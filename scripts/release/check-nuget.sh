#!/usr/bin/env bash
set -euo pipefail

for project in "$@"; do
    dotnet list "$project" package --vulnerable --include-transitive --format json |
        jq -e '[
          .projects[].frameworks[]? |
          (.topLevelPackages[]?, .transitivePackages[]?) |
          select((.vulnerabilities // []) | length > 0) |
          {id, resolvedVersion, vulnerabilities}
        ] | if length == 0 then {vulnerablePackages: 0} else error(tojson) end'
done
