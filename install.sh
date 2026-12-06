#!/usr/bin/env bash
set -euo pipefail
umask 077

# shellcheck source=scripts/deployment-common.sh
source "$(dirname -- "${BASH_SOURCE[0]}")/scripts/deployment-common.sh"

state=/var/lib/dlpsimple
DLP_PROJECT=dlpsimple
origin=''
bind=''
port=''
cert=''
key=''
ca=''
server_image=''
external=false
self_signed=false
prepare_only=false

while (( $# )); do
    case "$1" in
        --state-dir|--project|--public-origin|--bind|--port|--cert|--key|--ca|--server-image)
            (( $# >= 2 )) || fail "Укажите значение параметра $1."
            case "$1" in
                --state-dir) state=$2 ;;
                --project) DLP_PROJECT=$2 ;;
                --public-origin) origin=$2 ;;
                --bind) bind=$2 ;;
                --port) port=$2 ;;
                --cert) cert=$2 ;;
                --key) key=$2 ;;
                --ca) ca=$2 ;;
                --server-image) server_image=$2 ;;
            esac
            shift 2 ;;
        --external-proxy) external=true; shift ;;
        --self-signed) self_signed=true; shift ;;
        --prepare-only) prepare_only=true; shift ;;
        --help)
            cat <<'HELP'
Первичная установка:
  ./install.sh --public-origin https://dlp.example --cert fullchain.pem --key key.pem
  ./install.sh --public-origin https://dlp.example --external-proxy --cert fullchain.pem --key key.pem
Параметры:
  --state-dir DIR      Каталог экземпляра, по умолчанию /var/lib/dlpsimple.
  --project NAME       Имя проекта Compose, по умолчанию dlpsimple.
  --bind IPV4          Адрес публикации, по умолчанию 127.0.0.1.
  --port PORT          Порт публикации, по умолчанию порт origin или 8443 для внешнего прокси.
  --ca FILE            Доверенный CA PEM для проверки готовности.
  --server-image REF   Использовать уже загруженный образ из комплекта этой версии.
  --self-signed        Создать самоподписанный сертификат для локального стенда.
  --prepare-only       Подготовить экземпляр без запуска, например для восстановления.
Повторный запуск:
  ./install.sh [--state-dir DIR]
HELP
            exit 0 ;;
        *) fail "Неизвестный параметр: $1" ;;
    esac
done

docker compose version >/dev/null
docker info --format '{{.ServerVersion}}' >/dev/null
command -v curl >/dev/null || fail "Установите curl."
command -v flock >/dev/null || fail "Установите util-linux."

if [[ -f "$state/instance.env" ]]; then
    [[ -z "$origin$bind$port$cert$key$ca$server_image" && "$DLP_PROJECT" == dlpsimple &&
        "$external" == false && "$self_signed" == false ]] ||
        fail "Для существующего экземпляра передавайте только --state-dir."
    [[ "$prepare_only" == false ]] || fail "Каталог экземпляра уже подготовлен."
else
    command -v openssl >/dev/null || fail "Установите OpenSSL."
    [[ "$origin" =~ ^https://([a-zA-Z0-9][a-zA-Z0-9.-]*)(:([1-9][0-9]{0,4}))?$ ]] ||
        fail "Укажите HTTPS origin без пути, например https://dlp.example."
    host=${BASH_REMATCH[1]}
    public_port=${BASH_REMATCH[3]:-443}
    [[ "$DLP_PROJECT" =~ ^[a-z0-9][a-z0-9_-]*$ ]] || fail "Некорректное имя проекта Compose."
    if "$external"; then
        [[ -z "$bind" || "$bind" == 127.0.0.1 ]] || fail "Для внешнего прокси требуется bind 127.0.0.1."
        port=${port:-8443}
    fi
    bind=${bind:-127.0.0.1}
    port=${port:-$public_port}
    [[ "$bind" =~ ^[0-9]{1,3}(\.[0-9]{1,3}){3}$ ]] || fail "Укажите IPv4 в --bind."
    IFS=. read -r -a octets <<<"$bind"
    for octet in "${octets[@]}"; do
        [[ "$octet" == 0 || "$octet" != 0* ]] ||
            fail "Некорректный IPv4 в --bind."
        (( 10#$octet <= 255 )) || fail "Некорректный IPv4 в --bind."
    done
    [[ "$port" =~ ^[1-9][0-9]{0,4}$ ]] || fail "Порты должны быть в диапазоне 1–65535."
    (( port <= 65535 && public_port <= 65535 )) || fail "Порты должны быть в диапазоне 1–65535."
    if [[ -n "$server_image" ]]; then
        [[ "$server_image" =~ ^[a-zA-Z0-9][a-zA-Z0-9._:/@-]{0,254}$ ]] || fail "Имя образа недопустимо."
        docker image inspect "$server_image" postgres:17 caddy:2-alpine >/dev/null ||
            fail "Предварительно загрузите образы выбранной версии, postgres:17 и caddy:2-alpine."
    fi
    project_is_empty || fail "Проект Compose $DLP_PROJECT занят. Укажите свободное имя в --project."
    [[ ! -e "$state" && ! -L "$state" ]] || fail "Каталог для нового экземпляра уже существует: $state"

    staged=$(mktemp -d -- "$state.setup.XXXXXX")
    trap 'rm -rf -- "$staged"' EXIT
    mkdir -m 700 -- "$staged/secrets"
    if "$self_signed"; then
        [[ "$bind" == 127.0.0.1 && -z "$cert$key$ca" ]] ||
            fail "Для --self-signed требуется loopback без собственных --cert, --key и --ca."
        san="DNS:$host"
        [[ ! "$host" =~ ^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$ ]] || san="IP:$host"
        openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -noenc \
            -days 30 -subj "/CN=$host" -addext "subjectAltName=$san" \
            -keyout "$staged/secrets/tls.key" -out "$staged/secrets/tls.crt" >/dev/null 2>&1
        install -m 0600 -- "$staged/secrets/tls.crt" "$staged/tls-ca.pem"
    else
        [[ -f "$cert" && -f "$key" ]] || fail "Укажите файлы --cert и --key."
        install -m 0444 -- "$cert" "$staged/secrets/tls.crt"
        install -m 0444 -- "$key" "$staged/secrets/tls.key"
        if [[ -n "$ca" ]]; then
            install -m 0600 -- "$ca" "$staged/tls-ca.pem"
        fi
    fi

    openssl x509 -in "$staged/secrets/tls.crt" -noout -checkend 0 >/dev/null ||
        fail "Сертификат не читается или истёк."
    check=-checkhost
    [[ ! "$host" =~ ^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$ ]] || check=-checkip
    certificate_name=$(LC_ALL=C openssl x509 -in "$staged/secrets/tls.crt" -noout "$check" "$host")
    [[ "$certificate_name" == *' does match certificate'* ]] ||
        fail "Сертификат не соответствует $host."
    cert_pub=$(openssl x509 -in "$staged/secrets/tls.crt" -noout -pubkey)
    key_pub=$(openssl pkey -in "$staged/secrets/tls.key" -passin pass: -pubout)
    [[ "$cert_pub" == "$key_pub" ]] || fail "Сертификат и ключ не составляют пару."

    openssl rand -hex 32 >"$staged/secrets/bootstrap_token"
    openssl rand -hex 32 >"$staged/secrets/db_password"
    openssl rand -base64 32 >"$staged/secrets/data_key"
    chmod 0444 -- "$staged/secrets/"*
    version=$(cat "$repo_root/VERSION")
    [[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || fail "Некорректный VERSION."
    cat >"$staged/instance.env" <<CONFIG
DLP_PROJECT=$DLP_PROJECT
DLP_PUBLIC_ORIGIN=$origin
DLP_HOST=$host
DLP_PUBLIC_PORT=$public_port
DLP_BIND_IP=$bind
DLP_BIND_PORT=$port
DLP_APP_VERSION=$version
DLP_INSTALL_IMAGE=$server_image
CONFIG
    mv -T --no-clobber -- "$staged" "$state"
    [[ ! -e "$staged" ]] || fail "Каталог для нового экземпляра уже существует: $state"
    trap - EXIT
    printf 'Каталог экземпляра: %s\nФайл токена первоначальной настройки: %s/secrets/bootstrap_token\n' "$state" "$state"
fi

if ! "$prepare_only"; then
    load_instance "$state"
    if [[ -f "$DLP_STATE_DIR/release.env" || -n "${DLP_INSTALL_IMAGE:-}" ]]; then
        compose up --pull never --no-build -d
    else
        [[ $(cat "$repo_root/VERSION") == "$DLP_APP_VERSION" ]] ||
            fail "Для обновления экземпляра используйте подписанный релиз."
        compose build web
        # A previous sidecar must detach from the web namespace before the web container changes.
        compose rm --force --stop proxy
        compose up --no-build -d
    fi
    wait_https || fail "HTTPS или сервис недоступны. Проверьте сертификат, сеть и журналы Compose."
    printf 'DLPsimple готов: %s\n' "$DLP_PUBLIC_ORIGIN"
fi
