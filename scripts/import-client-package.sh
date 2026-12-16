#!/usr/bin/env bash
set -euo pipefail
umask 077

# shellcheck source=scripts/deployment-common.sh
source "$(dirname -- "${BASH_SOURCE[0]}")/deployment-common.sh"

if (( $# != 3 )); then
    fail "Использование: $0 КАТАЛОГ_ЭКЗЕМПЛЯРА КАТАЛОГ_РЕЛИЗА ПУБЛИЧНЫЙ_КЛЮЧ_РЕЛИЗОВ"
fi
state=$1
release=$(realpath -- "$2")
verify_key=$(realpath -- "$3")
load_instance "$state"
filename=DLPsimple-Setup-win-x64.exe
msi=DLPsimple-Agent-win-x64.msi
tool=DLPsimple-InstallerTool-win-x64.exe
temporary=$(mktemp -d)
trap 'rm -rf -- "$temporary"' EXIT
[[ -f "$verify_key" ]] || fail "Укажите проверенный публичный ключ выпуска."
for item in "$filename" SHA256SUMS SHA256SUMS.sig server-release.json server-release.json.sig; do
    [[ -f "$release/$item" && ! -L "$release/$item" ]] || fail "В архиве отсутствует обычный файл $item."
    cp -- "$release/$item" "$temporary/$item"
done
has_msi=0
if [[ -e "$release/$msi" || -L "$release/$msi" ]]; then
    [[ -f "$release/$msi" && ! -L "$release/$msi" ]] || fail "В архиве отсутствует обычный файл $msi."
    cp -- "$release/$msi" "$temporary/$msi"
    has_msi=1
fi
has_tool=0
if [[ -e "$release/$tool" || -L "$release/$tool" ]]; then
    [[ -f "$release/$tool" && ! -L "$release/$tool" ]] || fail "В архиве отсутствует обычный файл $tool."
    cp -- "$release/$tool" "$temporary/$tool"
    has_tool=1
fi
(
    cd -- "$temporary"
    openssl dgst -sha256 -verify "$verify_key" -signature SHA256SUMS.sig SHA256SUMS >/dev/null
    openssl dgst -sha256 -verify "$verify_key" -signature server-release.json.sig server-release.json >/dev/null
)
checks=( "$filename" server-release.json server-release.json.sig )
if (( has_msi )); then checks+=( "$msi" ); fi
if (( has_tool )); then checks+=( "$tool" ); fi
for item in "${checks[@]}"; do
    expected=$(awk -v name="$item" 'NF==2 && $2==name { print $1 }' "$temporary/SHA256SUMS")
    actual=$(sha256sum -- "$temporary/$item")
    [[ "$expected" =~ ^[0-9a-f]{64}$ && "$expected" == "${actual%% *}" ]] ||
        fail "Контрольная сумма $item не соответствует подписанному комплекту."
    if [[ "$item" == "$filename" ]]; then installer_sha256=$expected; fi
    if [[ "$item" == "$msi" ]]; then msi_sha256=$expected; fi
    if [[ "$item" == "$tool" ]]; then tool_sha256=$expected; fi
done

msi_name=''
if (( has_msi )); then
    msi_name=$msi
    printf '%s\n' "$msi_sha256" >"$temporary/msi.sha256"
fi
tool_name=''
if (( has_tool )); then
    tool_name=$tool
    printf '%s\n' "$tool_sha256" >"$temporary/tool.sha256"
fi

python3 - "$temporary" "$filename" "$installer_sha256" "$msi_name" "$temporary/msi.sha256" "$tool_name" "$temporary/tool.sha256" >"$temporary/catalog.json" <<'PY'
import datetime
import json
import pathlib
import re
import sys

root, filename, checksum, msi_name, _, tool_name, _ = sys.argv[1:]
directory = pathlib.Path(root)
release = json.loads((directory / "server-release.json").read_text())
version = release["version"]
if not re.fullmatch(r"[0-9]{1,6}(\.[0-9]{1,6}){2}", version):
    raise SystemExit("Некорректная версия релиза.")
entry = {
    "version": version,
    "name": f"DLPsimple-Setup-v{version}-win-x64.exe",
    "sha256": checksum,
    "releasedAt": datetime.datetime.now(datetime.timezone.utc).isoformat(),
    "size": (directory / filename).stat().st_size,
    "notes": f"https://github.com/calleograph/DLPsimple/releases/tag/v{version}",
    "compatibleServer": release["minimumServer"],
}
if msi_name:
    msi_checksum = (directory / "msi.sha256").read_text().strip()
    entry.update({
        "msiName": f"DLPsimple-Agent-v{version}-win-x64.msi",
        "msiSha256": msi_checksum,
        "msiSize": (directory / msi_name).stat().st_size,
    })
if tool_name:
    tool_checksum = (directory / "tool.sha256").read_text().strip()
    entry.update({
        "toolName": f"DLPsimple-InstallerTool-v{version}-win-x64.exe",
        "toolSha256": tool_checksum,
        "toolSize": (directory / tool_name).stat().st_size,
    })
print(json.dumps(entry))
PY

version=$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["version"])' "$temporary/catalog.json")
published="DLPsimple-Setup-v$version-win-x64.exe"
published_msi="DLPsimple-Agent-v$version-win-x64.msi"
published_tool="DLPsimple-InstallerTool-v$version-win-x64.exe"
# shellcheck disable=SC2016
compose exec -T web sh -euc '
    cd /var/lib/dlpsimple/releases
    stage=$(mktemp .client.XXXXXX)
    trap '\''rm -f -- "$stage"'\'' EXIT
    cat >"$stage"
    expected=$2
    measured=$(sha256sum -- "$stage")
    [ "${measured%% *}" = "$expected" ]
    if [ -e "$1" ]; then
        stored=$(sha256sum -- "$1")
        [ "${stored%% *}" = "$expected" ]
    else
        mv -T -- "$stage" "$1"
    fi
' sh "$published" "$installer_sha256" <"$temporary/$filename"

if (( has_msi )); then
    # shellcheck disable=SC2016
    compose exec -T web sh -euc '
        cd /var/lib/dlpsimple/releases
        stage=$(mktemp .client-msi.XXXXXX)
        trap '\''rm -f -- "$stage"'\'' EXIT
        cat >"$stage"
        expected=$2
        measured=$(sha256sum -- "$stage")
        [ "${measured%% *}" = "$expected" ]
        if [ -e "$1" ]; then
            stored=$(sha256sum -- "$1")
            [ "${stored%% *}" = "$expected" ]
        else
            mv -T -- "$stage" "$1"
        fi
    ' sh "$published_msi" "$msi_sha256" <"$temporary/$msi"
fi

if (( has_tool )); then
    # shellcheck disable=SC2016
    compose exec -T web sh -euc '
        cd /var/lib/dlpsimple/releases
        stage=$(mktemp .client-tool.XXXXXX)
        trap '\''rm -f -- "$stage"'\'' EXIT
        cat >"$stage"
        expected=$2
        measured=$(sha256sum -- "$stage")
        [ "${measured%% *}" = "$expected" ]
        if [ -e "$1" ]; then
            stored=$(sha256sum -- "$1")
            [ "${stored%% *}" = "$expected" ]
        else
            mv -T -- "$stage" "$1"
        fi
    ' sh "$published_tool" "$tool_sha256" <"$temporary/$tool"
fi

# Keep only the latest agent package: old versions are removed from disk and catalogue.
python3 -c 'import json,sys; print(json.dumps([json.load(open(sys.argv[1]))]))' "$temporary/catalog.json" >"$temporary/list.json"
# shellcheck disable=SC2016
compose exec -T web sh -euc '
    cd /var/lib/dlpsimple/releases
    stage=$(mktemp .catalog.XXXXXX)
    trap '\''rm -f -- "$stage"'\'' EXIT
    cat >"$stage"
    mv -T -- "$stage" client-releases.json
    for old in DLPsimple-Setup-v*-win-x64.exe DLPsimple-Setup-win-x64.exe DLPsimple-Agent-v*-win-x64.msi DLPsimple-Agent-win-x64.msi DLPsimple-InstallerTool-v*-win-x64.exe DLPsimple-InstallerTool-win-x64.exe; do
        [ -e "$old" ] || continue
        if [ "$old" = "$1" ] || [ "$old" = "$2" ] || [ "$old" = "$3" ]; then continue; fi
        rm -f -- "$old"
    done
' sh "$published" "$(if (( has_msi )); then printf '%s' "$published_msi"; fi)" "$(if (( has_tool )); then printf '%s' "$published_tool"; fi)" <"$temporary/list.json"
printf 'Установщик проверен и добавлен в панель: %s' "$published"
if (( has_msi )); then printf ' и %s' "$published_msi"; fi
if (( has_tool )); then printf ', %s' "$published_tool"; fi
printf '\n'
