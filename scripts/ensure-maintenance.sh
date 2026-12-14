#!/usr/bin/env bash
# Called after a verified first installation. Existing services remain operator-managed.
set -euo pipefail
umask 077

skip() {
    printf 'Помощник обслуживания пропущен. %s\n' "$1" >&2
    exit 0
}

state=/var/lib/dlpsimple
units=/etc/systemd/system
name=dlpsimple-maintenance
config=$state/maintenance
bundle=$(realpath -e -- "$(dirname -- "${BASH_SOURCE[0]}")/..")
[[ $EUID == 0 && "$bundle" =~ ^/opt/dlpsimple/v[0-9]+\.[0-9]+\.[0-9]+$ &&
    -x "$bundle/scripts/operations.sh" && -f "$state/instance.env" ]] || exit 1
[[ -d /run/systemd/system ]] || skip "На узле нет работающего systemd."
command -v gpg >/dev/null || skip "Для шифрования резервных копий требуется GnuPG."
for dir in /opt/dlpsimple "$bundle" "$state"; do
    [[ -d "$dir" && -O "$dir" && $(realpath -e -- "$dir") == "$dir" &&
        $(stat -c '%a' -- "$dir") == 700 ]] || exit 1
done
for unit in "$name.service" "$name.timer"; do
    [[ ! -e "$units/$unit" && ! -L "$units/$unit" && ! -d "$units/$unit.d" &&
       $(systemctl show "$unit" -p LoadState --value) == not-found ]] ||
        skip "Обнаружена существующая настройка $unit."
done

# A failed systemd start may be retried with the same public key. Preserve the
# original passphrase even if a backup has already been created.
if [[ -e "$config" || -L "$config" ]]; then
    if ! [[ ! -L "$config" && -O "$config" && $(stat -c '%a' "$config") == 700 &&
       -f "$config/managed" && ! -L "$config/managed" &&
       -d "$config/archives" && -O "$config/archives" && ! -L "$config/archives" &&
       $(stat -c '%a' "$config/archives") == 700 &&
       -s "$config/passphrase" && -f "$config/passphrase" && -O "$config/passphrase" &&
       ! -L "$config/passphrase" && $(stat -c '%a' "$config/passphrase") == 400 &&
       -f "$config/release.pem" && ! -L "$config/release.pem" ]] ||
        ! openssl pkey -pubin -in "$1" -pubout | cmp -s - "$config/release.pem"; then
        skip "Настройки помощника уже существуют."
    fi
else
    tmp=$(mktemp -d "$state/.maintenance.XXXXXX")
    trap 'rm -rf -- "$tmp"' EXIT
    mkdir -m 700 -- "$tmp/archives"
    openssl pkey -pubin -in "${1:?Укажите публичный ключ выпуска}" -pubout -out "$tmp/release.pem"
    openssl rand -hex 32 >"$tmp/passphrase"
    chmod 0400 "$tmp/passphrase"
    touch "$tmp/managed"
    mv -T --no-clobber "$tmp" "$config"
    [[ ! -e "$tmp" ]] || exit 1
    trap - EXIT
fi

# Publish without replacing any pre-existing file, even during concurrent setup.
work=$(mktemp -d "$units/.dlpsimple.XXXXXX")
cleanup() {
    if (( $? != 0 )); then
        for unit in "$name.service" "$name.timer"; do
            if [[ "$work/$unit" -ef "$units/$unit" ]]; then
                rm -f -- "$units/$unit"
            fi
        done
        systemctl daemon-reload || true
    fi
    rm -rf -- "$work"
}
trap cleanup EXIT

cat >"$work/$name.service" <<UNIT
[Unit]
Description=DLPsimple server maintenance
Requires=docker.service
After=docker.service

[Service]
Type=oneshot
UMask=0077
Environment=DLP_SERVER_MAINTENANCE_ONLY=1
ExecStart=$bundle/scripts/operations.sh $state $config/archives $config/passphrase $config/release.pem
UNIT
cat >"$work/$name.timer" <<UNIT
[Unit]
Description=Check queued DLPsimple server operations

[Timer]
OnActiveSec=15s
OnUnitInactiveSec=1min
AccuracySec=5s

[Install]
WantedBy=timers.target
UNIT
for unit in "$name.service" "$name.timer"; do
    chmod 0644 "$work/$unit"
    ln -T -- "$work/$unit" "$units/$unit"
done
systemctl daemon-reload
systemctl enable --now "$name.timer"
systemctl is-active --quiet "$name.timer"
printf 'Помощник обслуживания включён. Архивы хранятся в %s/archives. Сохраните %s/passphrase отдельно от архивов.\n' "$config" "$config"
