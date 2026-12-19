#!/usr/bin/env bash
set -euo pipefail
# Host-side retention for release installations created by install.sh.
# Usage: prune-host-artifacts.sh [ОПТ_КАТАЛОГ=/opt/dlpsimple] [КАТАЛОГ_БЭКАПОВ=/secure/dlp-backups]
opt_dir=${1:-/opt/dlpsimple}
backup_dir=${2:-/secure/dlp-backups}
keep_opt=${DLP_KEEP_OPT_VERSIONS:-2}
keep_backups=${DLP_KEEP_BACKUPS:-4}
keep_images=${DLP_KEEP_SERVER_IMAGES:-2}
[[ "$keep_opt" =~ ^[0-9]+$ ]] && (( keep_opt >= 1 )) || keep_opt=2
[[ "$keep_backups" =~ ^[0-9]+$ ]] && (( keep_backups >= 2 )) || keep_backups=4
[[ "$keep_images" =~ ^[0-9]+$ ]] && (( keep_images >= 1 )) || keep_images=2
current_version=$(sed -n 's/^DLP_APP_VERSION=//p' /var/lib/dlpsimple/release.env 2>/dev/null || true)
if [[ -d "$opt_dir" ]]; then
    mapfile -t old_versions < <(
        find "$opt_dir" -mindepth 1 -maxdepth 1 -type d -name 'v*' -printf '%T@ %p\n' |
            sort -rn | tail -n +$((keep_opt + 1)) | cut -d' ' -f2-
    )
    for version in "${old_versions[@]}"; do
        [[ -n "$version" ]] || continue
        [[ "${version##*/}" != "v$current_version" ]] || continue
        rm -rf -- "$version"
    done
fi
if [[ -d "$backup_dir" ]]; then
    mapfile -t old_backups < <(
        find "$backup_dir" -maxdepth 1 -type f -name 'dlpsimple-*.gpg' -printf '%T@ %p\n' |
            sort -rn | tail -n +$((keep_backups + 1)) | cut -d' ' -f2-
    )
    for backup in "${old_backups[@]}"; do
        [[ -n "$backup" ]] && rm -f -- "$backup"
    done
fi
if command -v docker >/dev/null 2>&1; then
    current_image=$(docker inspect -f '{{.Image}}' dlpsimple-web-1 2>/dev/null || true)
    kept=0
    while IFS=$'\t' read -r created tag id; do
        [[ -n "$tag" ]] || continue
        if [[ -n "$current_image" && "$id" == "$current_image" ]]; then
            kept=$((kept + 1))
            continue
        fi
        if (( kept < keep_images )); then
            kept=$((kept + 1))
            continue
        fi
        docker rmi "$tag" >/dev/null 2>&1 || true
    done < <(
        docker images --format '{{.CreatedAt}}\t{{.Repository}}:{{.Tag}}\t{{.ID}}' |
            awk -F'\t' '$2 ~ /^ghcr\.io\/calleograph\/dlpsimple-server:/ {print}' |
            sort -r
    )
    docker image prune -f >/dev/null 2>&1 || true
fi
df -h / | tail -n 1
