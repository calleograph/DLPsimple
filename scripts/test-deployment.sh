#!/usr/bin/env bash
set -euo pipefail
umask 077

# shellcheck source=scripts/deployment-common.sh
source "$(dirname -- "${BASH_SOURCE[0]}")/deployment-common.sh"

root=$(mktemp -d)
export GNUPGHOME="$root/nonexistent-gpg-home"
label="dlpsimple-test-$(openssl rand -hex 5)"
before="$root/before"
after="$root/after"
cleanup() {
    local status=$?
    trap - EXIT
    cd -- "$repo_root"
    for instance in "$before" "$after"; do
        if [[ -f "$instance/instance.env" ]]; then
            (
                load_instance "$instance" 20
                if (( status != 0 )); then
                    compose logs --tail 25 >&2
                fi
                compose --profile maintenance down --volumes
                volumes=$(docker volume ls -q --filter "label=com.docker.compose.project=$DLP_PROJECT")
                if [[ -n "$volumes" ]]; then
                    mapfile -t remaining <<<"$volumes"
                    docker volume rm "${remaining[@]}"
                fi
                if docker image inspect "dlpsimple-local:$DLP_PROJECT" >/dev/null 2>&1; then
                    docker image rm "dlpsimple-local:$DLP_PROJECT"
                fi
            ) || status=1
        fi
    done
    rm -rf -- "$root"
    exit "$status"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

free_ports=$(python3 - <<'PY'
import socket

with socket.socket() as first, socket.socket() as second:
    for listener in (first, second):
        listener.bind(("127.0.0.1", 0))
    print(first.getsockname()[1], second.getsockname()[1])
PY
)
read -r before_port after_port <<<"$free_ports"
cd -- "$repo_root"
origin=https://dlp.test
install_test() {
    local instance=$1 project=$2 port=$3
    local -a image=()
    shift 3
    if [[ -n "${DLP_SMOKE_SERVER_IMAGE:-}" ]]; then
        image=(--server-image "$DLP_SMOKE_SERVER_IMAGE")
    fi
    ./install.sh --state-dir "$instance" --project "$project" --port "$port" \
        --public-origin "$origin" --self-signed "${image[@]}" "$@"
}
request() {
    local instance=$1 port=$2
    shift 2
    curl --noproxy '*' --fail --silent --show-error --retry 4 --retry-connrefused --retry-delay 1 \
        --cacert "$instance/tls-ca.pem" --connect-to "dlp.test:443:127.0.0.1:$port" "$@"
}

install_test "$before" "$label-before" "$before_port"
request "$before" "$before_port" -H 'X-Forwarded-Proto: http' "$origin/" >/dev/null
if curl --noproxy '*' --fail --silent "http://127.0.0.1:$before_port/healthz" >/dev/null; then
    fail "Незашифрованный запрос неожиданно принят."
fi

python3 - "$before/secrets/bootstrap_token" >"$root/setup.json" <<'PY'
import json
import pathlib
import sys

print(json.dumps({
    "token": pathlib.Path(sys.argv[1]).read_text().strip(),
    "organization": "Synthetic backup trial",
    "username": "restore-owner",
    "password": "Synthetic Password 2026",
}))
PY
request "$before" "$before_port" -H 'X-DLP-Request: 1' -H 'Content-Type: application/json' \
    --data-binary "@$root/setup.json" "$origin/api/v1/setup" >"$root/setup-result.json"
(
    load_instance "$before"
    compose exec -T web sh -c 'printf "%s" "synthetic release fixture" >/var/lib/dlpsimple/releases/fixture'
)

openssl rand -hex 32 >"$root/passphrase"
openssl rand -hex 32 >"$root/other-passphrase"
scripts/backup.sh "$before" "$root/backup.gpg" "$root/passphrase"
request "$before" "$before_port" "$origin/healthz" >/dev/null
install_test "$after" "$label-after" "$after_port" --external-proxy --prepare-only
if scripts/restore.sh "$after" "$root/backup.gpg" "$root/other-passphrase" >/dev/null 2>&1; then
    fail "Неверная парольная фраза была принята."
fi
scripts/restore.sh "$after" "$root/backup.gpg" "$root/passphrase"
cmp "$before/secrets/data_key" "$after/secrets/data_key"
./install.sh --state-dir "$after"
if scripts/restore.sh "$after" "$root/backup.gpg" "$root/passphrase" >/dev/null 2>&1; then
    fail "Восстановление в занятый проект неожиданно разрешено."
fi
(
    load_instance "$after"
    [[ $(compose exec -T web cat /var/lib/dlpsimple/releases/fixture) == 'synthetic release fixture' ]]
)

python3 - "$root/setup-result.json" >"$root/login.json" <<'PY'
import base64
import hmac
import json
import pathlib
import sys
import time

seed = json.loads(pathlib.Path(sys.argv[1]).read_text())["totpSecret"]
key = base64.b32decode(seed + "=" * (-len(seed) % 8))
digest = hmac.digest(key, (int(time.time()) // 30).to_bytes(8, "big"), "sha1")
offset = digest[-1] & 15
code = (int.from_bytes(digest[offset:offset+4], "big") & 0x7fffffff) % 1_000_000
print(json.dumps({
    "username": "restore-owner",
    "password": "Synthetic Password 2026",
    "code": f"{code:06d}",
}))
PY
request "$after" "$after_port" -c "$root/cookies" -H 'X-DLP-Request: 1' \
    -H 'Content-Type: application/json' --data-binary "@$root/login.json" "$origin/api/v1/login" >/dev/null
request "$after" "$after_port" -b "$root/cookies" "$origin/api/v1/session" |
    python3 -c 'import json, sys; data = json.load(sys.stdin); assert data["authenticated"] and data["organization"] == "Synthetic backup trial"'

mkdir -m 700 -- "$root/operation-archives"
job_id=$(request "$after" "$after_port" -b "$root/cookies" -H 'X-DLP-Request: 1' \
    -H 'Content-Type: application/json' --data '{"operation":"backup"}' "$origin/api/v1/operations" |
    python3 -c 'import json, sys; print(json.load(sys.stdin)["id"])')
scripts/operations.sh "$after" "$root/operation-archives" "$root/passphrase"
[[ -s "$root/operation-archives/dlpsimple-$job_id.gpg" ]]
request "$after" "$after_port" -b "$root/cookies" "$origin/api/v1/operations" |
    python3 -c 'import json, sys; assert any(job["id"] == sys.argv[1] and job["status"] == "succeeded" for job in json.load(sys.stdin)["items"])' "$job_id"

# Use the built image as a compatible previous release to exercise the generation switch without a registry.
(
    load_instance "$after"
    schema=$(postgres_command psql -At -v ON_ERROR_STOP=1 -h 127.0.0.1 -U dlpsimple -d dlpsimple \
        -c 'SELECT count(*) FROM schema_versions')
    {
        printf 'DLP_PREVIOUS_IMAGE=%s\n' "$DLP_SERVER_IMAGE"
        printf 'DLP_PREVIOUS_SCHEMA=%s\n' "$schema"
        printf 'DLP_PREVIOUS_VERSION=%s\n' "$DLP_APP_VERSION"
    } >"$after/release.env"
)
change_id=$(request "$after" "$after_port" -b "$root/cookies" -H 'X-DLP-Request: 1' \
    -H 'Content-Type: application/json' --data '{"operation":"rollback"}' "$origin/api/v1/operations" |
    python3 -c 'import json, sys; print(json.load(sys.stdin)["id"])')
scripts/operations.sh "$after" "$root/operation-archives" "$root/passphrase"
(
    load_instance "$after"
    [[ "$DLP_DATA_SUFFIX" == "_${change_id//-/}" ]]
    [[ $(compose exec -T web cat /var/lib/dlpsimple/releases/fixture) == 'synthetic release fixture' ]]
)
request "$after" "$after_port" -b "$root/cookies" "$origin/api/v1/session" |
    python3 -c 'import json, sys; assert json.load(sys.stdin)["authenticated"]'
request "$after" "$after_port" -b "$root/cookies" "$origin/api/v1/operations" |
    python3 -c 'import json, sys; assert any(job["id"] == sys.argv[1] and job["status"] == "succeeded" for job in json.load(sys.stdin)["items"])' "$change_id"
printf '%s\n' 'Проверены HTTPS, зашифрованная копия, файлы, вход с TOTP после восстановления и задания backup и rollback из веб-интерфейса.'
