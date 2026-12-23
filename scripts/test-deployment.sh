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
ip_origin="$root/ip-origin"
fixture_image=''
cleanup() {
    local status=$?
    trap - EXIT
    cd -- "$repo_root"
    for instance in "$before" "$after" "$ip_origin"; do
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
    if [[ -n "$fixture_image" ]] && docker image inspect "$fixture_image" >/dev/null 2>&1; then
        docker image rm "$fixture_image" || status=1
    fi
    rm -rf -- "$root"
    exit "$status"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

free_ports=$(python3 - <<'PY'
import socket

with socket.socket() as first, socket.socket() as second, socket.socket() as third:
    for listener in (first, second, third):
        listener.bind(("127.0.0.1", 0))
    print(first.getsockname()[1], second.getsockname()[1], third.getsockname()[1])
PY
)
read -r before_port after_port ip_port <<<"$free_ports"
cd -- "$repo_root"
origin=https://dlp.test
install_test() {
    local instance=$1 project=$2 port=$3 instance_origin=$4
    local -a image=()
    shift 4
    if [[ -n "${DLP_SMOKE_SERVER_IMAGE:-}" ]]; then
        image=(--server-image "$DLP_SMOKE_SERVER_IMAGE")
    fi
    ./install.sh --state-dir "$instance" --project "$project" --port "$port" \
        --public-origin "$instance_origin" --self-signed "${image[@]}" "$@"
}
request() {
    local instance=$1 port=$2
    shift 2
    curl --noproxy '*' --fail --silent --show-error --retry 4 --retry-connrefused --retry-delay 1 \
        --cacert "$instance/tls-ca.pem" --connect-to "dlp.test:443:127.0.0.1:$port" "$@"
}
queue_job() {
    request "$after" "$after_port" -b "$root/cookies" -H 'X-DLP-Request: 1' \
        -H 'Content-Type: application/json' --data "$1" "$origin/api/v1/operations" |
        python3 -c 'import json, sys; print(json.load(sys.stdin)["id"])'
}
operation_list() {
    request "$after" "$after_port" -b "$root/cookies" "$origin/api/v1/operations"
}
check_job() {
    operation_list |
        python3 -c 'import json, sys; assert any(job["id"] == sys.argv[1] and job["status"] == sys.argv[2] for job in json.load(sys.stdin)["items"])' "$1" "$2"
}

install_test "$before" "$label-before" "$before_port" "$origin"
request "$before" "$before_port" -H 'X-Forwarded-Proto: http' "$origin/" >/dev/null
if curl --noproxy '*' --fail --silent "http://127.0.0.1:$before_port/healthz" >/dev/null; then
    fail "Незашифрованный запрос неожиданно принят."
fi

# Clients omit SNI for IP-literal origins (RFC 6066); the instance must still serve its certificate.
install_test "$ip_origin" "$label-ip" "$ip_port" "https://127.0.0.1"
curl --noproxy '*' --fail --silent --show-error --cacert "$ip_origin/tls-ca.pem" \
    "https://127.0.0.1:$ip_port/healthz" | health_body_ok
# External reverse proxy forwards its own Host header; Caddy must proxy it, not return an empty 200.
curl --noproxy '*' --fail --silent --show-error --cacert "$ip_origin/tls-ca.pem" \
    -H 'Host: public-alias.test' "https://127.0.0.1:$ip_port/healthz" | health_body_ok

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
scripts/backup.sh "$before" "$root/backup.gpg" "$root/passphrase" 2> "$root/backup.log" ||
    { cat "$root/backup.log" >&2; exit 1; }
grep -q 'SMB' "$root/backup.log"
request "$before" "$before_port" "$origin/healthz" >/dev/null
install_test "$after" "$label-after" "$after_port" "$origin" --external-proxy --prepare-only
if scripts/restore.sh "$after" "$root/backup.gpg" "$root/other-passphrase" >/dev/null 2>&1; then
    fail "Неверная парольная фраза была принята."
fi
scripts/restore.sh "$after" "$root/backup.gpg" "$root/passphrase" 2> "$root/restore.log" ||
    { cat "$root/restore.log" >&2; exit 1; }
grep -q 'изолируйте' "$root/restore.log"
cmp "$before/secrets/data_key" "$after/secrets/data_key"
./install.sh --state-dir "$after"
if scripts/restore.sh "$after" "$root/backup.gpg" "$root/passphrase" >/dev/null 2>&1; then
    fail "Восстановление в занятый проект неожиданно разрешено."
fi
(
    load_instance "$after"
    [[ $(compose exec -T web cat /var/lib/dlpsimple/releases/fixture) == 'synthetic release fixture' ]]
)

write_login() {
    python3 - "$root/setup-result.json" "$1" >"$root/login.json" <<'PY'
import base64
import hmac
import json
import pathlib
import sys
import time

seed = json.loads(pathlib.Path(sys.argv[1]).read_text())["totpSecret"]
key = base64.b32decode(seed + "=" * (-len(seed) % 8))
step = int(time.time()) // 30 + int(sys.argv[2])
digest = hmac.digest(key, step.to_bytes(8, "big"), "sha1")
offset = digest[-1] & 15
code = (int.from_bytes(digest[offset:offset+4], "big") & 0x7fffffff) % 1_000_000
print(json.dumps({
    "username": "restore-owner",
    "password": "Synthetic Password 2026",
    "code": f"{code:06d}",
}))
PY
}
login() {
    write_login "$1"
    request "$after" "$after_port" -c "$root/cookies" -H 'X-DLP-Request: 1' \
        -H 'Content-Type: application/json' --data-binary "@$root/login.json" "$origin/api/v1/login" >/dev/null
}
login 0
request "$after" "$after_port" -b "$root/cookies" "$origin/api/v1/session" |
    python3 -c 'import json, sys; data = json.load(sys.stdin); assert data["authenticated"] and data["organization"] == "Synthetic backup trial"'

mkdir -m 700 -- "$root/operation-archives"
future=$(date -u -d '+1 hour' +%FT%TZ)
later_id=$(queue_job "$(printf '{"operation":"update","releaseId":"v999.0.0","scheduledAt":"%s"}' "$future")")
check_job "$later_id" scheduled
job_id=$(queue_job '{"operation":"backup"}')
scripts/operations.sh "$after" "$root/operation-archives" "$root/passphrase"
[[ -s "$root/operation-archives/dlpsimple-$job_id.gpg" ]]
check_job "$job_id" succeeded
check_job "$later_id" scheduled
request "$after" "$after_port" -b "$root/cookies" -H 'X-DLP-Request: 1' -X DELETE \
    "$origin/api/v1/operations/$later_id" >/dev/null
check_job "$later_id" cancellationRequested
scripts/operations.sh "$after" "$root/operation-archives" "$root/passphrase"
check_job "$later_id" cancelled
request "$after" "$after_port" -b "$root/cookies" "$origin/api/v1/diagnostics" |
    python3 -c 'import json, sys
worker = json.load(sys.stdin)["maintenance"]
assert worker["recent"] and worker["host"]["archives"] == 1
assert worker["host"]["archiveBytes"] > 0 and worker["host"]["newestAt"]
assert ".gpg" not in json.dumps(worker)'

installed=$(
    load_instance "$after"
    schema=$(postgres_command psql -At -v ON_ERROR_STOP=1 -h 127.0.0.1 -U dlpsimple -d dlpsimple \
        -c 'SELECT count(*) FROM schema_versions')
    printf '%s %s %s %s\n' "$DLP_SERVER_IMAGE" "$DLP_APP_VERSION" "$schema" "$(compose ps -q web)"
)
read -r base_image base_version schema original_web <<<"$installed"
IFS=. read -r major minor patch <<<"$base_version"
next_version="$major.$minor.$((10#$patch + 1))"
release_image="ghcr.io/calleograph/dlpsimple-server:$next_version"
if docker image inspect "$release_image" >/dev/null 2>&1; then
    fail "Тег синтетического образа уже существует: $release_image"
fi

mkdir -- "$root/update-image" "$root/update-version" "$root/update-assets"
dotnet publish server/DlpSimple.Server.csproj --artifacts-path "$root/version-build" \
    -c Release -p:RestoreLockedMode=true -p:Version="$next_version" -o "$root/update-image/app"
cat >"$root/update-image/Dockerfile" <<'DOCKERFILE'
ARG BASE
FROM ${BASE}
COPY --chown=app:app app/ /app/
DOCKERFILE
fixture_image=$release_image
docker build --network none --build-arg "BASE=$base_image" --tag "$fixture_image" "$root/update-image"
test_digest=$(docker image inspect --format '{{.Id}}' "$fixture_image")
docker image save --platform linux/amd64 "$fixture_image" | gzip -1n >"$root/update-assets/server-image.tar.gz"
docker image rm "$fixture_image"
printf '%s\n' "$next_version" >"$root/update-version/VERSION"
server_bundle="dlpsimple-server-linux-v$next_version.tar.gz"
tar --exclude='server/bin' --exclude='server/obj' --exclude='scripts/**/__pycache__' \
    -czf "$root/update-assets/$server_bundle" \
    -C "$root/update-version" VERSION \
    -C "$repo_root" install.sh deploy scripts server DEPLOYMENT.md docs/FILE-STORAGE.md LICENSE .dockerignore
printf '{"version":"%s","image":"ghcr.io/calleograph/dlpsimple-server@%s","schema":%s,"minimumServer":"%s"}\n' \
    "$next_version" "$test_digest" "$schema" "$base_version" >"$root/update-assets/server-release.json"
for key in release other-release; do
    openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:prime256v1 -out "$root/$key.key"
    openssl pkey -in "$root/$key.key" -pubout -out "$root/$key.pem"
done
(
    cd -- "$root/update-assets"
    openssl dgst -sha256 -sign "$root/release.key" -out server-release.json.sig server-release.json
    sha256sum "$server_bundle" server-image.tar.gz server-release.json server-release.json.sig >SHA256SUMS
    openssl dgst -sha256 -sign "$root/release.key" -out SHA256SUMS.sig SHA256SUMS
)
verified_image=$(scripts/install-release.sh "v$next_version" --verify-key "$root/release.pem" \
    --install-dir "$after/release-bundles" --assets-dir "$root/update-assets" --stage-only)
[[ "$verified_image" =~ ^sha256:[0-9a-f]{64}$ ]]
docker image rm "$fixture_image"

update_job=$(printf '{"operation":"update","releaseId":"v%s"}' "$next_version")
wrong_id=$(queue_job "$update_job")
if scripts/operations.sh "$after" "$root/operation-archives" "$root/passphrase" "$root/other-release.pem"; then
    fail "Обновление с чужим ключом неожиданно принято."
fi
check_job "$wrong_id" failed
[[ ! -e "$root/operation-archives/dlpsimple-$wrong_id.gpg" ]]
if docker image inspect "$fixture_image" >/dev/null 2>&1; then
    fail "Неверная подпись привела к загрузке образа."
fi
(
    load_instance "$after"
    [[ -z "$DLP_DATA_SUFFIX" && "$DLP_APP_VERSION" == "$base_version" && $(compose ps -q web) == "$original_web" ]]
)

start_epoch=$(date -u -d '+12 seconds' +%s)
scheduled=$(date -u -d "@$start_epoch" +%FT%TZ)
update_id=$(queue_job "$(printf '{"operation":"update","releaseId":"v%s","scheduledAt":"%s"}' "$next_version" "$scheduled")")
check_job "$update_id" scheduled
while (( $(date -u +%s) < start_epoch )); do sleep 1; done
scripts/operations.sh "$after" "$root/operation-archives" "$root/passphrase" "$root/release.pem"
check_job "$update_id" succeeded
operation_list | python3 -c '
import json
import sys

result = json.load(sys.stdin)
assert result["lastError"]["id"] == sys.argv[2] and result["lastError"]["stage"] == "verifying"
job = next(item for item in result["items"] if item["id"] == sys.argv[1])
assert job["scheduledAt"] is not None
assert [entry["stage"] for entry in job["log"]] == ["verifying", "backup", "restoring", "starting", "publishing", "completed"]
' "$update_id" "$wrong_id"
[[ -s "$root/operation-archives/dlpsimple-$update_id.gpg" ]]
(
    load_instance "$after"
    [[ "$DLP_APP_VERSION" == "$next_version" && "$DLP_SERVER_IMAGE" == "$verified_image" &&
        "$DLP_DATA_SUFFIX" == "_${update_id//-/}" ]]
    [[ $(docker inspect "$(compose ps -q web)" --format '{{index .Config.Labels "com.docker.compose.project.config_files"}}') == \
        "$(realpath "$after")/release-bundles/v$next_version/deploy/compose.yaml" ]]
    docker volume inspect "${DLP_PROJECT}_app" "${DLP_PROJECT}_postgres" >/dev/null
    [[ $(compose exec -T web cat /var/lib/dlpsimple/releases/fixture) == 'synthetic release fixture' ]]
    DLP_DATA_SUFFIX='' compose run --rm --no-deps -T archive -cf - -C /data releases/fixture |
        tar -xOf - releases/fixture | cmp - <(printf '%s' 'synthetic release fixture')
)
login 1
request "$after" "$after_port" -b "$root/cookies" "$origin/api/v1/session" |
    python3 -c 'import json, sys; data = json.load(sys.stdin); assert data["authenticated"] and data["organization"] == "Synthetic backup trial"'
request "$after" "$after_port" -b "$root/cookies" "$origin/api/v1/overview" |
    python3 -c 'import json, sys; assert json.load(sys.stdin)["version"] == sys.argv[1]' "$next_version"

change_id=$(queue_job '{"operation":"rollback"}')
scripts/operations.sh "$after" "$root/operation-archives" "$root/passphrase"
(
    load_instance "$after"
    [[ "$DLP_DATA_SUFFIX" == "_${change_id//-/}" && "$DLP_APP_VERSION" == "$base_version" ]]
    [[ $(compose exec -T web cat /var/lib/dlpsimple/releases/fixture) == 'synthetic release fixture' ]]
)
request "$after" "$after_port" -b "$root/cookies" "$origin/api/v1/session" |
    python3 -c 'import json, sys; assert json.load(sys.stdin)["authenticated"]'
check_job "$change_id" succeeded
printf 'Проверены HTTPS, копия, данные и TOTP после восстановления, расписание и журнал подписанного обновления %s → %s и откат.\n' \
    "$base_version" "$next_version"
