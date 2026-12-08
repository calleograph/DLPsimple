#!/usr/bin/env bash
set -euo pipefail
umask 077

repository=$1
handoff=$2
release=$3
tag=v0.4.0
base="https://github.com/calleograph/DLPsimple/releases/download/$tag"

kernel=$(uname -r)
[[ $kernel == *microsoft-standard-WSL2* ]]
printf 'Linux kernel used by PostgreSQL and DLPsimple: %s\n' "$kernel"
export DEBIAN_FRONTEND=noninteractive
apt-get update -qq
apt-get install -y -qq --no-install-recommends ca-certificates curl openssl python3 docker.io docker-compose-v2 iproute2 kmod >/root/dlp-apt.log
nohup dockerd >/root/dlp-docker.log 2>&1 </dev/null &
for attempt in {1..30}; do
    if docker info >/dev/null 2>&1; then break; fi
    sleep 1
done
if ! docker info >/dev/null 2>&1; then
    tail -30 /root/dlp-docker.log >&2
    exit 1
fi

for name in SHA256SUMS SHA256SUMS.sig server-release.json server-release.json.sig "dlpsimple-server-linux-$tag.tar.gz" server-image.tar.gz DLPsimple-Setup-win-x64.exe dlpsimple-test-signer.cer; do
    curl -fsSL --proto '=https' --proto-redir '=https' --max-time 300 --retry 2 -o "$release/$name" "$base/$name"
done
(
    cd -- "$release"
    openssl dgst -sha256 -verify "$repository/keys/test-release-signing.pub" -signature SHA256SUMS.sig SHA256SUMS
    grep -E ' (DLPsimple-Setup-win-x64.exe|dlpsimple-test-signer.cer)$' SHA256SUMS | sha256sum --strict -c -
)
docker pull postgres:17
docker pull caddy:2-alpine
bash "$repository/scripts/install-release.sh" "$tag" \
    --verify-key "$repository/keys/test-release-signing.pub" --install-dir /root/dlp-releases --assets-dir "$release" -- \
    --state-dir /root/dlp-state --project dlpdirect --public-origin https://dlp.test:18443 --self-signed
openssl x509 -in /root/dlp-state/tls-ca.pem -outform DER -out "$handoff/linux-ca.cer"
cp /root/dlp-state/tls-ca.pem "$handoff/linux-ca.pem"
cp /root/dlp-state/secrets/bootstrap_token "$handoff/bootstrap"
