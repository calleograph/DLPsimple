#!/usr/bin/env bash
set -euo pipefail
umask 077

tag=v0.4.0
base="https://github.com/calleograph/DLPsimple/releases/download/$tag"

if [[ ${1:-} == prepare ]]; then
    payload=$2
    mkdir -p -- "$payload"
    ubuntu_name=ubuntu-base-24.04.5-base-amd64.tar.gz
    ubuntu_sha=e77b6f10c2590cef872b33ee9f635a0e3fd1f57fb074c0e52b5c7f56147a0c86
    ubuntu_url=https://cdimage.ubuntu.com/ubuntu-base/releases/24.04/release
    ubuntu_package=$(mktemp)
    fixture_name=dlp-direct-ubuntu-prepare
    trap 'docker rm -f "$fixture_name" >/dev/null 2>&1 || true; unlink "$ubuntu_package"' EXIT
    curl -fsSL --proto '=https' --proto-redir '=https' --max-time 120 --retry 2 -o "$ubuntu_package" "$ubuntu_url/$ubuntu_name"
    printf '%s  %s\n' "$ubuntu_sha" "$ubuntu_package" | sha256sum --strict -c -
    docker import "$ubuntu_package" dlp-direct-ubuntu-base
    docker run --name "$fixture_name" dlp-direct-ubuntu-base bash -euc '
        export DEBIAN_FRONTEND=noninteractive
        apt-get update -qq
        apt-get install -y -qq --no-install-recommends ca-certificates curl openssl python3 docker.io docker-compose-v2 iproute2 kmod
        apt-get clean
    '
    docker export "$fixture_name" | gzip -1 >"$payload/linux-docker-rootfs.tar.gz"
    docker pull postgres:17
    docker pull caddy:2-alpine
    docker image save postgres:17 caddy:2-alpine | gzip -1 >"$payload/dependencies.tar.gz"
    for name in SHA256SUMS SHA256SUMS.sig server-release.json server-release.json.sig "dlpsimple-server-linux-$tag.tar.gz" server-image.tar.gz DLPsimple-Setup-win-x64.exe dlpsimple-test-signer.cer; do
        curl -fsSL --proto '=https' --proto-redir '=https' --max-time 300 --retry 2 -o "$payload/$name" "$base/$name"
    done
    exit 0
fi

repository=$1
handoff=$2
release=$3
kernel=$(uname -r)
[[ $kernel == *microsoft-standard-WSL2* ]]
printf 'Linux kernel used by PostgreSQL and DLPsimple: %s\n' "$kernel"
nohup dockerd >/root/dlp-docker.log 2>&1 </dev/null &
for _ in {1..30}; do
    if docker info >/dev/null 2>&1; then break; fi
    sleep 1
done
if ! docker info >/dev/null 2>&1; then
    tail -30 /root/dlp-docker.log >&2
    exit 1
fi

printf 'Verifying published baseline %s\n' "$tag"
(
    cd -- "$release"
    openssl dgst -sha256 -verify "$repository/keys/test-release-signing.pub" -signature SHA256SUMS.sig SHA256SUMS
    grep -E ' (DLPsimple-Setup-win-x64.exe|dlpsimple-test-signer.cer)$' SHA256SUMS | sha256sum --strict -c -
)
docker image load -i "$release/dependencies.tar.gz"
bash "$repository/scripts/install-release.sh" "$tag" \
    --verify-key "$repository/keys/test-release-signing.pub" --install-dir /root/dlp-releases --assets-dir "$release" -- \
    --state-dir /root/dlp-state --project dlpdirect --public-origin https://dlp.test:18443 --self-signed
openssl x509 -in /root/dlp-state/tls-ca.pem -outform DER -out "$handoff/linux-ca.cer"
cp /root/dlp-state/tls-ca.pem "$handoff/linux-ca.pem"
cp /root/dlp-state/secrets/bootstrap_token "$handoff/bootstrap"
