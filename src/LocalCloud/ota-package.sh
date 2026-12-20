#!/usr/bin/env bash
# Create, upload and publish Meadow OTA packages (.mpak) for LocalCloud.
#
#   ota-package.sh create  (--project <path> | --source <dir>) [options]
#   ota-package.sh upload  <file.mpak> [--id ID] [--description TEXT] [--os-version VER]
#   ota-package.sh publish <package-id> <device-id>... [--metadata TEXT]
#   ota-package.sh list
#   ota-package.sh show    <package-id>
#   ota-package.sh delete  <package-id>
#   ota-package.sh firmware            # OS versions available for app+OS bundles
#
# create options:
#   --project <path>     Build a Meadow app project with the Meadow CLI
#                        (`meadow cloud package create`) and package the result.
#   --source <dir>       Package an already-built output folder as-is.
#   --os-version <ver>   Target OS version, written to info.json. When the LocalCloud firmware
#                        cache has this version, the server also builds an app+OS bundle.
#   --name <file.mpak>   Output file name (default: <folder>-<timestamp>.mpak)
#   --output <dir>       Output folder for --source (default: current directory)
#   -c <config>          Build configuration for --project (default: Release)
#   --upload             Upload the package after creating it
#   --id <id>            Package id to use when uploading (default: file name without .mpak)
#   --description <text> Package description when uploading
#   --publish <device>   After uploading, send an OTA notification to this device
#                        (repeatable; implies --upload)
#
# Environment: LOCALCLOUD_URL (default http://localhost:5080)
#
# An .mpak is a zip archive: app files under app/, plus info.json at the root
# ({"v":"1.0","osVersion":"<ver>"}), the layout the Meadow CLI produces.
set -euo pipefail

LOCALCLOUD_URL="${LOCALCLOUD_URL:-http://localhost:5080}"

die() { echo "error: $*" >&2; exit 1; }
need() { command -v "$1" >/dev/null 2>&1 || die "'$1' is required but not installed"; }
usage() { sed -n '2,32p' "$0" | sed 's/^# \{0,1\}//'; exit "${1:-0}"; }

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

json_escape() { printf '%s' "$1" | sed -e 's/\\/\\\\/g' -e 's/"/\\"/g'; }

cmd_upload() {
  local file="" id="" description="" os_version=""
  while [ $# -gt 0 ]; do
    case "$1" in
      --id) id=$2; shift 2 ;;
      --description) description=$2; shift 2 ;;
      --os-version) os_version=$2; shift 2 ;;
      -h|--help) usage ;;
      -*) die "unknown upload option $1" ;;
      *) file=$1; shift ;;
    esac
  done
  [ -n "$file" ] || die "upload needs a .mpak file"
  [ -f "$file" ] || die "file not found: $file"

  local size meta query=""
  size=$(wc -c < "$file" | tr -d ' ')
  meta="{\"description\":\"$(json_escape "$description")\",\"fileSize\":$size"
  [ -n "$os_version" ] && meta+=",\"osVersion\":\"$(json_escape "$os_version")\""
  meta+="}"
  [ -n "$id" ] && query="?id=$id"

  echo "Uploading $file ($size bytes) to $LOCALCLOUD_URL ..." >&2
  api POST "/api/packages$query" -F "file=@$file;type=application/octet-stream" -F "json=$meta"
}

cmd_publish() {
  local id="" metadata="" devices=()
  while [ $# -gt 0 ]; do
    case "$1" in
      --metadata) metadata=$2; shift 2 ;;
      -h|--help) usage ;;
      -*) die "unknown publish option $1" ;;
      *) if [ -z "$id" ]; then id=$1; else devices+=("$1"); fi; shift ;;
    esac
  done
  [ -n "$id" ] || die "publish needs a package id"
  [ ${#devices[@]} -gt 0 ] || die "publish needs at least one device id"

  local list="" d
  for d in "${devices[@]}"; do list+="${list:+,}\"$(json_escape "$d")\""; done
  api POST "/api/packages/$id/publish" -H 'Content-Type: application/json' \
    -d "{\"deviceIds\":[$list],\"metadata\":\"$(json_escape "$metadata")\"}"
}

create_from_source() {
  local source=$1 os_version=$2 name=$3 output=$4
  [ -d "$source" ] || die "source folder not found: $source"
  need zip
  [ -n "$(ls -A "$source")" ] || die "source folder is empty: $source"

  local staging; staging=$(mktemp -d)
  mkdir -p "$staging/app"
  cp -R "$source"/. "$staging/app/"
  printf '{"v":"1.0","osVersion":"%s"}' "$(json_escape "$os_version")" > "$staging/info.json"

  mkdir -p "$output"
  local target; target="$(cd "$output" && pwd)/$name"
  rm -f "$target"
  (cd "$staging" && zip -qr -X "$target" app info.json)
  rm -rf "$staging"
  echo "$target"
}

create_from_project() {
  local project=$1 os_version=$2 name=$3 config=$4
  need meadow
  [ -e "$project" ] || die "project not found: $project"
  local project_dir
  if [ -d "$project" ]; then project_dir=$(cd "$project" && pwd); else project_dir=$(cd "$(dirname "$project")" && pwd); fi

  local marker; marker=$(mktemp)
  local args=(cloud package create "$project" -c "$config" -n "$name")
  [ -n "$os_version" ] && args+=(-v "$os_version")
  echo "Running: meadow ${args[*]}" >&2
  meadow "${args[@]}" >&2 || die "meadow cloud package create failed"

  # The CLI writes the mpak under the project's bin/ folder; pick the one it just wrote.
  local mpak
  mpak=$(find "$project_dir" -name "$name" -newer "$marker" -type f 2>/dev/null | head -1)
  rm -f "$marker"
  [ -n "$mpak" ] || die "could not find $name produced by the Meadow CLI under $project_dir"
  echo "$mpak"
}

cmd_create() {
  local project="" source="" os_version="" name="" output="." config="Release"
  local upload=false id="" description="" publish=()
  while [ $# -gt 0 ]; do
    case "$1" in
      --project) project=$2; shift 2 ;;
      --source) source=$2; shift 2 ;;
      --os-version) os_version=$2; shift 2 ;;
      --name) name=$2; shift 2 ;;
      --output) output=$2; shift 2 ;;
      -c|--configuration) config=$2; shift 2 ;;
      --upload) upload=true; shift ;;
      --id) id=$2; shift 2 ;;
      --description) description=$2; shift 2 ;;
      --publish) publish+=("$2"); upload=true; shift 2 ;;
      -h|--help) usage ;;
      *) die "unknown create option $1" ;;
    esac
  done
  [ -n "$project$source" ] || die "create needs --project or --source"
  [ -z "$project" ] || [ -z "$source" ] || die "use either --project or --source, not both"

  if [ -z "$name" ]; then
    local base; base=$(basename "${project:-$source}"); base=${base%.csproj}
    name="${base}-$(date -u +%Y%m%d%H%M%S).mpak"
  fi
  case "$name" in *.mpak) ;; *) name="$name.mpak" ;; esac

  local mpak
  if [ -n "$source" ]; then
    mpak=$(create_from_source "$source" "$os_version" "$name" "$output")
  else
    mpak=$(create_from_project "$project" "$os_version" "$name" "$config")
  fi
  echo "Created $mpak" >&2
  unzip -l "$mpak" 2>/dev/null | tail -1 | awk '{print "  " $2 " files, " $1 " bytes uncompressed"}' >&2 || true

  if $upload; then
    [ -n "$id" ] || id=$(basename "$mpak" .mpak)
    cmd_upload "$mpak" --id "$id" --description "$description" ${os_version:+--os-version "$os_version"}
    if [ ${#publish[@]} -gt 0 ]; then
      cmd_publish "$id" "${publish[@]}"
    fi
  fi
}

need curl
[ $# -gt 0 ] || usage 1
command=$1; shift
case "$command" in
  create) cmd_create "$@" ;;
  upload) cmd_upload "$@" ;;
  publish) cmd_publish "$@" ;;
  list) api GET /api/packages ;;
  show) [ $# -eq 1 ] || die "show needs a package id"; api GET "/api/packages/$1" ;;
  delete) [ $# -eq 1 ] || die "delete needs a package id"; api DELETE "/api/packages/$1" >/dev/null; echo "Deleted $1" ;;
  firmware) api GET /api/firmware ;;
  -h|--help|help) usage ;;
  *) echo "unknown command: $command" >&2; usage 1 ;;
esac
