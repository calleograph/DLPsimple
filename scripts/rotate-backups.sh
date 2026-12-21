#!/usr/bin/env bash
set -euo pipefail

# shellcheck source=scripts/deployment-common.sh
source "$(dirname -- "${BASH_SOURCE[0]}")/deployment-common.sh"

[[ $# == 2 || $# == 3 ]] ||
    fail "Использование: $0 КАТАЛОГ KEEP [ИСКЛЮЧИТЬ_ИМЯ]"
dir=$1
keep=$2
exclude=${3:-}
[[ -d "$dir" ]] || fail "Каталог резервных копий не найден: $dir"
[[ "$keep" =~ ^[0-9]{1,3}$ ]] || fail "Число сохраняемых копий должно быть целым от 1 до 365."
keep=$((10#$keep))
(( keep >= 1 && keep <= 365 )) || fail "Число сохраняемых копий должно быть целым от 1 до 365."
if [[ -n "$exclude" ]]; then
    if [[ "$exclude" == */* || "$exclude" == . || "$exclude" == .. ||
        "$exclude" == *$'\n'* || "$exclude" == *$'\r'* ]]; then
        fail "Некорректное имя исключаемой копии."
    fi
fi

mapfile -d '' -t stale < <(
    while IFS= read -r -d '' entry; do
        mtime=${entry%%$'\t'*}
        path=${entry#*$'\t'}
        name=${path##*/}
        if [[ "$name" == "$exclude" ]]; then
            continue
        fi
        printf '%s\t%s\0' "$mtime" "$path"
    done < <(find "$dir" -maxdepth 1 -type f -name 'dlpsimple-*.gpg' -printf '%T@\t%p\0') |
        sort -z -t $'\t' -k1,1gr |
        tail -z -n +$((keep + 1)) |
        cut -z -f2-
)

count=0
for path in "${stale[@]}"; do
    if [[ -z "$path" ]]; then
        continue
    fi
    rm -f -- "$path"
    count=$((count + 1))
done
printf 'Удалено старых копий: %d\n' "$count"
