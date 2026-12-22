#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
BASE_DIR="/Library/Application Support/DLPsimple"
CONFIG="$BASE_DIR/agent.json"
STATE="$BASE_DIR/state"
PLIST="/Library/LaunchDaemons/com.dlpsimple.agent.plist"
LABEL="com.dlpsimple.agent"
WRAPPER="/usr/local/bin/dlpsimple-agent"
AGENT="$BASE_DIR/dlpsimple_agent.py"
PYTHON="${PYTHON:-/usr/bin/python3}"

if [ "$(id -u)" != "0" ]; then
    echo "Запустите команду от root (sudo)." >&2
    exit 1
fi

command_text=${1:-help}
shift || true

find_agent_source() {
    for candidate in "$SCRIPT_DIR/dlpsimple_agent.py" "$SCRIPT_DIR/../unix/dlpsimple_agent.py" "$AGENT"; do
        if [ -f "$candidate" ]; then echo "$candidate"; return 0; fi
    done
    return 1
}

find_version_source() {
    for candidate in "$SCRIPT_DIR/VERSION" "$SCRIPT_DIR/../../VERSION" "$BASE_DIR/VERSION"; do
        if [ -f "$candidate" ]; then echo "$candidate"; return 0; fi
    done
    return 1
}

run_agent() {
    [ -f "$AGENT" ] || { echo "Агент не установлен. Сначала: agent-macos.sh install <URL> <ключ>." >&2; exit 1; }
    "$PYTHON" "$AGENT" --config "$CONFIG" "$@"
}

launchctl_loaded() {
    launchctl print "system/$LABEL" >/dev/null 2>&1
}

load_daemon() {
    install -m 0644 "$PLIST" "$PLIST"
    if launchctl_loaded; then
        launchctl kickstart -k "system/$LABEL" >/dev/null 2>&1 || true
    else
        launchctl bootstrap system "$PLIST" >/dev/null 2>&1 || launchctl load -w "$PLIST"
    fi
}

unload_daemon() {
    if launchctl_loaded; then
        launchctl bootout "system/$LABEL" >/dev/null 2>&1 || launchctl unload -w "$PLIST" >/dev/null 2>&1 || true
    fi
}

case "$command_text" in
    install)
        [ $# -ge 2 ] || { echo "Использование: sudo agent-macos.sh install <URL> <ключ_регистрации> [--ca файл]" >&2; exit 2; }
        URL=$1; TOKEN=$2; shift 2
        CA_FILE=""
        while [ $# -gt 0 ]; do
            case "$1" in
                --ca) CA_FILE=${2:-}; shift 2 ;;
                *) echo "Неизвестный параметр: $1" >&2; exit 2 ;;
            esac
        done
        source_file=$(find_agent_source) || { echo "Не найден dlpsimple_agent.py рядом со скриптом." >&2; exit 1; }
        version_file=$(find_version_source) || { echo "Не найден файл VERSION рядом со скриптом." >&2; exit 1; }
        install -d -m 0755 "$BASE_DIR" "$STATE"
        install -m 0755 "$source_file" "$AGENT"
        install -m 0644 "$version_file" "$BASE_DIR/VERSION"
        CA_TARGET=""
        if [ -n "$CA_FILE" ]; then
            install -m 0644 "$CA_FILE" "$BASE_DIR/ca.pem"
            CA_TARGET="$BASE_DIR/ca.pem"
        fi
        "$PYTHON" - "$CONFIG" "$URL" "$TOKEN" "$STATE" "$CA_TARGET" <<'PY'
import json, os, sys
path, url, token, state, ca = sys.argv[1:]
backups = []
if os.path.exists(path):
    try:
        previous = json.load(open(path, encoding="utf-8"))
        backups = previous.get("backupServers") or []
    except Exception:
        pass
config = {"serverUrl": url.rstrip("/"), "backupServers": backups, "enrollmentToken": token,
          "stateDir": state, "intervalSeconds": 3, "caFile": ca, "preloadEnabled": False,
          "filePollEnabled": True}
with open(path, "w", encoding="utf-8") as handle:
    json.dump(config, handle, ensure_ascii=False, indent=1)
os.chmod(path, 0o600)
PY
        cat > "$WRAPPER" <<WRAP
#!/usr/bin/env bash
exec "$PYTHON" "$AGENT" --config "$CONFIG" "\$@"
WRAP
        chmod 0755 "$WRAPPER"
        cat > "$PLIST" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
  <key>Label</key><string>$LABEL</string>
  <key>ProgramArguments</key><array>
    <string>$PYTHON</string><string>$AGENT</string><string>--config</string><string>$CONFIG</string><string>run</string>
  </array>
  <key>RunAtLoad</key><true/>
  <key>KeepAlive</key><true/>
  <key>StandardOutPath</key><string>$STATE/agent.out.log</string>
  <key>StandardErrorPath</key><string>$STATE/agent.err.log</string>
</dict></plist>
PLIST
        load_daemon
        echo "DLPsimple macOS-агент установлен. Для окон System Events выдайте разрешения Accessibility в Системных настройках."
        echo "Команды: dlpsimple-agent status|logs|restart|backup-server add URL|server set URL"
        ;;
    start) load_daemon; echo "Запущен" ;;
    stop) unload_daemon; echo "Остановлен" ;;
    restart) unload_daemon; load_daemon; echo "Перезапущен" ;;
    status)
        launchctl print "system/$LABEL" >/dev/null 2>&1 && echo "launchd: запущен" || echo "launchd: остановлен"
        run_agent status
        ;;
    logs)
        count=${1:-40}
        file="$STATE/agent.log"
        [ -f "$file" ] && tail -n "$count" "$file" || echo "Журнал пока пуст."
        ;;
    backup-server)
        run_agent backup-server "$@"
        if launchctl_loaded; then unload_daemon; load_daemon; fi
        ;;
    server)
        run_agent server "$@"
        if launchctl_loaded; then unload_daemon; load_daemon; fi
        ;;
    uninstall)
        unload_daemon
        rm -f "$PLIST" "$WRAPPER" "$AGENT"
        rm -rf "$BASE_DIR"
        echo "DLPsimple macOS-агент удалён."
        ;;
    version)
        run_agent version ;;
    *)
        cat <<USAGE
Использование: sudo agent-macos.sh <команда>
  install <URL> <ключ_регистрации> [--ca файл]
  start | stop | restart | status | logs [строк]
  backup-server add|remove|list [URL]
  server set <URL>
  version | uninstall
USAGE
        exit 2 ;;
esac
