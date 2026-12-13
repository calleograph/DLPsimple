#!/usr/bin/env bash
set -euo pipefail
umask 077

# shellcheck source=scripts/deployment-common.sh
source "$(dirname -- "${BASH_SOURCE[0]}")/deployment-common.sh"

[[ $# == 3 ]] || fail "Использование: $0 КАТАЛОГ_ЭКЗЕМПЛЯРА АРХИВ.gpg ФАЙЛ_ПАРОЛЬНОЙ_ФРАЗЫ"
load_instance "$1"
archive=$(realpath -e -- "$2")
load_passphrase "$3"
[[ -f "$archive" ]] || fail "Архив недоступен: $archive"
project_is_empty || fail "Восстановление возможно только в новый проект Compose без контейнеров и томов."

stage=$(mktemp -d -- "$DLP_STATE_DIR/.restore.XXXXXX")
restore_started=false
cleanup() {
    local status=$?
    trap - EXIT
    rm -rf -- "$stage"
    rm -f -- "$DLP_STATE_DIR/secrets/data_key.restoring"
    if "$restore_started"; then
        compose --profile maintenance down --volumes ||
            printf '%s\n' 'Очистить новый целевой проект после ошибки не удалось.' >&2
    fi
    exit "$status"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

unseal_backup "$archive" "$stage" "$DLP_APP_VERSION"

restore_started=true
restore_files "$stage"
install -m 0444 -- "$stage/data_key" "$DLP_STATE_DIR/secrets/data_key.restoring"
# Once the original key is in place, keep the restored state even if starting the application fails.
mv -f -- "$DLP_STATE_DIR/secrets/data_key.restoring" "$DLP_STATE_DIR/secrets/data_key"
restore_started=false
printf '%s\n' 'Восстановлены база, том приложения и ключ. Проверьте отдельные снимки SMB и внешних томов.' >&2
printf '%s\n' 'До первого запуска изолируйте тестовый экземпляр от рабочих хранилищ. При запуске выполняется фоновая очистка.' >&2
printf 'Запустите ./install.sh --state-dir %q\n' "$DLP_STATE_DIR"
