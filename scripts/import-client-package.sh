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
exec 9>"$state/.import-client-package.lock"
flock -w 120 9 || fail "Импорт пакета уже выполняется. Повторите попытку позже."
filename=DLPsimple-Setup-win-x64.exe
msi=DLPsimple-Agent-win-x64.msi
tool=DLPsimple-InstallerTool-win-x64.exe
linux=DLPsimple-Agent-linux-x64.tar.gz
linux_sig=DLPsimple-Agent-linux-x64.tar.gz.sig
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
has_linux=0
if [[ -e "$release/$linux" || -L "$release/$linux" || -e "$release/$linux_sig" || -L "$release/$linux_sig" ]]; then
    [[ -f "$release/$linux" && ! -L "$release/$linux" ]] || fail "В архиве отсутствует обычный файл $linux."
    [[ -f "$release/$linux_sig" && ! -L "$release/$linux_sig" ]] || fail "В архиве отсутствует обычный файл $linux_sig."
    cp -- "$release/$linux" "$temporary/$linux"
    cp -- "$release/$linux_sig" "$temporary/$linux_sig"
    has_linux=1
fi
(
    cd -- "$temporary"
    openssl dgst -sha256 -verify "$verify_key" -signature SHA256SUMS.sig SHA256SUMS >/dev/null
    openssl dgst -sha256 -verify "$verify_key" -signature server-release.json.sig server-release.json >/dev/null
    if (( has_linux )); then
        openssl dgst -sha256 -verify "$verify_key" -signature "$linux_sig" "$linux" >/dev/null
    fi
)
checks=( "$filename" server-release.json server-release.json.sig )
if (( has_msi )); then checks+=( "$msi" ); fi
if (( has_tool )); then checks+=( "$tool" ); fi
if (( has_linux )); then checks+=( "$linux" ); fi
for item in "${checks[@]}"; do
    expected=$(awk -v name="$item" 'NF==2 && $2==name { print $1 }' "$temporary/SHA256SUMS")
    actual=$(sha256sum -- "$temporary/$item")
    [[ "$expected" =~ ^[0-9a-f]{64}$ && "$expected" == "${actual%% *}" ]] ||
        fail "Контрольная сумма $item не соответствует подписанному комплекту."
    if [[ "$item" == "$filename" ]]; then installer_sha256=$expected; fi
    if [[ "$item" == "$msi" ]]; then msi_sha256=$expected; fi
    if [[ "$item" == "$tool" ]]; then tool_sha256=$expected; fi
    if [[ "$item" == "$linux" ]]; then linux_sha256=$expected; fi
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
linux_name=''
if (( has_linux )); then
    linux_name=$linux
    printf '%s\n' "$linux_sha256" >"$temporary/linux.sha256"
    base64 -w0 -- "$temporary/$linux_sig" >"$temporary/linux.sig.b64"
fi

python3 - "$temporary" "$filename" "$installer_sha256" "$msi_name" "$temporary/msi.sha256" "$tool_name" "$temporary/tool.sha256" "$linux_name" "$temporary/linux.sha256" "$temporary/linux.sig.b64" >"$temporary/catalog.json" <<'PY'
import datetime
import json
import pathlib
import re
import sys

root, filename, checksum, msi_name, _, tool_name, _, linux_name, _, _ = sys.argv[1:]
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
if linux_name:
    linux_checksum = (directory / "linux.sha256").read_text().strip()
    linux_signature = (directory / "linux.sig.b64").read_text().strip()
    entry.update({
        "linuxName": f"DLPsimple-Agent-v{version}-linux-x64.tar.gz",
        "linuxSha256": linux_checksum,
        "linuxSize": (directory / linux_name).stat().st_size,
        "linuxSignature": linux_signature,
    })
print(json.dumps(entry))
PY

version=$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["version"])' "$temporary/catalog.json")
published="DLPsimple-Setup-v$version-win-x64.exe"
published_msi="DLPsimple-Agent-v$version-win-x64.msi"
published_tool="DLPsimple-InstallerTool-v$version-win-x64.exe"
published_linux="DLPsimple-Agent-v$version-linux-x64.tar.gz"

current_catalog="$temporary/current-client-releases.json"
if compose exec -T web sh -euc '
    if [ -f /var/lib/dlpsimple/releases/client-releases.json ]; then
        cat /var/lib/dlpsimple/releases/client-releases.json
    else
        exit 3
    fi
' >"$current_catalog" 2>/dev/null; then
    python3 - "$current_catalog" "$temporary/catalog.json" <<'PY'
import json
import re
import sys

def load(path):
    data = json.loads(open(path, encoding="utf-8").read() or "[]")
    return data if isinstance(data, list) else [data]

current = [item for item in load(sys.argv[1]) if isinstance(item, dict) and
           re.fullmatch(r"[0-9]{1,6}(\.[0-9]{1,6}){2}", str(item.get("version", "")))]
new = json.loads(open(sys.argv[2], encoding="utf-8").read())
if not current:
    raise SystemExit(0)

def key(item):
    return tuple(int(part) for part in item["version"].split("."))

latest = max(current, key=key)
if key(new) < key(latest):
    raise SystemExit(f"В каталоге уже установлена версия {latest['version']}; понижение до {new['version']} запрещено.")
if key(new) == key(latest):
    if str(new.get("sha256", "")).lower() != str(latest.get("sha256", "")).lower():
        raise SystemExit(f"Версия {new['version']} уже установлена с другой сборкой: SHA-256 не совпадает.")
    if latest.get("linuxSha256") and new.get("linuxSha256") and \
            str(new["linuxSha256"]).lower() != str(latest["linuxSha256"]).lower():
        raise SystemExit(f"Версия {new['version']} уже установлена с другой Linux-сборкой: SHA-256 не совпадает.")
PY
fi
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

if (( has_linux )); then
    # shellcheck disable=SC2016
    compose exec -T web sh -euc '
        cd /var/lib/dlpsimple/releases
        stage=$(mktemp .client-linux.XXXXXX)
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
    ' sh "$published_linux" "$linux_sha256" <"$temporary/$linux"
fi

# Keep only the latest agent package: old versions are removed from disk and catalogue.
python3 -c 'import json,sys; print(json.dumps([json.load(open(sys.argv[1]))]))' "$temporary/catalog.json" >"$temporary/list.json"
# shellcheck disable=SC2016
compose exec -T web sh -euc '
    cd /var/lib/dlpsimple/releases
    exec 8>.catalog.lock
    flock 8
    stage=$(mktemp .catalog.XXXXXX)
    trap '\''rm -f -- "$stage"'\'' EXIT
    cat >"$stage"
    mv -T -- "$stage" client-releases.json
    for old in DLPsimple-Setup-v*-win-x64.exe DLPsimple-Setup-win-x64.exe DLPsimple-Agent-v*-win-x64.msi DLPsimple-Agent-win-x64.msi DLPsimple-InstallerTool-v*-win-x64.exe DLPsimple-InstallerTool-win-x64.exe DLPsimple-Agent-v*-linux-x64.tar.gz DLPsimple-Agent-linux-x64.tar.gz; do
        [ -e "$old" ] || continue
        if [ "$old" = "$1" ] || [ "$old" = "$2" ] || [ "$old" = "$3" ] || [ "$old" = "$4" ]; then continue; fi
        rm -f -- "$old"
    done
' sh "$published" "$(if (( has_msi )); then printf '%s' "$published_msi"; fi)" "$(if (( has_tool )); then printf '%s' "$published_tool"; fi)" "$(if (( has_linux )); then printf '%s' "$published_linux"; fi)" <"$temporary/list.json"
printf 'Установщик проверен и добавлен в панель: %s' "$published"
if (( has_msi )); then printf ' и %s' "$published_msi"; fi
if (( has_tool )); then printf ', %s' "$published_tool"; fi
if (( has_linux )); then printf ', %s' "$published_linux"; fi
printf '\n'
