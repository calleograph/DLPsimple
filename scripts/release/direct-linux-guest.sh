#!/usr/bin/env bash
set -euo pipefail
umask 077

kernel=$(uname -r)
[[ $kernel == *microsoft-standard-WSL2* ]]
printf 'Linux kernel used by PostgreSQL and DLPsimple: %s\n' "$kernel"
if [[ $1 == runtime ]]; then
    export DEBIAN_FRONTEND=noninteractive
    printf 'Installing the Linux container runtime\n'
    apt=(apt-get -o Acquire::Retries=2 -o Acquire::http::Timeout=15 -o Acquire::https::Timeout=15)
    timeout 120 "${apt[@]}" update -qq
    if ! timeout 180 "${apt[@]}" install -y -qq --no-install-recommends ca-certificates curl openssl python3 docker.io docker-compose-v2 iproute2 kmod >/root/dlp-apt.log; then
        tail -30 /root/dlp-apt.log >&2
        exit 1
    fi
    exit 0
fi

repository=$1
handoff=$2
release=$3
candidate_commit=${4:-}
tag=v0.4.0
base="https://github.com/calleograph/DLPsimple/releases/download/$tag"
for _ in {1..30}; do
    if docker info >/dev/null 2>&1; then break; fi
    sleep 1
done
if ! docker info >/dev/null 2>&1; then
    tail -30 "$handoff/linux-docker.err" >&2
    exit 1
fi

docker pull postgres:17
docker pull caddy:2-alpine
if [[ -n "$candidate_commit" ]]; then
    [[ $candidate_commit =~ ^[0-9a-f]{40}$ ]]
    image=dlpsimple:direct-candidate
    docker build --build-arg "DLP_COMMIT=$candidate_commit" -f "$repository/server/Dockerfile" -t "$image" "$repository"
    bash "$repository/install.sh" --server-image "$image" --state-dir /root/dlp-state \
        --project dlpdirect --public-origin https://dlp.test:18443 --self-signed
else
    printf 'Downloading published baseline %s\n' "$tag"
    for name in SHA256SUMS SHA256SUMS.sig server-release.json server-release.json.sig "dlpsimple-server-linux-$tag.tar.gz" server-image.tar.gz DLPsimple-Setup-win-x64.exe dlpsimple-test-signer.cer; do
        curl -fsSL --proto '=https' --proto-redir '=https' --max-time 300 --retry 2 -o "$release/$name" "$base/$name"
    done
    (
        cd -- "$release"
        openssl dgst -sha256 -verify "$repository/keys/test-release-signing.pub" -signature SHA256SUMS.sig SHA256SUMS
        grep -E ' (DLPsimple-Setup-win-x64.exe|dlpsimple-test-signer.cer)$' SHA256SUMS | sha256sum --strict -c -
    )
    bash "$repository/scripts/install-release.sh" "$tag" \
        --verify-key "$repository/keys/test-release-signing.pub" --install-dir /root/dlp-releases --assets-dir "$release" -- \
        --state-dir /root/dlp-state --project dlpdirect --public-origin https://dlp.test:18443 --self-signed
fi
openssl x509 -in /root/dlp-state/tls-ca.pem -outform DER -out "$handoff/linux-ca.cer"
cp /root/dlp-state/tls-ca.pem "$handoff/linux-ca.pem"
cp /root/dlp-state/secrets/bootstrap_token "$handoff/bootstrap"
printf 'Linux launch completed and generated a TLS certificate\n'
