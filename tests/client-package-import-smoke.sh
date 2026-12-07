#!/usr/bin/env bash
set -euo pipefail
umask 077

root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
scratch=$(mktemp -d)
trap 'rm -rf -- "$scratch"' EXIT
mkdir "$scratch/instance" "$scratch/release"
printf 'DLP_PROJECT=dlpsimple-mixed-release-test\n' >"$scratch/instance/instance.env"
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 -out "$scratch/key.pem" 2>/dev/null
openssl pkey -in "$scratch/key.pem" -pubout -out "$scratch/public.pem"
(
    cd "$scratch/release"
    printf 'synthetic fixture; never executed\n' >DLPsimple-Setup-win-x64.exe
    printf '{"version":"0.1.0","minimumServer":"0.1.0"}\n' >server-release.json
    openssl dgst -sha256 -sign "$scratch/key.pem" -out server-release.json.sig server-release.json
    sha256sum DLPsimple-Setup-win-x64.exe server-release.json server-release.json.sig >SHA256SUMS
    openssl dgst -sha256 -sign "$scratch/key.pem" -out SHA256SUMS.sig SHA256SUMS
    printf '{"version":"0.2.0","minimumServer":"0.1.0"}\n' >server-release.json
    openssl dgst -sha256 -sign "$scratch/key.pem" -out server-release.json.sig server-release.json
)
if bash "$root/scripts/import-client-package.sh" "$scratch/instance" "$scratch/release" "$scratch/public.pem" \
    >"$scratch/output" 2>&1 ||
    ! grep -Fxq 'Контрольная сумма server-release.json не соответствует подписанному комплекту.' "$scratch/output"; then
    cat "$scratch/output" >&2
    exit 1
fi
printf 'DLPsimple: rejected a validly signed manifest from a different release.\n'
