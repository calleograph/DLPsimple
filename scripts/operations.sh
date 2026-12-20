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

# Keep the heartbeat even when a host counter or archive directory is unavailable.
snapshot=$(timeout 3 python3 "$repo_root/scripts/operation-journal.py" health "$DLP_STATE_DIR" "$archive_dir") || snapshot=''
# Pass only pending bounded files to the host parser.
# shellcheck disable=SC2016
job=$(ipc '
    # A queue mount alone does not establish that the timer is alive.
    marker=$(mktemp /reports/.tick.XXXXXX)
    printf "%s" "$1" >"$marker"
    chmod 0644 "$marker"
    mv -fT -- "$marker" /reports/worker.tick
    for path in /requests/*.json; do
        [ -f "$path" ] && [ ! -L "$path" ] || continue
        name=${path##*/}
        printf "%s\n" "$name" | grep -Eq "^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}\.json$" || continue
        state=new
        marker="/requests/${name%.json}.cancel"
        if [ -e "/reports/$name" ]; then
            grep -q "\"status\":\"running\"" "/reports/$name" || continue
            state=interrupted
        elif [ -f "$marker" ] && [ ! -L "$marker" ]; then
            state=cancel
        fi
        printf "%s\t%s\t" "${name%.json}" "$state"
        timeout --signal=KILL 5 head -c 4097 -- "$path" | base64 -w0
        printf "\t"
        if [ "$state" = interrupted ]; then
            head -c 4097 -- "/reports/$name" | base64 -w0
        fi
        printf "\n"
    done
' sh "$snapshot" | python3 "$repo_root/scripts/operation-journal.py" select)
[[ -n "$job" ]] || exit 0
read -r id job_status operation release_id scheduled started <<<"$job"
[[ "$id" =~ ^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$ ]] || fail "Некорректное имя задания."
[[ "$started" != '-' ]] || started=$(date -u +%FT%TZ)
[[ "$release_id" != '-' ]] || release_id=''
backup_name=''
logs="$DLP_STATE_DIR/operation-logs"
mkdir -p -- "$logs"
events="$logs/$id.stages"
archive="$archive_dir/dlpsimple-$id.gpg"

report() {
    local status=$1
    # shellcheck disable=SC2016
    python3 "$repo_root/scripts/operation-journal.py" report \
        "$id" "$operation" "$status" "$started" "$backup_name" "$events" "${2:-}" |
        ipc '
            temp=$(mktemp /reports/.pending.XXXXXX)
            last=
            trap "rm -f -- \"\$temp\" \"\$last\"" EXIT
            cat >"$temp"
            chmod 0644 "$temp"
            if [ "$2" = failed ]; then
                last=$(mktemp /reports/.error.XXXXXX)
                cp -- "$temp" "$last"
                chmod 0644 "$last"
            fi
            mv -f -- "$temp" "/reports/$1.json"
            if [ -n "$last" ]; then
                mv -f -- "$last" /reports/last-error.json
            fi
        ' sh "$id" "$status"
}

record_stage() {
    printf '%s\t%s\n' "$(date -u +%FT%TZ)" "$1" >>"$events"
}

if [[ "$job_status" == invalid ]]; then
    record_stage validation
    report failed
    exit 1
fi
if [[ "$job_status" == cancel ]]; then
    record_stage cancelled
    report cancelled
    exit 0
fi
if [[ "$job_status" == interrupted ]]; then
    record_stage recovering
    report running
    [[ ! -f "$archive" ]] || backup_name=${archive##*/}
    if compose rm --force --stop proxy && compose up --pull never --no-build --force-recreate -d && wait_https; then
        if [[ -n "$backup_name" && ( "$operation" == backup ||
            ( "$operation" == update && "$DLP_APP_VERSION" == "${release_id#v}" ) ) ]]; then
            record_stage completed
            report succeeded 'Результат операции подтверждён после перезапуска обработчика.'
            exit 0
        fi
        report failed 'Предыдущий запуск прерван. Экземпляр снова доступен на сохранённой конфигурации.'
    else
        report failed 'Предыдущий запуск прерван. Проверьте состояние экземпляра и журнал операции перед повтором.'
    fi
    exit 1
fi

: >"$logs/$id.log"
if [[ "$operation" == backup ]]; then
    record_stage backup
    action=("$repo_root/scripts/backup.sh" "$DLP_STATE_DIR" "$archive" "$passphrase")
elif [[ "$operation" == import_client_package ]]; then
    record_stage verifying
    action=("$repo_root/scripts/download-client-release.sh" "$DLP_STATE_DIR" "$release_id" "$verification_key")
elif [[ "$operation" == install_windows || "$operation" == uninstall_windows ]]; then
    record_stage installing
    action=("$repo_root/scripts/remote-install.sh" "$DLP_STATE_DIR" "${operation%_windows}" "$release_id" "$id")
else
    if [[ "$operation" == update ]]; then
        record_stage verifying
    else
        record_stage rollback
    fi
    action=("$repo_root/scripts/apply-release.sh" "$DLP_STATE_DIR" "$operation" "$release_id" "$id" "$archive" "$passphrase" "$verification_key")
    [[ "$scheduled" == no ]] || action+=(--staged-only)
fi
report running
if [[ "$scheduled" == yes ]]; then
    # Check again after marking the job running, so an accepted cancellation cannot race with the action.
    # shellcheck disable=SC2016
    if ! claim=$(ipc '
        if [ -f "/requests/$1.cancel" ] && [ ! -L "/requests/$1.cancel" ]; then
            printf cancelled
        else
            printf ready
        fi
    ' sh "$id"); then
        report failed 'Не удалось проверить отмену запланированного обновления.'
        exit 1
    fi
    if [[ "$claim" == cancelled ]]; then
        record_stage cancelled
        report cancelled
        exit 0
    fi
    [[ "$claim" == ready ]] || fail "Неизвестный ответ канала обслуживания."
fi

if DLP_RECORD_OPERATION_STAGES=1 "${action[@]}" 2>&1 | while IFS= read -r line || [[ -n "$line" ]]; do
    case "$line" in
        DLP_STAGE:backup|DLP_STAGE:restoring|DLP_STAGE:starting|DLP_STAGE:publishing|DLP_STAGE:rollback|DLP_STAGE:importing|DLP_STAGE:installing)
            record_stage "${line#DLP_STAGE:}"
            report running || printf '%s\n' 'Не удалось сохранить промежуточный статус.' >&2 ;;
        *) printf '%s\n' "$line" >>"$logs/$id.log" ;;
    esac
done; then
    if [[ -f "$archive" ]]; then
        backup_name=${archive##*/}
    fi
    record_stage completed
    report succeeded
else
    if [[ -f "$archive" ]]; then
        backup_name=${archive##*/}
    fi
    report failed
    exit 1
fi
