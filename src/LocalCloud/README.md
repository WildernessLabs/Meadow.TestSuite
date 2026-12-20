# LocalCloud

A local stand-in for Meadow.Cloud for testing the cloud services in
[Meadow.Core](https://github.com/WildernessLabs/Meadow.Core) (`source/Meadow.Core/Cloud`)
without the hosted service. It runs entirely in Docker and covers everything Core's cloud
code does: device provisioning and login, telemetry, commands and OTA updates.

| Container    | Purpose                                                              | Host port |
|--------------|----------------------------------------------------------------------|-----------|
| `mosquitto`  | MQTT v5 broker; Core subscribes here for commands and OTA notices    | `1883`    |
| `localcloud` | Provisioning/login, telemetry, OTA package store, admin API (.NET 8) | `5080`    |

> Port 5080 rather than 5000 because macOS AirPlay Receiver holds 5000.

To test against a real device, follow [TEST-PLAN.md](TEST-PLAN.md).

## Start / stop

```bash
cd src/LocalCloud
# The URL the *device* uses to download OTA packages -- your machine's LAN address:
export LOCALCLOUD_PUBLIC_URL=http://192.168.1.50:5080
docker compose up -d --build
./smoke-test.sh                       # optional: verifies every endpoint end to end
docker compose logs -f localcloud     # watch logins and telemetry arrive
docker compose down
```

Settings can go in a `.env` file next to `docker-compose.yml` instead of the shell:

| Variable                  | Default                                                 | Purpose |
|---------------------------|---------------------------------------------------------|---------|
| `LOCALCLOUD_PUBLIC_URL`   | address of the admin request                            | Base URL put in OTA messages; must be reachable by the device |
| `LOCALCLOUD_STORE`        | `./store`                                               | Host folder for devices, signing key, packages and history |
| `LOCALCLOUD_REQUIRE_AUTH` | `false`                                                 | `true`: devices must log in; anonymous HTTP and MQTT access is refused |
| `LOCALCLOUD_DEFAULT_ORG`  | `local`                                                 | Org for devices provisioned without one |
| `MEADOW_FIRMWARE_DIR`     | `~/Library/Application Support/WildernessLabs/Firmware` | Meadow CLI firmware cache for app+OS bundles (Linux: `~/.local/share/WildernessLabs/Firmware`) |
| `MQTT_ADMIN_PASSWORD`     | `localcloud-admin`                                      | Broker admin password, shared by both containers |
| `HTTP_PORT` / `MQTT_PORT` | `5080` / `1883`                                         | Host ports |
| `LOCALCLOUD_ORG_ID`       | literal `{OID}`                                         | See [Topics and orgs](#topics-and-orgs) |

## Point a device at it

In the Meadow app's `app.config.yaml` (replace the IP with this machine's address):

```yaml
MeadowCloud:
  Enabled: true
  UseAuthentication: true   # needs the device provisioned (below); false skips login entirely
  AuthHostname: http://192.168.1.50:5080
  DataHostname: http://192.168.1.50:5080
  MqttHostname: 192.168.1.50
  MqttPort: 1883            # anything other than 8883 means no TLS
  EnableUpdates: true       # OTA
  EnableHealthMetrics: true # optional: health events
```

By default both modes work at once: provisioned devices with `UseAuthentication: true` and
unprovisioned devices with `UseAuthentication: false`. Set `LOCALCLOUD_REQUIRE_AUTH=true` to
allow only the first.

## Provisioning and login

How it works in Meadow.Cloud, and here:

1. **Keys stay on the device.** An F7 has its RSA key pair built into the hardware; the
   private key never leaves it. Desktop Meadow uses `~/.ssh/id_rsa`.
2. **Provisioning registers the public key** against the device ID and an org
   (`POST /api/devices`). The cloud never sees or issues private keys.
3. **Login** (`POST /api/devices/login`, body `{"Id": "<DEVICE ID>"}`, no credentials): the
   server signs a JWT (`sub` = device ID, `oid` = org, 60-minute lifetime, `mqtt-acl` =
   `<org>/#`), encrypts it with a fresh AES-256 key, and encrypts that key with the device's
   public key. Only the device's private key can recover the token.
4. **The JWT is then the device's credential**: the bearer token for telemetry and package
   downloads, and the MQTT password (username = device ID). Core also reads `oid` from it to
   fill in `{OID}` in its topics.

LocalCloud differences: it signs tokens with a local key (`store/keys/jwt-signing.pem`,
created on first start; public half at `/.well-known/jwks.json`) instead of Azure Key Vault,
and it enforces MQTT access with Mosquitto's dynamic-security plugin instead of EMQX's JWT
check: on each login the server sets the device's broker password to the new JWT, limited to
`<org>/#`. Provisioning needs no user account, and there are no plan/device limits.

```bash
# A real device on USB: read its ID and public key through the Meadow CLI and register it.
# (Uses `meadow device provision --gen-command`, which needs no Meadow.Cloud login.)
./provision.sh from-device --name "Bench F7" [--org my-org]

# A known ID and public key (e.g. copied from `meadow device provision --gen-command`):
./provision.sh register --id <DEVICE_ID> --public-key device-public.pem

# Desktop Meadow (Windows/Mac/Linux) authenticates with ~/.ssh/id_rsa:
./provision.sh from-ssh --id <DESKTOP_DEVICE_ID>

# A throwaway key pair for tests and simulated devices (written to ./keys/<ID>, git-ignored):
./provision.sh keygen --id TESTDEVICE01

# Log in exactly as Core does and decrypt the response -- checks the whole path without a device:
./provision.sh login --id TESTDEVICE01 --private-key keys/TESTDEVICE01/private.pem

./provision.sh list | show <ID> | delete <ID>
```

Devices are stored as `store/devices/<ID>.json`. Deleting a device also removes its broker
account. If Core logs *"this device has likely not been provisioned"*, the login returned 404:
the device ID is not registered.

## OTA updates

The flow matches Meadow.Cloud: **create** an .mpak, **upload** it to the package store,
**publish** it to devices over MQTT; Core then downloads it from the store.

```bash
export LOCALCLOUD_URL=http://localhost:5080   # where the scripts reach LocalCloud

# Build a Meadow app project with the Meadow CLI, upload it and push it to a device:
./ota-package.sh create --project ~/src/MyMeadowApp --os-version 2.5.7.30 \
    --id myapp-1.2 --publish <DEVICE_ID>

# Or package an existing build output folder as-is:
./ota-package.sh create --source ./bin/Release/net8.0/publish --name myapp-1.2.mpak

# Individual steps:
./ota-package.sh upload myapp-1.2.mpak --id myapp-1.2 --description "Fix sensor timing"
./ota-package.sh publish myapp-1.2 <DEVICE_ID> [<DEVICE_ID>...] [--metadata "any string"]
./ota-package.sh list | show <id> | delete <id>
./ota-package.sh firmware             # OS versions available for app+OS bundles
./ota-package.sh --help
```

**Package format.** An .mpak is a zip with the app files under `app/` and an `info.json`
at the root (`{"v":"1.0","osVersion":"<ver>"}`), the layout `meadow cloud package create`
produces. Uploads that are not zip archives are rejected, because Core extracts the package.

**Persistence.** Packages are stored under `store/packages`:

```
<id>.mpak          the package as uploaded
<id>_withos.mpak   app + OS bundle (only when one could be built)
<id>.json          metadata: name, description, osVersion, size, crc, bundle info, upload/publish times
```

**App + OS bundles.** As in Meadow.Cloud, when a package targets an OS version (the
`--os-version` flag, or `osVersion` in its `info.json`), the server builds a second package
with `os/Meadow.OS.Runtime.bin`, `os/Meadow.OS.Update.bin` and the ESP32 network firmware
under `firmware/` (`bootloader.bin`, `partition-table.bin`, `MeadowComms.bin`). Meadow.Cloud
takes these from Wilderness Labs' S3 bucket; LocalCloud takes them from the Meadow CLI
firmware cache mounted read-only at `/firmware`. If that version is not in the cache, the
package is still stored, without a bundle, and the upload response includes a warning;
run `meadow firmware download -v <ver>` and upload again.

The OTA message only includes `OsVersion` and `MpakWithOsDownloadUrl` when a bundle exists.
Core downloads the bundle instead of the app-only package when that `OsVersion` differs from
the OS on the device.

## Persistence

Everything LocalCloud keeps is in the host folder `$LOCALCLOUD_STORE` (`./store`), a bind
mount, so it survives container restarts, image rebuilds and `docker compose down -v`:

```
store/devices/      provisioned devices (ID, org, public key)
store/keys/         JWT signing key
store/packages/     OTA packages and metadata
store/*.jsonl       telemetry (logs, events) and publish history, reloaded at startup
```

Delete `./store` to start clean. (Devices then need provisioning again, and existing tokens
stop validating because the signing key changes.) The broker's own volume holds only queued
messages and broker accounts, which are recreated at each login, so `down -v` is safe.

## Endpoints

### Device-facing (what Core calls)

| Core does                                 | LocalCloud                                           |
|-------------------------------------------|------------------------------------------------------|
| `POST /api/devices/login`                 | Encrypted JWT for a provisioned device; 404 otherwise |
| `POST /api/logs`, `/api/events`           | Records one item (attributed to the device when a bearer token is sent) |
| `POST /api/bulklogs`, `/api/bulkevents`   | Records each item in the JSON array                  |
| MQTT connect (ID + JWT, or anonymous)     | Accepted per the rules above                         |
| MQTT subscribe `<org>/commands/<ID>`      | Receives commands from `/admin/devices/{id}/commands` |
| MQTT subscribe `<org>/ota/<ID>`           | Receives OTA messages from `/api/packages/{id}/publish` |
| `GET /api/packages/{id}/download[?withos=true]` | Serves the package, resumable (`Range`), with `Content-Digest: meadowCrc=<crc>` |

A bearer token that is present must be valid (else 401, after which Core logs in again, as
with Meadow.Cloud). Requests without one are accepted unless `LOCALCLOUD_REQUIRE_AUTH=true`.

### Management (same routes and shapes as Meadow.Cloud, no user auth)

| Route | Notes |
|-------|-------|
| `POST /api/devices` | `{id, publicKey, orgId?, name?, collectionId?}`, the body `meadow device provision` sends. Accepts `PUBLIC KEY` (F7) and `RSA PUBLIC KEY` (desktop) PEM, including single-line. |
| `GET /api/devices`, `GET /api/devices/{id}` | Device records |
| `POST /api/devices/{id}` | `{name?, publicKey?}` update |
| `DELETE /api/devices/{id}` | Removes the device and its broker account |
| `POST /api/packages[?id=<id>]` | multipart: `file` (.mpak) plus optional `json` = `{description, osVersion, crc, fileSize}` (what `meadow cloud package upload` sends). `crc` and `fileSize` are checked when given. |
| `GET /api/packages`, `GET /api/packages/{id}` | Package metadata |
| `DELETE /api/packages/{id}` | Removes the package, its bundle and its metadata |
| `POST /api/packages/{id}/publish` | `{"deviceIds": ["..."], "metadata": "..."}`. Meadow.Cloud publishes to a collection; LocalCloud takes device IDs. |
| `GET /api/firmware` | Firmware versions in the mounted cache and whether each can be bundled |
| `GET /.well-known/jwks.json` | Public key that verifies device JWTs |

`/api/v1/...` aliases are accepted for the `/api/devices` and `/api/packages` routes and
the telemetry routes.

### Admin / test harness

```bash
BASE=http://localhost:5080
curl $BASE/health
curl "$BASE/admin/logs?since=<sequence>&limit=<n>"
curl $BASE/admin/events
curl $BASE/admin/publishes
curl -X DELETE $BASE/admin/records   # clears logs/events; files are renamed *.jsonl.<timestamp>

# Send a command. "arguments" becomes the MQTT payload; commandName goes in the
# MQTT v5 user property Core reads.
curl -X POST $BASE/admin/devices/<DEVICE_ID>/commands -H 'Content-Type: application/json' \
  -d '{"commandName":"SetInterval","arguments":{"Seconds":30}}'

# Single-device publish shortcut
curl -X POST $BASE/admin/devices/<DEVICE_ID>/ota -H 'Content-Type: application/json' \
  -d '{"packageId":"myapp-1.2"}'
```

Commands and OTA messages are published with QoS 1. Core connects with a persistent
session, so a device that is offline receives them when it reconnects. To watch MQTT
traffic directly (the admin account can see everything):

```bash
docker compose exec mosquitto sh -c \
  'mosquitto_sub -V mqttv5 -u admin -P "$MQTT_ADMIN_PASSWORD" -v -F "%t | %P | %p" -t "#"'
```

### Topics and orgs

Core subscribes to `{OID}/commands/<ID>` and `{OID}/ota/<ID>`, replacing `{OID}` with the
`oid` claim of its JWT. Device IDs are uppercased, as Core does.

- **Authenticated device:** `{OID}` becomes the org it was provisioned with.
- **Unauthenticated device:** it has no JWT, so it subscribes to the *literal* topic
  `{OID}/commands/<ID>`.

When sending a command or publishing an update, LocalCloud publishes to the provisioned
org's topic and, unless `LOCALCLOUD_REQUIRE_AUTH=true`, also to the literal `{OID}` topic,
so the device receives it in either mode. Set `LOCALCLOUD_ORG_ID` only if you have changed
Core's unauthenticated behaviour.

## Layout

```
docker-compose.yml        both services
mosquitto/                broker config + entrypoint (initialises dynamic security)
LocalCloud.Server/        ASP.NET Core minimal API (routes in Program.cs)
provision.sh              provision devices, test logins
ota-package.sh            create / upload / publish OTA packages
smoke-test.sh             end-to-end check of every endpoint
store/  keys/             local state and generated keys (git-ignored)
```

LocalCloud.Server is intentionally not in `Meadow.TestSuite.sln`. It is a standalone
net8.0 web app; build it with `docker compose build` or `dotnet build` in its folder.
