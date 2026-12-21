#!/usr/bin/env bash
set -euo pipefail
umask 077

# shellcheck source=scripts/deployment-common.sh
source "$(dirname -- "${BASH_SOURCE[0]}")/deployment-common.sh"

CONTAINER_SHARES_DIR=/var/lib/dlpsimple/shares
SHARES_DIR=''
META_DIR=''
TSV=''
JSON_PATH=''
CREDS_DIR=''
ERRORS_DIR=''
ATTEMPTS_DIR=''
APP_UID=''
APP_GID=''
VALIDATION_ERROR=''
ATTEMPT_ID=''
ATTEMPT_KIND=''
ATTEMPT_ADDRESS=''
ATTEMPT_OPTIONS=''
ATTEMPT_TARGET=''
ATTEMPT_PREEXISTING=0
ATTEMPT_DID_MOUNT=0
CRED_CREATED=0
QUIET=0
PARSE_TMP=''

init_paths() {
    SHARES_DIR="$DLP_STATE_DIR/shares"
    META_DIR="$DLP_STATE_DIR/shares-meta"
    TSV="$META_DIR/state.tsv"
    JSON_PATH="$SHARES_DIR/state.json"
    CREDS_DIR="$META_DIR/credentials"
    ERRORS_DIR="$META_DIR/errors"
    ATTEMPTS_DIR="$META_DIR/attempts"
}

init_dirs() {
    init_paths
    mkdir -p -- "$SHARES_DIR" "$META_DIR" "$CREDS_DIR" "$ERRORS_DIR" "$ATTEMPTS_DIR" ||
        fail "Не удалось создать каталоги общих ресурсов."
    chown root:root -- "$SHARES_DIR" "$META_DIR" "$CREDS_DIR" "$ERRORS_DIR" "$ATTEMPTS_DIR" ||
        fail "Для управления общими каталогами требуются права root."
    chmod 0755 -- "$SHARES_DIR"
    chmod 0700 -- "$META_DIR" "$CREDS_DIR" "$ERRORS_DIR" "$ATTEMPTS_DIR"
}

sanitize_text() {
    local text=$1
    text=$(printf '%s' "$text" | tr '\r\n\t' '   ' | tr -d '\000-\010\013\014\016-\037\177') || text=''
    printf '%s' "${text:0:400}"
}

valid_uuid() {
    [[ "$1" =~ ^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$ ]]
}

valid_server() {
    local host=$1 octet
    local -a octets
    [[ "$host" =~ ^[A-Za-z0-9]([A-Za-z0-9.-]{0,251}[A-Za-z0-9])?$ ]] || return 1
    if [[ "$host" =~ ^[0-9]+(\.[0-9]+){3}$ ]]; then
        IFS='.' read -r -a octets <<<"$host"
        for octet in "${octets[@]}"; do
            if [[ ! "$octet" =~ ^[0-9]{1,3}$ ]] || (( 10#$octet > 255 )); then
                return 1
            fi
        done
    fi
    return 0
}

valid_segments() {
    local value=$1 segment
    local -a segments
    IFS='/' read -r -a segments <<<"$value"
    [[ ${#segments[@]} -ge 1 ]] || return 1
    for segment in "${segments[@]}"; do
        if [[ -z "$segment" || "$segment" == . || "$segment" == .. ]]; then
            return 1
        fi
    done
    return 0
}

overlaps() {
    local path=$1 protected=$2
    [[ "$path" == "$protected" || "$path" == "$protected"/* || "$protected" == "$path"/* ]]
}

is_allowed_root() {
    local path=$1 raw root resolved
    local -a roots
    raw=${DLP_SHARE_ALLOWED_ROOTS-/mnt:/media:/srv}
    IFS=: read -r -a roots <<<"$raw"
    for root in "${roots[@]}"; do
        [[ -n "$root" && "$root" == /* ]] || continue
        resolved=$(realpath -m -- "$root" 2>/dev/null) || continue
        if [[ "$resolved" == / ]]; then
            [[ "$path" != / ]] && return 0
            continue
        fi
        resolved=${resolved%/}
        if [[ "$path" != "$resolved" && "$path" == "$resolved"/* ]]; then
            return 0
        fi
    done
    return 1
}

validate_host() {
    local path=$1 resolved state_real repo_real info mount_target mount_fstype
    if [[ ! "$path" =~ ^/[A-Za-z0-9._/-]{1,300}$ ]]; then
        VALIDATION_ERROR='Недопустимый путь к общему каталогу.'
        return 1
    fi
    if [[ "$path" == *//* || "$path" == *"/./"* || "$path" == */ || "$path" == *"/." || "$path" == *"/.." ]] ||
        ! valid_segments "${path#/}"; then
        VALIDATION_ERROR='Путь к общему каталогу должен быть нормализованным.'
        return 1
    fi
    resolved=$(realpath -e -- "$path" 2>/dev/null) || {
        VALIDATION_ERROR='Каталог общего ресурса не существует.'
        return 1
    }
    if [[ "$resolved" != "$path" || ! -d "$resolved" ]]; then
        VALIDATION_ERROR='Каталог общего ресурса не должен содержать символических ссылок.'
        return 1
    fi
    state_real=$(realpath -e -- "$DLP_STATE_DIR" 2>/dev/null) || state_real=$DLP_STATE_DIR
    repo_real=$(realpath -e -- "$repo_root" 2>/dev/null) || repo_real=$repo_root
    if overlaps "$path" "$state_real" || overlaps "$path" "$repo_real"; then
        VALIDATION_ERROR='Каталог не должен совпадать с каталогом экземпляра или проекта и входить в них.'
        return 1
    fi
    if ! is_allowed_root "$path"; then
        VALIDATION_ERROR='Каталог вне разрешённых корневых каталогов DLP_SHARE_ALLOWED_ROOTS.'
        return 1
    fi
    info=$(findmnt -nrUo TARGET,FSTYPE,SOURCE -T "$path" 2>/dev/null) || {
        VALIDATION_ERROR='Не удалось определить файловую систему каталога.'
        return 1
    }
    read -r mount_target mount_fstype _ <<<"$info"
    if [[ -z "$mount_target" || "$mount_target" == / || -z "$mount_fstype" ]]; then
        VALIDATION_ERROR='Системный диск или корень нельзя подключить как общий каталог.'
        return 1
    fi
    return 0
}

validate_smb_address() {
    local address=$1 rest server path
    if [[ "$address" != //* ]]; then
        VALIDATION_ERROR='Адрес SMB должен начинаться с //.'
        return 1
    fi
    rest=${address#//}
    if [[ "$rest" != */* ]]; then
        VALIDATION_ERROR='Укажите SMB-ресурс в формате //сервер/ресурс.'
        return 1
    fi
    server=${rest%%/*}
    path=${rest#*/}
    if ! valid_server "$server"; then
        VALIDATION_ERROR='Недопустимое имя или адрес SMB-сервера.'
        return 1
    fi
    if [[ ! "$path" =~ ^[A-Za-z0-9._-]{1,100}(/[A-Za-z0-9._-]{1,100}){0,7}$ ]] ||
        ! valid_segments "$path"; then
        VALIDATION_ERROR='Недопустимый путь SMB-ресурса.'
        return 1
    fi
    return 0
}

validate_nfs_address() {
    local address=$1 server path
    if [[ "$address" != *:* ]]; then
        VALIDATION_ERROR='Укажите NFS-ресурс в формате сервер:/экспорт.'
        return 1
    fi
    server=${address%%:*}
    path=${address#*:}
    if ! valid_server "$server"; then
        VALIDATION_ERROR='Недопустимое имя или адрес NFS-сервера.'
        return 1
    fi
    if [[ ! "$path" =~ ^(/[A-Za-z0-9._-]{1,100})+$ ]] || ! valid_segments "${path#/}"; then
        VALIDATION_ERROR='Недопустимый путь NFS-ресурса.'
        return 1
    fi
    return 0
}

validate_smb_auth() {
    local user=$1 pass=$2 dom=$3
    if [[ -z "$user" || -z "$pass" ]]; then
        VALIDATION_ERROR='Для SMB укажите имя пользователя и пароль.'
        return 1
    fi
    if [[ "$user" =~ [[:cntrl:]] || "$pass" =~ [[:cntrl:]] ]]; then
        VALIDATION_ERROR='Имя пользователя и пароль SMB не должны содержать управляющих символов.'
        return 1
    fi
    if [[ "$user" == [[:space:]]* || "$user" == *[[:space:]] ||
        "$pass" == [[:space:]]* || "$pass" == *[[:space:]] ]]; then
        VALIDATION_ERROR='Имя пользователя и пароль SMB не должны начинаться или заканчиваться пробелом.'
        return 1
    fi
    if [[ -n "$dom" ]]; then
        if [[ "$dom" =~ [[:cntrl:]] || "$dom" == [[:space:]]* || "$dom" == *[[:space:]] ]]; then
            VALIDATION_ERROR='Домен SMB не должен содержать управляющих символов или пробелов по краям.'
            return 1
        fi
    fi
    return 0
}

is_mountpoint() {
    local target=$1 output
    output=$(findmnt -nrUo TARGET --mountpoint "$target" 2>/dev/null) || return 1
    [[ -n "$output" ]]
}

ensure_target_dir() {
    local target=$1
    if [[ -e "$target" || -L "$target" ]]; then
        [[ -d "$target" && ! -L "$target" ]] || return 1
    else
        mkdir -- "$target" || return 1
    fi
    chown root:root -- "$target" || return 1
    chmod 0555 -- "$target" || return 1
}

umount_target() {
    local target=$1
    timeout 5 umount -- "$target" 2>/dev/null ||
        timeout 5 umount -l -- "$target" 2>/dev/null ||
        true
}

cleanup_attempt_mount() {
    [[ -n "$ATTEMPT_TARGET" && "$ATTEMPT_PREEXISTING" == 0 ]] || return 0
    if [[ "$ATTEMPT_DID_MOUNT" == 1 ]] || is_mountpoint "$ATTEMPT_TARGET"; then
        umount_target "$ATTEMPT_TARGET"
    fi
    rmdir -- "$ATTEMPT_TARGET" 2>/dev/null || true
    return 0
}

app_ids() {
    if [[ -n "$APP_UID" && -n "$APP_GID" ]]; then
        return 0
    fi
    APP_UID=$(compose exec -T web id -u 2>/dev/null || true)
    APP_GID=$(compose exec -T web id -g 2>/dev/null || true)
    if [[ ! "$APP_UID" =~ ^[0-9]+$ ]]; then
        APP_UID=1654
    fi
    if [[ ! "$APP_GID" =~ ^[0-9]+$ ]]; then
        APP_GID=1654
    fi
}

smb_mount() {
    local source=$1 target=$2 version=$3 cred=$4
    local options="uid=$APP_UID,gid=$APP_GID,file_mode=0640,dir_mode=0750,iocharset=utf8,noserverino,soft"
    version=${version:-3.0}
    if [[ "$version" == default ]]; then
        timeout 20 mount -t cifs -o "credentials=$cred,$options" -- "$source" "$target"
    else
        timeout 20 mount -t cifs -o "vers=$version,credentials=$cred,$options" -- "$source" "$target"
    fi
}

nfs_mount() {
    local source=$1 target=$2 fstype=$3
    timeout 20 mount -t "$fstype" -o soft,timeo=30,retrans=2,nosuid,nodev -- "$source" "$target"
}

test_write() {
    local target=$1
    command -v setpriv >/dev/null 2>&1 || return 1
    if ! exec 8<"$target" 2>/dev/null; then
        return 1
    fi
    # /proc/self/fd/8 lets the unprivileged user reach the mount despite the 0700 state directory.
    # shellcheck disable=SC2016
    if timeout 10 setpriv --reuid="$APP_UID" --regid="$APP_GID" --clear-groups \
        sh -c 'cd /proc/self/fd/8 && f=".dlpsimple-write-test-$$"; echo ok >"$f" && cat "$f" >/dev/null && rm -f "$f"' \
        >/dev/null 2>&1; then
        exec 8<&-
        return 0
    fi
    exec 8<&-
    return 1
}

ensure_marker() {
    local target=$1 marker="$1/.dlpsimple-storage" tmp
    if [[ -f "$marker" && ! -L "$marker" ]]; then
        return 0
    fi
    tmp=$(mktemp -- "$target/.dlpsimple-storage.XXXXXX") || return 1
    if ! printf 'dlpsimple-share\n' >"$tmp"; then
        rm -f -- "$tmp"
        return 1
    fi
    if ! chmod 0644 -- "$tmp"; then
        rm -f -- "$tmp"
        return 1
    fi
    chown root:root -- "$tmp" 2>/dev/null || true
    if ! mv -fT -- "$tmp" "$marker"; then
        rm -f -- "$tmp"
        return 1
    fi
    return 0
}

write_credentials() {
    local id=$1 user=$2 pass=$3 dom=$4 tmp
    tmp=$(mktemp -- "$CREDS_DIR/.$id.XXXXXX") || return 1
    {
        printf 'username=%s\n' "$user"
        printf 'password=%s\n' "$pass"
        if [[ -n "$dom" ]]; then
            printf 'domain=%s\n' "$dom"
        fi
    } >"$tmp" || {
        rm -f -- "$tmp"
        return 1
    }
    if ! chmod 0600 -- "$tmp"; then
        rm -f -- "$tmp"
        return 1
    fi
    if ! mv -f -- "$tmp" "$CREDS_DIR/$id"; then
        rm -f -- "$tmp"
        return 1
    fi
    return 0
}

write_error_file() {
    local id=$1 message=$2 tmp clean
    clean=$(sanitize_text "$message")
    [[ -n "$clean" ]] || clean='Ошибка подключения общего каталога.'
    tmp=$(mktemp -- "$ERRORS_DIR/.$id.XXXXXX") || return 1
    if ! printf '%s\n' "$clean" >"$tmp"; then
        rm -f -- "$tmp"
        return 1
    fi
    if ! chmod 0600 -- "$tmp"; then
        rm -f -- "$tmp"
        return 1
    fi
    if ! mv -f -- "$tmp" "$ERRORS_DIR/$id"; then
        rm -f -- "$tmp"
        return 1
    fi
    return 0
}

write_attempt_file() {
    local id=$1 kind=$2 address=$3 options=$4 clean_address clean_options tmp
    valid_uuid "$id" || return 1
    case "$kind" in
        host|smb|nfs) ;;
        *) return 1 ;;
    esac
    clean_address=$(sanitize_text "$address")
    clean_options=$(sanitize_text "$options")
    tmp=$(mktemp -- "$ATTEMPTS_DIR/.$id.XXXXXX") || return 1
    if ! printf '%s\t%s\t%s\t%s\n' "$id" "$kind" "$clean_address" "$clean_options" >"$tmp"; then
        rm -f -- "$tmp"
        return 1
    fi
    if ! chmod 0600 -- "$tmp"; then
        rm -f -- "$tmp"
        return 1
    fi
    if ! mv -f -- "$tmp" "$ATTEMPTS_DIR/$id"; then
        rm -f -- "$tmp"
        return 1
    fi
    return 0
}

write_state_line() {
    local id=$1 kind=$2 address=$3 options=$4 tmp
    tmp=$(mktemp -- "$META_DIR/.state.tsv.XXXXXX") || return 1
    if [[ -f "$TSV" ]]; then
        awk -F '\t' -v id="$id" '$1 != id && NF > 0' "$TSV" >"$tmp" || {
            rm -f -- "$tmp"
            return 1
        }
    fi
    if ! printf '%s\t%s\t%s\t%s\n' "$id" "$kind" "$address" "$options" >>"$tmp"; then
        rm -f -- "$tmp"
        return 1
    fi
    if ! chmod 0600 -- "$tmp"; then
        rm -f -- "$tmp"
        return 1
    fi
    if ! mv -f -- "$tmp" "$TSV"; then
        rm -f -- "$tmp"
        return 1
    fi
    return 0
}

remove_state_line() {
    local id=$1 tmp
    if [[ ! -f "$TSV" ]]; then
        return 0
    fi
    tmp=$(mktemp -- "$META_DIR/.state.tsv.XXXXXX") || return 1
    awk -F '\t' -v id="$id" '$1 != id && NF > 0' "$TSV" >"$tmp" || {
        rm -f -- "$tmp"
        return 1
    }
    if ! chmod 0600 -- "$tmp"; then
        rm -f -- "$tmp"
        return 1
    fi
    if ! mv -f -- "$tmp" "$TSV"; then
        rm -f -- "$tmp"
        return 1
    fi
    return 0
}

fail_attach() {
    local message=$1 clean
    clean=$(sanitize_text "$message")
    [[ -n "$clean" ]] || clean='Ошибка подключения общего каталога.'
    if [[ -n "$ATTEMPT_ID" ]]; then
        if [[ "$CRED_CREATED" == 1 ]]; then
            rm -f -- "$CREDS_DIR/$ATTEMPT_ID" || true
        fi
        write_error_file "$ATTEMPT_ID" "$clean" || true
        write_attempt_file "$ATTEMPT_ID" "$ATTEMPT_KIND" "$ATTEMPT_ADDRESS" "$ATTEMPT_OPTIONS" || true
    fi
    cleanup_attempt_mount || true
    render_state 2>/dev/null || true
    printf '%s\n' "$clean" >&2
    exit 1
}

render_state() {
    python3 - "$TSV" "$ATTEMPTS_DIR" "$ERRORS_DIR" "$JSON_PATH" "$SHARES_DIR" "$CONTAINER_SHARES_DIR" <<'PY'
import json
import os
import re
import subprocess
import sys
import tempfile
import time

tsv_path, attempts_dir, errors_dir, out_path, shares_dir, container_root = sys.argv[1:7]
uuid_re = re.compile(r'^[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}$')
kinds = {'host', 'smb', 'nfs'}


def read_text(path, limit=4000):
    try:
        with open(path, 'r', encoding='utf-8', errors='replace') as handle:
            return handle.read(limit).strip()
    except OSError:
        return None


def run(args, timeout):
    try:
        return subprocess.run(args, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                              text=True, timeout=timeout)
    except (OSError, subprocess.SubprocessError):
        return None


def is_mounted(target):
    result = run(['findmnt', '-nrUo', 'TARGET', '--mountpoint', target], 2)
    return bool(result and result.returncode == 0 and result.stdout.strip())


def mount_info(target):
    result = run(['findmnt', '-nrUo', 'FSTYPE,SOURCE', '--mountpoint', target], 2)
    if not result or result.returncode != 0:
        return '', ''
    for line in result.stdout.splitlines():
        if not line.strip():
            continue
        parts = line.split('\t', 1)
        if len(parts) == 2:
            return parts[0].strip(), parts[1].strip()
        pieces = line.split(None, 1)
        if pieces:
            return pieces[0].strip(), pieces[1].strip() if len(pieces) > 1 else ''
    return '', ''


def is_alive(target):
    result = run(['stat', '-f', '-c', '%T', target], 3)
    return bool(result and result.returncode == 0)


def df_info(target):
    result = run(['df', '-B1', '--output=size,avail', '--', target], 3)
    if not result or result.returncode != 0:
        return None, None
    lines = [line for line in result.stdout.splitlines() if line.strip()]
    if len(lines) < 2:
        return None, None
    parts = lines[-1].split()
    if len(parts) < 2:
        return None, None
    try:
        total = int(parts[0])
        free = int(parts[1])
    except ValueError:
        return None, None
    return free, total


entries = []
seen = set()
try:
    with open(tsv_path, 'r', encoding='utf-8', errors='replace') as handle:
        for raw in handle:
            line = raw.rstrip('\r\n')
            if not line:
                continue
            parts = line.split('\t')
            if len(parts) < 4:
                continue
            sid, kind, address, options = parts[0], parts[1], parts[2], parts[3]
            if not uuid_re.match(sid) or kind not in kinds or sid in seen:
                continue
            seen.add(sid)
            entries.append((sid, kind, address, options))
except OSError:
    pass

items = []
for sid, kind, address, options in entries:
    target = os.path.join(shares_dir, sid)
    error_text = read_text(os.path.join(errors_dir, sid))
    mounted = is_mounted(target)
    if mounted:
        fstype, source = mount_info(target)
    else:
        fstype, source = '', ''
    error = None
    if error_text is not None:
        state = 'error'
        error = error_text or 'Ошибка подключения общего каталога.'
    elif not mounted:
        state = 'detached'
    elif kind == 'host':
        state = 'attached'
    elif not is_alive(target):
        state = 'unreachable'
    else:
        state = 'attached'
    free = None
    total = None
    if state == 'attached':
        free, total = df_info(target)
    items.append({
        'id': sid,
        'kind': kind,
        'address': address,
        'hostPath': address if kind == 'host' else None,
        'containerPath': container_root + '/' + sid,
        'fstype': fstype,
        'source': source,
        'state': state,
        'free': free,
        'total': total,
        'error': error,
    })

try:
    attempt_names = sorted(os.listdir(attempts_dir))
except OSError:
    attempt_names = []
for name in attempt_names:
    if not uuid_re.match(name) or name in seen:
        continue
    content = read_text(os.path.join(attempts_dir, name))
    if not content:
        continue
    parts = content.splitlines()[0].split('\t')
    if len(parts) < 3:
        continue
    aid, kind, address = parts[0], parts[1], parts[2]
    options = parts[3] if len(parts) > 3 else ''
    if not uuid_re.match(aid) or aid in seen or kind not in kinds:
        continue
    seen.add(aid)
    error_text = read_text(os.path.join(errors_dir, aid))
    error = error_text or 'Ошибка подключения общего каталога.'
    items.append({
        'id': aid,
        'kind': kind,
        'address': address,
        'hostPath': address if kind == 'host' else None,
        'containerPath': container_root + '/' + aid,
        'fstype': '',
        'source': '',
        'state': 'error',
        'free': None,
        'total': None,
        'error': error,
    })

payload = json.dumps({'ts': int(time.time()), 'items': items}, ensure_ascii=False,
                     separators=(',', ':')) + '\n'
directory = os.path.dirname(out_path) or '.'
fd, tmp_path = tempfile.mkstemp(prefix='.state.', suffix='.tmp', dir=directory)
try:
    with os.fdopen(fd, 'w', encoding='utf-8') as handle:
        handle.write(payload)
        handle.flush()
        os.fsync(handle.fileno())
    os.chmod(tmp_path, 0o644)
    os.replace(tmp_path, out_path)
except BaseException:
    try:
        os.unlink(tmp_path)
    except OSError:
        pass
    raise
PY
}

finalize_attach() {
    local target=$ATTEMPT_TARGET
    timeout 5 stat -f -c %T "$target" >/dev/null 2>&1 ||
        fail_attach "Смонтированный общий каталог недоступен."
    app_ids
    if ! test_write "$target"; then
        fail_attach "Пользователь приложения (uid=$APP_UID) не может записать файл в общий каталог."
    fi
    if ! ensure_marker "$target"; then
        fail_attach "Не удалось создать файл-маркер .dlpsimple-storage в общем каталоге."
    fi
    if compose exec -T web true >/dev/null 2>&1 &&
        ! compose exec -T web test -f "/var/lib/dlpsimple/shares/$ATTEMPT_ID/.dlpsimple-storage" >/dev/null 2>&1; then
        fail_attach "Том смонтирован на сервере, но не виден приложению. Проверьте распространение монтирований (rslave)."
    fi
    if ! write_state_line "$ATTEMPT_ID" "$ATTEMPT_KIND" "$ATTEMPT_ADDRESS" "$ATTEMPT_OPTIONS"; then
        fail_attach "Не удалось сохранить список общих каталогов."
    fi
    rm -f -- "$ATTEMPTS_DIR/$ATTEMPT_ID" "$ERRORS_DIR/$ATTEMPT_ID"
    if [[ "$ATTEMPT_KIND" != smb ]]; then
        rm -f -- "$CREDS_DIR/$ATTEMPT_ID"
    fi
    render_state
}

require_setpriv() {
    command -v setpriv >/dev/null 2>&1 ||
        fail_attach "Установите пакет util-linux (команда setpriv не найдена)."
}

cmd_attach() {
    local state=$2 payload=$3
    load_instance "$state"
    init_dirs
    [[ -f "$payload" && -r "$payload" ]] || fail "Файл запроса подключения не найден: $payload"
    command -v python3 >/dev/null 2>&1 || fail "Установите Python 3."

    PARSE_TMP=$(mktemp -- "$META_DIR/.payload.XXXXXX") || fail "Не удалось подготовить разбор запроса."
    # shellcheck disable=SC2016
    trap 'rm -f -- "${PARSE_TMP:-}"' EXIT
    if ! python3 - "$payload" >"$PARSE_TMP" <<'PY'
import json
import sys

try:
    with open(sys.argv[1], 'r', encoding='utf-8') as handle:
        data = json.load(handle)
except Exception:
    print('Не удалось прочитать JSON запроса подключения.', file=sys.stderr)
    sys.exit(1)
if not isinstance(data, dict):
    print('Запрос подключения должен быть JSON-объектом.', file=sys.stderr)
    sys.exit(1)
result = []
for key in ('id', 'kind', 'address', 'username', 'password', 'domain', 'smbVersion'):
    value = data.get(key, '')
    if value is None:
        value = ''
    if not isinstance(value, str):
        print('Поле %s должно быть строкой.' % key, file=sys.stderr)
        sys.exit(1)
    if '\x00' in value:
        print('Поле %s содержит недопустимый символ.', file=sys.stderr)
        sys.exit(1)
    result.append(value)
sys.stdout.buffer.write(b'\x00'.join(item.encode('utf-8') for item in result) + b'\x00')
PY
    then
        rm -f -- "$PARSE_TMP"
        PARSE_TMP=''
        fail "Некорректный файл запроса подключения."
    fi
    local -a fields=()
    mapfile -d '' -t fields <"$PARSE_TMP"
    rm -f -- "$PARSE_TMP"
    PARSE_TMP=''
    [[ ${#fields[@]} == 7 ]] || fail "Некорректный файл запроса подключения."
    local id=${fields[0]} kind=${fields[1]} address=${fields[2]}
    local username=${fields[3]} password=${fields[4]} domain=${fields[5]} smb_version=${fields[6]}

    valid_uuid "$id" || fail "Некорректный идентификатор общего каталога."
    case "$kind" in
        host|smb|nfs) ;;
        *) fail "Неизвестный тип общего каталога." ;;
    esac

    ATTEMPT_ID=$id
    ATTEMPT_KIND=$kind
    ATTEMPT_ADDRESS=$address
    ATTEMPT_OPTIONS=''
    ATTEMPT_TARGET=''
    ATTEMPT_PREEXISTING=0
    ATTEMPT_DID_MOUNT=0
    CRED_CREATED=0

    local version=''
    local mount_err=''
    local nfs_fstype=''
    case "$kind" in
        host)
            if ! validate_host "$address"; then
                fail_attach "${VALIDATION_ERROR:-Недопустимый путь общего каталога.}"
            fi
            require_setpriv
            ATTEMPT_TARGET="$SHARES_DIR/$id"
            if is_mountpoint "$ATTEMPT_TARGET"; then
                ATTEMPT_PREEXISTING=1
            else
                if ! ensure_target_dir "$ATTEMPT_TARGET"; then
                    fail_attach "Не удалось подготовить точку монтирования."
                fi
                if ! mount_err=$(timeout 20 mount --bind -- "$address" "$ATTEMPT_TARGET" 2>&1); then
                    fail_attach "Не удалось смонтировать каталог $address: ${mount_err:-ошибка mount}"
                fi
                ATTEMPT_DID_MOUNT=1
            fi
            ;;
        smb)
            if ! validate_smb_address "$address"; then
                fail_attach "${VALIDATION_ERROR:-Недопустимый SMB-адрес.}"
            fi
            if ! validate_smb_auth "$username" "$password" "$domain"; then
                fail_attach "${VALIDATION_ERROR:-Некорректные данные подключения SMB.}"
            fi
            version=${smb_version:-3.0}
            case "$version" in
                2.1|3.0|3.1.1|default) ;;
                *) fail_attach "Недопустимая версия протокола SMB." ;;
            esac
            ATTEMPT_OPTIONS=$version
            if ! command -v mount.cifs >/dev/null 2>&1; then
                fail_attach "Установите пакет cifs-utils (команда mount.cifs не найдена)."
            fi
            require_setpriv
            app_ids
            if ! write_credentials "$id" "$username" "$password" "$domain"; then
                fail_attach "Не удалось сохранить данные подключения SMB."
            fi
            CRED_CREATED=1
            ATTEMPT_TARGET="$SHARES_DIR/$id"
            if is_mountpoint "$ATTEMPT_TARGET"; then
                ATTEMPT_PREEXISTING=1
            else
                if ! ensure_target_dir "$ATTEMPT_TARGET"; then
                    fail_attach "Не удалось подготовить точку монтирования."
                fi
                if ! mount_err=$(smb_mount "$address" "$ATTEMPT_TARGET" "$version" "$CREDS_DIR/$id" 2>&1); then
                    fail_attach "Не удалось смонтировать SMB-ресурс $address: ${mount_err:-ошибка mount}"
                fi
                ATTEMPT_DID_MOUNT=1
            fi
            ;;
        nfs)
            if ! validate_nfs_address "$address"; then
                fail_attach "${VALIDATION_ERROR:-Недопустимый NFS-адрес.}"
            fi
            if command -v mount.nfs >/dev/null 2>&1; then
                nfs_fstype=nfs
            elif command -v mount.nfs4 >/dev/null 2>&1; then
                nfs_fstype=nfs4
            else
                fail_attach "Установите пакет nfs-common (команда mount.nfs не найдена)."
            fi
            require_setpriv
            ATTEMPT_TARGET="$SHARES_DIR/$id"
            if is_mountpoint "$ATTEMPT_TARGET"; then
                ATTEMPT_PREEXISTING=1
            else
                if ! ensure_target_dir "$ATTEMPT_TARGET"; then
                    fail_attach "Не удалось подготовить точку монтирования."
                fi
                if ! mount_err=$(nfs_mount "$address" "$ATTEMPT_TARGET" "$nfs_fstype" 2>&1); then
                    fail_attach "Не удалось смонтировать NFS-ресурс $address: ${mount_err:-ошибка mount}"
                fi
                ATTEMPT_DID_MOUNT=1
            fi
            ;;
    esac
    ATTEMPT_OPTIONS=$version
    finalize_attach
    printf 'Общий каталог подключён: %s\n' "$id"
}

cmd_detach() {
    local state=$2 id=$3
    valid_uuid "$id" || fail "Некорректный идентификатор общего каталога."
    load_instance "$state"
    init_dirs
    local target="$SHARES_DIR/$id"
    if is_mountpoint "$target"; then
        umount -- "$target" 2>/dev/null || umount -l -- "$target" 2>/dev/null || true
    fi
    rmdir -- "$target" 2>/dev/null || true
    remove_state_line "$id"
    rm -f -- "$CREDS_DIR/$id" "$ERRORS_DIR/$id" "$ATTEMPTS_DIR/$id"
    render_state
    printf 'Общий каталог отключён: %s\n' "$id"
}

log_reconcile() {
    if [[ "$QUIET" != 1 ]]; then
        printf '%s\n' "$*"
    fi
}

handle_host_unavailable() {
    local id=$1 address=$2 target=$3 message
    if is_mountpoint "$target"; then
        umount_target "$target"
    fi
    rmdir -- "$target" 2>/dev/null || true
    message="Том $address не смонтирован на сервере."
    write_error_file "$id" "$message" || true
    log_reconcile "$message"
}

reconcile_host() {
    local id=$1 address=$2 target="$SHARES_DIR/$1"
    local info='' mount_target='' mount_fstype='' message='' mount_err=''
    info=$(findmnt -nrUo TARGET,FSTYPE -T "$address" 2>/dev/null) || info=''
    if [[ -z "$info" ]]; then
        handle_host_unavailable "$id" "$address" "$target"
        return 0
    fi
    read -r mount_target mount_fstype _ <<<"$info"
    if [[ -z "$mount_target" || "$mount_target" == / || -z "$mount_fstype" ]]; then
        handle_host_unavailable "$id" "$address" "$target"
        return 0
    fi
    if ! is_mountpoint "$target"; then
        if ! ensure_target_dir "$target"; then
            message="Не удалось подготовить точку монтирования для $address."
            write_error_file "$id" "$message" || true
            log_reconcile "$message"
            return 0
        fi
        if ! mount_err=$(timeout 20 mount --bind -- "$address" "$target" 2>&1); then
            if is_mountpoint "$target"; then
                umount_target "$target"
            fi
            rmdir -- "$target" 2>/dev/null || true
            message=$(sanitize_text "Не удалось смонтировать каталог $address: ${mount_err:-ошибка mount}")
            write_error_file "$id" "$message" || true
            log_reconcile "$message"
            return 0
        fi
        rm -f -- "$ERRORS_DIR/$id"
        log_reconcile "Общий каталог подключён: $id"
    else
        rm -f -- "$ERRORS_DIR/$id"
    fi
    return 0
}

reconcile_network() {
    local id=$1 kind=$2 address=$3 options=$4
    local target="$SHARES_DIR/$id"
    local message='' mount_err='' nfs_fstype=''
    if is_mountpoint "$target"; then
        if timeout 3 stat -f -c %T "$target" >/dev/null 2>&1; then
            rm -f -- "$ERRORS_DIR/$id"
        else
            log_reconcile "Сетевой ресурс недоступен: $id"
        fi
        return 0
    fi
    if ! ensure_target_dir "$target"; then
        message="Не удалось подготовить точку монтирования для $address."
        write_error_file "$id" "$message" || true
        log_reconcile "$message"
        return 0
    fi
    if [[ "$kind" == smb ]]; then
        if [[ ! -f "$CREDS_DIR/$id" || -L "$CREDS_DIR/$id" ]]; then
            rmdir -- "$target" 2>/dev/null || true
            message="Не найдены данные подключения SMB для $address."
            write_error_file "$id" "$message" || true
            log_reconcile "$message"
            return 0
        fi
        app_ids
        if ! mount_err=$(smb_mount "$address" "$target" "${options:-3.0}" "$CREDS_DIR/$id" 2>&1); then
            if is_mountpoint "$target"; then
                umount_target "$target"
            fi
            rmdir -- "$target" 2>/dev/null || true
            message=$(sanitize_text "Не удалось смонтировать SMB-ресурс $address: ${mount_err:-ошибка mount}")
            write_error_file "$id" "$message" || true
            log_reconcile "$message"
            return 0
        fi
    else
        if command -v mount.nfs >/dev/null 2>&1; then
            nfs_fstype=nfs
        elif command -v mount.nfs4 >/dev/null 2>&1; then
            nfs_fstype=nfs4
        else
            rmdir -- "$target" 2>/dev/null || true
            message="Установите пакет nfs-common (команда mount.nfs не найдена)."
            write_error_file "$id" "$message" || true
            log_reconcile "$message"
            return 0
        fi
        if ! mount_err=$(nfs_mount "$address" "$target" "$nfs_fstype" 2>&1); then
            if is_mountpoint "$target"; then
                umount_target "$target"
            fi
            rmdir -- "$target" 2>/dev/null || true
            message=$(sanitize_text "Не удалось смонтировать NFS-ресурс $address: ${mount_err:-ошибка mount}")
            write_error_file "$id" "$message" || true
            log_reconcile "$message"
            return 0
        fi
    fi
    if ! timeout 5 stat -f -c %T "$target" >/dev/null 2>&1; then
        umount_target "$target"
        rmdir -- "$target" 2>/dev/null || true
        message="Смонтированный сетевой ресурс недоступен: $address"
        write_error_file "$id" "$message" || true
        log_reconcile "$message"
        return 0
    fi
    if ! ensure_marker "$target"; then
        umount_target "$target"
        rmdir -- "$target" 2>/dev/null || true
        message="Не удалось создать файл-маркер .dlpsimple-storage в общем каталоге $address."
        write_error_file "$id" "$message" || true
        log_reconcile "$message"
        return 0
    fi
    rm -f -- "$ERRORS_DIR/$id"
    log_reconcile "Сетевой общий каталог подключён: $id"
    return 0
}

reconcile_entry() {
    case "$2" in
        host) reconcile_host "$1" "$3" ;;
        smb|nfs) reconcile_network "$1" "$2" "$3" "$4" ;;
    esac
    return 0
}

cmd_reconcile() {
    local state=$2 quiet=${3:-}
    QUIET=0
    if [[ "$quiet" == quiet ]]; then
        QUIET=1
    fi
    load_instance "$state"
    init_dirs
    if [[ -f "$TSV" ]]; then
        local line='' id='' kind='' address='' options=''
        while IFS= read -r line || [[ -n "$line" ]]; do
            if [[ -z "$line" ]]; then
                continue
            fi
            IFS=$'\t' read -r id kind address options <<<"$line"
            if ! valid_uuid "$id"; then
                continue
            fi
            case "$kind" in
                host|smb|nfs) ;;
                *) continue ;;
            esac
            reconcile_entry "$id" "$kind" "$address" "$options" || true
        done <"$TSV"
    fi
    render_state
    return 0
}

cmd_list() {
    load_instance "$2"
    init_dirs
    render_state
    cat -- "$JSON_PATH"
}

case "${1:-}" in
    attach)
        [[ $# == 3 ]] ||
            fail "Использование: $0 attach КАТАЛОГ_ЭКЗЕМПЛЯРА PAYLOAD.json"
        cmd_attach "$@"
        ;;
    detach)
        [[ $# == 3 ]] ||
            fail "Использование: $0 detach КАТАЛОГ_ЭКЗЕМПЛЯРА UUID"
        cmd_detach "$@"
        ;;
    reconcile)
        [[ $# == 2 || ( $# == 3 && "$3" == quiet ) ]] ||
            fail "Использование: $0 reconcile КАТАЛОГ_ЭКЗЕМПЛЯРА [quiet]"
        cmd_reconcile "$@"
        ;;
    list)
        [[ $# == 2 ]] ||
            fail "Использование: $0 list КАТАЛОГ_ЭКЗЕМПЛЯРА"
        cmd_list "$@"
        ;;
    *)
        fail "Использование: $0 {attach|detach|reconcile|list} КАТАЛОГ_ЭКЗЕМПЛЯРА [АРГУМЕНТЫ]"
        ;;
esac
