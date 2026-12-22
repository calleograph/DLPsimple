#!/usr/bin/env bash
set -euo pipefail
umask 077

root=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)
scratch=$(mktemp -d)
trap 'rm -rf -- "$scratch"' EXIT
mkdir "$scratch/instance" "$scratch/bin" "$scratch/releases"
printf 'DLP_PROJECT=dlpsimple-mixed-release-test\n' >"$scratch/instance/instance.env"
openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 -out "$scratch/key.pem" 2>/dev/null
openssl pkey -in "$scratch/key.pem" -pubout -out "$scratch/public.pem"

cat >"$scratch/bin/docker" <<'SH'
#!/usr/bin/env bash
set -euo pipefail
if [[ "${1:-}" == compose ]]; then shift; fi
if [[ "${1:-}" == version ]]; then exit 0; fi
while (( $# )); do
    case "$1" in
        exec) shift; break ;;
        *) shift ;;
    esac
done
[[ "${1:-}" == -T ]] || exit 1
shift
[[ "${1:-}" == web ]] || exit 1
shift
[[ "${1:-}" == sh && "${2:-}" == -euc ]] || exit 1
shift 2
script=$1
shift
if [[ -n "${FAKE_RELEASE_DIR:-}" ]]; then
    script=${script//\/var\/lib\/dlpsimple\/releases/$FAKE_RELEASE_DIR}
fi
exec sh -euc "$script" "$@"
SH
chmod 0755 "$scratch/bin/docker"
export PATH="$scratch/bin:$PATH"
export FAKE_RELEASE_DIR="$scratch/releases"

make_release() {
    local directory=$1 version=$2 windows_content=$3 with_linux=$4
    rm -rf -- "$directory"
    mkdir -p -- "$directory"
    printf '%s' "$windows_content" >"$directory/DLPsimple-Setup-win-x64.exe"
    if [[ "$with_linux" == 1 ]]; then
        printf 'linux-agent-%s' "$version" >"$directory/DLPsimple-Agent-linux-x64.tar.gz"
        openssl dgst -sha256 -sign "$scratch/key.pem" \
            -out "$directory/DLPsimple-Agent-linux-x64.tar.gz.sig" \
            "$directory/DLPsimple-Agent-linux-x64.tar.gz"
    fi
    printf '{"version":"%s","minimumServer":"0.1.0"}\n' "$version" >"$directory/server-release.json"
    openssl dgst -sha256 -sign "$scratch/key.pem" -out "$directory/server-release.json.sig" \
        "$directory/server-release.json"
    (
        cd -- "$directory"
        files=(DLPsimple-Setup-win-x64.exe server-release.json server-release.json.sig)
        if [[ "$with_linux" == 1 ]]; then
            files+=(DLPsimple-Agent-linux-x64.tar.gz)
        fi
        sha256sum "${files[@]}" >SHA256SUMS
        openssl dgst -sha256 -sign "$scratch/key.pem" -out SHA256SUMS.sig SHA256SUMS
    )
}

import_release() {
    bash "$root/scripts/import-client-package.sh" "$scratch/instance" "$1" "$scratch/public.pem"
}

make_release "$scratch/release-mismatch" 0.1.0 "mismatch-exe" 0
printf '{"version":"0.2.0","minimumServer":"0.1.0"}\n' >"$scratch/release-mismatch/server-release.json"
openssl dgst -sha256 -sign "$scratch/key.pem" -out "$scratch/release-mismatch/server-release.json.sig" \
    "$scratch/release-mismatch/server-release.json"
if import_release "$scratch/release-mismatch" >"$scratch/output" 2>&1 ||
    ! grep -Fxq 'Контрольная сумма server-release.json не соответствует подписанному комплекту.' "$scratch/output"; then
    cat "$scratch/output" >&2
    exit 1
fi

make_release "$scratch/release-020" 0.2.0 "windows-0.2.0" 0
import_release "$scratch/release-020" >"$scratch/output"
python3 - "$FAKE_RELEASE_DIR" <<'PY'
import hashlib
import json
import pathlib
import sys

directory = pathlib.Path(sys.argv[1])
catalog = json.loads((directory / "client-releases.json").read_text())
assert len(catalog) == 1 and catalog[0]["version"] == "0.2.0", catalog
entry = catalog[0]
assert entry["name"] == "DLPsimple-Setup-v0.2.0-win-x64.exe", entry
assert not any(key.startswith("linux") for key in entry), entry
assert (directory / entry["name"]).read_bytes() == b"windows-0.2.0"
PY

make_release "$scratch/release-030" 0.3.0 "windows-0.3.0" 1
import_release "$scratch/release-030" >"$scratch/output"
python3 - "$FAKE_RELEASE_DIR" "$scratch/release-030/DLPsimple-Agent-linux-x64.tar.gz.sig" <<'PY'
import base64
import hashlib
import json
import pathlib
import sys

directory = pathlib.Path(sys.argv[1])
signature = pathlib.Path(sys.argv[2]).read_bytes()
catalog = json.loads((directory / "client-releases.json").read_text())
assert len(catalog) == 1 and catalog[0]["version"] == "0.3.0", catalog
entry = catalog[0]
assert entry["linuxName"] == "DLPsimple-Agent-v0.3.0-linux-x64.tar.gz", entry
linux = directory / entry["linuxName"]
assert linux.is_file() and linux.read_bytes() == b"linux-agent-0.3.0"
assert entry["linuxSize"] == linux.stat().st_size
assert entry["linuxSha256"] == hashlib.sha256(linux.read_bytes()).hexdigest()
assert entry["linuxSignature"] == base64.b64encode(signature).decode()
assert (directory / "DLPsimple-Setup-v0.3.0-win-x64.exe").is_file()
assert not (directory / "DLPsimple-Setup-v0.2.0-win-x64.exe").exists()
PY

make_release "$scratch/release-010" 0.1.0 "windows-0.1.0" 1
if import_release "$scratch/release-010" >"$scratch/output" 2>&1 ||
    ! grep -q 'понижение до 0.1.0 запрещено' "$scratch/output"; then
    cat "$scratch/output" >&2
    exit 1
fi
python3 - "$FAKE_RELEASE_DIR" <<'PY'
import json
import pathlib
import sys

directory = pathlib.Path(sys.argv[1])
catalog = json.loads((directory / "client-releases.json").read_text())
assert len(catalog) == 1 and catalog[0]["version"] == "0.3.0", catalog
assert not (directory / "DLPsimple-Setup-v0.1.0-win-x64.exe").exists()
assert not (directory / "DLPsimple-Agent-v0.1.0-linux-x64.tar.gz").exists()
PY

make_release "$scratch/release-030-other" 0.3.0 "windows-0.3.0-other" 1
if import_release "$scratch/release-030-other" >"$scratch/output" 2>&1 ||
    ! grep -q 'Версия 0.3.0 уже установлена с другой сборкой' "$scratch/output"; then
    cat "$scratch/output" >&2
    exit 1
fi
python3 - "$FAKE_RELEASE_DIR" <<'PY'
import json
import pathlib
import sys

directory = pathlib.Path(sys.argv[1])
catalog = json.loads((directory / "client-releases.json").read_text())
assert len(catalog) == 1 and catalog[0]["version"] == "0.3.0", catalog
assert (directory / "DLPsimple-Setup-v0.3.0-win-x64.exe").read_bytes() == b"windows-0.3.0"
PY

import_release "$scratch/release-030" >"$scratch/output"
python3 - "$FAKE_RELEASE_DIR" <<'PY'
import json
import pathlib
import sys

directory = pathlib.Path(sys.argv[1])
catalog = json.loads((directory / "client-releases.json").read_text())
assert len(catalog) == 1 and catalog[0]["version"] == "0.3.0", catalog
assert (directory / "DLPsimple-Setup-v0.3.0-win-x64.exe").read_bytes() == b"windows-0.3.0"
assert (directory / "DLPsimple-Agent-v0.3.0-linux-x64.tar.gz").read_bytes() == b"linux-agent-0.3.0"
PY

make_release "$scratch/release-040" 0.4.0 "windows-0.4.0" 0
import_release "$scratch/release-040" >"$scratch/output"
python3 - "$FAKE_RELEASE_DIR" <<'PY'
import json
import pathlib
import sys

directory = pathlib.Path(sys.argv[1])
catalog = json.loads((directory / "client-releases.json").read_text())
assert len(catalog) == 1 and catalog[0]["version"] == "0.4.0", catalog
assert not any(key.startswith("linux") for key in catalog[0]), catalog
assert (directory / "DLPsimple-Setup-v0.4.0-win-x64.exe").is_file()
assert not (directory / "DLPsimple-Setup-v0.3.0-win-x64.exe").exists()
assert not (directory / "DLPsimple-Agent-v0.3.0-linux-x64.tar.gz").exists()
assert not list(directory.glob("DLPsimple-Agent-v*-linux-x64.tar.gz"))
PY

printf 'DLPsimple: release import validates Linux signature, blocks downgrade and cleans previous packages.\n'
