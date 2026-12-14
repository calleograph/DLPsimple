#!/usr/bin/env bash
set -euo pipefail
umask 077

# shellcheck source=scripts/deployment-common.sh
source "$(dirname -- "${BASH_SOURCE[0]}")/deployment-common.sh"

if (( $# != 3 )); then
    fail "Использование: $0 КАТАЛОГ_ЭКЗЕМПЛЯРА ПАКЕТ ID_ЗАДАНИЯ"
fi
state=$1
package=$2
id=$3
[[ "$id" =~ ^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$ ]] || fail "Некорректный идентификатор задания."
[[ "$package" =~ ^DLPsimple-Setup-v[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}-win-x64\.exe$ ]] ||
    fail "Некорректное имя пакета установки."
load_instance "$state"
command -v python3 >/dev/null || fail "Установите Python 3."

work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT

payload="$work/$id"
payload_ok=1
if ! compose run --rm --no-deps -T operations "cat /requests/$id.payload" >"$payload"; then
    payload_ok=0
fi
# The payload holds the installation password and is deleted before anything else.
if ! compose exec -T web rm -f -- "/var/lib/dlpsimple/operations/requests/$id.payload" >/dev/null; then
    fail "Не удалось удалить файл параметров установки."
fi
if [[ "$payload_ok" != 1 || ! -s "$payload" ]]; then
    fail "Файл параметров установки отсутствует."
fi

if ! compose exec -T web cat "/var/lib/dlpsimple/releases/$package" >"$work/package.exe" ||
    [[ ! -s "$work/package.exe" ]]; then
    fail "Файл пакета установки отсутствует в локальном каталоге."
fi
if ! compose exec -T web cat /var/lib/dlpsimple/releases/client-releases.json >"$work/catalog.json" ||
    [[ ! -s "$work/catalog.json" ]]; then
    fail "Локальный каталог пакетов Windows недоступен."
fi

status=0
python3 "$repo_root/scripts/remote-install.py" "$payload" "$work/package.exe" "$work/catalog.json" || status=$?
exit "$status"
