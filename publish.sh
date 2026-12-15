#!/usr/bin/env bash
# Builds all Avalonia/WinLinux CefGlue.Next NuGet packages and saves them into
# Nuget/output/<YYYYMMDD>_<HHMM>/ without renaming the .nupkg files. head.txt in that
# folder lists the commits since the previous build.
#
#   ./publish.sh                      # Release
#   CONFIGURATION=Debug ./publish.sh
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

UNAME_S="$(uname -s)"
case "$UNAME_S" in
    Linux*|MINGW*|MSYS*|CYGWIN*)
        ;;
    *)
        echo "Unsupported OS: $UNAME_S (this fork supports Avalonia on Windows and Linux x64 only)" >&2
        exit 1
        ;;
esac

CONFIGURATION="${CONFIGURATION:-Release}"
VERSION="$(sed -n 's/.*"cefglue_version"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$ROOT_DIR/cef-version.json" | head -n 1 | tr -d '\r[:space:]')"
if [[ -z "$VERSION" ]]; then
    echo "Error: could not read cefglue_version from $ROOT_DIR/cef-version.json" >&2
    exit 1
fi

OUTPUT_DIR="$ROOT_DIR/Nuget/output"
TIMESTAMP="$(date +%Y%m%d_%H%M)"
RELEASE_DIR="$OUTPUT_DIR/$TIMESTAMP"
PACKAGE_IDS=(
    "CefGlue.Next.Core"
    "CefGlue.Next.Common.Shared"
    "CefGlue.Next.BrowserProcess.Core"
    "CefGlue.Next.Common"
    "CefGlue.Next.Avalonia"
)

# write_head <release dir> <commit> <previous build name> <previous commit, or empty>
write_head() {
    local git=(git -C "$ROOT_DIR")
    {
        "${git[@]}" log -1 --format='commit: %H%nsubject: %s' "$2"
        echo
        if [[ -n "$4" ]] && "${git[@]}" merge-base --is-ancestor "$4" "$2" 2>/dev/null; then
            echo "previous: $3 ($("${git[@]}" rev-parse --short "$4"))"
            echo "commits since previous build: $("${git[@]}" rev-list --count --no-merges "$4..$2")"
            "${git[@]}" log --no-merges --date=short --format='- %h %ad [%an] %s' "$4..$2"
        else
            echo "previous: none found in the history of this commit"
        fi
    } > "$1/head.txt"
}

# The newest earlier release folder. Names sort by date.
PREVIOUS_DIR=""
for file in "$OUTPUT_DIR"/*/head.txt; do
    if [[ -f "$file" && "$(dirname "$file")" != "$RELEASE_DIR" ]]; then
        PREVIOUS_DIR="$(dirname "$file")"
    fi
done
PREVIOUS_COMMIT=""
if [[ -n "$PREVIOUS_DIR" ]]; then
    PREVIOUS_COMMIT="$(sed -n 's/^commit: //p' "$PREVIOUS_DIR/head.txt" | tr -d '\r')"
fi

echo "Packing: Configuration=$CONFIGURATION, Version=$VERSION -> $RELEASE_DIR"

# Remove any .nupkg files directly under Nuget/output before building (timestamped subfolders are kept).
rm -f "$OUTPUT_DIR"/*.nupkg

# Building CefGlue.Avalonia builds and packs all five packages into Nuget/output.
dotnet build "$ROOT_DIR/CefGlue.Avalonia/CefGlue.Avalonia.csproj" \
    -c "$CONFIGURATION" \
    --no-incremental

mkdir -p "$RELEASE_DIR"
FINAL_PACKAGES=()

for id in "${PACKAGE_IDS[@]}"; do
    src="$OUTPUT_DIR/$id.$VERSION.nupkg"
    if [[ ! -f "$src" ]]; then
        echo "Error: package not created: $src" >&2
        exit 1
    fi
    dst="$RELEASE_DIR/$id.$VERSION.nupkg"
    mv -f "$src" "$dst"
    FINAL_PACKAGES+=("$dst")
done

HEAD_FILE="$RELEASE_DIR/head.txt"
write_head "$RELEASE_DIR" HEAD "$(basename "$PREVIOUS_DIR")" "$PREVIOUS_COMMIT"

echo "Packages ($RELEASE_DIR):"
ls -lh "${FINAL_PACKAGES[@]}" "$HEAD_FILE"
cat "$HEAD_FILE"
