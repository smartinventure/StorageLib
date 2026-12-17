#!/bin/bash
# Publishes StorageLib.AotSmoke with Native AOT and runs it against a throwaway SFTP server on 127.0.0.1.
#
# Usage: Tools/AotSmoke/run-aot-smoke.sh <openssh|rclone|rclone-links|rclone-storage> [--listing]
#   openssh       /usr/sbin/sshd started as the current user (not root) with its own config, host key, client key and
#                 authorized_keys in a temporary folder; links are resolved by REALPATH as on any OpenSSH server.
#                 Overwriting moves must be atomic there.
#   rclone        rclone serve sftp over a local folder (links are not shown by rclone, the link checks are skipped).
#   rclone-links  the same with --links, so rclone shows symbolic links.
#   rclone-storage RcloneStorage itself (it starts its own rclone serve sftp from the options JSON); rclone shows no
#                 links there, the link checks are skipped.
#   --listing     SshStorage sends its exact-path requests through directory listings, the fallback for when the
#                 reflection binding is unavailable. Overwriting moves are not atomic then and are only reported.
# Environment: DOTNET (default: dotnet), RCLONE (default: rclone), SSHD (default: /usr/sbin/sshd),
#              TMPDIR (where the temporary folder goes), KEEP_SMOKE_DIR=1 (keep that folder, with its throwaway keys
#              and logs, instead of removing it on exit). Nothing outside that folder is touched; ~/.ssh is not used.
# Needs python3 (to pick a free port and write the rclone options) and ssh-keygen/sshd or rclone.
# Fails if the publish reports any IL (trim or AOT) warning.
set -euo pipefail

MODE="${1:-}"
REQUESTS="${2:-}"
DOTNET="${DOTNET:-dotnet}"
RCLONE="${RCLONE:-rclone}"
SSHD="${SSHD:-/usr/sbin/sshd}"
SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
STARTUP_SECONDS=3

case "$MODE" in
  openssh|rclone|rclone-links|rclone-storage) ;;
  *) echo "usage: $0 <openssh|rclone|rclone-links|rclone-storage> [--listing]" >&2; exit 2 ;;
esac
if [ "$MODE" = rclone-storage ] && [ -n "$REQUESTS" ]; then
  echo "--listing applies to SshStorage only, not to rclone-storage" >&2; exit 2
fi
case "$REQUESTS" in
  ''|--listing) ;;
  *) echo "usage: $0 <openssh|rclone|rclone-links|rclone-storage> [--listing]" >&2; exit 2 ;;
esac

case "$(uname -m)" in
  aarch64|arm64) RID=linux-arm64 ;;
  x86_64) RID=linux-x64 ;;
  *) echo "unsupported machine $(uname -m)" >&2; exit 2 ;;
esac

WORK="$(mktemp -d "${TMPDIR:-/tmp}/storagelib-aot-smoke.XXXXXX")"
chmod 700 "$WORK"
mkdir -p "$WORK/root" "$WORK/outside"
SERVER_PID=""
cleanup() {
  if [ -n "$SERVER_PID" ] && kill -0 "$SERVER_PID" 2>/dev/null; then
    kill "$SERVER_PID"
    wait "$SERVER_PID" 2>/dev/null || true
  fi
  if [ "${KEEP_SMOKE_DIR:-}" = 1 ]; then
    echo "kept $WORK"
  else
    rm -rf -- "$WORK"
  fi
}
trap cleanup EXIT

"$DOTNET" publish "$SCRIPT_DIR/StorageLib.AotSmoke.csproj" -c Release -r "$RID" -o "$WORK/app" \
  -nodeReuse:false -p:UseSharedCompilation=false -p:GeneratePackageOnBuild=false > "$WORK/publish.log" 2>&1 \
  || { tail -30 "$WORK/publish.log"; exit 1; }
if grep -qE "warning IL[0-9]+" "$WORK/publish.log"; then
  grep -E "warning IL[0-9]+" "$WORK/publish.log" | sort -u
  echo "FAIL: the Native AOT publish reported IL warnings"
  exit 1
fi
echo "publish: no IL warnings"

# The checks write files straight into the served folder; rclone would not see them behind its directory cache. Set as
# an environment flag so the rclone that RcloneStorage starts inherits it too.
export RCLONE_DIR_CACHE_TIME=0s
PORT="$(python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1])')"
OPTIONS=()
case "$MODE" in
  openssh)
    ssh-keygen -q -t ed25519 -N '' -f "$WORK/host_key"
    ssh-keygen -q -t ed25519 -N '' -f "$WORK/client_key"
    cp "$WORK/client_key.pub" "$WORK/authorized_keys"
    cat > "$WORK/sshd_config" <<CONFIG
Port $PORT
ListenAddress 127.0.0.1
HostKey $WORK/host_key
PidFile $WORK/sshd.pid
AuthorizedKeysFile $WORK/authorized_keys
AllowUsers $(id -un)
PubkeyAuthentication yes
PasswordAuthentication no
KbdInteractiveAuthentication no
UsePAM no
StrictModes no
Subsystem sftp internal-sftp
CONFIG
    "$SSHD" -D -e -f "$WORK/sshd_config" > "$WORK/server.log" 2>&1 &
    SERVER_PID=$!
    CONNECTION="sftp://$(id -un)@127.0.0.1:$PORT?keyFile=$WORK/client_key"
    BASE="$WORK/root"
    if [ -z "$REQUESTS" ]; then OPTIONS+=(--expect-atomic); fi
    ;;
  rclone|rclone-links)
    USER_NAME="u$(head -c 6 /dev/urandom | od -An -tx1 | tr -d ' \n')"
    PASSWORD="$(head -c 18 /dev/urandom | base64 | tr '+/' 'xy')"
    : > "$WORK/rclone.conf"
    EXTRA=()
    if [ "$MODE" = rclone-links ]; then EXTRA+=(--links); else OPTIONS+=(--no-links); fi
    # The password goes through the environment (rclone reads every flag as RCLONE_<FLAG>), not the command line.
    RCLONE_PASS="$PASSWORD" "$RCLONE" serve sftp "$WORK/root" --addr "127.0.0.1:$PORT" --user "$USER_NAME" \
      --config "$WORK/rclone.conf" --cache-dir "$WORK/cache" --log-file "$WORK/server.log" "${EXTRA[@]}" &
    SERVER_PID=$!
    CONNECTION="sftp://$USER_NAME:$PASSWORD@127.0.0.1:$PORT"
    BASE="/"
    ;;
  rclone-storage)
    printf '[smoke]\ntype = alias\nremote = %s\n' "$WORK/root" > "$WORK/rclone.conf"
    CONNECTION="$(python3 -c 'import json,sys; print(json.dumps({"RemoteName": "smoke", "ExecutablePath": sys.argv[1], "ConfigPath": sys.argv[2], "CacheFolder": sys.argv[3], "UseWriteCache": False}))' "$(command -v "$RCLONE")" "$WORK/rclone.conf" "$WORK/cache")"
    BASE=""
    OPTIONS+=(--no-links)
    STARTUP_SECONDS=0
    ;;
esac

if [ -n "$REQUESTS" ]; then OPTIONS+=("$REQUESTS"); fi
sleep "$STARTUP_SECONDS"
echo "server: $MODE (pid ${SERVER_PID:-started by RcloneStorage}, port $PORT), folder $WORK"
set +e
export STORAGELIB_SMOKE_CONNECTION="$CONNECTION"
"$WORK/app/StorageLib.AotSmoke" - "$BASE" "$WORK/root" "$WORK/outside" "${OPTIONS[@]}"
RESULT=$?
set -e
if [ "$RESULT" -ne 0 ] && [ -f "$WORK/server.log" ]; then
  echo "--- server log (last lines)"
  tail -20 "$WORK/server.log"
fi
exit $RESULT
