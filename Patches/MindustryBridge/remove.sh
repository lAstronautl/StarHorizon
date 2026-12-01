#!/usr/bin/env bash
# Removes exactly what apply.sh installed.
#   Patches/MindustryBridge/remove.sh [path to StarHorizon]
# Files changed after installation are kept and listed, so local edits aren't lost.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
TARGET="$(cd "${1:-$HERE/../..}" && pwd)"
MANIFEST="$TARGET/.mindustry-bridge-installed"

[ -f "$MANIFEST" ] || { echo "remove.sh: nothing installed in $TARGET" >&2; exit 1; }

kept=0
while IFS= read -r line; do
    case "$line" in
        "#patch "*)
            (cd "$TARGET" && git apply -R "$HERE/${line#\#patch }") || echo "remove.sh: could not revert ${line#\#patch }; revert it by hand" >&2
            continue;;
    esac
    hash="${line%%  *}"; f="${line#*  }"
    [ -f "$TARGET/$f" ] || continue
    if [ "$(sha256sum "$TARGET/$f" | cut -d' ' -f1)" = "$hash" ]; then
        rm "$TARGET/$f"
        dir="$(dirname "$TARGET/$f")"
        while [ "$dir" != "$TARGET" ] && rmdir "$dir" 2>/dev/null; do dir="$(dirname "$dir")"; done
    else
        echo "remove.sh: kept $f (changed since installation)" >&2
        kept=$((kept + 1))
    fi
done < "$MANIFEST"

rm "$MANIFEST"
echo "Removed the Mindustry bridge from $TARGET${kept:+ ($kept changed files kept)}."
