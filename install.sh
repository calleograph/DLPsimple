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
profile=''
external=false
self_signed=false
prepare_only=false

while (( $# )); do
    case "$1" in
        --state-dir|--project|--public-origin|--bind|--port|--cert|--key|--ca|--server-image|--profile)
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
                --profile) profile=$2 ;;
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
  --profile NAME       shared-host (по умолчанию) или standalone.
  --bind IPV4          Адрес публикации, по умолчанию 127.0.0.1 для shared-host.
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
docker_limits=$(docker info --format '{{.OSType}} {{.NCPU}} {{.MemTotal}}')
read -r docker_os docker_cpu docker_memory <<<"$docker_limits"
[[ "$docker_os" == linux && "$docker_cpu" =~ ^[0-9]+$ && "$docker_memory" =~ ^[0-9]+$ ]] ||
    fail "Нужен Docker Engine для Linux."
(( docker_cpu >= 1 && docker_memory >= 536870912 )) ||
    fail "Для запуска Docker-экземпляра требуется не менее 1 CPU и 512 МиБ доступной Docker памяти."
command -v curl >/dev/null || fail "Установите curl."
command -v flock >/dev/null || fail "Установите util-linux."

if [[ -f "$state/instance.env" ]]; then
    [[ -z "$origin$bind$port$cert$key$ca$server_image$profile" && "$DLP_PROJECT" == dlpsimple &&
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
    profile=${profile:-shared-host}
    [[ "$profile" == shared-host || "$profile" == standalone ]] || fail "Неизвестный профиль установки."
    if "$external"; then
        [[ -z "$bind" || "$bind" == 127.0.0.1 ]] || fail "Для внешнего прокси требуется bind 127.0.0.1."
        bind=127.0.0.1
        port=${port:-8443}
    elif [[ "$profile" == standalone ]]; then
        bind=${bind:-0.0.0.0}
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
    parent_dir=$(dirname -- "$state")
    [[ -d "$parent_dir" && -w "$parent_dir" ]] || fail "Нужен доступный родительский каталог $parent_dir."
    free_kib=$(df -Pk -- "$parent_dir" | awk 'END { print $4 }')
    [[ "$free_kib" =~ ^[0-9]+$ ]] || fail "Не удалось проверить свободное место для установки."
    (( free_kib >= 262144 )) || fail "На разделе каталога экземпляра требуется 256 МиБ свободного места для установки."
    if command -v ss >/dev/null; then
        listeners=$(ss -H -ltn "sport = :$port" | awk '{print $4}')
        while IFS= read -r listener; do
            [[ -z "$listener" ]] && continue
            addr=${listener%:*}
            if [[ "$bind" == 0.0.0.0 || "$addr" == "$bind" || "$addr" == 0.0.0.0 || "$addr" == '*' ]]; then
                fail "Порт $port уже используется на $addr. Укажите другой порт."
            fi
        done <<<"$listeners"
    fi
    printf 'Проверены Linux Docker, CPU (%s), RAM (%s МиБ), свободное место для состояния (%s МиБ).\n' \
        "$docker_cpu" "$((docker_memory / 1048576))" "$((free_kib / 1024))"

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

    if [[ -n "$ca" ]]; then
        openssl verify -purpose sslserver -trusted "$staged/tls-ca.pem" \
            -untrusted "$staged/secrets/tls.crt" "$staged/secrets/tls.crt" >/dev/null ||
            fail "Не удалось проверить цепочку доверия TLS. Проверьте --ca и промежуточные сертификаты в --cert."
    fi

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
DLP_INSTALL_PROFILE=$profile
CONFIG
    mv -T --no-clobber -- "$staged" "$state"
    [[ ! -e "$staged" ]] || fail "Каталог для нового экземпляра уже существует: $state"
    trap - EXIT
    printf 'Каталог экземпляра: %s\nФайл токена первоначальной настройки: %s/secrets/bootstrap_token\n' "$state" "$state"
fi

if ! "$prepare_only"; then
    load_instance "$state"
    mkdir -p -- "$DLP_STATE_DIR/shares"
    chmod 0755 -- "$DLP_STATE_DIR/shares"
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
