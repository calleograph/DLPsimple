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
temporary=$(mktemp -d)
trap 'rm -rf -- "$temporary"' EXIT
[[ -f "$verify_key" ]] || fail "Укажите проверенный публичный ключ выпуска."
for item in "$filename" SHA256SUMS SHA256SUMS.sig server-release.json server-release.json.sig; do
    [[ -f "$release/$item" && ! -L "$release/$item" ]] || fail "В архиве отсутствует обычный файл $item."
    cp -- "$release/$item" "$temporary/$item"
done
(
    cd -- "$temporary"
    openssl dgst -sha256 -verify "$verify_key" -signature SHA256SUMS.sig SHA256SUMS >/dev/null
    openssl dgst -sha256 -verify "$verify_key" -signature server-release.json.sig server-release.json >/dev/null
)
for item in "$filename" server-release.json server-release.json.sig; do
    expected=$(awk -v name="$item" 'NF==2 && $2==name { print $1 }' "$temporary/SHA256SUMS")
    actual=$(sha256sum -- "$temporary/$item")
    [[ "$expected" =~ ^[0-9a-f]{64}$ && "$expected" == "${actual%% *}" ]] ||
        fail "Контрольная сумма $item не соответствует подписанному комплекту."
    if [[ "$item" == "$filename" ]]; then installer_sha256=$expected; fi
done

python3 - "$temporary" "$filename" "$installer_sha256" >"$temporary/catalog.json" <<'PY'
import datetime
import json
import pathlib
import re
import sys

root, filename, checksum = sys.argv[1:]
directory = pathlib.Path(root)
release = json.loads((directory / "server-release.json").read_text())
version = release["version"]
if not re.fullmatch(r"[0-9]{1,6}(\.[0-9]{1,6}){2}", version):
    raise SystemExit("Некорректная версия релиза.")
print(json.dumps({
    "version": version,
    "name": f"DLPsimple-Setup-v{version}-win-x64.exe",
    "sha256": checksum,
    "releasedAt": datetime.datetime.now(datetime.timezone.utc).isoformat(),
    "size": (directory / filename).stat().st_size,
    "notes": f"https://github.com/calleograph/DLPsimple/releases/tag/v{version}",
    "compatibleServer": release["minimumServer"],
}))
PY

version=$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["version"])' "$temporary/catalog.json")
published="DLPsimple-Setup-v$version-win-x64.exe"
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

# Publish the catalogue atomically after the immutable package is in place.
current="$temporary/current.json"
# shellcheck disable=SC2016
compose exec -T web sh -euc '
    cd /var/lib/dlpsimple/releases
    if [ -f client-releases.json ]; then cat client-releases.json; else printf "[]"; fi
' >"$current"
python3 - "$current" "$temporary/catalog.json" <<'PY' >"$temporary/list.json"
import json
import pathlib
import sys

items = json.loads(pathlib.Path(sys.argv[1]).read_text())
entry = json.loads(pathlib.Path(sys.argv[2]).read_text())
print(json.dumps([entry] + [item for item in items if item["name"] != entry["name"]][:49]))
PY
# shellcheck disable=SC2016
compose exec -T web sh -euc '
    cd /var/lib/dlpsimple/releases
    stage=$(mktemp .catalog.XXXXXX)
    trap '\''rm -f -- "$stage"'\'' EXIT
    cat >"$stage"
    mv -T -- "$stage" client-releases.json
' <"$temporary/list.json"
printf 'Установщик проверен и добавлен в панель: %s\n' "$published"
