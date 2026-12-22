#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
SERVER_URL=""
TOKEN=""
CA_FILE=""
STATE_DIR=""
HAS_STATE_DIR="0"
CONFIG_PATH="/etc/dlpsimple/agent.json"
INTERVAL=""
HAS_INTERVAL="0"
NO_PRELOAD="0"
PYTHON="$(command -v python3 || true)"
AGENT_SOURCE=""
UPDATE_SOURCE=""
RELEASE_KEY=""
RELEASE_KEY_TARGET="/etc/dlpsimple/release-public.pem"
HAVE_RELEASE_KEY="0"

usage() {
    echo "Использование: sudo bash agent-install.sh <URL_сервера> <ключ_регистрации> [--ca файл] [--state-dir каталог] [--interval секунд] [--source файл_агента] [--no-preload] [--release-key файл_ключа]" >&2
    exit 2
}

find_source() {
    local candidate
    for candidate in "$@"; do
        if [ -f "$candidate" ]; then
            printf '%s\n' "$candidate"
            return 0
        fi
    done
    return 1
}

while [ $# -gt 0 ]; do
    case "$1" in
        --ca)
            [ $# -ge 2 ] || usage
            CA_FILE=$2; shift 2 ;;
        --state-dir)
            [ $# -ge 2 ] || usage
            STATE_DIR=$2; HAS_STATE_DIR="1"; shift 2 ;;
        --interval)
            [ $# -ge 2 ] || usage
            INTERVAL=$2; HAS_INTERVAL="1"; shift 2 ;;
        --source)
            [ $# -ge 2 ] || usage
            AGENT_SOURCE=$2; shift 2 ;;
        --release-key)
            [ $# -ge 2 ] || usage
            RELEASE_KEY=$2; shift 2 ;;
        --no-preload) NO_PRELOAD="1"; shift ;;
        -h|--help) usage ;;
        *)
            if [ -z "$SERVER_URL" ]; then SERVER_URL=$1
            elif [ -z "$TOKEN" ]; then TOKEN=$1
            else usage
            fi
            shift ;;
    esac
done

[ "$(id -u)" = "0" ] || { echo "Запустите установщик от root (sudo)." >&2; exit 1; }
if [ -z "$SERVER_URL" ] || [ -z "$TOKEN" ]; then usage; fi
[ -n "$PYTHON" ] || { echo "Не найден python3." >&2; exit 1; }

if [ -z "$AGENT_SOURCE" ]; then
    AGENT_SOURCE=$(find_source "$SCRIPT_DIR/dlpsimple_agent.py" "$SCRIPT_DIR/../unix/dlpsimple_agent.py") || {
        echo "Не найден dlpsimple_agent.py рядом со скриптом; укажите --source." >&2; exit 1; }
fi
[ -f "$AGENT_SOURCE" ] || { echo "Не найден dlpsimple_agent.py; укажите --source." >&2; exit 1; }

UPDATE_SOURCE=$(find_source "$SCRIPT_DIR/dlpsimple_update.py" "$SCRIPT_DIR/../linux/dlpsimple_update.py" "$SCRIPT_DIR/../unix/dlpsimple_update.py") || {
    echo "Не найден dlpsimple_update.py рядом со скриптом." >&2; exit 1; }
PRELOAD_SOURCE=$(find_source "$SCRIPT_DIR/preload.c" "$SCRIPT_DIR/../linux/preload.c") || {
    echo "Не найден preload.c рядом со скриптом." >&2; exit 1; }
VERSION_SOURCE=$(find_source "$SCRIPT_DIR/VERSION" "$SCRIPT_DIR/../../VERSION" "$SCRIPT_DIR/../VERSION") || {
    echo "Не найден файл VERSION рядом со скриптом." >&2; exit 1; }
VERSION_VALUE=$(tr -d '[:space:]' < "$VERSION_SOURCE")
[[ "$VERSION_VALUE" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || {
    echo "Некорректная версия в $VERSION_SOURCE." >&2; exit 1; }

if [ -n "$RELEASE_KEY" ]; then
    [ -f "$RELEASE_KEY" ] || { echo "Не найден ключ подписи релиза: $RELEASE_KEY" >&2; exit 1; }
    HAVE_RELEASE_KEY="1"
elif [ -f "$RELEASE_KEY_TARGET" ]; then
    HAVE_RELEASE_KEY="1"
fi

if [ -n "$CA_FILE" ]; then
    [ -f "$CA_FILE" ] || { echo "Не найден CA-файл: $CA_FILE" >&2; exit 1; }
fi

install -d -m 0755 /opt/dlpsimple /etc/dlpsimple /usr/local/bin /usr/local/lib/dlpsimple /var/run/dlpsimple
install -m 0644 "$AGENT_SOURCE" /opt/dlpsimple/dlpsimple_agent.py
install -m 0644 "$UPDATE_SOURCE" /opt/dlpsimple/dlpsimple_update.py
install -m 0644 "$PRELOAD_SOURCE" /opt/dlpsimple/preload.c
install -m 0644 "$VERSION_SOURCE" /opt/dlpsimple/VERSION

PRELOAD_ENABLED="false"
FILE_POLL_ENABLED="true"
if [ "$NO_PRELOAD" != "1" ] && command -v cc >/dev/null 2>&1; then
    PRELOAD_TMP="/usr/local/lib/dlpsimple/.libdlp_preload.so.tmp.$$"
    if cc -shared -fPIC -O2 -o "$PRELOAD_TMP" "$PRELOAD_SOURCE" -ldl; then
        mv -f "$PRELOAD_TMP" /usr/local/lib/dlpsimple/libdlp_preload.so
        chmod 0755 /usr/local/lib/dlpsimple/libdlp_preload.so
        PRELOAD_ENABLED="true"
        FILE_POLL_ENABLED="false"
        install -d -m 0777 /var/run/dlpsimple
        touch /var/run/dlpsimple/preload.log
        chmod 0666 /var/run/dlpsimple/preload.log
        if ! grep -qxF "/usr/local/lib/dlpsimple/libdlp_preload.so" /etc/ld.so.preload 2>/dev/null; then
            if [ -s /etc/ld.so.preload ] && [ -n "$(tail -c 1 /etc/ld.so.preload)" ]; then
                printf '\n' >> /etc/ld.so.preload
            fi
            echo "/usr/local/lib/dlpsimple/libdlp_preload.so" >> /etc/ld.so.preload
        fi
    else
        rm -f "$PRELOAD_TMP"
        echo "Не удалось собрать preloader; будет использован файловый монитор." >&2
    fi
fi

CA_TARGET=""
if [ -n "$CA_FILE" ]; then
    install -m 0644 "$CA_FILE" /etc/dlpsimple/ca.pem
    CA_TARGET="/etc/dlpsimple/ca.pem"
fi

STATE_DIR=$("$PYTHON" - "$CONFIG_PATH" "$SERVER_URL" "$TOKEN" "$HAS_STATE_DIR" "$STATE_DIR" "$HAS_INTERVAL" "$INTERVAL" "$CA_TARGET" "$PRELOAD_ENABLED" "$FILE_POLL_ENABLED" <<'PY'
import json, os, sys, tempfile

path, url, token, has_state, state, has_interval, interval, ca, preload, poll = sys.argv[1:]
previous = {}
if os.path.exists(path):
    try:
        with open(path, encoding="utf-8") as handle:
            loaded = json.load(handle)
    except (OSError, ValueError) as error:
        raise SystemExit(f"Не удалось прочитать существующий конфиг {path}: {error}")
    if not isinstance(loaded, dict):
        raise SystemExit(f"Существующий конфиг {path} должен быть JSON-объектом.")
    previous = loaded
config = dict(previous)
config["serverUrl"] = url.rstrip("/")
config["enrollmentToken"] = token
if has_state == "1":
    config["stateDir"] = state
else:
    existing = config.get("stateDir")
    config["stateDir"] = existing if isinstance(existing, str) and existing else "/var/lib/dlpsimple"
if has_interval == "1":
    config["intervalSeconds"] = float(interval)
else:
    existing = config.get("intervalSeconds")
    if isinstance(existing, bool) or not isinstance(existing, (int, float)):
        config["intervalSeconds"] = 3.0
if ca:
    config["caFile"] = ca
elif "caFile" not in config:
    config["caFile"] = ""
config["preloadEnabled"] = preload == "true"
config["filePollEnabled"] = poll == "true"
config.setdefault("backupServers", [])
directory = os.path.dirname(os.path.abspath(path))
os.makedirs(directory, mode=0o755, exist_ok=True)
fd, temporary = tempfile.mkstemp(dir=directory, prefix=".agent-", text=True)
try:
    os.fchmod(fd, 0o600)
    with os.fdopen(fd, "w", encoding="utf-8") as handle:
        json.dump(config, handle, ensure_ascii=False, indent=1)
        handle.write("\n")
        handle.flush()
        os.fsync(handle.fileno())
    os.replace(temporary, path)
finally:
    if os.path.exists(temporary):
        os.unlink(temporary)
os.chmod(path, 0o600)
print(config["stateDir"])
PY
)
install -d -m 0700 -o root -g root "$STATE_DIR"

if [ -n "$RELEASE_KEY" ]; then
    install -m 0644 -o root -g root "$RELEASE_KEY" "$RELEASE_KEY_TARGET"
fi

cat > /usr/local/bin/dlpsimple-agent <<'WRAPPER'
#!/usr/bin/env bash
if [ "${1:-}" = "update" ]; then
    shift
    exec /usr/bin/python3 /opt/dlpsimple/dlpsimple_update.py --config /etc/dlpsimple/agent.json "$@"
fi
exec /usr/bin/python3 /opt/dlpsimple/dlpsimple_agent.py --config /etc/dlpsimple/agent.json "$@"
WRAPPER
chmod 0755 /usr/local/bin/dlpsimple-agent

if [ -f "$SCRIPT_DIR/systemd/dlpsimple-agent.service" ]; then
    install -m 0644 "$SCRIPT_DIR/systemd/dlpsimple-agent.service" /etc/systemd/system/dlpsimple-agent.service
else
    cat > /etc/systemd/system/dlpsimple-agent.service <<'UNIT'
[Unit]
Description=DLPsimple Unix Agent
After=network-online.target
Wants=network-online.target

[Service]
Type=simple
ExecStart=/usr/bin/python3 /opt/dlpsimple/dlpsimple_agent.py --config /etc/dlpsimple/agent.json run
Restart=always
RestartSec=5
Environment=PYTHONUNBUFFERED=1
NoNewPrivileges=yes
ProtectSystem=full
ReadWritePaths=/var/lib/dlpsimple /etc/dlpsimple

[Install]
WantedBy=multi-user.target
UNIT
fi

if [ "$HAVE_RELEASE_KEY" = "1" ]; then
    if [ -f "$SCRIPT_DIR/systemd/dlpsimple-agent-update.service" ]; then
        install -m 0644 "$SCRIPT_DIR/systemd/dlpsimple-agent-update.service" /etc/systemd/system/dlpsimple-agent-update.service
    else
        cat > /etc/systemd/system/dlpsimple-agent-update.service <<'UNIT'
[Unit]
Description=DLPsimple Agent Update
After=network-online.target
Wants=network-online.target

[Service]
Type=oneshot
ExecStart=/usr/local/bin/dlpsimple-agent update
User=root
Group=root
ProtectHome=yes
PrivateTmp=yes
UNIT
    fi
    if [ -f "$SCRIPT_DIR/systemd/dlpsimple-agent-update.timer" ]; then
        install -m 0644 "$SCRIPT_DIR/systemd/dlpsimple-agent-update.timer" /etc/systemd/system/dlpsimple-agent-update.timer
    else
        cat > /etc/systemd/system/dlpsimple-agent-update.timer <<'UNIT'
[Unit]
Description=DLPsimple Agent Auto Update Timer

[Timer]
OnBootSec=2min
OnUnitActiveSec=15min
RandomizedDelaySec=2min
Persistent=true

[Install]
WantedBy=timers.target
UNIT
    fi
fi

systemctl daemon-reload
systemctl enable --now dlpsimple-agent.service
if [ "$HAVE_RELEASE_KEY" = "1" ]; then
    systemctl enable --now dlpsimple-agent-update.timer
else
    echo "Внимание: ключ подписи релиза не задан и $RELEASE_KEY_TARGET отсутствует; автообновление не настроено." >&2
fi
systemctl --no-pager --full status dlpsimple-agent.service | sed -n '1,12p' || true
echo "DLPsimple Linux-агент $VERSION_VALUE установлен. Журнал: dlpsimple-agent logs 50"
