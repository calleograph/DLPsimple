#!/usr/bin/env bash

repo_root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)

fail() {
    printf '%s\n' "$*" >&2
    exit 1
}

load_instance() {
    export DLP_STATE_DIR
    DLP_STATE_DIR=$(realpath -e -- "$1") || fail "Каталог экземпляра недоступен: $1"
    [[ -O "$DLP_STATE_DIR" && $(stat -c '%a' -- "$DLP_STATE_DIR") == 700 ]] ||
        fail "Каталог экземпляра должен принадлежать текущему пользователю и иметь права 0700."
    [[ -f "$DLP_STATE_DIR/instance.env" ]] || fail "Сначала выполните install.sh для $DLP_STATE_DIR"
    # shellcheck disable=SC1091
    source "$DLP_STATE_DIR/instance.env"
    [[ "$DLP_PROJECT" =~ ^[a-z0-9][a-z0-9_-]*$ ]] || fail "Некорректное имя проекта Compose."
    if [[ ! "/proc/self/fd/9" -ef "$DLP_STATE_DIR/.lock" ]]; then
        exec 9>"$DLP_STATE_DIR/.lock"
    fi
    flock -w "${2:-0}" 9 || fail "С экземпляром уже выполняется операция."
    export DLP_PROJECT
    export DLP_SERVER_IMAGE="${DLP_INSTALL_IMAGE:-dlpsimple-local:$DLP_PROJECT}"
    export DLP_DATA_SUFFIX=''
    DLP_APP_VERSION=${DLP_APP_VERSION:-$(cat "$repo_root/VERSION")}
    if [[ -f "$DLP_STATE_DIR/release.env" ]]; then
        # shellcheck disable=SC1091
        source "$DLP_STATE_DIR/release.env"
    fi
    docker compose version >/dev/null
}

compose() {
    local -a config=(--file "$repo_root/deploy/compose.yaml")
    if [[ -n "${DLP_FILE_STORAGE_MOUNT_SOURCE:-}" ]]; then
        [[ "$DLP_FILE_STORAGE_MOUNT_SOURCE" == /* ]] || fail "Укажите абсолютный путь к внешнему тому."
        config+=(--file "$repo_root/deploy/file-storage-mount.yaml")
    fi
    COMPOSE_PROFILES='' docker compose --env-file "$DLP_STATE_DIR/instance.env" \
        --project-name "$DLP_PROJECT" "${config[@]}" "$@"
}

project_is_empty() {
    local containers networks volumes
    containers=$(docker ps -aq --filter "label=com.docker.compose.project=$DLP_PROJECT") || return
    networks=$(docker network ls --format '{{.Name}}' --filter "name=^${DLP_PROJECT}_default$") || return
    volumes=$(docker volume ls -q --filter "label=com.docker.compose.project=$DLP_PROJECT") || return
    [[ -z "$volumes$networks" ]] || return 1
    volumes=$(docker volume ls -q) || return
    [[ -z "$containers" && $'\n'"$volumes"$'\n' != *$'\n'"${DLP_PROJECT}_app"$'\n'* &&
        $'\n'"$volumes"$'\n' != *$'\n'"${DLP_PROJECT}_postgres"$'\n'* ]]
}

operation_stage() {
    if [[ "${DLP_RECORD_OPERATION_STAGES:-}" == 1 ]]; then
        printf 'DLP_STAGE:%s\n' "$1"
    fi
}

health_body_ok() {
    python3 -c '
import json
import sys

try:
    data = json.loads(sys.stdin.read())
except ValueError:
    sys.exit(1)
sys.exit(0 if isinstance(data, dict) and data.get("status") == "ok" else 1)
'
}

wait_https() {
    command -v python3 >/dev/null || fail "Установите Python 3 для проверки ответа /healthz."
    local target=$DLP_BIND_IP
    local -a trust=()
    [[ "$target" != 0.0.0.0 ]] || target=127.0.0.1
    if [[ -f "$DLP_STATE_DIR/tls-ca.pem" ]]; then
        trust=(--cacert "$DLP_STATE_DIR/tls-ca.pem")
    fi

    local saved_origin=''
    saved_origin=$(postgres_command psql -At -v ON_ERROR_STOP=1 -h 127.0.0.1 -U dlpsimple -d dlpsimple \
        -c 'SELECT public_origin FROM settings WHERE singleton' 2>/dev/null | head -n 1 | tr -d '\r' || true)
    saved_origin=${saved_origin%/}
    local instance_origin=${DLP_PUBLIC_ORIGIN%/}
    local origin_re='^https://([A-Za-z0-9._-]+|\[[0-9A-Fa-f:]+\])(:[0-9]+)?$'
    if [[ -n "$saved_origin" && "$saved_origin" != "$instance_origin" &&
          ! "$saved_origin" =~ $origin_re ]]; then
        printf 'Некорректный основной адрес сервера в настройках: %s\n' "$saved_origin" >&2
        return 1
    fi

    local phase url body
    for phase in instance proxy; do
        [[ "$phase" != proxy || ( -n "$saved_origin" && "$saved_origin" != "$instance_origin" ) ]] || continue
        if [[ "$phase" == instance ]]; then
            url=$instance_origin
        else
            url=$saved_origin
        fi
        for (( attempt=1; ; attempt++ )); do
            if [[ "$phase" == instance ]]; then
                body=$(curl --noproxy '*' --fail --silent --show-error --max-time 5 \
                    --connect-to "$DLP_HOST:$DLP_PUBLIC_PORT:$target:$DLP_BIND_PORT" \
                    "${trust[@]}" "$url/healthz" 2>"$DLP_STATE_DIR/health-error.log") || body=''
            else
                # Saved public origin is checked end-to-end through its proxy with normal DNS/TLS trust.
                body=$(curl --noproxy '*' --fail --silent --show-error --max-time 10 \
                    "$url/healthz" 2>"$DLP_STATE_DIR/health-error.log") || body=''
            fi
            if [[ -n "$body" ]] && printf '%s' "$body" | health_body_ok; then
                break
            fi
            if (( attempt >= 30 )); then
                printf 'Проверка /healthz (%s) не прошла: пустой или некорректный ответ либо ошибка соединения.\n' "$url" >&2
                cat "$DLP_STATE_DIR/health-error.log" >&2 2>/dev/null || true
                rm -f -- "$DLP_STATE_DIR/health-error.log"
                return 1
            fi
            sleep 2
        done
    done
    rm -f -- "$DLP_STATE_DIR/health-error.log"
}

postgres_command() {
    # shellcheck disable=SC2016
    compose exec -T db sh -euc '
        PGPASSWORD=$(cat "$POSTGRES_PASSWORD_FILE")
        export PGPASSWORD
        exec "$@"
    ' sh "$@"
}

load_passphrase() {
    passphrase=$(realpath -e -- "$1")
    [[ -f "$passphrase" && -O "$passphrase" && -s "$passphrase" &&
        $(stat -c '%a' -- "$passphrase") =~ ^[46]00$ ]] ||
        fail "Файл парольной фразы должен принадлежать текущему пользователю, иметь права 0400 или 0600 и содержать случайную парольную фразу."
    command -v gpg >/dev/null || fail "Установите GnuPG."
}

backup_gpg() (
    local gpg_home
    gpg_home=$(mktemp -d -- /tmp/dlpsimple-gpg.XXXXXX)
    trap '
        gpgconf --homedir "$gpg_home" --kill gpg-agent >/dev/null 2>&1 || true
        rm -rf -- "$gpg_home"
    ' EXIT
    gpg --no-options --homedir "$gpg_home" --batch --pinentry-mode loopback --no-symkey-cache \
        --passphrase-file "$passphrase" "$@"
)

unseal_backup() {
    local archive=$1 stage=$2 expected_version=$3 member
    local -a metadata
    backup_gpg --decrypt -- "$archive" |
        tar -xf - -C "$stage" --no-same-owner --no-same-permissions \
            format database.dump app-data.tar data_key SHA256SUMS
    for member in format database.dump app-data.tar data_key SHA256SUMS; do
        [[ -f "$stage/$member" && ! -L "$stage/$member" ]] || fail "Отсутствует обычный файл архива: $member"
    done
    mapfile -t metadata <"$stage/format"
    [[ ${#metadata[@]} == 2 && ${metadata[0]} == dlpsimple-backup-v1 &&
        ${metadata[1]} =~ ^[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9}$ ]] ||
        fail "Неизвестный формат резервной копии."
    (
        cd -- "$stage" || exit
        sha256sum format database.dump app-data.tar data_key | cmp - SHA256SUMS
        [[ $(base64 -d data_key | wc -c) == 32 ]] || fail "Неверная длина ключа данных."
    )
    [[ "${metadata[1]}" == "$expected_version" ]] ||
        fail "Для восстановления подготовьте установочный комплект версии ${metadata[1]}."
}

restore_files() {
    local stage=$1
    compose up -d --force-recreate --wait --wait-timeout 75 db
    postgres_command pg_restore --exit-on-error --single-transaction --no-owner --no-acl \
        --host=127.0.0.1 --username=dlpsimple --dbname=dlpsimple <"$stage/database.dump"
    compose run --rm --no-deps -T archive \
        --extract --file=- --numeric-owner --same-owner --preserve-permissions -C /data <"$stage/app-data.tar"
}
