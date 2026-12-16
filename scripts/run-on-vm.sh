#!/usr/bin/env bash
# scripts/run-on-vm.sh
# Build the desktop client on the host and launch it inside the libvirt test VM.
#
# Replaces the old run_guest.sh, which had to be invoked by hand from inside the
# guest and hardcoded both the host address and the publish path. This runs
# entirely from the host: it publishes for linux-x64, then drives the guest over
# the QEMU guest agent (the VM has no sshd).
#
# The guest sees the repo through the virtiofs share (tag "recontrol"), so the
# publish output is visible in the VM immediately — nothing is copied.
#
# Prerequisites:
#   host   - .NET 10 SDK, virsh, python3, a running libvirt domain
#   guest  - qemu-guest-agent with guest-exec enabled, dotnet runtime,
#            the virtiofs share mounted, and a logged-in graphical session
#
# Usage:
#   bash scripts/run-on-vm.sh                  # build + (re)launch
#   bash scripts/run-on-vm.sh --fake-audio     # launch with the 440 Hz fake audio source
#   bash scripts/run-on-vm.sh --no-build       # relaunch what is already published
#   bash scripts/run-on-vm.sh --stop           # stop the app in the guest
#   bash scripts/run-on-vm.sh --logs           # show the guest-side log tail
#
# Config via environment:
#   VM_NAME=debian13  GUEST_USER=test  GUEST_DISPLAY=:0
#   GUEST_MOUNT=/mnt/recontrol  HOST_PORT=3003  CONFIGURATION=Release
set -euo pipefail

VM_NAME="${VM_NAME:-debian13}"
GUEST_USER="${GUEST_USER:-test}"
GUEST_DISPLAY="${GUEST_DISPLAY:-:0}"
GUEST_MOUNT="${GUEST_MOUNT:-/mnt/recontrol}"
HOST_PORT="${HOST_PORT:-3003}"
CONFIGURATION="${CONFIGURATION:-Release}"

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
CSPROJ="$REPO_ROOT/ReControl.Desktop/ReControl.Desktop.csproj"
PUBLISH_DIR="$REPO_ROOT/publish-vm"
PUBLISH_NAME="publish-vm"
GUEST_APP_DIR="$GUEST_MOUNT/$PUBLISH_NAME"
GUEST_LOG="/tmp/recontrol-vm.out"

DO_BUILD=1
DO_STOP_ONLY=0
DO_LOGS_ONLY=0
ENABLE_FAKE_AUDIO=""
FAKE_AUDIO_SILENT=""
LOG_LEVEL=""

while [ $# -gt 0 ]; do
  case "$1" in
    --no-build)    DO_BUILD=0 ;;
    --stop)        DO_STOP_ONLY=1 ;;
    --logs)        DO_LOGS_ONLY=1 ;;
    --fake-audio)  ENABLE_FAKE_AUDIO="true" ;;
    --silent-audio) ENABLE_FAKE_AUDIO="true"; FAKE_AUDIO_SILENT="true" ;;
    --log-level)   shift; LOG_LEVEL="${1:-}" ;;
    -h|--help)     sed -n '2,30p' "${BASH_SOURCE[0]}" | sed 's|^# \{0,1\}||'; exit 0 ;;
    *) echo "Unknown option: $1 (try --help)" >&2; exit 2 ;;
  esac
  shift
done

# ---------------------------------------------------------------------------
# Guest agent plumbing
#
# virsh qemu-agent-command takes a JSON blob, so both the request and the
# base64-wrapped response are built with python3 rather than string-mangled in
# shell — the commands carry quotes, and hand-quoting them is how you get a
# script that silently runs the wrong thing.
# ---------------------------------------------------------------------------

GX_PY="$(mktemp "${TMPDIR:-/tmp}/recontrol-gx-XXXXXX.py")"
trap 'rm -f "$GX_PY"' EXIT

cat > "$GX_PY" <<'PYEOF'
import base64, json, subprocess, sys, time

domain, cmd = sys.argv[1], sys.argv[2]
arg3 = sys.argv[3] if len(sys.argv) > 3 else "120"
# "detach": fire the command and return without waiting for it to exit. Needed
# for launching the app — su's shell can outlive the backgrounded child, so
# polling guest-exec-status for "exited" would block until the timeout.
detach = arg3 == "detach"
wait = 0.0 if detach else float(arg3)


def agent(payload):
    r = subprocess.run(
        ["virsh", "--connect", "qemu:///system", "qemu-agent-command", domain, json.dumps(payload)],
        capture_output=True, text=True, timeout=60,
    )
    if r.returncode != 0:
        sys.stderr.write("guest agent error: " + r.stderr.strip() + "\n")
        sys.exit(1)
    return json.loads(r.stdout)


pid = agent({
    "execute": "guest-exec",
    "arguments": {"path": "/bin/sh", "arg": ["-c", cmd], "capture-output": not detach},
})["return"]["pid"]

if detach:
    sys.exit(0)

deadline = time.time() + wait
st = {}
while True:
    st = agent({"execute": "guest-exec-status", "arguments": {"pid": pid}})["return"]
    if st.get("exited"):
        break
    if time.time() > deadline:
        sys.stderr.write("timed out waiting for guest command\n")
        sys.exit(1)
    time.sleep(0.3)

for key in ("out-data", "err-data"):
    if st.get(key):
        sys.stdout.write(base64.b64decode(st[key]).decode("utf-8", "replace"))

sys.exit(st.get("exitcode", 0) or 0)
PYEOF

guest() { python3 "$GX_PY" "$VM_NAME" "$1" "${2:-120}"; }

# Count/kill only the real app process. `pgrep -f ReControl.Desktop` also matches
# the guest-exec shell running the query itself (its own command line contains
# the pattern), so it always over-reports; keying on comm=="dotnet" does not.
APP_PS_FILTER='ps -eo pid,comm,args --no-headers | awk '"'"'$2=="dotnet" && /ReControl\.Desktop\.dll/ {print $1}'"'"''
count_app() { guest "$APP_PS_FILTER | wc -l" 30 | tr -d '[:space:]'; }

# ---------------------------------------------------------------------------
# Preflight
# ---------------------------------------------------------------------------

for tool in virsh python3; do
  command -v "$tool" >/dev/null 2>&1 || { echo "ERROR: $tool not found on the host." >&2; exit 1; }
done

if ! virsh --connect qemu:///system domstate "$VM_NAME" 2>/dev/null | grep -q running; then
  echo "ERROR: libvirt domain '$VM_NAME' is not running." >&2
  echo "       Start it with:  virsh --connect qemu:///system start $VM_NAME" >&2
  exit 1
fi

if ! virsh --connect qemu:///system qemu-agent-command "$VM_NAME" '{"execute":"guest-ping"}' >/dev/null 2>&1; then
  echo "ERROR: no response from the QEMU guest agent in '$VM_NAME'." >&2
  echo "       Install and start it in the guest:  apt install qemu-guest-agent && systemctl start qemu-guest-agent" >&2
  exit 1
fi

# ---------------------------------------------------------------------------
# --stop / --logs short-circuits
# ---------------------------------------------------------------------------

stop_app() {
  echo "Stopping any running client in $VM_NAME..."
  # Deliberately thorough: a second live instance answers the same WebRTC offer
  # twice, which breaks signalling in a way that looks like an app bug.
  guest "PIDS=\$($APP_PS_FILTER); [ -n \"\$PIDS\" ] && kill \$PIDS 2>/dev/null; sleep 2; PIDS=\$($APP_PS_FILTER); [ -n \"\$PIDS\" ] && kill -9 \$PIDS 2>/dev/null; true" 40
  local remaining
  remaining="$(count_app)"
  echo "  running instances now: ${remaining:-0}"
}

if [ "$DO_LOGS_ONLY" -eq 1 ]; then
  echo "=== $GUEST_LOG (stdout/stderr) ==="
  guest "tail -n 40 $GUEST_LOG 2>&1 || echo '(no stdout log yet)'" 30
  echo ""
  echo "=== app log file ==="
  guest "tail -n 40 /home/$GUEST_USER/.local/share/recontrol/recontrol.log 2>&1 || echo '(no app log yet)'" 30
  exit 0
fi

if [ "$DO_STOP_ONLY" -eq 1 ]; then
  stop_app
  exit 0
fi

# ---------------------------------------------------------------------------
# Host IP as seen from the guest
# ---------------------------------------------------------------------------

HOST_IP="$(ip -4 addr show virbr0 2>/dev/null | awk '/inet /{print $2}' | cut -d/ -f1 | head -1)"
HOST_IP="${HOST_IP:-192.168.122.1}"
API_BASE_URL="http://${HOST_IP}:${HOST_PORT}"
WS_URL="ws://${HOST_IP}:${HOST_PORT}/cable"

echo "=== ReControl Desktop — run on VM ==="
echo "  Domain:   $VM_NAME  (guest user: $GUEST_USER, display: $GUEST_DISPLAY)"
echo "  Backend:  $API_BASE_URL"
echo "  Guest app dir: $GUEST_APP_DIR"

# ---------------------------------------------------------------------------
# Build
# ---------------------------------------------------------------------------

if [ "$DO_BUILD" -eq 1 ]; then
  # The linux .so ItemGroup in the csproj is conditioned on
  # RuntimeIdentifier == linux-x64, so a RID-less publish would ship the app
  # without FFmpeg and it would die at startup with "Unable to find FFMPEG binaries".
  if ! compgen -G "$REPO_ROOT/ReControl.Desktop/ffmpeg/libavcodec.so.62" >/dev/null 2>&1; then
    echo ""
    echo "=== Fetching FFmpeg .so libs (missing) ==="
    bash "$SCRIPT_DIR/fetch-ffmpeg-linux.sh"
  fi

  echo ""
  echo "=== Publishing ($CONFIGURATION, linux-x64, framework-dependent) ==="
  # Framework-dependent: the guest already has a dotnet runtime, and a
  # self-contained tree is ~5x more bytes to push over virtiofs on every build.
  dotnet publish "$CSPROJ" \
    -c "$CONFIGURATION" \
    -r linux-x64 \
    --no-self-contained \
    -o "$PUBLISH_DIR"

  if ! compgen -G "$PUBLISH_DIR/ffmpeg/libavcodec.so.62" >/dev/null 2>&1; then
    echo "ERROR: $PUBLISH_NAME/ffmpeg/libavcodec.so* missing after publish." >&2
    echo "       The app will fail at startup with 'Unable to find FFMPEG binaries'." >&2
    exit 1
  fi
  # dotnet publish copies the versioned .so files but not the SONAME symlinks
  # (libavcodec.so.62 -> libavcodec.so.62.x.y), and dlopen resolves by SONAME.
  # Recreate them in the publish output; harmless if they already exist.
  ( cd "$PUBLISH_DIR/ffmpeg" && for f in *.so.*.*.*; do
      [ -e "$f" ] || continue
      soname="${f%.*.*}"; [ -e "$soname" ] || ln -s "$f" "$soname"
      short="${soname%.*}"; [ -e "$short" ] || ln -s "$soname" "$short"
    done )
  echo "  FFmpeg .so present in publish output (SONAME symlinks ensured) — OK"
fi

if [ ! -f "$PUBLISH_DIR/ReControl.Desktop.dll" ]; then
  echo "ERROR: $PUBLISH_NAME/ReControl.Desktop.dll not found. Run without --no-build first." >&2
  exit 1
fi

# ---------------------------------------------------------------------------
# Guest-side checks
# ---------------------------------------------------------------------------

echo ""
echo "=== Guest checks ==="
if ! guest "test -f $GUEST_APP_DIR/ReControl.Desktop.dll && echo ok" 30 | grep -q ok; then
  echo "ERROR: $GUEST_APP_DIR/ReControl.Desktop.dll not visible inside the guest." >&2
  echo "       Is the virtiofs share mounted at $GUEST_MOUNT? In the guest:" >&2
  echo "         mount -t virtiofs recontrol $GUEST_MOUNT" >&2
  exit 1
fi
echo "  publish output visible in guest — OK"

if ! guest "command -v dotnet >/dev/null && echo ok" 30 | grep -q ok; then
  echo "ERROR: no dotnet runtime in the guest." >&2
  exit 1
fi
echo "  dotnet runtime present — OK"

# ---------------------------------------------------------------------------
# Relaunch
# ---------------------------------------------------------------------------

echo ""
stop_app

# Resolve the desktop user's session bus. An Avalonia app launched from a bare
# `su -` inherits no session environment and stalls during renderer/dbus init —
# XDG_RUNTIME_DIR and DBUS_SESSION_BUS_ADDRESS are what the real desktop session
# provides, so pass them explicitly rather than hoping the app copes without.
GUEST_UID="$(guest "id -u $GUEST_USER" 30 | tr -d '[:space:]')"
if [ -z "$GUEST_UID" ]; then
  echo "ERROR: could not resolve uid of '$GUEST_USER' in the guest." >&2
  exit 1
fi
GUEST_RUNTIME_DIR="/run/user/$GUEST_UID"

ENV_ASSIGNMENTS="API_BASE_URL='$API_BASE_URL' WS_URL='$WS_URL'"
ENV_ASSIGNMENTS="$ENV_ASSIGNMENTS XDG_RUNTIME_DIR='$GUEST_RUNTIME_DIR'"
ENV_ASSIGNMENTS="$ENV_ASSIGNMENTS DBUS_SESSION_BUS_ADDRESS='unix:path=$GUEST_RUNTIME_DIR/bus'"
ENV_ASSIGNMENTS="$ENV_ASSIGNMENTS XDG_SESSION_TYPE=x11"
[ -n "$ENABLE_FAKE_AUDIO" ] && ENV_ASSIGNMENTS="$ENV_ASSIGNMENTS ENABLE_FAKE_AUDIO=true"
[ -n "$FAKE_AUDIO_SILENT" ] && ENV_ASSIGNMENTS="$ENV_ASSIGNMENTS FAKE_AUDIO_SILENT=true"
[ -n "$LOG_LEVEL" ]         && ENV_ASSIGNMENTS="$ENV_ASSIGNMENTS LOG_LEVEL='$LOG_LEVEL'"

echo ""
echo "=== Launching in guest ==="
[ -n "$ENABLE_FAKE_AUDIO" ] && echo "  ENABLE_FAKE_AUDIO=true${FAKE_AUDIO_SILENT:+ FAKE_AUDIO_SILENT=true}"
[ -n "$LOG_LEVEL" ] && echo "  LOG_LEVEL=$LOG_LEVEL"

# setsid + nohup so the app outlives the short-lived guest-exec shell.
# Run as the desktop user, not root: the app stores tokens and logs under the
# user's home, and root would write them somewhere the session never reads.
# Launched by DLL rather than apphost — the apphost's exec bit does not reliably
# survive virtiofs.
LAUNCH_CMD="su - $GUEST_USER -c \"export DISPLAY='$GUEST_DISPLAY' XAUTHORITY='/home/$GUEST_USER/.Xauthority' $ENV_ASSIGNMENTS; cd '$GUEST_APP_DIR' && exec setsid nohup dotnet ReControl.Desktop.dll >'$GUEST_LOG' 2>&1 </dev/null\" &"
guest "$LAUNCH_CMD" detach

# The GUI takes a moment to come up; poll rather than sleeping a fixed guess.
RUNNING=0
for _ in 1 2 3 4 5 6 7 8 9 10; do
  sleep 2
  RUNNING="$(count_app)"
  [ "${RUNNING:-0}" -ge 1 ] && break
done
if [ "${RUNNING:-0}" -ge 1 ]; then
  echo "  started — $RUNNING process(es) running in $VM_NAME"
else
  echo "  WARNING: no ReControl.Desktop process found after launch." >&2
  echo "  Last output:" >&2
  guest "tail -n 25 $GUEST_LOG 2>&1 || true" 30
  exit 1
fi

echo ""
echo "=== Done ==="
echo "  Logs:  bash scripts/run-on-vm.sh --logs"
echo "  Stop:  bash scripts/run-on-vm.sh --stop"
echo "  App log in guest: /home/$GUEST_USER/.local/share/recontrol/recontrol.log"
