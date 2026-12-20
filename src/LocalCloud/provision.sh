#!/usr/bin/env bash
# Provision Meadow devices with LocalCloud (register device ID + RSA public key) and test logins.
#
#   provision.sh from-device [--org ORG] [--name NAME]
#       Read the ID and public key from the device attached to the Meadow CLI
#       (`meadow device provision --gen-command`, which needs no Meadow.Cloud account) and register it.
#
#   provision.sh register --id ID --public-key <file|PEM> [--org ORG] [--name NAME]
#       Register a device from a known ID and public key.
#
#   provision.sh from-ssh --id ID [--key ~/.ssh/id_rsa] [--org ORG] [--name NAME]
#       Desktop Meadow (Windows/Mac/Linux) authenticates with ~/.ssh/id_rsa. Register that key's
#       public half under the desktop device's ID.
#
#   provision.sh keygen --id ID [--dir DIR] [--org ORG] [--name NAME]
#       Generate a new RSA key pair in DIR (default ./keys/<ID>) and register it. For tests and
#       simulated devices; real F7 devices keep their private key in hardware.
#
#   provision.sh login --id ID --private-key FILE
#       Log in exactly as Meadow.Core does, decrypt the response with the private key, and print
#       the JWT and its claims. Verifies the whole provisioning/login path without a device.
#
#   provision.sh list | show <ID> | delete <ID>
#
# Environment: LOCALCLOUD_URL (default http://localhost:5080)
set -euo pipefail

LOCALCLOUD_URL="${LOCALCLOUD_URL:-http://localhost:5080}"

die() { echo "error: $*" >&2; exit 1; }
need() { command -v "$1" >/dev/null 2>&1 || die "'$1' is required but not installed"; }
usage() { sed -n '2,28p' "$0" | sed 's/^# \{0,1\}//'; exit "${1:-0}"; }

api() {
  # api <method> <path> [curl args...]  -- prints the body, fails on HTTP >= 400
  local method=$1 path=$2; shift 2
  local out code
  out=$(mktemp)
  code=$(curl -sS -o "$out" -w '%{http_code}' -X "$method" "$LOCALCLOUD_URL$path" "$@") \
    || { rm -f "$out"; die "cannot reach LocalCloud at $LOCALCLOUD_URL (is 'docker compose up -d' running?)"; }
  cat "$out"; echo
  rm -f "$out"
  [ "$code" -lt 400 ] || die "$method $path returned HTTP $code"
}

json_escape() { printf '%s' "$1" | awk 'BEGIN{ORS=""} {gsub(/\\/,"\\\\"); gsub(/"/,"\\\""); if (NR>1) print "\\n"; print}'; }

# json_field <name>: reads JSON on stdin, prints the string value of the first "<name>": "..."
json_field() { tr -d '\n' | sed -n "s/.*\"$1\": *\"\([^\"]*\)\".*/\1/p"; }

register() {
  local id=$1 public_key=$2 org=$3 name=$4
  [ -n "$id" ] || die "device id is required"
  [ -n "$public_key" ] || die "public key is required"
  local body="{\"id\":\"$(json_escape "$id")\",\"publicKey\":\"$(json_escape "$public_key")\""
  [ -n "$org" ] && body+=",\"orgId\":\"$(json_escape "$org")\""
  [ -n "$name" ] && body+=",\"name\":\"$(json_escape "$name")\""
  body+="}"
  api POST /api/devices -H 'Content-Type: application/json' -d "$body"
}

parse_common() {
  # sets ID ORG NAME and leaves the rest in REST
  ID="" ORG="" NAME="" REST=()
  while [ $# -gt 0 ]; do
    case "$1" in
      --id) ID=$2; shift 2 ;;
      --org) ORG=$2; shift 2 ;;
      --name) NAME=$2; shift 2 ;;
      -h|--help) usage ;;
      *) REST+=("$1"); shift ;;
    esac
  done
}

cmd_register() {
  parse_common "$@"
  set -- ${REST[@]+"${REST[@]}"}
  local key=""
  while [ $# -gt 0 ]; do
    case "$1" in
      --public-key) key=$2; shift 2 ;;
      *) die "unknown register option $1" ;;
    esac
  done
  [ -n "$key" ] || die "register needs --public-key"
  [ -f "$key" ] && key=$(cat "$key")
  register "$ID" "$key" "$ORG" "$NAME"
}

cmd_from_device() {
  parse_common "$@"
  [ ${#REST[@]} -eq 0 ] || die "unknown from-device option ${REST[0]}"
  need meadow
  echo "Reading ID and public key from the attached device (meadow device provision --gen-command)..." >&2
  local out line
  out=$(meadow device provision --gen-command 2>&1) || { echo "$out" >&2; die "meadow CLI failed"; }
  line=$(printf '%s\n' "$out" | grep -- '--id "' | tail -1)
  [ -n "$line" ] || { echo "$out" >&2; die "could not find the provisioning command in the CLI output"; }

  local id key
  id=$(printf '%s' "$line" | sed -n 's/.*--id "\([^"]*\)".*/\1/p')
  key=$(printf '%s' "$line" | sed -n 's/.*-k "\([^"]*\)".*/\1/p')
  [ -n "$id" ] && [ -n "$key" ] || die "could not parse id/public key from: $line"
  echo "Device ID: $id" >&2
  register "$id" "$key" "$ORG" "$NAME"
}

cmd_from_ssh() {
  parse_common "$@"
  set -- ${REST[@]+"${REST[@]}"}
  local key_file="$HOME/.ssh/id_rsa"
  while [ $# -gt 0 ]; do
    case "$1" in
      --key) key_file=$2; shift 2 ;;
      *) die "unknown from-ssh option $1" ;;
    esac
  done
  need ssh-keygen
  [ -n "$ID" ] || die "from-ssh needs --id (the desktop device's UniqueID)"
  [ -f "$key_file" ] || die "private key not found: $key_file"
  local pub="$key_file.pub"
  [ -f "$pub" ] || die "public key not found: $pub"
  grep -q '^ssh-rsa ' "$pub" || die "$pub is not an RSA key; Meadow.Core needs RSA"
  # Same conversion Core and the CLI use for desktop keys: OpenSSH public key -> PEM "RSA PUBLIC KEY".
  local pem; pem=$(ssh-keygen -e -m pem -f "$pub")
  register "$ID" "$pem" "$ORG" "$NAME"
}

cmd_keygen() {
  parse_common "$@"
  set -- ${REST[@]+"${REST[@]}"}
  local dir=""
  while [ $# -gt 0 ]; do
    case "$1" in
      --dir) dir=$2; shift 2 ;;
      *) die "unknown keygen option $1" ;;
    esac
  done
  need openssl
  [ -n "$ID" ] || die "keygen needs --id"
  dir=${dir:-keys/$ID}
  mkdir -p "$dir"
  local priv="$dir/private.pem" pub="$dir/public.pem"
  [ ! -f "$priv" ] || die "$priv already exists; delete it or use another --dir"
  # PKCS#1 ("BEGIN RSA PRIVATE KEY") -- the format Meadow.Core's desktop path expects.
  openssl genrsa -traditional -out "$priv" 2048 2>/dev/null || openssl genrsa -out "$priv" 2048 2>/dev/null
  chmod 600 "$priv"
  openssl rsa -in "$priv" -RSAPublicKey_out -out "$pub" 2>/dev/null
  echo "Key pair written to $dir (private.pem, public.pem)" >&2
  register "$ID" "$(cat "$pub")" "$ORG" "$NAME"
}

cmd_login() {
  parse_common "$@"
  set -- ${REST[@]+"${REST[@]}"}
  local key_file=""
  while [ $# -gt 0 ]; do
    case "$1" in
      --private-key) key_file=$2; shift 2 ;;
      *) die "unknown login option $1" ;;
    esac
  done
  need openssl
  [ -n "$ID" ] || die "login needs --id"
  [ -f "$key_file" ] || die "login needs --private-key <file>"

  local response enc_key enc_token iv tmp
  response=$(api POST /api/devices/login -H 'Content-Type: application/json' -d "{\"Id\":\"$(json_escape "$ID")\"}")
  enc_key=$(printf '%s' "$response" | json_field encryptedKey)
  enc_token=$(printf '%s' "$response" | json_field encryptedToken)
  iv=$(printf '%s' "$response" | json_field iv)
  [ -n "$enc_key" ] && [ -n "$enc_token" ] && [ -n "$iv" ] || die "unexpected login response: $response"

  tmp=$(mktemp -d)
  # Same steps as Core: RSA (PKCS#1 v1.5) -> AES key; AES-256-CBC with IV -> JWT.
  printf '%s' "$enc_key" | openssl base64 -d -A > "$tmp/key.enc"
  openssl pkeyutl -decrypt -inkey "$key_file" -pkeyopt rsa_padding_mode:pkcs1 -in "$tmp/key.enc" -out "$tmp/key.bin" \
    || { rm -rf "$tmp"; die "RSA decrypt failed -- private key does not match the registered public key"; }
  local key_hex iv_hex jwt
  key_hex=$(od -An -vtx1 "$tmp/key.bin" | tr -d ' \n')
  iv_hex=$(printf '%s' "$iv" | openssl base64 -d -A | od -An -vtx1 | tr -d ' \n')
  jwt=$(printf '%s' "$enc_token" | openssl base64 -d -A | openssl enc -d -aes-256-cbc -K "$key_hex" -iv "$iv_hex") \
    || { rm -rf "$tmp"; die "AES decrypt failed"; }
  rm -rf "$tmp"

  local payload
  payload=$(printf '%s' "$jwt" | cut -d. -f2 | tr '_-' '/+')
  while [ $(( ${#payload} % 4 )) -ne 0 ]; do payload+="="; done
  echo "Login OK for $ID" >&2
  echo "JWT: $jwt"
  echo "Claims: $(printf '%s' "$payload" | openssl base64 -d -A)"
}

need curl
[ $# -gt 0 ] || usage 1
command=$1; shift
case "$command" in
  register) cmd_register "$@" ;;
  from-device) cmd_from_device "$@" ;;
  from-ssh) cmd_from_ssh "$@" ;;
  keygen) cmd_keygen "$@" ;;
  login) cmd_login "$@" ;;
  list) api GET /api/devices ;;
  show) [ $# -eq 1 ] || die "show needs a device id"; api GET "/api/devices/$1" ;;
  delete) [ $# -eq 1 ] || die "delete needs a device id"; api DELETE "/api/devices/$1" >/dev/null; echo "Deleted $1" ;;
  -h|--help|help) usage ;;
  *) echo "unknown command: $command" >&2; usage 1 ;;
esac
