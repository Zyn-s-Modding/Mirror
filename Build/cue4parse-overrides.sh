#!/bin/bash
# Lists Mirror's CUE4Parse overrides (Build/CUE4Parse) against the pinned submodule.
#
#   bash Build/cue4parse-overrides.sh          one line per override: replaces / adds, and lines changed
#   bash Build/cue4parse-overrides.sh diff     the full diff of every override against upstream
#   bash Build/cue4parse-overrides.sh diff X   the diff of the overrides whose path contains X
#
# Run it after moving the submodule to a newer CUE4Parse: an override is a whole copy of the
# upstream file, so whatever upstream changed in that file has to be carried into the copy, and
# an override upstream now does the same as is one to delete.
set -euo pipefail

repo_root="$(cd "$(dirname "$0")/.." && pwd)"
overrides="$repo_root/Build/CUE4Parse"
upstream="$repo_root/Dependencies/CUE4Parse/CUE4Parse"
mode="${1:-list}"
filter="${2:-}"

if [[ ! -d "$upstream" ]]; then
    echo "CUE4Parse is not checked out. Run git submodule update --init --recursive." >&2
    exit 1
fi

echo "CUE4Parse at $(git -C "$repo_root/Dependencies/CUE4Parse" rev-parse --short HEAD 2>/dev/null || echo unknown)"

while IFS= read -r file; do
    relative="${file#"$overrides"/}"
    [[ -n "$filter" && "$relative" != *"$filter"* ]] && continue

    if [[ ! -f "$upstream/$relative" ]]; then
        echo "adds      $relative"
        continue
    fi

    if [[ "$mode" == diff ]]; then
        diff -u --label "upstream/$relative" --label "mirror/$relative" "$upstream/$relative" "$file" || true
    else
        changed="$(diff "$upstream/$relative" "$file" | grep -c '^[<>]' || true)"
        echo "replaces  $relative ($changed lines differ)"
    fi
done < <(find "$overrides" -name '*.cs' -type f | sort)
