#!/usr/bin/env bash
# Downloads the LGPL FFmpeg build from BtbN for Linux x64 to ./ffmpeg. gyan.dev publishes Windows builds only. The demo build copies it next to the app.
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
# shortcut: BtbN drops old release branches from "latest", bump 9.1 when it returns 404
ARCHIVE="ffmpeg-n9.1-latest-linux64-lgpl-9.1.tar.xz"
BASE_URL="https://github.com/BtbN/FFmpeg-Builds/releases/download/latest"

if [[ "$(uname -s)-$(uname -m)" != "Linux-x86_64" ]]; then
    echo "This script supports Linux x64 only. On Windows, run download_ffmpeg.bat." >&2
    exit 1
fi

WORK_DIR="$(mktemp -d)"
trap 'rm -rf "$WORK_DIR"' EXIT
cd "$WORK_DIR"

echo "Downloading $ARCHIVE..."
curl -fL --retry 3 -o "$ARCHIVE" "$BASE_URL/$ARCHIVE"
curl -fsSL --retry 3 -o checksums.sha256 "$BASE_URL/checksums.sha256"
grep -F "  $ARCHIVE" checksums.sha256 | sha256sum -c -

tar -xJf "$ARCHIVE" --strip-components=2 "${ARCHIVE%.tar.xz}/bin/ffmpeg"
./ffmpeg -version | head -n 1
mv -f ffmpeg "$ROOT_DIR/ffmpeg"

echo "Saved: $ROOT_DIR/ffmpeg"
echo "Rebuild the demo to use it: ./run_demo.sh, then answer y."
