#!/usr/bin/env bash
set -euo pipefail
umask 077

# shellcheck source=scripts/deployment-common.sh
source "$(dirname -- "${BASH_SOURCE[0]}")/deployment-common.sh"

[[ $# == 7 || ( $# == 8 && $8 == --staged-only ) ]] ||
    fail "Использование: $0 КАТАЛОГ update|rollback ВЕРСИЯ ID АРХИВ ФАЙЛ_ПАРОЛЬНОЙ_ФРАЗЫ ПУБЛИЧНЫЙ_КЛЮЧ [--staged-only]"
load_instance "$1"
operation=$2
requested_version=${3#v}
id=$4
backup=$5
load_passphrase "$6"
verification_key=$7
[[ "$id" =~ ^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$ ]] || fail "Некорректный ID операции."

schema_version() {
    postgres_command psql -At -v ON_ERROR_STOP=1 -h 127.0.0.1 -U dlpsimple -d dlpsimple \
        -c 'SELECT count(*) FROM schema_versions'
}

original_image=$DLP_SERVER_IMAGE
original_suffix=$DLP_DATA_SUFFIX
original_version=$DLP_APP_VERSION
original_schema=$(schema_version)
stage=$(mktemp -d -- "$DLP_STATE_DIR/.release.XXXXXX")
quiesced=false
committed=false
cleanup() {
    local status=$?
    trap - EXIT
    rm -rf -- "$stage"
    if "$quiesced" && ! "$committed"; then
        operation_stage rollback
        DLP_DATA_SUFFIX=$original_suffix
        DLP_SERVER_IMAGE=$original_image
        if compose rm --force --stop proxy && compose up --pull never --no-build --force-recreate -d && wait_https; then
            printf '%s\n' 'Возвращён предыдущий экземпляр с исходными данными.' >&2
        else
            printf 'Автоматический возврат не завершился. Проверьте прежний экземпляр: %s\n' "$DLP_STATE_DIR" >&2
        fi
    fi
    exit "$status"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

case "$operation" in
    update)
        [[ "$requested_version" =~ ^[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9}$ ]] ||
            fail "Некорректная версия релиза."
        [[ -f "$verification_key" ]] || fail "Администратор должен задать публичный ключ проверки релизов."
        bundle_dir="$DLP_STATE_DIR/release-bundles"
        local_bundle="$bundle_dir/v$requested_version"
        asset_args=()
        if [[ -e "$local_bundle" || -L "$local_bundle" ]]; then
            [[ ! -L "$bundle_dir" && ! -L "$local_bundle" && ! -L "$local_bundle/.release" &&
                -d "$local_bundle/.release" ]] || fail "Локальный комплект релиза недоступен."
            asset_args=(--assets-dir "$local_bundle/.release")
        elif [[ "${8:-}" == --staged-only ]]; then
            fail "Для обновления по расписанию подготовьте утверждённый подписанный комплект $local_bundle."
        fi
        base="https://github.com/calleograph/DLPsimple/releases/download/v$requested_version"
        for asset in server-release.json server-release.json.sig; do
            if (( ${#asset_args[@]} )); then
                source_asset="$local_bundle/.release/$asset"
                [[ -f "$source_asset" && ! -L "$source_asset" ]] || fail "В комплекте отсутствует файл $asset."
                (( $(stat -c '%s' -- "$source_asset") <= 16384 )) || fail "Превышен размер файла релиза."
                cp -- "$source_asset" "$stage/$asset"
            else
                curl --fail --silent --show-error --location --max-redirs 3 \
                    --proto '=https' --proto-redir '=https' --max-filesize 16384 --max-time 60 \
                    --output "$stage/$asset" "$base/$asset"
            fi
            (( $(wc -c <"$stage/$asset") <= 16384 )) || fail "Превышен размер файла релиза."
        done
        openssl dgst -sha256 -verify "$verification_key" -signature "$stage/server-release.json.sig" \
            "$stage/server-release.json" >/dev/null || fail "Подпись манифеста релиза недействительна."
        target=$(python3 - "$stage/server-release.json" "$requested_version" "$original_version" "$original_schema" <<'PY'
import json
import re
import sys

path, requested, installed, current_schema = sys.argv[1:]
with open(path) as manifest:
    data = json.load(manifest)

def version(value):
    if not isinstance(value, str) or not re.fullmatch(r"[0-9]{1,9}(\.[0-9]{1,9}){2}", value):
        raise SystemExit("Некорректная версия в манифесте релиза.")
    return tuple(map(int, value.split(".")))

if not isinstance(data, dict) or set(data) != {"version", "image", "schema", "minimumServer"}:
    raise SystemExit("Неверная структура манифеста релиза.")
if data["version"] != requested or not version(data["minimumServer"]) <= version(installed) < version(requested):
    raise SystemExit("Манифест не соответствует запрошенной или установленной версии.")
if type(data["schema"]) is not int or data["schema"] < int(current_schema):
    raise SystemExit("Обновление на более старую схему запрещено.")
if not isinstance(data["image"], str) or not re.fullmatch(r"ghcr\.io/calleograph/dlpsimple-server@sha256:[0-9a-f]{64}", data["image"]):
    raise SystemExit("Манифест содержит недопустимый образ сервера.")
print(data["image"], data["schema"], data["version"])
PY
        )
        read -r target_image target_schema target_version <<<"$target"
        if (( ${#asset_args[@]} )) || ! docker pull "$target_image"; then
            target_image=$("$repo_root/scripts/install-release.sh" "v$target_version" \
                --verify-key "$verification_key" --install-dir "$bundle_dir" --stage-only "${asset_args[@]}")
            [[ "$target_image" =~ ^sha256:[0-9a-f]{64}$ ]] ||
                fail "Проверка комплекта не вернула неизменяемый идентификатор образа."
            cmp -- "$stage/server-release.json" "$bundle_dir/v$target_version/.release/server-release.json"
        fi ;;
    rollback)
        [[ -n "${DLP_PREVIOUS_IMAGE:-}" && "$original_schema" == "${DLP_PREVIOUS_SCHEMA:-}" ]] ||
            fail "Откат без потери новых событий недоступен. Используйте архив до обновления в отдельном экземпляре."
        target_image=$DLP_PREVIOUS_IMAGE
        target_version=$DLP_PREVIOUS_VERSION
        target_schema=$DLP_PREVIOUS_SCHEMA
        docker image inspect "$target_image" >/dev/null ;;
    *) fail "Неизвестная операция обновления." ;;
esac

target_suffix="_${id//-/}"
if docker volume inspect "${DLP_PROJECT}_app$target_suffix" >/dev/null 2>&1 ||
    docker volume inspect "${DLP_PROJECT}_postgres$target_suffix" >/dev/null 2>&1; then
    fail "Тома целевой версии уже существуют."
fi

operation_stage backup
"$repo_root/scripts/backup.sh" "$DLP_STATE_DIR" "$backup" "$passphrase" --keep-stopped
quiesced=true
compose rm --force proxy
operation_stage restoring
unseal_backup "$backup" "$stage" "$original_version"

DLP_DATA_SUFFIX=$target_suffix
DLP_SERVER_IMAGE=$target_image
restore_files "$stage"
operation_stage starting
compose up --pull never --no-build --force-recreate --no-deps -d web
web_container=$(compose ps -q web)
for (( attempt=1; ; attempt++ )); do
    if docker run --rm --network "container:$web_container" --entrypoint wget caddy:2-alpine \
        -q -T 3 -O /dev/null http://127.0.0.1:8080/healthz 2>/dev/null; then
        break
    fi
    (( attempt < 30 )) || fail "Новая версия не прошла проверку готовности."
    sleep 2
done
[[ $(schema_version) == "$target_schema" ]] || fail "Фактическая версия схемы расходится с манифестом."

cat >"$stage/new-release.env" <<CONFIG
DLP_SERVER_IMAGE=$target_image
DLP_DATA_SUFFIX=$target_suffix
DLP_APP_VERSION=$target_version
DLP_PREVIOUS_IMAGE=$original_image
DLP_PREVIOUS_SCHEMA=$original_schema
DLP_PREVIOUS_VERSION=$original_version
CONFIG
mv -f -- "$stage/new-release.env" "$DLP_STATE_DIR/release.env"
committed=true
operation_stage publishing
compose up --pull never --no-build -d proxy
wait_https || fail "Новая версия готова, но проверка опубликованного HTTPS не прошла. Проверьте прокси."
printf 'Активная версия: %s\n' "$target_version"
