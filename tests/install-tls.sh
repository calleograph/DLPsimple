#!/usr/bin/env bash
set -euo pipefail
umask 077
cd "$(dirname "$0")/.."
root=$(mktemp -d)
trap 'rm -rf -- "$root"' EXIT
# Isolate installer validation from the host Docker daemon.
docker() {
    case "$1 $2" in
        "info --format") echo 'linux 2 2147483648' ;;
        "compose version"|"ps -aq"|"network ls"|"volume ls") return 0 ;;
        *) return 1 ;;
    esac
}
export -f docker
for name in primary other; do
    openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -noenc \
        -subj /CN=fixture.test -addext subjectAltName=DNS:fixture.test -days 1 \
        -keyout "$root/$name.key" -out "$root/$name.pem" 2>/dev/null
done
args=(--prepare-only --project "tls-check-$(openssl rand -hex 5)" --state-dir "$root/state"
      --public-origin https://fixture.test:51981 --cert "$root/primary.pem" --key "$root/primary.key")
if ./install.sh "${args[@]}" --ca "$root/other.pem" >"$root/log" 2>&1; then
    echo 'Установщик принял чужой центр сертификации.' >&2
    exit 1
fi
grep -q 'цепочку доверия' "$root/log" || { cat "$root/log"; exit 1; }
[[ ! -e "$root/state" ]]
./install.sh "${args[@]}" --ca "$root/primary.pem"
[[ -s "$root/state/instance.env" ]]
