#!/usr/bin/env bash
set -euo pipefail
umask 022

if [ "$#" -ne 1 ] || [ -z "${1:-}" ]; then
    echo "Использование: build-linux-agent-package.sh <outdir>" >&2
    exit 2
fi

outdir=$1
script_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
repo_root=$(cd -- "$script_dir/../.." && pwd)
mkdir -p -- "$outdir"
outdir=$(cd -- "$outdir" && pwd)
cd -- "$repo_root"

python3_bin=$(command -v python3 || true)
[ -n "$python3_bin" ] || { echo "Не найден python3." >&2; exit 1; }

version=$(tr -d '[:space:]' < VERSION)
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "Некорректная версия в VERSION." >&2; exit 1; }
agent_version=$("$python3_bin" agent/unix/dlpsimple_agent.py version)
if [ "$agent_version" != "$version" ]; then
    echo "Версия агента ($agent_version) не совпадает с VERSION ($version)." >&2
    exit 1
fi

sources=(
    agent/unix/dlpsimple_agent.py
    agent/linux/dlpsimple_update.py
    agent/linux/preload.c
    agent/linux/agent-install.sh
    agent/linux/systemd/dlpsimple-agent.service
    agent/linux/systemd/dlpsimple-agent-update.service
    agent/linux/systemd/dlpsimple-agent-update.timer
)
for file in "${sources[@]}"; do
    [ -f "$file" ] || { echo "Не найден файл пакета: $file" >&2; exit 1; }
done

stage=$(mktemp -d)
trap 'rm -rf -- "$stage"' EXIT
root="$stage/dlpsimple-agent"
install -d -m 0755 "$root" "$root/systemd"
install -m 0644 VERSION "$root/VERSION"
install -m 0644 agent/unix/dlpsimple_agent.py "$root/dlpsimple_agent.py"
install -m 0644 agent/linux/dlpsimple_update.py "$root/dlpsimple_update.py"
install -m 0644 agent/linux/preload.c "$root/preload.c"
install -m 0755 agent/linux/agent-install.sh "$root/agent-install.sh"
install -m 0644 agent/linux/systemd/dlpsimple-agent.service "$root/systemd/dlpsimple-agent.service"
install -m 0644 agent/linux/systemd/dlpsimple-agent-update.service "$root/systemd/dlpsimple-agent-update.service"
install -m 0644 agent/linux/systemd/dlpsimple-agent-update.timer "$root/systemd/dlpsimple-agent-update.timer"

tar --format=gnu --sort=name --mtime=@0 --owner=0 --group=0 --numeric-owner \
    -cf - -C "$stage" dlpsimple-agent | gzip -n > "$outdir/DLPsimple-Agent-linux-x64.tar.gz"
echo "$outdir/DLPsimple-Agent-linux-x64.tar.gz"
