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
            # After run_apply_release pre-stages scripts via --bundle-only, .release has no server-image.tar.gz:
            # use --assets-dir only for a complete --stage-only set so full staging merges the image archive.
            local_assets_complete=true
            for rel_file in SHA256SUMS SHA256SUMS.sig server-release.json server-release.json.sig \
                "dlpsimple-server-linux-v$requested_version.tar.gz" server-image.tar.gz; do
                if [[ ! -f "$local_bundle/.release/$rel_file" || -L "$local_bundle/.release/$rel_file" ]]; then
                    local_assets_complete=false
                    break
                fi
            done
            if "$local_assets_complete"; then
                asset_args=(--assets-dir "$local_bundle/.release")
            fi
        fi
        if (( ! ${#asset_args[@]} )) && [[ "${8:-}" == --staged-only ]]; then
            fail "Для обновления по расписанию подготовьте утверждённый подписанный комплект $local_bundle (с server-image.tar.gz в .release)."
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
        if (( ${#asset_args[@]} )); then
            target_image=$("$repo_root/scripts/install-release.sh" "v$target_version" \
                --verify-key "$verification_key" --install-dir "$bundle_dir" --stage-only "${asset_args[@]}")
            [[ "$target_image" =~ ^sha256:[0-9a-f]{64}$ ]] ||
                fail "Проверка комплекта не вернула неизменяемый идентификатор образа."
        elif ! docker pull "$target_image"; then
            target_image=$("$repo_root/scripts/install-release.sh" "v$target_version" \
                --verify-key "$verification_key" --install-dir "$bundle_dir" --stage-only)
            [[ "$target_image" =~ ^sha256:[0-9a-f]{64}$ ]] ||
                fail "Проверка комплекта не вернула неизменяемый идентификатор образа."
        else
            # Registry pull by digest succeeded: still stage verified host scripts (without server-image.tar.gz).
            "$repo_root/scripts/install-release.sh" "v$target_version" \
                --verify-key "$verification_key" --install-dir "$bundle_dir" --bundle-only >&2 ||
                fail "Не удалось подготовить проверенные скрипты хоста версии $target_version."
        fi
        cmp -- "$stage/server-release.json" "$bundle_dir/v$target_version/.release/server-release.json" ;;
    rollback)
        [[ -n "${DLP_PREVIOUS_IMAGE:-}" && "$original_schema" == "${DLP_PREVIOUS_SCHEMA:-}" ]] ||
            fail "Откат без потери новых событий недоступен. Используйте архив до обновления в отдельном экземпляре."
        target_image=$DLP_PREVIOUS_IMAGE
        target_version=$DLP_PREVIOUS_VERSION
        target_schema=$DLP_PREVIOUS_SCHEMA
        [[ "$target_version" =~ ^[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9}$ && "$target_schema" =~ ^[0-9]+$ ]] ||
            fail "Некорректные параметры предыдущей версии для отката."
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
operation_stage publishing
compose up --pull never --no-build -d proxy
wait_https || fail "Новая версия готова, но проверка опубликованного HTTPS не прошла. Проверьте прокси."
mv -f -- "$stage/new-release.env" "$DLP_STATE_DIR/release.env"
committed=true

# Point host maintenance worker to the target release's scripts for the next timer tick, preserving
# operator arguments, paths to keys/archives and environment. Never restart a running oneshot worker.
sync_maintenance_script() {
    [[ ( "$operation" == "update" || "$operation" == "rollback" ) && $EUID == 0 ]] || return 0
    [[ -d /run/systemd/system ]] || return 0
    command -v systemctl >/dev/null && command -v python3 >/dev/null || return 0
    local script_src=''
    for candidate in "$DLP_STATE_DIR/release-bundles/v$target_version/scripts/operations.sh" \
                     "/opt/dlpsimple/v$target_version/scripts/operations.sh"; do
        if [[ -f "$candidate" && -x "$candidate" && -O "$candidate" && ! -L "$candidate" ]]; then
            script_src=$candidate
            break
        fi
    done
    [[ -n "$script_src" ]] || {
        printf 'Внимание: комплект скриптов версии %s для помощника не найден — путь помощника не менялся.\n' "$target_version" >&2
        return 0
    }
    script_src=$(realpath -e -- "$script_src") || return 0
    [[ "$script_src" == */scripts/operations.sh ]] || return 0
    local frag dropins unit_files expected_state
    frag=$(systemctl show dlpsimple-maintenance.service -p FragmentPath --value 2>/dev/null) || return 0
    dropins=$(systemctl show dlpsimple-maintenance.service -p DropInPaths --value 2>/dev/null || true)
    [[ "$frag" == /* && -f "$frag" ]] || return 0
    unit_files="$frag $dropins"
    expected_state=$(realpath -e -- "$DLP_STATE_DIR") || return 0
    if ! DLP_UNIT_FILES="$unit_files" DLP_TARGET_SCRIPT="$script_src" DLP_EXPECTED_STATE="$expected_state" \
        python3 - <<'PY'
import os
import re
import shlex
import subprocess
import sys
import tempfile

MARKER = '# Managed by DLPsimple apply-release.sh'
target_script = os.environ['DLP_TARGET_SCRIPT']
expected_state = os.environ['DLP_EXPECTED_STATE']
paths = [p for p in os.environ.get('DLP_UNIT_FILES', '').split() if p.startswith('/')]
dropin_dir = os.environ.get('DLP_DROPIN_DIR', '/etc/systemd/system/dlpsimple-maintenance.service.d')
target_dropin = os.path.join(dropin_dir, '30-dlp-release-script.conf')


def note(msg):
    print(msg, file=sys.stderr)


def write_file(path, content):
    fd, tmp = tempfile.mkstemp(prefix='.dlp-script-', dir=os.path.dirname(path))
    try:
        with os.fdopen(fd, 'w', encoding='utf-8') as out:
            out.write(content)
        os.chmod(tmp, 0o644)
        os.replace(tmp, path)
    except BaseException:
        try:
            os.unlink(tmp)
        except OSError:
            pass
        raise


def systemctl(*args):
    return subprocess.run(['systemctl', *args], capture_output=True, text=True, timeout=30, check=True).stdout


had_previous = os.path.isfile(target_dropin) and not os.path.islink(target_dropin)
previous_content = None

try:
    if os.path.islink(target_dropin) or (os.path.exists(target_dropin) and not had_previous):
        note('Файл 30-dlp-release-script.conf является symlink или необычным файлом — оставлен оператору.')
        sys.exit(0)
    if had_previous:
        with open(target_dropin, encoding='utf-8') as fh:
            previous_content = fh.read()
        if MARKER not in previous_content:
            note('Файл 30-dlp-release-script.conf создан оператором без служебного маркера — не перезаписывается.')
            sys.exit(0)

    exec_values = []
    for path in paths:
        if not os.path.isfile(path):
            continue
        with open(path, encoding='utf-8', errors='replace') as fh:
            for raw in fh:
                raw = raw.strip()
                if raw.startswith('ExecStart='):
                    value = raw[len('ExecStart='):].strip()
                    if value == '':
                        exec_values = []
                    else:
                        exec_values.append(value)
    if len(exec_values) != 1:
        note('ExecStart пуст или задан несколькими строками — настройка помощника оставлена оператору.')
        sys.exit(0)

    raw_exec = exec_values[0]
    if raw_exec[0] in '@-+!:' or '\\' in raw_exec or '\n' in raw_exec:
        note('ExecStart использует специальные префиксы systemd — изменение оставлено оператору.')
        sys.exit(0)
    argv = shlex.split(raw_exec, posix=True)
    if not argv or os.path.basename(argv[0]) != 'operations.sh':
        note('ExecStart не вызывает operations.sh напрямую — изменение оставлено оператору.')
        sys.exit(0)
    if len(argv) < 2 or os.path.realpath(argv[1]) != expected_state:
        note('Аргумент каталога состояния помощника не совпадает с текущим экземпляром — помощник не меняется.')
        sys.exit(0)

    known = re.fullmatch(r'/opt/dlpsimple/v[0-9]+\.[0-9]+\.[0-9]+/scripts/operations\.sh', argv[0]) or \
        re.fullmatch(r'/[A-Za-z0-9._/-]+/release-bundles/v[0-9]+\.[0-9]+\.[0-9]+/scripts/operations\.sh', argv[0])
    if not known and argv[0] != target_script:
        note(f'Нестандартный путь скрипта ({argv[0]}) — изменение оставлено оператору.')
        sys.exit(0)
    if argv[0] == target_script and not had_previous:
        sys.exit(0)

    # Preserve the exact original argument tail verbatim so quoting by the operator is never altered.
    # Rebuild argv[1:] via shlex.quote so spaces/quotes survive systemd tokenization.
    new_tail = ' '.join(shlex.quote(part) for part in argv[1:])
    content = f'{MARKER}\n[Service]\nExecStart=\nExecStart={shlex.quote(target_script)} {new_tail}\n'

    created_dir = not os.path.isdir(dropin_dir)
    os.makedirs(dropin_dir, mode=0o755, exist_ok=True)
    if created_dir:
        os.chmod(dropin_dir, 0o755)
    write_file(target_dropin, content)
    try:
        systemctl('daemon-reload')
        effective = systemctl('show', 'dlpsimple-maintenance.service', '-p', 'ExecStart', '--value')
        if f'path={target_script} ;' not in effective:
            raise RuntimeError('effective ExecStart points elsewhere (e.g. a later operator drop-in)')
    except Exception as verify_exc:
        if had_previous and previous_content is not None:
            write_file(target_dropin, previous_content)
        else:
            try:
                os.unlink(target_dropin)
            except OSError:
                pass
        try:
            systemctl('daemon-reload')
        except Exception:
            pass
        note(f'Путь скрипта помощника не переключён ({verify_exc}); прежняя конфигурация восстановлена.')
        sys.exit(0)

    note(f'Путь скрипта помощника синхронизирован: {argv[0]} -> {target_script} (аргументов: {len(argv) - 1})')
except SystemExit:
    raise
except Exception as exc:
    try:
        if had_previous and previous_content is not None:
            write_file(target_dropin, previous_content)
        elif os.path.isfile(target_dropin):
            os.unlink(target_dropin)
        systemctl('daemon-reload')
    except Exception:
        pass
    note(f'Ошибка синхронизации пути скрипта помощника ({exc}); обновление сервера не отменяется.')
PY
    then
        printf 'Внимание: не удалось синхронизировать путь скрипта помощника — проверьте dlpsimple-maintenance.service.\n' >&2
    fi
}

sync_maintenance_script
printf 'Активная версия: %s\n' "$target_version"
