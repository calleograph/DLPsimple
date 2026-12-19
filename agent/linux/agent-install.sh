#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
SERVER_URL=""
TOKEN=""
CA_FILE=""
STATE_DIR="/var/lib/dlpsimple"
CONFIG_PATH="/etc/dlpsimple/agent.json"
INTERVAL="3"
NO_PRELOAD="0"
PYTHON="$(command -v python3 || true)"
AGENT_SOURCE=""

usage() {
    echo "Использование: sudo bash agent-install.sh <URL_сервера> <ключ_регистрации> [--ca файл] [--state-dir каталог] [--interval секунд] [--source файл_агента] [--no-preload]" >&2
    exit 2
}

while [ $# -gt 0 ]; do
    case "$1" in
        --ca) CA_FILE=${2:-}; shift 2 ;;
        --state-dir) STATE_DIR=${2:-}; shift 2 ;;
        --interval) INTERVAL=${2:-}; shift 2 ;;
        --source) AGENT_SOURCE=${2:-}; shift 2 ;;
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
    for candidate in "$SCRIPT_DIR/dlpsimple_agent.py" "$SCRIPT_DIR/../unix/dlpsimple_agent.py"; do
        if [ -f "$candidate" ]; then AGENT_SOURCE=$candidate; break; fi
    done
fi
[ -f "$AGENT_SOURCE" ] || { echo "Не найден dlpsimple_agent.py рядом со скриптом; укажите --source." >&2; exit 1; }

install -d -m 0755 /opt/dlpsimple /etc/dlpsimple /usr/local/bin /usr/local/lib/dlpsimple /var/run/dlpsimple
install -d -m 0700 -o root -g root "$STATE_DIR"
install -m 0644 "$AGENT_SOURCE" /opt/dlpsimple/dlpsimple_agent.py

PRELOAD_ENABLED="false"
FILE_POLL_ENABLED="true"
PRELOAD_SOURCE="$SCRIPT_DIR/preload.c"
if [ "$NO_PRELOAD" != "1" ] && [ -f "$PRELOAD_SOURCE" ] && command -v cc >/dev/null 2>&1; then
    if cc -shared -fPIC -O2 -o /usr/local/lib/dlpsimple/libdlp_preload.so "$PRELOAD_SOURCE" -ldl; then
        chmod 0755 /usr/local/lib/dlpsimple/libdlp_preload.so
        PRELOAD_ENABLED="true"
        FILE_POLL_ENABLED="false"
        install -d -m 0777 /var/run/dlpsimple
        touch /var/run/dlpsimple/preload.log
        chmod 0666 /var/run/dlpsimple/preload.log
        if ! grep -qxF "/usr/local/lib/dlpsimple/libdlp_preload.so" /etc/ld.so.preload 2>/dev/null; then
            echo "/usr/local/lib/dlpsimple/libdlp_preload.so" >> /etc/ld.so.preload
        fi
    else
        echo "Не удалось собрать preloader; будет использован файловый монитор." >&2
    fi
fi

CA_TARGET=""
if [ -n "$CA_FILE" ]; then
    install -m 0644 "$CA_FILE" /etc/dlpsimple/ca.pem
    CA_TARGET="/etc/dlpsimple/ca.pem"
fi

"$PYTHON" - "$CONFIG_PATH" "$SERVER_URL" "$TOKEN" "$STATE_DIR" "$INTERVAL" "$PRELOAD_ENABLED" "$FILE_POLL_ENABLED" "$CA_TARGET" <<'PY'
import json, os, sys
path, url, token, state, interval, preload, poll, ca = sys.argv[1:]
config = {
    "serverUrl": url.rstrip("/"),
    "enrollmentToken": token,
    "stateDir": state,
    "intervalSeconds": float(interval),
    "caFile": ca,
    "preloadEnabled": preload == "true",
    "filePollEnabled": poll == "true",
    "backupServers": [],
}
if os.path.exists(path):
    try:
        previous = json.load(open(path, encoding="utf-8"))
        if isinstance(previous, dict):
            config["backupServers"] = previous.get("backupServers") or []
    except Exception:
        pass
os.makedirs(os.path.dirname(path), mode=0o700, exist_ok=True)
with open(path, "w", encoding="utf-8") as handle:
    json.dump(config, handle, ensure_ascii=False, indent=1)
os.chmod(path, 0o600)
PY

cat > /usr/local/bin/dlpsimple-agent <<'WRAPPER'
#!/usr/bin/env bash
exec /usr/bin/python3 /opt/dlpsimple/dlpsimple_agent.py --config /etc/dlpsimple/agent.json "$@"
WRAPPER
chmod 0755 /usr/local/bin/dlpsimple-agent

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

systemctl daemon-reload
systemctl enable --now dlpsimple-agent.service
systemctl --no-pager --full status dlpsimple-agent.service | sed -n '1,12p'
echo "DLPsimple Linux-агент установлен. Журнал: dlpsimple-agent logs 50"
