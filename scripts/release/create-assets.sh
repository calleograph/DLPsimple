#!/usr/bin/env bash
set -euo pipefail
umask 077

image=${1:?Укажите неизменяемую ссылку на образ GHCR.}
out=${2:?Укажите каталог релизных файлов.}
version=$(git show HEAD:VERSION)
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]
[[ "$image" =~ ^ghcr\.io/calleograph/dlpsimple-server@sha256:[0-9a-f]{64}$ ]]
: "${DLP_RELEASE_SIGNING_KEY_PEM:?Настройте секрет ключа подписи манифеста.}"

mkdir -p -- "$out"
key=$(mktemp)
trap 'rm -f -- "$key" "$key.pub"' EXIT
printf '%s\n' "$DLP_RELEASE_SIGNING_KEY_PEM" >"$key"
unset DLP_RELEASE_SIGNING_KEY_PEM
openssl pkey -in "$key" -passin pass: -check -noout >/dev/null

schema=$(git ls-tree -r --name-only HEAD server/Sql |
    awk '/^server\/Sql\/[[:digit:]][[:digit:]][[:digit:]]\.sql$/ {count++} END {print count+0}')
[[ "$schema" -gt 0 ]]

jq -n --arg version "$version" --arg image "$image" --argjson schema "$schema" \
    '{version: $version, image: $image, schema: $schema, minimumServer: "0.1.0"}' >"$out/server-release.json"
openssl dgst -sha256 -sign "$key" -passin pass: -out "$out/server-release.json.sig" "$out/server-release.json"

bundle="dlpsimple-server-linux-v$version.tar.gz"
git archive --format=tar HEAD -- \
    install.sh deploy scripts server VERSION .dockerignore DEPLOYMENT.md docs/FILE-STORAGE.md LICENSE |
    gzip -n >"$out/$bundle"
git show HEAD:scripts/install-release.sh >"$out/install-release.sh"
chmod 0755 "$out/install-release.sh"

linux_agent="DLPsimple-Agent-linux-x64.tar.gz"
scripts/release/build-linux-agent-package.sh "$out"
[[ "$(tar -xOzf "$out/$linux_agent" dlpsimple-agent/VERSION)" == "$version" ]]
openssl dgst -sha256 -sign "$key" -passin pass: -out "$out/$linux_agent.sig" "$out/$linux_agent"

(
    cd -- "$out"
    files=("$bundle" server-image.tar.gz install-release.sh server-release.json server-release.json.sig DLPsimple-Setup-win-x64.exe
        "$linux_agent" "$linux_agent.sig" server.spdx.json windows.spdx.json)
    if [[ -f DLPsimple-Agent-win-x64.msi ]]; then
        files+=(DLPsimple-Agent-win-x64.msi)
    fi
    if [[ -f DLPsimple-InstallerTool-win-x64.exe ]]; then
        files+=(DLPsimple-InstallerTool-win-x64.exe)
    fi
    if [[ -f dlpsimple-test-signer.cer ]]; then
        files+=(dlpsimple-test-signer.cer)
    fi
    sha256sum "${files[@]}" > SHA256SUMS
    openssl dgst -sha256 -sign "$key" -passin pass: -out SHA256SUMS.sig SHA256SUMS
    sha256sum -c SHA256SUMS
    openssl pkey -in "$key" -passin pass: -pubout -out "$key.pub"
    openssl dgst -sha256 -verify "$key.pub" -signature server-release.json.sig server-release.json
    openssl dgst -sha256 -verify "$key.pub" -signature SHA256SUMS.sig SHA256SUMS
    openssl dgst -sha256 -verify "$key.pub" -signature "$linux_agent.sig" "$linux_agent"
)
