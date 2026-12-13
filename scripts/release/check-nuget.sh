#!/usr/bin/env bash
set -euo pipefail

for project in "$@"; do
    for attempt in 1 2 3; do
        report=$(mktemp)
        if dotnet list "$project" package --vulnerable --include-transitive --format json >"$report" &&
            jq empty "$report" 2>/dev/null; then
            if jq -e '[
              .projects[].frameworks[]? |
              (.topLevelPackages[]?, .transitivePackages[]?) |
              select((.vulnerabilities // []) | length > 0) |
              {id, resolvedVersion, vulnerabilities}
            ] | if length == 0 then {vulnerablePackages: 0} else error(tojson) end' "$report"; then
                rm -f -- "$report"
                break
            else
                status=$?
                rm -f -- "$report"
                exit "$status"
            fi
        fi
        status=$?
        printf 'NuGet audit attempt %d failed for %s:\n' "$attempt" "$project" >&2
        head -c 1000 "$report" >&2 || true
        printf '\n' >&2
        rm -f -- "$report"
        if (( attempt == 3 )); then
            exit "${status:-1}"
        fi
        sleep $(( attempt * 5 ))
    done
done
