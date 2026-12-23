#!/usr/bin/env bash
set -euo pipefail
umask 077

# shellcheck source=scripts/deployment-common.sh
source "$(dirname -- "${BASH_SOURCE[0]}")/deployment-common.sh"

[[ $# == 3 || $# == 4 ]] ||
    fail "Использование: $0 КАТАЛОГ_ЭКЗЕМПЛЯРА КАТАЛОГ_АРХИВОВ ФАЙЛ_ПАРОЛЬНОЙ ФРАЗЫ [ПУБЛИЧНЫЙ_КЛЮЧ_РЕЛИЗОВ]"
load_instance "$1"
archive_dir=$(realpath -e -- "$2")
[[ -d "$archive_dir" && -O "$archive_dir" && $(stat -c '%a' -- "$archive_dir") == 700 ]] ||
    fail "Каталог архивов должен принадлежать текущему пользователю и иметь права 0700."
load_passphrase "$3"
verification_key=${4:-}
command -v python3 >/dev/null || fail "Установите Python 3."

payload_dir=''
cleanup_payload() {
    [[ -z "$payload_dir" ]] || rm -rf -- "$payload_dir"
}
trap cleanup_payload EXIT

ipc() {
    compose run --rm --no-deps -T operations "$@"
}

if [[ -x "$repo_root/scripts/shares.sh" && -s "$DLP_STATE_DIR/shares-meta/state.tsv" ]]; then
    "$repo_root/scripts/shares.sh" reconcile "$DLP_STATE_DIR" quiet >/dev/null 2>&1 || true
fi

# Keep the heartbeat even when a host counter or archive directory is unavailable.
snapshot=$(timeout 3 python3 "$repo_root/scripts/operation-journal.py" health "$DLP_STATE_DIR" "$archive_dir") || snapshot=''
backups=$(timeout 3 python3 "$repo_root/scripts/operation-journal.py" backups "$archive_dir") || backups='{"ts":0,"items":[]}'
if timeout 3 python3 -c 'import impacket' >/dev/null 2>&1; then
    impacket_available=true
else
    impacket_available=false
fi
caps=$(printf '{"checkedAt":"%s","impacket":%s}' "$(date -u +%FT%TZ)" "$impacket_available")
# Pass only pending bounded files to the host parser.
# shellcheck disable=SC2016
job=$(ipc '
    # A queue mount alone does not establish that the timer is alive.
    marker=$(mktemp /reports/.tick.XXXXXX)
    printf "%s" "$1" >"$marker"
    chmod 0644 "$marker"
    mv -fT -- "$marker" /reports/worker.tick
    marker=$(mktemp /reports/.backups.XXXXXX)
    printf "%s" "$2" >"$marker"
    chmod 0644 "$marker"
    mv -fT -- "$marker" /reports/backups.json
    marker=$(mktemp /reports/.caps.XXXXXX)
    printf "%s" "$3" >"$marker"
    chmod 0644 "$marker"
    mv -fT -- "$marker" /reports/host-capabilities.json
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
' sh "$snapshot" "$backups" "$caps" | python3 "$repo_root/scripts/operation-journal.py" select)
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

failure_note() {
    tail -n 3 "$logs/$id.log" 2>/dev/null | tr '\n' ' ' | sed 's/[[:space:]]\+/ /g; s/^ //; s/ $//' | cut -c1-400
}

read_payload() {
    payload_dir=$(mktemp -d -- "$DLP_STATE_DIR/.operation.XXXXXX")
    if ! compose run --rm --no-deps -T operations "cat /requests/$id.payload" >"$payload_dir/payload.json" 2>/dev/null; then
        rm -rf -- "$payload_dir"
        payload_dir=''
        return 1
    fi
    compose exec -T web rm -f -- "/var/lib/dlpsimple/operations/requests/$id.payload" >/dev/null 2>&1 ||
        compose run --rm --no-deps -T --entrypoint rm web -f "/var/lib/dlpsimple/operations/requests/$id.payload" >/dev/null 2>&1 || true
    if [[ ! -s "$payload_dir/payload.json" ]]; then
        rm -rf -- "$payload_dir"
        payload_dir=''
        return 1
    fi
    return 0
}

payload_value() {
    python3 "$repo_root/scripts/operation-journal.py" payload "$operation" "$payload_dir/payload.json"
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

if [[ "$operation" == mount_share || "$operation" == unmount_share || "$operation" == verify_backup ||
    "$operation" == rotate_backups || "$operation" == database_maintenance ]]; then
    if ! read_payload; then
        record_stage validation
        report failed 'Не удалось прочитать параметры задания.'
        exit 1
    fi
    action_ok=1
    action_note=''
    case "$operation" in
        mount_share)
            record_stage mounting
            report running
            if ! "$repo_root/scripts/shares.sh" attach "$DLP_STATE_DIR" "$payload_dir/payload.json" >>"$logs/$id.log" 2>&1; then
                action_ok=0
            fi
            ;;
        unmount_share)
            share_id=$(payload_value) || { record_stage validation; report failed 'Некорректный идентификатор внешнего тома.'; exit 1; }
            record_stage mounting
            report running
            if ! "$repo_root/scripts/shares.sh" detach "$DLP_STATE_DIR" "$share_id" >>"$logs/$id.log" 2>&1; then
                action_ok=0
            fi
            ;;
        rotate_backups)
            parsed=$(payload_value) || { record_stage validation; report failed 'Некорректные параметры ротации.'; exit 1; }
            IFS=$'\t' read -r keep share_id <<<"$parsed"
            record_stage rotating
            report running
            if ! "$repo_root/scripts/rotate-backups.sh" "$archive_dir" "$keep" >>"$logs/$id.log" 2>&1; then
                action_ok=0
            fi
            if [[ "$share_id" != "-" ]]; then
                share_root="$DLP_STATE_DIR/shares/$share_id"
                if findmnt -nrUo TARGET --mountpoint "$share_root" >/dev/null 2>&1; then
                    copy_dir="$share_root/dlpsimple-backups"
                    if [[ -d "$copy_dir" ]]; then
                        "$repo_root/scripts/rotate-backups.sh" "$copy_dir" "$keep" >>"$logs/$id.log" 2>&1 || action_ok=0
                    else
                        printf '%s\n' 'Каталог копий на внешнем томе ещё не создан.' >>"$logs/$id.log"
                    fi
                else
                    printf '%s\n' 'Внешний том для копий не подключён.' >>"$logs/$id.log"
                    action_ok=0
                fi
            fi
            ;;
        verify_backup)
            name=$(payload_value) || { record_stage validation; report failed 'Некорректное имя резервной копии.'; exit 1; }
            record_stage verifying_backup
            report running
            verify_stage=$(mktemp -d -- "$DLP_STATE_DIR/.verify.XXXXXX")
            archive_path=''
            if [[ "$name" == "-" ]]; then
                archive_path=$(find "$archive_dir" -maxdepth 1 -type f -name 'dlpsimple-*.gpg' -printf '%T@ %p\n' 2>/dev/null |
                    sort -rn | head -n 1 | cut -d' ' -f2- || true)
            else
                archive_path="$archive_dir/$name"
            fi
            if [[ -z "$archive_path" || ! -f "$archive_path" || -L "$archive_path" ]]; then
                printf '%s\n' 'Резервная копия не найдена.' >>"$logs/$id.log"
                action_ok=0
            elif ! backup_gpg --decrypt -- "$archive_path" 2>>"$logs/$id.log" |
                tar -xf - -C "$verify_stage" --no-same-owner --no-same-permissions format database.dump app-data.tar data_key SHA256SUMS 2>>"$logs/$id.log"; then
                printf '%s\n' 'Не удалось расшифровать или распаковать архив.' >>"$logs/$id.log"
                action_ok=0
            fi
            meta_version=''
            if [[ "$action_ok" == 1 ]]; then
                for member in format database.dump app-data.tar data_key SHA256SUMS; do
                    if [[ ! -f "$verify_stage/$member" || -L "$verify_stage/$member" ]]; then
                        printf 'В архиве отсутствует файл %s.\n' "$member" >>"$logs/$id.log"
                        action_ok=0
                    fi
                done
            fi
            if [[ "$action_ok" == 1 ]] &&
                ! (cd -- "$verify_stage" && sha256sum format database.dump app-data.tar data_key | cmp -s - SHA256SUMS); then
                printf '%s\n' 'Контрольные суммы архива не совпали.' >>"$logs/$id.log"
                action_ok=0
            fi
            if [[ "$action_ok" == 1 ]]; then
                mapfile -t meta <"$verify_stage/format"
                if [[ ${#meta[@]} != 2 || "${meta[0]}" != "dlpsimple-backup-v1" || ! "${meta[1]}" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
                    printf '%s\n' 'Неизвестный формат резервной копии.' >>"$logs/$id.log"
                    action_ok=0
                else
                    meta_version=${meta[1]}
                fi
            fi
            if [[ "$action_ok" == 1 && $(base64 -d "$verify_stage/data_key" | wc -c) != 32 ]]; then
                printf '%s\n' 'Неверная длина ключа данных в архиве.' >>"$logs/$id.log"
                action_ok=0
            fi
            if [[ "$action_ok" == 1 ]] &&
                ! compose run --rm --no-deps -T --entrypoint pg_restore db --list <"$verify_stage/database.dump" >/dev/null 2>>"$logs/$id.log"; then
                printf '%s\n' 'Дамп базы данных не читается pg_restore.' >>"$logs/$id.log"
                action_ok=0
            fi
            if [[ "$action_ok" == 1 ]]; then
                printf 'Копия цела: архив расшифрован, контрольные суммы и оглавление дампа проверены (версия %s).\n' \
                    "$meta_version" >>"$logs/$id.log"
            fi
            rm -rf -- "$verify_stage"
            ;;
        database_maintenance)
            action=$(payload_value) || { record_stage validation; report failed 'Некорректное действие обслуживания базы данных.'; exit 1; }
            record_stage database
            report running
            case "$action" in
                analyze) sql='ANALYZE' ;;
                vacuum) sql='VACUUM (ANALYZE)' ;;
                *) record_stage validation; report failed 'Некорректное действие обслуживания базы данных.'; exit 1 ;;
            esac
            if ! postgres_command psql -v ON_ERROR_STOP=1 -h 127.0.0.1 -U dlpsimple -d dlpsimple -c "$sql" >>"$logs/$id.log" 2>&1; then
                action_ok=0
            fi
            ;;
    esac
    if [[ "$action_ok" == 1 ]]; then
        record_stage completed
        report succeeded
    else
        action_note=$(failure_note)
        report failed "$action_note"
        exit 1
    fi
    exit 0
fi

run_apply_release() {
    local script="$repo_root/scripts/apply-release.sh"
    if [[ "$operation" == update ]]; then
        # Run the target release's own verified apply-release.sh so host-script fixes take effect on this
        # update (not only the next one) and compose uses the target bundle's deploy files.
        local tag="v${release_id#v}" bundle_root="$DLP_STATE_DIR/release-bundles"
        [[ "$tag" =~ ^v[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9}$ ]] || {
            printf 'Некорректная версия релиза: %s\n' "$release_id" >&2
            return 1
        }
        [[ -n "$verification_key" && -f "$verification_key" ]] || {
            printf 'Публичный ключ релизов не передан обработчику.\n' >&2
            return 1
        }
        local local_bundle="$bundle_root/$tag"
        local rel_meta="$local_bundle/.release"
        local -a stage_args=(--bundle-only)
        if [[ -f "$rel_meta/dlpsimple-server-linux-$tag.tar.gz" && ! -L "$rel_meta/dlpsimple-server-linux-$tag.tar.gz" &&
              -f "$rel_meta/SHA256SUMS" && ! -L "$rel_meta/SHA256SUMS" &&
              -f "$rel_meta/SHA256SUMS.sig" && ! -L "$rel_meta/SHA256SUMS.sig" &&
              -f "$rel_meta/server-release.json" && ! -L "$rel_meta/server-release.json" &&
              -f "$rel_meta/server-release.json.sig" && ! -L "$rel_meta/server-release.json.sig" ]]; then
            stage_args+=(--assets-dir "$rel_meta")
        elif [[ "$scheduled" != no ]]; then
            printf 'Утверждённый комплект %s не подготовлен локально для запланированного обновления.\n' "$tag" >&2
            return 1
        fi
        "$repo_root/scripts/install-release.sh" "$tag" --verify-key "$verification_key" \
            --install-dir "$bundle_root" "${stage_args[@]}" >&2 || return 1
        script="$local_bundle/scripts/apply-release.sh"
    fi
    exec "$script" "$@"
}

if [[ "$operation" == backup ]]; then
    if ! read_payload; then
        payload_dir=$(mktemp -d -- "$DLP_STATE_DIR/.operation.XXXXXX")
        printf '%s\n' '{"keep":4,"shareId":null}' >"$payload_dir/payload.json"
    fi
    parsed=$(payload_value) || { record_stage validation; report failed 'Некорректные параметры резервной копии.'; exit 1; }
    IFS=$'\t' read -r keep share_id <<<"$parsed"
    copy_dir=''
    copy_missing=''
    if [[ "$share_id" != "-" ]]; then
        share_root="$DLP_STATE_DIR/shares/$share_id"
        if findmnt -nrUo TARGET --mountpoint "$share_root" >/dev/null 2>&1; then
            copy_dir="$share_root/dlpsimple-backups"
        else
            copy_missing=1
        fi
    fi
    record_stage backup
    action=(env "DLP_KEEP_BACKUPS=$keep")
    [[ -z "$copy_dir" ]] || action+=("DLP_BACKUP_COPY_DIR=$copy_dir")
    action+=("$repo_root/scripts/backup.sh" "$DLP_STATE_DIR" "$archive" "$passphrase")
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
    action=(run_apply_release "$DLP_STATE_DIR" "$operation" "$release_id" "$id" "$archive" "$passphrase" "$verification_key")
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

action_ok=1
if ! DLP_RECORD_OPERATION_STAGES=1 "${action[@]}" 2>&1 | while IFS= read -r line || [[ -n "$line" ]]; do
    case "$line" in
        DLP_STAGE:backup|DLP_STAGE:restoring|DLP_STAGE:starting|DLP_STAGE:publishing|DLP_STAGE:rollback|DLP_STAGE:importing|DLP_STAGE:installing|DLP_STAGE:mounting|DLP_STAGE:database|DLP_STAGE:rotating|DLP_STAGE:verifying_backup)
            record_stage "${line#DLP_STAGE:}"
            report running || printf '%s\n' 'Не удалось сохранить промежуточный статус.' >&2 ;;
        *) printf '%s\n' "$line" >>"$logs/$id.log" ;;
    esac
done; then
    action_ok=0
fi
if [[ -f "$archive" ]]; then
    backup_name=${archive##*/}
fi
action_note=''
if [[ "$operation" == backup && -n "$copy_missing" && "$action_ok" == 1 ]]; then
    action_ok=0
    action_note='Внешний том для копии не подключён; локальная копия сохранена.'
fi
if [[ "$action_ok" == 1 ]]; then
    record_stage completed
    report succeeded
else
    [[ -n "$action_note" ]] || action_note=$(failure_note)
    report failed "$action_note"
    exit 1
fi
