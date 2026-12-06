#!/usr/bin/env bash
set -euo pipefail
umask 077

# shellcheck source=scripts/deployment-common.sh
source "$(dirname -- "${BASH_SOURCE[0]}")/../deployment-common.sh"

image=${1:-dlpsimple-server:ci}
[[ "$image" =~ ^[a-zA-Z0-9._:/@-]+$ ]] || fail 'Некорректное имя тестового образа.'
docker image inspect "$image" >/dev/null
for dependency in postgres:17 caddy:2-alpine; do
    if ! docker image inspect "$dependency" >/dev/null 2>&1; then
        docker pull "$dependency"
    fi
done

root=$(mktemp -d)
state="$root/instance"
cleanup() {
    local status=$?
    trap - EXIT
    if [[ -f "$state/instance.env" ]]; then
        (
            load_instance "$state"
            if (( status != 0 )); then
                compose logs --tail 40 >&2
            fi
            compose --profile maintenance down --volumes
        ) || status=1
    fi
    rm -rf -- "$root"
    exit "$status"
}
trap cleanup EXIT

port=$(python3 - <<'PY'
import socket
with socket.socket() as listener:
    listener.bind(("127.0.0.1", 0))
    print(listener.getsockname()[1])
PY
)
cd -- "$repo_root"
./install.sh --state-dir "$state" --project "dlpsimple-api-$(openssl rand -hex 5)" \
    --public-origin https://dlp.test --port "$port" --self-signed --server-image "$image"

python3 tests/server-smoke.py --origin https://dlp.test --ca "$state/tls-ca.pem" \
    --bootstrap "$state/secrets/bootstrap_token" --connect-to "dlp.test:443:127.0.0.1:$port"
