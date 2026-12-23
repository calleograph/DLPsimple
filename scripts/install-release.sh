#!/usr/bin/env bash
set -euo pipefail
umask 077

fail() {
    printf '%s\n' "$*" >&2
    exit 1
}

if [[ ${1:-} == --help ]]; then
    cat <<'HELP'
Использование:
  install-release.sh vX.Y.Z --verify-key ПУБЛИЧНЫЙ_PEM [--install-dir DIR]
    [--assets-dir DIR] [--stage-only] [--bundle-only] [--no-maintenance] -- ПАРАМЕТРЫ_INSTALL.SH

Каталог комплектов по умолчанию /opt/dlpsimple. --assets-dir использует
локальные файлы релиза и уже загруженные образы PostgreSQL и Caddy.
--stage-only сохраняет комплект и выводит проверенный идентификатор образа.
--bundle-only (вместе с --stage-only или отдельно) сохраняет только проверенные
скрипты и метаданные комплекта без скачивания server-image.tar.gz; образ не меняется.
При первой установке от root в стандартные каталоги помощник обслуживания
сервера включается автоматически через systemd. --no-maintenance пропускает этот шаг.
HELP
    exit 0
fi

tag=${1:-}
[[ "$tag" =~ ^v[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9}$ ]] || fail "Укажите тег релиза в формате vX.Y.Z."
shift
version=${tag#v}
verify_key=''
assets_dir=''
install_dir=/opt/dlpsimple
stage_only=false
bundle_only=false
maintenance=true
while (( $# )); do
    case "$1" in
        --verify-key|--install-dir|--assets-dir)
            (( $# >= 2 )) || fail "Укажите значение параметра $1."
            case "$1" in
                --verify-key) verify_key=$2 ;;
                --install-dir) install_dir=$2 ;;
                --assets-dir) assets_dir=$2 ;;
            esac
            shift 2 ;;
        --stage-only) stage_only=true; shift ;;
        --bundle-only) bundle_only=true; stage_only=true; shift ;;
        --no-maintenance) maintenance=false; shift ;;
        --) shift; break ;;
        *) fail "Неизвестный параметр: $1. Параметры install.sh передавайте после --." ;;
    esac
done
[[ -f "$verify_key" && -r "$verify_key" ]] || fail "Укажите доверенный публичный PEM-ключ через --verify-key."
if "$stage_only" && (( $# )); then
    fail "В режиме --stage-only параметры install.sh не используются."
fi
if [[ -n "$assets_dir" ]]; then
    [[ -d "$assets_dir" ]] || fail "Каталог файлов релиза недоступен."
fi
for required in docker curl openssl python3 sha256sum tar flock; do
    command -v "$required" >/dev/null || fail "Установите $required."
done
platform=$(docker info --format '{{.OSType}}/{{.Architecture}}')
[[ "$platform" == linux/x86_64 || "$platform" == linux/amd64 ]] ||
    fail "Серверный образ релиза собран для Linux AMD64."
docker compose version >/dev/null

mkdir -p -- "$install_dir"
install_dir=$(realpath -e -- "$install_dir")
[[ -O "$install_dir" && $(stat -c '%a' -- "$install_dir") == 700 ]] ||
    fail "Каталог комплектов должен принадлежать текущему пользователю и иметь права 0700."
free_kib=$(df -Pk -- "$install_dir" | awk 'END { print $4 }')
[[ "$free_kib" =~ ^[0-9]+$ ]] || fail "Не удалось проверить свободное место для комплекта."
prune_stale_bundles() {
    local keep=${DLP_KEEP_RELEASE_BUNDLES:-2}
    [[ "$keep" =~ ^[0-9]+$ ]] && (( keep >= 1 )) || keep=2
    mapfile -t stale_bundles < <(
        find "$install_dir" -mindepth 1 -maxdepth 1 -type d -name 'v*' -printf '%T@ %p\n' |
            sort -rn | tail -n +$((keep + 1)) | cut -d' ' -f2-
    )
    local helper_exec=''
    if [[ $EUID == 0 ]] && command -v systemctl >/dev/null 2>&1; then
        helper_exec=$(systemctl show dlpsimple-maintenance.service -p ExecStart --value 2>/dev/null || true)
    fi
    for stale in "${stale_bundles[@]}"; do
        [[ "$stale" == "$install_dir/$tag" ]] && continue
        [[ -n "$helper_exec" && "$helper_exec" == *"$stale/scripts/operations.sh"* ]] && continue
        case "$stale" in
            "$install_dir"/v*) rm -rf -- "$stale" ;;
        esac
    done
}
if [[ -n "${DLP_MIN_RELEASE_FREE_MIB:-}" ]]; then
    [[ "$DLP_MIN_RELEASE_FREE_MIB" =~ ^[0-9]+$ ]] || fail "Некорректный порог DLP_MIN_RELEASE_FREE_MIB."
    auto_free_kib=$(( DLP_MIN_RELEASE_FREE_MIB * 1024 ))
else
    auto_free_kib=3145728
fi
if (( free_kib < auto_free_kib )); then
    prune_stale_bundles
    free_kib=$(df -Pk -- "$install_dir" | awk 'END { print $4 }')
    [[ "$free_kib" =~ ^[0-9]+$ ]] || fail "Не удалось проверить свободное место для комплекта."
fi
min_free_kib=1048576
"$bundle_only" && min_free_kib=262144
(( free_kib >= min_free_kib )) || fail "Недостаточно свободного места на разделе каталога комплектов."
exec 8>"$install_dir/.install.lock"
flock -n 8 || fail "В этот каталог уже устанавливается релиз."
stage=$(mktemp -d -- "$install_dir/.download.XXXXXX")
trap 'rm -rf -- "$stage"' EXIT

# Use one snapshot for both signature checks and subsequent server updates.
openssl pkey -pubin -in "$verify_key" -pubout -out "$stage/release.pem"
verify_key="$stage/release.pem"

get_asset() {
    local name=$1 maximum=$2
    if [[ -n "$assets_dir" ]]; then
        [[ -f "$assets_dir/$name" ]] || fail "Файл релиза отсутствует: $name"
        (( $(stat -Lc '%s' -- "$assets_dir/$name") <= maximum )) || fail "Файл релиза слишком велик: $name"
        cp --reflink=auto -- "$assets_dir/$name" "$stage/$name"
    else
        curl --fail --silent --show-error --location --max-redirs 3 \
            --proto '=https' --proto-redir '=https' --max-filesize "$maximum" --max-time 900 \
            --output "$stage/$name" "https://github.com/calleograph/DLPsimple/releases/download/$tag/$name"
        (( $(stat -c '%s' -- "$stage/$name") <= maximum )) || fail "Файл релиза слишком велик: $name"
    fi
}

verify() {
    openssl dgst -sha256 -verify "$verify_key" -signature "$stage/$1.sig" "$stage/$1" >/dev/null ||
        fail "Подпись файла $1 недействительна."
}

get_asset SHA256SUMS 65536
get_asset SHA256SUMS.sig 16384
verify SHA256SUMS

bundle="dlpsimple-server-linux-$tag.tar.gz"
python3 - "$stage/SHA256SUMS" "$bundle" "$bundle_only" >"$stage/expected" <<'PY'
import pathlib
import re
import sys

checksums = {}
for line in pathlib.Path(sys.argv[1]).read_text().splitlines():
    match = re.fullmatch(r"([0-9a-f]{64}) [ *]([a-zA-Z0-9._-]+)", line)
    if not match or match[2] in checksums:
        raise SystemExit("Некорректный файл контрольных сумм релиза.")
    checksums[match[2]] = match[1]
required = [sys.argv[2], "server-release.json", "server-release.json.sig"]
if sys.argv[3] != "true":
    required.append("server-image.tar.gz")
for name in required:
    if name not in checksums:
        raise SystemExit(f"В подписанных контрольных суммах отсутствует файл {name}.")
    print(f"{checksums[name]}  {name}")
PY

get_asset "$bundle" 67108864
if ! "$bundle_only"; then
    get_asset server-image.tar.gz 2147483648
fi
get_asset server-release.json 16384
get_asset server-release.json.sig 16384
(
    cd -- "$stage" || exit
    sha256sum --strict -c expected >&2
)
verify server-release.json
registry_digest=$(python3 - "$stage/server-release.json" "$version" <<'PY'
import json
import re
import sys

with open(sys.argv[1]) as manifest:
    data = json.load(manifest)
if (not isinstance(data, dict) or set(data) != {"version", "image", "schema", "minimumServer"}
        or data["version"] != sys.argv[2] or type(data["schema"]) is not int or data["schema"] < 1
        or not isinstance(data["minimumServer"], str)
        or not re.fullmatch(r"[0-9]{1,9}(\.[0-9]{1,9}){2}", data["minimumServer"])
        or not isinstance(data["image"], str)
        or not re.fullmatch(r"ghcr\.io/calleograph/dlpsimple-server@sha256:[0-9a-f]{64}", data["image"])):
    raise SystemExit("Манифест не соответствует версии или формату Linux-релиза.")
print(data["image"].split("@", 1)[1])
PY
)

image="ghcr.io/calleograph/dlpsimple-server:$version"
archive_ids=''
if ! "$bundle_only"; then
archive_ids=$(python3 - "$stage/server-image.tar.gz" "$image" <<'PY'
import json
import re
import sys
import tarfile

metadata = {}
with tarfile.open(sys.argv[1], "r|gz") as archive:
    for member in archive:
        if member.name not in {"manifest.json", "index.json"}:
            continue
        if not member.isfile() or member.size > 65536 or member.name in metadata:
            raise SystemExit("Некорректные метаданные OCI-архива.")
        metadata[member.name] = json.load(archive.extractfile(member))
manifest = metadata.get("manifest.json")
if not isinstance(manifest, list) or len(manifest) != 1 or manifest[0].get("RepoTags") != [sys.argv[2]]:
    raise SystemExit("OCI-архив содержит неожиданный тег или несколько образов.")
config = re.fullmatch(r"(?:blobs/sha256/)?([0-9a-f]{64})(?:\.json)?", manifest[0].get("Config", ""))
if not config:
    raise SystemExit("OCI-архив не содержит идентификатор конфигурации образа.")
ids = ["sha256:" + config[1]]
if "index.json" in metadata:
    descriptors = metadata["index.json"].get("manifests", [])
    images = [item for item in descriptors if item.get("annotations", {}).get("io.containerd.image.name")]
    if len(images) != 1 or images[0]["annotations"]["io.containerd.image.name"] != sys.argv[2]:
        raise SystemExit("OCI-индекс не соответствует тегу релиза.")
    digest = images[0].get("digest", "")
    if not re.fullmatch(r"sha256:[0-9a-f]{64}", digest):
        raise SystemExit("Некорректный digest OCI-образа.")
    for item in descriptors:
        if item is not images[0] and item.get("annotations", {}).get("io.containerd.manifest.subject") != digest:
            raise SystemExit("OCI-индекс содержит отдельный образ.")
    ids.append(digest)
print(" ".join(ids))
PY
)
fi

check_local_image() {
    local metadata id platform
    metadata=$(docker image inspect --format '{{.Id}} {{.Os}}/{{.Architecture}}' "$image") || return
    read -r id platform <<<"$metadata"
    if [[ " $archive_ids $registry_digest " != *" $id "* ]]; then
        metadata=$(docker image inspect --platform linux/amd64 --format '{{.Id}} {{.Os}}/{{.Architecture}}' "$image") || return
        read -r id platform <<<"$metadata"
    fi
    [[ "$platform" == linux/amd64 && "$id" =~ ^sha256:[0-9a-f]{64}$ &&
        " $archive_ids $registry_digest " == *" $id "* ]] || return 1
    printf '%s\n' "$id"
}

staged_bundle="$stage/bundle"
mkdir -- "$staged_bundle"
(
    umask 022
    tar -xzf "$stage/$bundle" -C "$staged_bundle" --no-same-owner --no-same-permissions
)
[[ -f "$staged_bundle/install.sh" && $(cat "$staged_bundle/VERSION") == "$version" ]] ||
    fail "Установочный архив не содержит комплект версии $version."
mkdir -m 700 -- "$staged_bundle/.release"
cp -- "$stage/"{SHA256SUMS,SHA256SUMS.sig,server-release.json,server-release.json.sig} "$staged_bundle/.release/"
mv -- "$stage/$bundle" "$staged_bundle/.release/"
if ! "$bundle_only"; then
    mv -- "$stage/server-image.tar.gz" "$staged_bundle/.release/"
fi

destination="$install_dir/$tag"
if [[ -e "$destination" || -L "$destination" ]]; then
    [[ -d "$destination" && ! -L "$destination" ]] ||
        fail "Каталог $destination недоступен."
    diff -qr -x .release -- "$staged_bundle" "$destination" >/dev/null ||
        fail "В каталоге $destination уже находится другой комплект."
    mkdir -p -- "$destination/.release"
    for meta in "$staged_bundle/.release"/*; do
        target_meta="$destination/.release/$(basename "$meta")"
        if [[ -e "$target_meta" ]]; then
            cmp -s -- "$(realpath "$meta")" "$target_meta" ||
                fail "Метаданные комплекта в $destination расходятся с подписанным архивом."
        else
            cp -- "$(realpath "$meta")" "$target_meta"
        fi
    done
fi

if [[ ! -e "$destination" ]]; then
    mv -T --no-clobber -- "$staged_bundle" "$destination"
    [[ ! -e "$staged_bundle" ]] || fail "Каталог $destination уже создан другим процессом."
fi

if "$bundle_only"; then
    printf 'Проверенные скрипты Linux-релиза сохранены (без образа): %s\n' "$destination" >&2
    printf '%s\n' "$registry_digest"
    exit 0
fi

for prerequisite in postgres:17 caddy:2-alpine; do
    if ! docker image inspect "$prerequisite" >/dev/null 2>&1; then
        [[ -z "$assets_dir" ]] || fail "Перед установкой из локальных файлов загрузите образ $prerequisite."
        docker pull "$prerequisite" >&2
    fi
done
if docker image inspect "$image" >/dev/null 2>&1; then
    check_local_image >/dev/null || fail "Тег $image уже занят другим образом."
else
    docker image load --input "$destination/.release/server-image.tar.gz" >&2
fi
verified_image=$(check_local_image) ||
    fail "Загруженный образ не соответствует подписанному комплекту."

printf 'Проверенный комплект Linux-релиза сохранён: %s\n' "$destination" >&2
if "$stage_only"; then
    printf '%s\n' "$verified_image"
else
    state=/var/lib/dlpsimple
    if [[ $EUID != 0 || "$install_dir" != /opt/dlpsimple || -e "$state" || -L "$state" ||
          ! -f "$destination/scripts/ensure-maintenance.sh" ]]; then
        maintenance=false
    fi
    for arg in "$@"; do
        case "$arg" in --help|--prepare-only) maintenance=false ;; esac
    done
    bash "$destination/install.sh" "$@" --server-image "$verified_image"
    if "$maintenance" && [[ -f "$state/instance.env" ]] &&
        grep -Fxq 'DLP_PROJECT=dlpsimple' "$state/instance.env" &&
        grep -Fxq "DLP_INSTALL_IMAGE=$verified_image" "$state/instance.env"; then
        bash "$destination/scripts/ensure-maintenance.sh" "$verify_key" ||
            fail "Сервер установлен. Не удалось настроить помощник обслуживания. Проверьте сообщения выше."
    fi
fi
