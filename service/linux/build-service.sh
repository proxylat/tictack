#!/usr/bin/env bash
# Build + install TicTack as a hardened systemd service.
# Lanes: default (system dotnet = framework-dependent, else JIT), --jit, --aot.
# User:  defaults to dedicated system account 'tictack',
#        or --user <name> to opt in to a specific account.
set -euo pipefail
DIR="$(cd "$(dirname "$0")" && pwd)"
ROOT="$DIR/../.."
EXE="$DIR/TicTackSv"
CFG="$DIR/config.yaml"
EXAMPLE="$DIR/config_linux.yaml.example"
TARGET_DIR="/opt/tictack"
SERVICE_NAME="tictack"

MODE="auto"
RUN_USER=""
while [ $# -gt 0 ]; do
  case "$1" in
    --jit) MODE="jit" ;;
    --aot) MODE="aot" ;;
    --user)
      [ -n "${2:-}" ] || { echo "ERROR: --user requires a username."; exit 1; }
      RUN_USER="$2"; shift ;;
    --system-user) RUN_USER="$SERVICE_NAME" ;;
    *)
      echo "Usage: $0 [--jit | --aot] [--user <name> | --system-user]"
      exit 1 ;;
  esac
  shift
done

# Drop root privileges during dotnet publish when invoked via sudo.
run_as_builder() {
  if [ "$(id -u)" -eq 0 ] && [ -n "${SUDO_USER:-}" ] && [ "$SUDO_USER" != "root" ]; then
    if command -v runuser >/dev/null 2>&1; then
      runuser -u "$SUDO_USER" -- "$@"
    else
      sudo -u "$SUDO_USER" -- "$@"
    fi
  else
    "$@"
  fi
}

DOTNET="$(command -v dotnet || true)"
if [ -z "$DOTNET" ]; then
  if [ "$(id -u)" -eq 0 ] && [ -n "${SUDO_USER:-}" ] && [ "$SUDO_USER" != "root" ]; then
    SUDO_HOME="$(getent passwd "$SUDO_USER" | cut -d: -f6)"
    if [ -n "$SUDO_HOME" ] && [ -x "$SUDO_HOME/.dotnet/dotnet" ]; then
      DOTNET="$SUDO_HOME/.dotnet/dotnet"
      export DOTNET_ROOT="$SUDO_HOME/.dotnet"
      export DOTNET_CLI_TELEMETRY_OPTOUT=1
    fi
  elif [ -x "$HOME/.dotnet/dotnet" ]; then
    DOTNET="$HOME/.dotnet/dotnet"
    export DOTNET_ROOT="$HOME/.dotnet"
    export DOTNET_CLI_TELEMETRY_OPTOUT=1
  fi
  [ -x "${DOTNET:-}" ] || { echo "ERROR: no dotnet found — install a system or user .NET SDK."; exit 1; }
fi

if [ "$MODE" = "aot" ]; then
  command -v clang >/dev/null 2>&1 || { echo "ERROR: --aot needs clang (e.g. sudo apt install clang zlib1g-dev)."; exit 1; }
  [ -f /usr/include/zlib.h ] || { echo "ERROR: --aot needs zlib headers (e.g. sudo apt install zlib1g-dev)."; exit 1; }
  echo "Publishing NativeAOT..."
  run_as_builder "$DOTNET" publish "$ROOT/src/TicTack.csproj" -p:PublishProfile=Aot -r linux-x64 -o "$DIR/"
elif [ "$MODE" = "jit" ]; then
  echo "Publishing JIT single-file (runtime bundled, compiles at startup)..."
  run_as_builder "$DOTNET" publish "$ROOT/src/TicTack.csproj" -c Release -r linux-x64 --self-contained true -o "$DIR/"
else
  # A user-local SDK is invisible to a system service, so only a system-wide
  # dotnet earns framework-dependent.
  SELF_CONTAINED=1
  DOTNET_REAL="$(readlink -f "$DOTNET" 2>/dev/null || echo "$DOTNET")"
  case "$DOTNET_REAL" in
    /usr/*|/opt/*|/snap/*) SELF_CONTAINED=0 ;;
  esac
  if [ "$SELF_CONTAINED" = 1 ]; then
    echo "Publishing JIT (no system .NET runtime visible at '$DOTNET')."
    run_as_builder "$DOTNET" publish "$ROOT/src/TicTack.csproj" -c Release -r linux-x64 --self-contained true -o "$DIR/"
  else
    echo "Publishing framework-dependent..."
    run_as_builder "$DOTNET" publish "$ROOT/src/TicTack.csproj" -c Release -o "$DIR/"
  fi
fi

[ -x "$EXE" ] || { echo "ERROR: publish did not produce $EXE"; exit 1; }

if [ ! -f "$CFG" ]; then
  cp "$EXAMPLE" "$CFG"
  echo "Created $CFG from the example - edit it for this machine, then run $0 again."
  exit 1
fi

if [ "$(id -u)" -ne 0 ]; then
  echo "ERROR: install needs root — re-run with sudo."
  exit 1
fi

if [ -z "$RUN_USER" ]; then
  RUN_USER="$SERVICE_NAME"
fi

if [ "$RUN_USER" = "$SERVICE_NAME" ]; then
  id -u "$SERVICE_NAME" >/dev/null 2>&1 || useradd --system --no-create-home --shell /usr/sbin/nologin "$SERVICE_NAME"
else
  id -u "$RUN_USER" >/dev/null 2>&1 || { echo "ERROR: user '$RUN_USER' does not exist."; exit 1; }
fi
RUN_GROUP="$(id -gn "$RUN_USER")"
RUN_HOME="$(getent passwd "$RUN_USER" | cut -d: -f6)"

mkdir -p "$TARGET_DIR"
if command -v rsync >/dev/null 2>&1; then
  rsync -a --delete --exclude config.yaml --exclude 'tictack.service' --exclude '*.log' --exclude '*.dbg' --exclude '*.sh' "$DIR/" "$TARGET_DIR/"
else
  find "$TARGET_DIR" -mindepth 1 -maxdepth 1 ! -name 'config.yaml' -exec rm -rf {} +
  for f in "$DIR"/*; do
    [ -L "$f" ] && continue
    base="$(basename "$f")"
    case "$base" in
      config.yaml|tictack.service|*.log|*.dbg|*.sh) continue ;;
    esac
    cp -a "$f" "$TARGET_DIR/"
  done
fi
if [ ! -e "$TARGET_DIR/config.yaml" ]; then
  install -o root -g "$RUN_GROUP" -m 640 "$CFG" "$TARGET_DIR/config.yaml"
fi
chown -R root:"$RUN_GROUP" "$TARGET_DIR"
chmod 755 "$TARGET_DIR"
chmod 750 "$TARGET_DIR/TicTackSv"
chmod 640 "$TARGET_DIR/config.yaml"

AOT_HARDENING=""
if [ "$MODE" = "aot" ]; then
  AOT_HARDENING="MemoryDenyWriteExecute=yes"
fi

python3 - "$DIR/tictack.service" "/etc/systemd/system/$SERVICE_NAME.service" \
  "$TARGET_DIR" "$RUN_USER" "$RUN_GROUP" "$AOT_HARDENING" <<'PY'
import sys
src, dst, target_dir, user, group, aot = sys.argv[1:7]
with open(src, encoding="utf-8") as fh:
    text = fh.read()
text = (text
    .replace("{{TARGET_DIR}}", target_dir)
    .replace("{{SERVICE_USER}}", user)
    .replace("{{SERVICE_GROUP}}", group)
    .replace("{{AOT_HARDENING}}", aot))
with open(dst, "w", encoding="utf-8") as fh:
    fh.write(text)
PY
chmod 644 "/etc/systemd/system/$SERVICE_NAME.service"

# Generate ReadWritePaths drop-in from config.yaml using a real YAML parser so
# ProtectSystem=strict never blocks configured destinations, state DBs, or logs.
DROPIN_DIR="/etc/systemd/system/$SERVICE_NAME.service.d"
mkdir -p "$DROPIN_DIR"
PATHS_CONF="$DROPIN_DIR/paths.conf"
{
  echo "# Auto-generated by service/linux/build-service.sh"
  echo "[Service]"
  if [ -n "$RUN_HOME" ] && [ -d "$RUN_HOME" ] && [ "$RUN_USER" != "$SERVICE_NAME" ]; then
    echo "ReadWritePaths=-$RUN_HOME/.cache"
    echo "ReadWritePaths=-$RUN_HOME/.config"
  fi
  if command -v python3 >/dev/null 2>&1; then
    python3 - "$TARGET_DIR/config.yaml" <<'PY'
import os, sys
try:
    import yaml
except ImportError:
    sys.stderr.write("WARNING: PyYAML not installed; skipping automatic ReadWritePaths extraction.\n")
    sys.exit(0)

blocked = ("/", "/etc", "/usr", "/boot", "/lib", "/lib64", "/bin", "/sbin", "/proc", "/sys", "/dev", "/root")
path_keys = {"destination", "state_db_path", "alert_path", "working_dir", "path"}
file_keys = {"state_db_path", "alert_path"}
seen = set()

def walk(node):
    if isinstance(node, dict):
        for k, v in node.items():
            if isinstance(k, str) and k in path_keys and isinstance(v, str):
                yield k, v
            else:
                yield from walk(v)
    elif isinstance(node, list):
        for item in node:
            yield from walk(item)

with open(sys.argv[1], encoding="utf-8") as fh:
    doc = yaml.safe_load(fh)

for key, raw in walk(doc):
    val = raw.strip()
    if not val.startswith("/") or any(c.isspace() or ord(c) < 32 for c in val):
        continue
    val = os.path.normpath(val)
    if key in file_keys or (os.path.splitext(val)[1] and not os.path.isdir(val)):
        val = os.path.dirname(val) or "/"
    val = os.path.normpath(val)
    if val == "/" or any(val == b or val.startswith(b + "/") for b in blocked if b != "/"):
        continue
    if val not in seen:
        seen.add(val)
        print(f"ReadWritePaths=-{val}")
PY
  fi
} > "$PATHS_CONF"

systemctl daemon-reload
systemctl enable "$SERVICE_NAME"
systemctl restart "$SERVICE_NAME"
systemctl status "$SERVICE_NAME" --no-pager
echo "Installed (user=$RUN_USER:$RUN_GROUP, mode=$MODE). Config: $TARGET_DIR/config.yaml"
echo "Hardening paths drop-in: $PATHS_CONF"
echo "Security score: systemd-analyze security $SERVICE_NAME.service"
echo "Logs: journalctl -u $SERVICE_NAME -f"
