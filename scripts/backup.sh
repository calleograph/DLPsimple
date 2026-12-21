#!/usr/bin/env bash
set -euo pipefail
umask 077

# shellcheck source=scripts/deployment-common.sh
source "$(dirname -- "${BASH_SOURCE[0]}")/deployment-common.sh"

[[ $# == 3 || ( $# == 4 && $4 == --keep-stopped ) ]] ||
    fail "Использование: $0 КАТАЛОГ_ЭКЗЕМПЛЯРА АРХИВ.gpg ФАЙЛ_ПАРОЛЬНОЙ_ФРАЗЫ"
keep_stopped=${4:-}
load_instance "$1"
archive=$(realpath -m -- "$2")
load_passphrase "$3"
[[ ! -e "$archive" && ! -L "$archive" ]] || fail "Архив уже существует: $archive"
[[ -d "$(dirname -- "$archive")" ]] || fail "Создайте каталог назначения."

stage=$(mktemp -d -- "$DLP_STATE_DIR/.backup.XXXXXX")
saved_archive=
running=()
cleanup() {
    local status=$?
    trap - EXIT
    [[ -z "$saved_archive" ]] || rm -f -- "$saved_archive"
    rm -rf -- "$stage"
    if (( ${#running[@]} )) && { (( status != 0 )) || [[ -z "$keep_stopped" ]]; } &&
        ! compose start "${running[@]}"; then
        printf '%s\n' 'Возобновить приложение автоматически не удалось.' >&2
        status=1
    fi
    exit "$status"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

running_services=$(compose ps --status running --services web proxy)
if [[ -n "$running_services" ]]; then
    mapfile -t running <<<"$running_services"
    compose stop "${running[@]}"
fi

postgres_command pg_dump --format=custom --no-owner --no-acl \
    --host=127.0.0.1 --username=dlpsimple --dbname=dlpsimple >"$stage/database.dump"
compose run --rm --no-deps -T archive -cpf - -C /data . >"$stage/app-data.tar"
cp -- "$DLP_STATE_DIR/secrets/data_key" "$stage/data_key"
printf 'dlpsimple-backup-v1\n%s\n' "$DLP_APP_VERSION" >"$stage/format"
(
    cd -- "$stage"
    sha256sum format database.dump app-data.tar data_key >SHA256SUMS
)
restart_failed=false
if (( ${#running[@]} )) && [[ -z "$keep_stopped" ]]; then
    if compose start "${running[@]}"; then
        running=()
    else
        restart_failed=true
    fi
fi

saved_archive=$(mktemp -- "$archive.partial.XXXXXX")
tar -C "$stage" -cf - format database.dump app-data.tar data_key SHA256SUMS |
    backup_gpg --cipher-algo AES256 --symmetric >"$saved_archive"
mv -T --no-clobber -- "$saved_archive" "$archive"
[[ ! -e "$saved_archive" ]] || fail "Архив уже существует: $archive"
printf '%s\n' 'Архив содержит базу, ключ и том приложения. Для SMB и внешних томов нужны отдельные снимки.' >&2
printf 'Зашифрованная резервная копия: %s\n' "$archive"
if "$restart_failed"; then
    fail "Архив сохранён. Проверьте запуск сервисов в экземпляре $DLP_STATE_DIR."
fi
keep_backups=${DLP_KEEP_BACKUPS:-4}
if [[ "$keep_backups" =~ ^[0-9]{1,3}$ ]]; then
    keep_backups=$((10#$keep_backups))
else
    keep_backups=4
fi
if (( keep_backups < 1 || keep_backups > 365 )); then
    keep_backups=4
fi
archive_parent=$(dirname -- "$archive")
mapfile -t stale_backups < <(
    find "$archive_parent" -maxdepth 1 -type f -name 'dlpsimple-*.gpg' -printf '%T@ %p\n' |
        sort -rn | tail -n +$((keep_backups + 1)) | cut -d' ' -f2-
)
for stale in "${stale_backups[@]}"; do
    if [[ -n "$stale" && "$stale" != "$archive" ]]; then
        rm -f -- "$stale"
    fi
done
copy_dir=${DLP_BACKUP_COPY_DIR:-}
if [[ -n "$copy_dir" ]]; then
    [[ "$copy_dir" == /* ]] || fail "Укажите абсолютный путь к внешнему тому в DLP_BACKUP_COPY_DIR."
    copy_dir=$(realpath -m -- "$copy_dir")
    if [[ "$copy_dir" != "$archive_parent" ]]; then
        copy_name=${archive##*/}
        copy_dest="$copy_dir/$copy_name"
        copy_tmp="$copy_dir/.$copy_name.partial.$$"
        mkdir -p -- "$copy_dir" || fail "Не удалось создать каталог внешнего тома: $copy_dir"
        rm -f -- "$copy_tmp"
        if ! cp -- "$archive" "$copy_tmp" || ! cmp -s -- "$archive" "$copy_tmp"; then
            rm -f -- "$copy_tmp"
            fail "Не удалось скопировать архив на внешний том: $copy_dir"
        fi
        if ! mv -T --no-clobber -- "$copy_tmp" "$copy_dest" || [[ -e "$copy_tmp" ]]; then
            rm -f -- "$copy_tmp"
            fail "Не удалось разместить копию архива на внешнем томе: $copy_dest"
        fi
        printf 'Копия архива на внешнем томе: %s\n' "$copy_dest"
        if ! "$repo_root/scripts/rotate-backups.sh" "$copy_dir" "$keep_backups" "$copy_name"; then
            printf 'Не удалось удалить старые копии на внешнем томе: %s\n' "$copy_dir" >&2
            exit 1
        fi
    fi
fi

