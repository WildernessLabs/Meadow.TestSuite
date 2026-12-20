# LocalCloud Device Test Plan

Hardware tests for LocalCloud against a real Meadow device running Meadow.Core. The scripted
checks in `smoke-test.sh` cover the server side. This plan covers what only a device can
show: Core's login and decryption in F7 hardware, MQTT with device credentials, telemetry,
commands and OTA.

Work through the sections in order; each builds on the previous one. Every step has the
command to run and the result to expect. Steps marked **Manual** need a physical action; the
command block then checks the result. Record results in the checkboxes and the Results table
at the end, and keep `$LOGS` for any failure.

## Not yet verified (highest risk)

| Area | Why it is uncertain | Covered by |
|------|---------------------|-----------|
| Login response parsing and F7 hardware decryption | Only checked with OpenSSL. Core reads `Iv` while LocalCloud sends `iv` (as Meadow.Cloud does); this relies on Core's JSON parser ignoring case. | 3.3 |
| OTA message parsing | Mirrors Meadow.Cloud's message, including `MpakId` vs Core's `MpakID` and the `PublishedOn` date format. | 6.4 |
| Installing a downloaded package | Download, resume and CRC are tested; extraction and install by the OS are not. | 6.6, 6.7 |
| `ota-package.sh create --project` | Wraps `meadow cloud package create`; not run. | 6.1 |
| `provision.sh from-device` | Wraps `meadow device provision --gen-command`; not run. | 2.1 |

## Setup

### Terminals

| Terminal | Used for |
|----------|----------|
| **A** | Device: deploy and capture the device's console (`meadow app run`, `meadow listen`). Holds the USB connection, so stop it (Ctrl-C) before any other `meadow` command. |
| **B** | Everything else: LocalCloud, scripts, checks. |

Run the variable block below in **both** terminals, after filling in the values.

```bash
# --- fill these in ---
export LAN_IP=192.168.1.50                       # this machine's LAN address
export APP=~/src/MyMeadowApp/MyMeadowApp.csproj  # Meadow app project used for testing
export DEVICE_OS=2.5.7.30                        # device's current OS (from 'meadow device info')
export OTHER_OS=                                 # a different OS version in the firmware cache (section 7), or leave empty

# --- derived ---
export LC=/Users/markstevens/GitHub/WildernessLabs/Meadow.TestSuite/src/LocalCloud
export LOCALCLOUD_URL=http://localhost:5080
export LOCALCLOUD_PUBLIC_URL=http://$LAN_IP:5080
export APP_DIR=$(dirname "$APP")
export LOGS=$LC/test-logs/$(date +%Y%m%d)
mkdir -p "$LOGS"

# Writes the app's app.config.yaml for a test configuration.
#   cloud_config <UseAuthentication true|false> <EnableUpdates true|false>
cloud_config() {
  cat > "$APP_DIR/app.config.yaml" <<EOF
Logging:
  LogLevel:
    Default: Trace
MeadowCloud:
  Enabled: true
  UseAuthentication: $1
  AuthHostname: http://$LAN_IP:5080
  DataHostname: http://$LAN_IP:5080
  MqttHostname: $LAN_IP
  MqttPort: 1883
  EnableUpdates: $2
  EnableHealthMetrics: true
  HealthMetricsIntervalMinutes: 1
EOF
  echo "app.config.yaml: UseAuthentication=$1 EnableUpdates=$2"
}

# Shorthand used throughout
dev_log()   { grep -iE "$1" "$LOGS/device.log" | tail -${2:-5}; }           # search the device console
cloud_log() { (cd "$LC" && docker compose logs --no-log-prefix localcloud 2>&1) | grep -iE "$1" | tail -${2:-5}; }
mqtt_log()  { (cd "$LC" && docker compose logs --no-log-prefix mosquitto 2>&1) | grep -iE "$1" | tail -${2:-5}; }
```

### Prerequisites

| # | Check | Command | Expected | Pass |
|---|-------|---------|----------|------|
| P.1 | Docker running | `docker info --format '{{.ServerVersion}}'` | A version number | [ ] |
| P.2 | Meadow CLI installed | `meadow --version` | A version number | [ ] |
| P.3 | Device attached and selected | `meadow device info` | Device details print | [ ] |
| P.4 | Record device ID and OS | `meadow device info \| grep -iE "processor id\|serial\|os version"` | Set `DEVICE_OS` above; note the ID below | [ ] |
| P.5 | Back up the app's config (restored in section 9) | `cp -n "$APP_DIR/app.config.yaml" "$APP_DIR/app.config.yaml.orig" 2>/dev/null; ls "$APP_DIR"/app.config.yaml*` | `.orig` copy exists (if the app had a config) | [ ] |
| P.6 | Firmware for OTA bundles (only for section 7) | `meadow firmware list` | `$OTHER_OS` listed; if not: `meadow firmware download -v $OTHER_OS` | [ ] |

Device ID: `__________`. Then, in both terminals:

```bash
export DEVICE_ID=REPLACE_ME   # the device ID from P.4, uppercase
```

### Test hooks in the app

Core sends health metrics and handles OTA on its own; the hooks below make the rest
visible. Add them to the app's `Initialize()` (or `Run()`) for the duration of testing:

```csharp
// Version marker -- change for the OTA test (section 6)
Resolver.Log.Info("LOCALCLOUD-TEST app version 1");

// Commands (1.5, 3.7)
Resolver.CommandService?.Subscribe(cmd =>
    Resolver.Log.Info($"LOCALCLOUD-TEST command {cmd.CommandName} " +
        string.Join(",", cmd.Arguments?.Select(a => $"{a.Key}={a.Value}") ?? Array.Empty<string>())));

// Telemetry (1.4, 3.6)
_ = Task.Run(async () =>
{
    while (true)
    {
        await Task.Delay(TimeSpan.FromSeconds(30));
        await Resolver.MeadowCloudService.SendLog("Information", "LOCALCLOUD-TEST log");
        await Resolver.MeadowCloudService.SendEvent(100, "LOCALCLOUD-TEST event",
            new Dictionary<string, object> { ["value"] = 42 });
    }
});

// OTA progress (6.x)
if (Resolver.UpdateService is { } updates)
{
    updates.UpdateAvailable += (s, info, c) => Resolver.Log.Info($"LOCALCLOUD-TEST update available {info.ID}");
    updates.UpdateRetrieved += (s, info, c) => Resolver.Log.Info($"LOCALCLOUD-TEST update retrieved {info.ID}");
    updates.UpdateFailure   += (s, info, c) => Resolver.Log.Info($"LOCALCLOUD-TEST update FAILED {info?.ID}");
}
```

## 0. Start LocalCloud

| # | Step | Command (terminal B) | Expected | Pass |
|---|------|---------|----------|------|
| 0.1 | Start the stack | `cd "$LC" && docker compose up -d --build` | Both containers started | [ ] |
| 0.2 | Server-side checks | `"$LC/smoke-test.sh"` | Ends with `All smoke tests passed.` | [ ] |
| 0.3 | Health | `curl -s $LOCALCLOUD_URL/health \| grep -E '"status"\|brokerConfigured\|requireAuth'` | `"ok"`, `true`, `false` | [ ] |
| 0.4 | Reachable on the LAN address | `curl -s -o /dev/null -w '%{http_code}\n' http://$LAN_IP:5080/health; nc -z -w 3 $LAN_IP 1883 && echo mqtt-open` | `200` and `mqtt-open` | [ ] |
| 0.5 | Clean telemetry baseline | `curl -s -X DELETE $LOCALCLOUD_URL/admin/records -w '%{http_code}\n'` | `204` | [ ] |

If 0.4 fails, allow incoming connections to Docker on ports 5080 and 1883 in the macOS firewall.

## 1. Unauthenticated device (baseline)

Proves networking, telemetry and MQTT without login, so later failures can be pinned on
authentication.

| # | Step | Command | Expected | Pass |
|---|------|---------|----------|------|
| 1.1 | Configure | B: `cloud_config false false` | `UseAuthentication=false EnableUpdates=false` | [ ] |
| 1.2 | Build, deploy, capture console | A: `meadow app run "$APP" 2>&1 \| tee "$LOGS/device.log"` | App starts; leave running | [ ] |
| 1.3 | Cloud service started without login | B: `dev_log "cloud\|LOCALCLOUD-TEST app version" 10` | `LOCALCLOUD-TEST app version 1`; no `Attempting to login` | [ ] |
| 1.4 | Device on the broker, anonymously | B: `mqtt_log "connected.*$DEVICE_ID"` | `New client connected ... as <DEVICE_ID>` with no `u'...'` | [ ] |
| 1.5 | Subscribed to literal `{OID}` topics | B: `dev_log "subscribing to" 4` | `'{OID}/commands/<ID>'` and `'{OID}/ota/<ID>'` | [ ] |
| 1.6 | Telemetry arrives (wait 1 min) | B: `sleep 60; curl -s $LOCALCLOUD_URL/admin/logs \| grep -c LOCALCLOUD-TEST; curl -s $LOCALCLOUD_URL/admin/events \| grep -c '"EventId"'` | Both counts > 0 | [ ] |
| 1.7 | Telemetry is anonymous | B: `curl -s $LOCALCLOUD_URL/admin/logs \| grep -c '"deviceId"'` | `0` | [ ] |
| 1.8 | Send a command | B: `curl -s -X POST $LOCALCLOUD_URL/admin/devices/$DEVICE_ID/commands -H 'Content-Type: application/json' -d '{"commandName":"Test","arguments":{"Value":1}}' \| grep -A3 topics` | Topic `{OID}/commands/<ID>` | [ ] |
| 1.9 | Device handled it | B: `sleep 3; dev_log "LOCALCLOUD-TEST command"` | `LOCALCLOUD-TEST command Test Value=1` | [ ] |

Stop terminal A (Ctrl-C) before section 2.

## 2. Provisioning

| # | Step | Command (terminal B) | Expected | Pass |
|---|------|---------|----------|------|
| 2.1 | Provision from the attached device | `"$LC/provision.sh" from-device --name "Bench F7" \| tee "$LOGS/provision.json"` | Prints `Device ID: <ID>`; JSON with `"orgId": "local"` and `BEGIN PUBLIC KEY` | [ ] |
| 2.2 | ID and key match the CLI's own output | see block below | `ID match` and `key match` | [ ] |
| 2.3 | Stored | `"$LC/provision.sh" list \| grep -c "\"id\": \"$DEVICE_ID\""; ls "$LC/store/devices/$DEVICE_ID.json"` | `1` and the file path | [ ] |
| 2.4 | Re-provisioning is idempotent | `"$LC/provision.sh" from-device --name "Bench F7" > /dev/null && echo ok` | `ok` | [ ] |
| 2.5 | Org conflict is rejected | `"$LC/provision.sh" from-device --org other-org; echo "exit=$?"` | `error: ... returned HTTP 400`, `exit=1` | [ ] |

Block for 2.2:

```bash
gen=$(meadow device provision --gen-command 2>&1 | grep -- '--id "')
cli_id=$(echo "$gen" | sed -n 's/.*--id "\([^"]*\)".*/\1/p' | tr a-z A-Z)
cli_key=$(echo "$gen" | sed -n 's/.*-k "\([^"]*\)".*/\1/p' | sed 's/-----[A-Z ]*-----//g' | tr -d ' \n')
lc_key=$("$LC/provision.sh" show "$cli_id" | tr -d '\n' | sed 's/.*"publicKey": "\([^"]*\)".*/\1/' | sed 's/\\n//g; s/-----[A-Z ]*-----//g' | tr -d ' ')
[ "$cli_id" = "$DEVICE_ID" ] && echo "ID match" || echo "ID MISMATCH: cli=$cli_id expected=$DEVICE_ID"
[ "$cli_key" = "$lc_key" ] && echo "key match" || echo "KEY MISMATCH"
```

If 2.1 fails, register by hand and note the failure:

```bash
gen=$(meadow device provision --gen-command 2>&1 | grep -- '--id "')
"$LC/provision.sh" register --id "$(echo "$gen" | sed -n 's/.*--id "\([^"]*\)".*/\1/p')" \
  --public-key "$(echo "$gen" | sed -n 's/.*-k "\([^"]*\)".*/\1/p')" --name "Bench F7"
```

## 3. Authenticated device

| # | Step | Command | Expected | Pass |
|---|------|---------|----------|------|
| 3.1 | Configure | B: `cloud_config true false` | `UseAuthentication=true EnableUpdates=false` | [ ] |
| 3.2 | Build, deploy, capture console | A: `meadow app run "$APP" 2>&1 \| tee "$LOGS/device.log"` | App starts; leave running | [ ] |
| 3.3 | **Login and hardware decrypt** | B: `sleep 30; dev_log "login\|authentication\|decrypt" 8` | `Attempting to login to http://<LAN_IP>:5080/api/devices/login`, `decrypting auth payload`, `✓ Authentication completed successfully` | [ ] |
| 3.4 | Server side of the login | B: `cloud_log "logged in\|unprovisioned"` | `Device <ID> logged in (org local)` | [ ] |
| 3.5 | Broker login with ID + JWT | B: `mqtt_log "connected.*$DEVICE_ID"` | `New client connected ... as <ID> (... u'<ID>')` | [ ] |
| 3.6 | Subscribed with the org from the JWT | B: `dev_log "subscribing to" 4` | `'local/commands/<ID>'` and `'local/ota/<ID>'` (not `{OID}`) | [ ] |
| 3.7 | Telemetry attributed to the device | B: `curl -s -X DELETE $LOCALCLOUD_URL/admin/records; sleep 60; curl -s $LOCALCLOUD_URL/admin/logs \| grep -c "\"deviceId\": \"$DEVICE_ID\""` | > 0 | [ ] |
| 3.8 | Send a command | B: `curl -s -X POST $LOCALCLOUD_URL/admin/devices/$DEVICE_ID/commands -H 'Content-Type: application/json' -d '{"commandName":"Test","arguments":{"Value":2}}' \| grep -A3 topics` | Topics `local/commands/<ID>` and `{OID}/commands/<ID>` | [ ] |
| 3.9 | Handled exactly once | B: `sleep 3; dev_log "LOCALCLOUD-TEST command Test Value=2" 5 \| wc -l` | `1` | [ ] |
| 3.10 | Login recorded | B: `"$LC/provision.sh" show $DEVICE_ID \| grep lastLoginOn` | A timestamp | [ ] |

Failure triage for 3.3 (`dev_log "cloud" 30` shows the context):

| Device log | Likely cause |
|------------|--------------|
| `has likely not been provisioned` | Login returned 404: compare `$DEVICE_ID` with `provision.sh list` |
| `invalid auth payload - deserialization failed` | Core could not parse the login response (field names/case) |
| `RSA decrypt failure` | Registered public key does not match the device; repeat section 2 |
| `AES decrypt failure` | Key length, padding or IV handling differs from Meadow.Cloud |
| No login attempt at all | `AuthHostname` unreachable: repeat 0.4 |

Leave terminal A running for section 4.

## 4. Token lifetime and recovery

| # | Step | Command | Expected | Pass |
|---|------|---------|----------|------|
| 4.1 | Server restart keeps the session | B: `cd "$LC" && docker compose restart localcloud && sleep 75 && curl -s "$LOCALCLOUD_URL/admin/logs?limit=10000" \| grep -c "\"deviceId\": \"$DEVICE_ID\""` | Count keeps growing (run twice, a minute apart) | [ ] |
| 4.2 | Broker restart: device reconnects | B: `cd "$LC" && docker compose restart mosquitto && sleep 60 && mqtt_log "connected.*$DEVICE_ID" 1` | A new `New client connected ... as <ID>` after the restart | [ ] |
| 4.3 | Commands after reconnect | B: `curl -s -X POST $LOCALCLOUD_URL/admin/devices/$DEVICE_ID/commands -H 'Content-Type: application/json' -d '{"commandName":"Test","arguments":{"Value":3}}' > /dev/null; sleep 3; dev_log "Value=3"` | `LOCALCLOUD-TEST command Test Value=3` | [ ] |
| 4.4 | Re-login after 60 minutes | B: `sleep 3900; cloud_log "Device $DEVICE_ID logged in" 3` | Two or more login lines about 60 min apart; then repeat 4.3 with `Value=4` | [ ] |
| 4.5 | Unprovisioned device | B: `"$LC/provision.sh" delete $DEVICE_ID`, then A: Ctrl-C and `meadow device reset && meadow listen -t 2>&1 \| tee -a "$LOGS/device.log"`, then B: `sleep 60; dev_log "not been provisioned"; cloud_log "unprovisioned"` | Device: `this device has likely not been provisioned`; server: `Login from unprovisioned device`; app keeps running | [ ] |
| 4.6 | Re-provision | A: Ctrl-C. B: `"$LC/provision.sh" from-device --name "Bench F7" > /dev/null && echo ok` | `ok` | [ ] |
| 4.7 | **Manual:** LocalCloud down at boot | B: `cd "$LC" && docker compose stop localcloud`. A: `meadow device reset && meadow listen -t 2>&1 \| tee -a "$LOGS/device.log"`. B: `sleep 60; docker compose start localcloud; sleep 90; cloud_log "Device $DEVICE_ID logged in" 1` | Device retries, then a login line appears after the start | [ ] |

## 5. Strict mode

| # | Step | Command | Expected | Pass |
|---|------|---------|----------|------|
| 5.1 | Enable | B: `cd "$LC" && LOCALCLOUD_REQUIRE_AUTH=true docker compose up -d localcloud && sleep 10 && curl -s $LOCALCLOUD_URL/health \| grep requireAuth` | `"requireAuth": true` | [ ] |
| 5.2 | Authenticated device still works | A: Ctrl-C, `meadow device reset && meadow listen -t 2>&1 \| tee -a "$LOGS/device.log"`. B: `sleep 90; cloud_log "Device $DEVICE_ID logged in" 1; curl -s -X POST $LOCALCLOUD_URL/admin/devices/$DEVICE_ID/commands -H 'Content-Type: application/json' -d '{"commandName":"Test","arguments":{"Value":5}}' \| grep -A2 topics; sleep 3; dev_log "Value=5"` | Login line; topics list only `local/commands/<ID>`; device handles `Value=5` | [ ] |
| 5.3 | Unauthenticated device is refused | A: Ctrl-C. B: `cloud_config false false`. A: `meadow app run "$APP" 2>&1 \| tee -a "$LOGS/device.log"`. B: `sleep 90; cloud_log "401\|token required" 3; dev_log "401\|Unauthorized" 3` | Telemetry rejected with 401 | [ ] |
| 5.4 | Unauthenticated device gets no commands | B: `curl -s -X POST $LOCALCLOUD_URL/admin/devices/$DEVICE_ID/commands -H 'Content-Type: application/json' -d '{"commandName":"Test","arguments":{"Value":6}}' > /dev/null; sleep 5; dev_log "Value=6" \| wc -l` | `0` | [ ] |
| 5.5 | Back to default mode | A: Ctrl-C. B: `cd "$LC" && docker compose up -d localcloud && sleep 10 && curl -s $LOCALCLOUD_URL/health \| grep requireAuth` | `"requireAuth": false` | [ ] |

## 6. OTA: app update

| # | Step | Command | Expected | Pass |
|---|------|---------|----------|------|
| 6.1 | Configure for updates; deploy version 1 | B: `cloud_config true true`. A: `meadow app run "$APP" 2>&1 \| tee "$LOGS/device.log"`. B: `sleep 60; dev_log "app version\|Authentication completed" 3` | `app version 1`, authenticated | [ ] |
| 6.2 | **Manual:** make version 2 | In the app source change `app version 1` to `app version 2` | Saved | [ ] |
| 6.3 | Build the package (Meadow CLI) | A: Ctrl-C (frees the device). B: `cd "$LC" && ./ota-package.sh create --project "$APP" --os-version $DEVICE_OS --name app-v2.mpak 2>&1 \| tee "$LOGS/package.txt"` | `Created .../app-v2.mpak` | [ ] |
| 6.4 | Package layout | B: `MPAK=$(sed -n 's/^Created //p' "$LOGS/package.txt"); unzip -l "$MPAK" \| grep -E " app/App.dll\| info.json"; unzip -p "$MPAK" info.json` | `app/App.dll`, `info.json`; `{"v":"1.0","osVersion":"<DEVICE_OS>"}` | [ ] |
| 6.5 | Upload | B: `./ota-package.sh upload "$MPAK" --id app-v2 \| grep -E '"crc"\|hasOsBundle\|warning'; ls store/packages/app-v2.mpak` | A `crc`; file exists | [ ] |
| 6.6 | Restart console capture | A: `meadow listen -t 2>&1 \| tee -a "$LOGS/device.log"` | Device console visible | [ ] |
| 6.7 | Publish | B: `./ota-package.sh publish app-v2 $DEVICE_ID \| grep -A3 topics` | Includes `local/ota/<ID>` | [ ] |
| 6.8 | **Core parses the OTA message** | B: `sleep 10; dev_log "update available\|LOCALCLOUD-TEST update\|manifest" 5` | `LOCALCLOUD-TEST update available app-v2` | [ ] |
| 6.9 | Download from LocalCloud | B: `sleep 60; dev_log "download\|Content-Range\|size" 6` | Download from `http://<LAN_IP>:5080/api/packages/app-v2/download`; file size logged | [ ] |
| 6.10 | CRC validated | B: `dev_log "CRC\|hash\|Validat" 3` | No `Skipping CRC hash check`; no `CRC hash mismatch` | [ ] |
| 6.11 | Extracted and applied | B: `dev_log "Contents of Update\|app/\|reset to apply" 10` | Update tree lists `app/...`; `Requesting a device reset to apply the Update` | [ ] |
| 6.12 | Running version 2 | B: `sleep 120; dev_log "LOCALCLOUD-TEST app version" 2` | Last line `app version 2` | [ ] |
| 6.13 | **Manual:** interrupted download resumes | B: `./ota-package.sh upload "$MPAK" --id app-v2b > /dev/null && ./ota-package.sh publish app-v2b $DEVICE_ID > /dev/null`. As soon as `dev_log "download"` shows progress, switch off the Wi-Fi access point for 30 s, then switch it on. Then: `sleep 180; dev_log "Resuming from offset\|update retrieved" 3; cloud_log "app-v2b" 5` | `Resuming from offset <n>` with n > 0; `update retrieved app-v2b` | [ ] |

If 6.8 shows nothing: `dev_log "MQTT message\|ota\|deserial\|Exception" 20` shows whether the
message arrived and failed to parse, and `cloud_log "Published.*ota"` confirms it was sent.
Check `$LOCALCLOUD_PUBLIC_URL` is the LAN address, not `localhost`.

## 7. OTA: app + OS bundle

Skip unless `$OTHER_OS` is set (P.6).

| # | Step | Command (terminal B) | Expected | Pass |
|---|------|---------|----------|------|
| 7.1 | Version can be bundled | `cd "$LC" && ./ota-package.sh firmware \| tr -d ' \n' \| grep -o "\"version\":\"$OTHER_OS\",\"bundleable\":[a-z]*"` | `...,"bundleable":true` | [ ] |
| 7.2 | Build and upload for the other OS | A: Ctrl-C. B: `./ota-package.sh create --project "$APP" --os-version $OTHER_OS --name app-os.mpak --upload --id app-os 2>&1 \| grep -E '"hasOsBundle"\|osBundleCrc\|warning'` | `"hasOsBundle": true` | [ ] |
| 7.3 | Bundle contents | `curl -s -o /tmp/app-os-withos.mpak "$LOCALCLOUD_URL/api/packages/app-os/download?withos=true" && unzip -l /tmp/app-os-withos.mpak \| grep -E " os/\| firmware/"` | `os/Meadow.OS.Runtime.bin`, `os/Meadow.OS.Update.bin`, `firmware/*.bin` | [ ] |
| 7.4 | Publish | A: `meadow listen -t 2>&1 \| tee -a "$LOGS/device.log"`. B: `./ota-package.sh publish app-os $DEVICE_ID \| grep -E "OsVersion\|MpakWithOsDownloadUrl"` | Both fields present | [ ] |
| 7.5 | Device chose the OS bundle | `sleep 120; dev_log "requires an OS update\|withos" 3` | `This OTA requires an OS update.`; download URL ends `?withos=true` | [ ] |
| 7.6 | Device on the new OS | After it restarts — A: Ctrl-C. B: `meadow device info \| grep -i "os version"` | `$OTHER_OS` | [ ] |

## 8. Persistence

| # | Step | Command (terminal B) | Expected | Pass |
|---|------|---------|----------|------|
| 8.1 | Record state | `cd "$LC" && ./provision.sh list \| grep -c '"id"' > /tmp/lc-before; ./ota-package.sh list \| grep -c '"id"' >> /tmp/lc-before; cat /tmp/lc-before` | Device and package counts | [ ] |
| 8.2 | Remove containers and volumes | `docker compose down -v && docker compose up -d && sleep 15` | Stack back up | [ ] |
| 8.3 | State survived | `./provision.sh list \| grep -c '"id"'; ./ota-package.sh list \| grep -c '"id"'` | Same counts as 8.1 | [ ] |
| 8.4 | Device logs in without re-provisioning | A: `meadow device reset && meadow listen -t 2>&1 \| tee -a "$LOGS/device.log"`. B: `sleep 90; cloud_log "Device $DEVICE_ID logged in" 1; mqtt_log "connected.*$DEVICE_ID" 1` | Login line and broker connection (broker account recreated at login) | [ ] |

## 9. Clean up

| # | Step | Command | Expected | Pass |
|---|------|---------|----------|------|
| 9.1 | Restore the app's config | B: `[ -f "$APP_DIR/app.config.yaml.orig" ] && mv "$APP_DIR/app.config.yaml.orig" "$APP_DIR/app.config.yaml"; git -C "$APP_DIR" status --short app.config.yaml` | Original config back | [ ] |
| 9.2 | **Manual:** remove the test hooks from the app | Revert the `LOCALCLOUD-TEST` code | Removed | [ ] |
| 9.3 | Remove test packages | B: `cd "$LC" && for p in app-v2 app-v2b app-os; do ./ota-package.sh delete $p 2>/dev/null; done` | `Deleted ...` | [ ] |
| 9.4 | Keep the logs | B: `ls -la "$LOGS"` | `device.log`, `provision.json`, `package.txt` (attach to the results) | [ ] |
| 9.5 | Stop LocalCloud (optional) | B: `cd "$LC" && docker compose down` | Containers removed; `store/` kept | [ ] |

## Results

| Section | Result | Tester / date | Notes |
|---------|--------|---------------|-------|
| P Prerequisites | | | |
| 0 Start | | | |
| 1 Unauthenticated | | | |
| 2 Provisioning | | | |
| 3 Authenticated | | | |
| 4 Lifetime / recovery | | | |
| 5 Strict mode | | | |
| 6 OTA app | | | |
| 7 OTA app + OS | | | |
| 8 Persistence | | | |

Device: `______`  OS: `______`  Meadow.Core branch/commit: `______`  CLI: `______`
