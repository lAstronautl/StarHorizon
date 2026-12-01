#!/usr/bin/env bash
# Installs the Mindustry bridge patch into a StarHorizon checkout.
#   Patches/MindustryBridge/apply.sh [path to StarHorizon]      (default: the repository this folder is in)
# It only adds files (ss14/ → same paths) and applies ss14.patch; remove.sh undoes exactly that.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
TARGET="$(cd "${1:-$HERE/../..}" && pwd)"
BASE="a65be10e4"
MANIFEST="$TARGET/.mindustry-bridge-installed"

die() { echo "apply.sh: $*" >&2; exit 1; }

[ -d "$TARGET/Content.Server" ] && [ -d "$TARGET/Resources" ] || die "$TARGET is not a StarHorizon checkout"
[ -e "$MANIFEST" ] && die "already installed (see $MANIFEST); run remove.sh first"

if git -C "$TARGET" rev-parse --git-dir >/dev/null 2>&1; then
    if ! git -C "$TARGET" merge-base --is-ancestor "$BASE" HEAD 2>/dev/null; then
        echo "apply.sh: warning: $TARGET does not contain StarHorizon $BASE, the version this patch was made for." >&2
    fi
fi

cd "$HERE/ss14"
mapfile -t FILES < <(find . -type f | sed 's|^\./||' | sort)

# Refuse to overwrite anything.
for f in "${FILES[@]}"; do
    [ -e "$TARGET/$f" ] && die "refusing to overwrite existing $f"
done

# Check the edits apply before changing anything.
if [ -s "$HERE/ss14.patch" ]; then
    (cd "$TARGET" && git apply --check "$HERE/ss14.patch") || die "ss14.patch does not apply to $TARGET"
fi

: > "$MANIFEST"
for f in "${FILES[@]}"; do
    mkdir -p "$TARGET/$(dirname "$f")"
    cp "$f" "$TARGET/$f"
    echo "$(sha256sum "$TARGET/$f" | cut -d' ' -f1)  $f" >> "$MANIFEST"
done

if [ -s "$HERE/ss14.patch" ]; then
    (cd "$TARGET" && git apply "$HERE/ss14.patch")
    echo "#patch ss14.patch" >> "$MANIFEST"
fi

echo "Installed ${#FILES[@]} files into $TARGET (manifest: $MANIFEST)."
echo "Next: build the server (dotnet build), build the Mindustry mod (see README.md) and set the mindustrybridge.* cvars."
