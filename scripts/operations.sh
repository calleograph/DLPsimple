#!/usr/bin/env bash
set -euo pipefail
umask 077

# shellcheck source=scripts/deployment-common.sh
source "$(dirname -- "${BASH_SOURCE[0]}")/deployment-common.sh"

[[ $# == 3 || $# == 4 ]] ||
    fail "Использование: $0 КАТАЛОГ_ЭКЗЕМПЛЯРА КАТАЛОГ_АРХИВОВ ФАЙЛ_ПАРОЛЬНОЙ_ФРАЗЫ [ПУБЛИЧНЫЙ_КЛЮЧ_РЕЛИЗОВ]"
load_instance "$1"
archive_dir=$(realpath -e -- "$2")
[[ -d "$archive_dir" && -O "$archive_dir" && $(stat -c '%a' -- "$archive_dir") == 700 ]] ||
    fail "Каталог архивов должен принадлежать текущему пользователю и иметь права 0700."
load_passphrase "$3"
verification_key=${4:-}
command -v python3 >/dev/null || fail "Установите Python 3."

ipc() {
    compose run --rm --no-deps -T operations "$@"
}

# Read only a bounded request with an expected filename from the read-only request mount.
# shellcheck disable=SC2016
job=$(ipc '
    for path in /requests/*.json; do
        [ -f "$path" ] && [ ! -L "$path" ] || continue
        name=${path##*/}
        echo "$name" | grep -Eq "^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}\.json$" || continue
        if [ -e "/reports/$name" ]; then
            grep -q "\"status\":\"running\"" "/reports/$name" || continue
            printf "%s interrupted\n" "$name"
        else
            printf "%s new\n" "$name"
        fi
        break
    done
')
[[ -n "$job" ]] || exit 0
read -r name job_status <<<"$job"
[[ "$name" =~ ^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}\.json$ ]] || fail "Некорректное имя задания."
id=${name%.json}
started=$(date -u +%FT%TZ)
backup_name=
operation=unknown

report() {
    local status=$1 message=$2
    # shellcheck disable=SC2016
    python3 -c '
import datetime
import json
import sys

key, operation, status, started, message, backup = sys.argv[1:]
result = dict(id=key, operation=operation, status=status, startedAt=started, message=message)
if status != "running":
    result["finishedAt"] = datetime.datetime.now(datetime.timezone.utc).isoformat()
if backup:
    result["backupName"] = backup
print(json.dumps(result, separators=(",", ":"), ensure_ascii=False))
' "$id" "$operation" "$status" "$started" "$message" "$backup_name" |
        ipc '
            temp=$(mktemp /reports/.pending.XXXXXX)
            trap "rm -f -- \"$temp\"" EXIT
            cat >"$temp"
            chmod 0644 "$temp"
            mv -f -- "$temp" "/reports/$1"
        ' sh "$name"
}

# shellcheck disable=SC2016
if ! job_info=$(ipc '
    [ -f "/requests/$1" ] && [ ! -L "/requests/$1" ]
    timeout --signal=KILL 5 head -c 4097 -- "/requests/$1"
' sh "$name" | python3 -c '
import datetime
import json
import re
import sys

raw = sys.stdin.buffer.read(4097)
if len(raw) > 4096:
    raise SystemExit("Слишком большой запрос.")
try:
    value = json.loads(raw)
    if not isinstance(value, dict) or set(value) - {"id", "operation", "createdAt", "releaseId"}:
        raise ValueError()
    if value["id"] != sys.argv[1] or value["operation"] not in {"backup", "update", "rollback"}:
        raise ValueError()
    created = datetime.datetime.fromisoformat(value["createdAt"].replace("Z", "+00:00"))
    if created.tzinfo is None:
        raise ValueError()
    release = value.get("releaseId")
    if value["operation"] == "update":
        if not isinstance(release, str) or not re.fullmatch(r"v?[0-9]{1,9}(\.[0-9]{1,9}){2}", release):
            raise ValueError()
    elif release:
        raise ValueError()
except (AttributeError, KeyError, TypeError, ValueError):
    raise SystemExit("Некорректный запрос операции.")
print(value["operation"], release or "")
' "$id"); then
    report failed 'Хост отклонил некорректный запрос.'
    exit 1
fi
read -r operation release_id <<<"$job_info"
if [[ "$job_status" == interrupted ]]; then
    if compose up --pull never --no-build -d && wait_https; then
        report failed 'Предыдущий запуск прерван. Экземпляр снова доступен на сохранённой конфигурации.'
    else
        report failed 'Предыдущий запуск прерван. Проверьте состояние экземпляра и журнал операции перед повтором.'
    fi
    exit 1
fi

logs="$DLP_STATE_DIR/operation-logs"
mkdir -p -- "$logs"
report running 'Операция запущена.'
archive="$archive_dir/dlpsimple-$id.gpg"
if [[ "$operation" == backup ]]; then
    action=("$repo_root/scripts/backup.sh" "$DLP_STATE_DIR" "$archive" "$passphrase")
else
    action=("$repo_root/scripts/apply-release.sh" "$DLP_STATE_DIR" "$operation" "$release_id" "$id" "$archive" "$passphrase" "$verification_key")
fi
if "${action[@]}" >"$logs/$id.log" 2>&1; then
    backup_name=${archive##*/}
    report succeeded 'Операция завершена.'
else
    if [[ -f "$archive" ]]; then
        backup_name=${archive##*/}
    fi
    report failed 'Операция завершилась ошибкой. Детали доступны оператору Linux в журнале задания.'
    exit 1
fi
