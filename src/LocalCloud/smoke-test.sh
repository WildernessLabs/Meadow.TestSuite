#!/usr/bin/env bash
# Exercises every LocalCloud endpoint the way Meadow.Core uses it.
# Requires: the docker compose stack running (docker compose up -d --build), curl, zip, unzip.
set -euo pipefail

cd "$(dirname "$0")"
BASE="${BASE:-http://localhost:${HTTP_PORT:-5080}}"
export LOCALCLOUD_URL="$BASE"
DEVICE="${DEVICE:-smoketestdevice01}"
DEVICE_UC=$(echo "$DEVICE" | tr '[:lower:]' '[:upper:]')
PKG=smoke-ota
TMP=$(mktemp -d)
SUB_PID=
trap 'rm -rf "$TMP"; kill $SUB_PID 2>/dev/null || true' EXIT

pass() { echo "  PASS: $*"; }
fail() { echo "  FAIL: $*"; exit 1; }

echo "== health"
curl -fsS "$BASE/health" | grep -q '"mqttConnected": true' && pass "server up, MQTT connected" || fail "health"

echo "== telemetry (as Core's CloudDataQueue sends it)"
curl -fsS "$BASE/admin/records" -X DELETE
curl -fsS -X POST "$BASE/api/logs" -H 'Content-Type: application/json' \
  -d '{"Severity":"Information","Message":"smoke log","Timestamp":"2026-01-01T00:00:00Z","Exception":null}'
curl -fsS -X POST "$BASE/api/bulkevents" -H 'Content-Type: application/json' \
  -d '[{"EventId":100,"Description":"a","Measurements":{"t":21.5},"Timestamp":"2026-01-01T00:00:00Z"},{"EventId":101,"Description":"b","Measurements":{},"Timestamp":"2026-01-01T00:00:01Z"}]'
[ "$(curl -fsS "$BASE/admin/logs" | grep -c '"sequence"')" = 1 ] && pass "1 log recorded" || fail "log count"
[ "$(curl -fsS "$BASE/admin/events" | grep -c '"sequence"')" = 2 ] && pass "2 bulk events recorded" || fail "event count"

echo "== provisioning + login (UseAuthentication: true path)"
AUTH_DEV=SMOKEAUTHDEVICE01
./provision.sh delete "$AUTH_DEV" > /dev/null
./provision.sh keygen --id "$AUTH_DEV" --dir "$TMP/keys" --org smoke-org --name "Smoke test" > "$TMP/dev.json" 2>/dev/null
grep -q '"orgId": "smoke-org"' "$TMP/dev.json" && grep -q 'BEGIN RSA PUBLIC KEY' "$TMP/dev.json" \
  && pass "device registered with its public key" || fail "register: $(cat "$TMP/dev.json")"
[ -f "store/devices/$AUTH_DEV.json" ] && pass "device persisted in ./store/devices" || echo "  SKIP: store check"
code=$(curl -s -o /dev/null -w '%{http_code}' -X POST "$BASE/api/devices/login" -H 'Content-Type: application/json' -d '{"Id":"NOSUCHDEVICE"}')
[ "$code" = 404 ] && pass "unprovisioned device login returns 404" || fail "unprovisioned login returned $code"
./provision.sh login --id "$AUTH_DEV" --private-key "$TMP/keys/private.pem" > "$TMP/login.txt" 2>/dev/null \
  && pass "login response decrypts with the device's private key (RSA + AES, as Core does)" || fail "login/decrypt"
JWT=$(sed -n 's/^JWT: //p' "$TMP/login.txt")
grep -q '"oid":"smoke-org"' "$TMP/login.txt" && grep -q "\"sub\":\"$AUTH_DEV\"" "$TMP/login.txt" \
  && pass "JWT carries sub=$AUTH_DEV, oid=smoke-org" || fail "claims: $(cat "$TMP/login.txt")"
openssl genrsa -out "$TMP/other.pem" 2048 2>/dev/null
./provision.sh login --id "$AUTH_DEV" --private-key "$TMP/other.pem" > /dev/null 2>&1 \
  && fail "login decrypted with the wrong key" || pass "wrong private key cannot decrypt the token"

curl -fsS -X POST "$BASE/api/logs" -H "Authorization: Bearer $JWT" -H 'Content-Type: application/json' \
  -d '{"Severity":"Information","Message":"authenticated log","Timestamp":"2026-01-01T00:00:00Z"}'
curl -fsS "$BASE/admin/logs" | grep -q "\"deviceId\": \"$AUTH_DEV\"" && pass "telemetry with bearer token attributed to $AUTH_DEV" || fail "attribution"
code=$(curl -s -o /dev/null -w '%{http_code}' -X POST "$BASE/api/logs" -H "Authorization: Bearer ${JWT}x" -H 'Content-Type: application/json' -d '{}')
[ "$code" = 401 ] && pass "tampered token rejected with 401" || fail "tampered token returned $code"

docker compose exec -T mosquitto mosquitto_sub -V mqttv5 -u "$AUTH_DEV" -P "$JWT" -i "$AUTH_DEV" -v -F '%t|%P|%p' \
  -t "smoke-org/commands/$AUTH_DEV" -C 1 -W 15 > "$TMP/authmqtt.txt" &
AUTH_SUB=$!
sleep 2
curl -fsS -X POST "$BASE/admin/devices/$AUTH_DEV/commands" -H 'Content-Type: application/json' \
  -d '{"commandName":"Ping"}' > /dev/null
wait $AUTH_SUB || true
grep -q "^smoke-org/commands/$AUTH_DEV|commandName:Ping|" "$TMP/authmqtt.txt" \
  && pass "device connects to the broker with ID + JWT and gets commands on smoke-org/commands/$AUTH_DEV" \
  || fail "authenticated MQTT: $(cat "$TMP/authmqtt.txt")"
docker compose exec -T mosquitto mosquitto_sub -V mqttv5 -u "$AUTH_DEV" -P wrong -t x -C 1 -W 3 > /dev/null 2>&1 \
  && fail "broker accepted a wrong password" || pass "broker rejects a wrong password"
./provision.sh delete "$AUTH_DEV" > /dev/null

echo "== MQTT: subscribe as the device would (literal {OID})"
docker compose exec -T mosquitto mosquitto_sub -V mqttv5 -v -F '%t|%P|%p' \
  -t "{OID}/commands/$DEVICE_UC" -t "{OID}/ota/$DEVICE_UC" -C 2 -W 30 > "$TMP/mqtt.txt" &
SUB_PID=$!
sleep 2

echo "== command"
curl -fsS -X POST "$BASE/admin/devices/$DEVICE/commands" -H 'Content-Type: application/json' \
  -d '{"commandName":"SetInterval","arguments":{"Seconds":30}}' > /dev/null

echo "== OTA: create package with ota-package.sh"
OS_VERSION=$(curl -fsS "$BASE/api/firmware" | tr -d ' \n' | grep -o '"version":"[^"]*","bundleable":true' | head -1 | sed 's/"version":"\([^"]*\)".*/\1/' || true)
mkdir -p "$TMP/build"
head -c 200000 /dev/urandom > "$TMP/build/App.dll"
echo '{"Lifecycle":{"RestartOnAppFailure":true}}' > "$TMP/build/app.config.json"
./ota-package.sh create --source "$TMP/build" --output "$TMP" --name app.mpak ${OS_VERSION:+--os-version "$OS_VERSION"} 2>/dev/null
unzip -l "$TMP/app.mpak" | grep -q ' app/App.dll' && unzip -p "$TMP/app.mpak" info.json | grep -q '"v":"1.0"' \
  && pass "mpak has app/ and info.json" || fail "mpak layout"

echo "== OTA: upload (persisted in the store)"
./ota-package.sh upload "$TMP/app.mpak" --id "$PKG" --description "smoke test" > "$TMP/pkg.json" 2>/dev/null
grep -q '"crc"' "$TMP/pkg.json" && pass "package uploaded" || fail "upload: $(cat "$TMP/pkg.json")"
[ -f "store/packages/$PKG.mpak" ] && [ -f "store/packages/$PKG.json" ] && pass "stored on host in ./store/packages" \
  || echo "  SKIP: store check (LOCALCLOUD_STORE is not ./store)"
code=$(curl -s -o /dev/null -w '%{http_code}' -X POST "$BASE/api/packages?id=bad" -F "file=@$TMP/build/App.dll")
[ "$code" = 400 ] && pass "non-zip upload rejected" || fail "non-zip upload returned $code"

echo "== OTA: download as Core does (resumable, Content-Digest)"
URL="$BASE/api/packages/$PKG/download"
curl -fsS -D "$TMP/h1" -o "$TMP/part1" -H 'Range: bytes=0-49999' "$URL"
curl -fsS -D "$TMP/h2" -o "$TMP/part2" -H 'Range: bytes=50000-' "$URL"
grep -qi '^HTTP/1.1 206' "$TMP/h2" && pass "range request returns 206" || fail "range"
cat "$TMP/part1" "$TMP/part2" | cmp -s - "$TMP/app.mpak" && pass "resumed download is byte-identical" || fail "download mismatch"
crc=$(grep -i '^content-digest:' "$TMP/h1" | sed 's/.*meadowCrc=//I' | tr -d '\r')
grep -q "\"crc\": \"$crc\"" "$TMP/pkg.json" && pass "Content-Digest meadowCrc=$crc" || fail "digest"

if [ -n "$OS_VERSION" ]; then
  grep -q '"hasOsBundle": true' "$TMP/pkg.json" && pass "app+OS bundle built for OS $OS_VERSION" || fail "no OS bundle"
  curl -fsS -o "$TMP/withos.mpak" "$URL?withos=true"
  unzip -l "$TMP/withos.mpak" | grep -q ' os/Meadow.OS.Runtime.bin' && unzip -l "$TMP/withos.mpak" | grep -q ' firmware/MeadowComms.bin' \
    && pass "bundle contains os/ and firmware/" || fail "bundle layout"
else
  echo "  SKIP: OS bundle (no complete firmware version in the firmware cache)"
fi

echo "== OTA: publish"
./ota-package.sh publish "$PKG" "$DEVICE" --metadata smoke > /dev/null 2>&1

wait $SUB_PID || true
echo "== received on MQTT"
cat "$TMP/mqtt.txt"
grep -q "^{OID}/commands/$DEVICE_UC|commandName:SetInterval|{\"Seconds\":30}" "$TMP/mqtt.txt" \
  && pass "command delivered with commandName user property" || fail "command not received"
grep -q "^{OID}/ota/$DEVICE_UC|.*\"MpakDownloadUrl\":\"[^\"]*/api/packages/$PKG/download\"" "$TMP/mqtt.txt" \
  && pass "OTA message delivered" || fail "OTA not received"
if [ -n "$OS_VERSION" ]; then
  grep -q "\"MpakWithOsDownloadUrl\":\"[^\"]*/api/packages/$PKG/download?withos=true\"" "$TMP/mqtt.txt" \
    && pass "OTA message advertises OS bundle" || fail "OS bundle URL missing"
fi
curl -fsS "$BASE/admin/publishes" | grep -q "\"packageId\": \"$PKG\"" && pass "publish recorded in history" || fail "publish history"

./ota-package.sh delete "$PKG" > /dev/null
[ ! -f "store/packages/$PKG.mpak" ] && pass "package deleted" || fail "delete"
echo "All smoke tests passed."
