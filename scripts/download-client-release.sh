#!/usr/bin/env bash
set -euo pipefail
umask 077

# shellcheck source=scripts/deployment-common.sh
source "$(dirname -- "${BASH_SOURCE[0]}")/deployment-common.sh"

if (( $# < 2 || $# > 3 )); then
    fail "Использование: $0 КАТАЛОГ_ЭКЗЕМПЛЯРА ТЕГ_РЕЛИЗА ПУБЛИЧНЫЙ_КЛЮЧ_РЕЛИЗОВ"
fi
state=$1
tag=$2
verify_key=${3:-}
[[ "$tag" =~ ^v?[0-9]{1,9}(\.[0-9]{1,9}){2}$ ]] || fail "Укажите тег релиза в формате vX.Y.Z."
tag="v${tag#v}"
load_instance "$state"
[[ -n "$verify_key" ]] ||
    fail "Публичный ключ релизов не передан обработчику. Укажите его четвёртым аргументом operations.sh."
[[ -f "$verify_key" && -r "$verify_key" ]] || fail "Файл публичного ключа релизов недоступен."
verify_key=$(realpath -e -- "$verify_key")
command -v curl >/dev/null || fail "Установите curl."

temporary=$(mktemp -d)
trap 'rm -rf -- "$temporary"' EXIT

base="https://github.com/calleograph/DLPsimple/releases/download/$tag"
for item in SHA256SUMS SHA256SUMS.sig server-release.json server-release.json.sig; do
    curl --fail --silent --show-error --location --max-redirs 3 \
        --proto '=https' --proto-redir '=https' --max-filesize 65536 --max-time 300 \
        --output "$temporary/$item" "$base/$item"
done
curl --fail --silent --show-error --location --max-redirs 3 \
    --proto '=https' --proto-redir '=https' --max-filesize 268435456 --max-time 900 \
    --output "$temporary/DLPsimple-Setup-win-x64.exe" "$base/DLPsimple-Setup-win-x64.exe"
for item in DLPsimple-Agent-win-x64.msi DLPsimple-InstallerTool-win-x64.exe; do
    if ! curl --fail --silent --show-error --location --max-redirs 3 \
        --proto '=https' --proto-redir '=https' --max-filesize 268435456 --max-time 900 \
        --output "$temporary/$item" "$base/$item"; then
        rm -f -- "$temporary/$item"
    fi
done
for item in DLPsimple-Agent-linux-x64.tar.gz DLPsimple-Agent-linux-x64.tar.gz.sig; do
    if ! curl --fail --silent --show-error --location --max-redirs 3 \
        --proto '=https' --proto-redir '=https' --max-filesize 67108864 --max-time 300 \
        --output "$temporary/$item" "$base/$item"; then
        rm -f -- "$temporary/$item"
    fi
done

printf 'DLP_STAGE:importing\n'
bash "$repo_root/scripts/import-client-package.sh" "$DLP_STATE_DIR" "$temporary" "$verify_key"
