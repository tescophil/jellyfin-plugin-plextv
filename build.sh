#!/usr/bin/env bash
# Builds the plugin and packages it for Jellyfin.
# Needs the .NET 10 SDK (https://dotnet.microsoft.com/download).
# Usage: ./build.sh [version] [jellyfin]   e.g. ./build.sh 1.1.2.12 12   or   ./build.sh 1.1.2.11 10.11
# The second argument picks the Jellyfin line to build for: 12 (default, .NET 10) or 10.11 (.NET 9).
set -euo pipefail
cd "$(dirname "$0")"

VERSION="${1:-1.0.0.0}"
JELLYFIN="${2:-12}"
case "$JELLYFIN" in
    12)    ABI="12.0.0.0" ;;
    10.11) ABI="10.11.0.0" ;;
    *) echo "Unknown Jellyfin line '$JELLYFIN' (use 12 or 10.11)"; exit 1 ;;
esac
OUT="dist/Plex_TV_${VERSION}"
rm -rf "$OUT" "$OUT-build" "dist/plex-tv_${VERSION}.zip"
mkdir -p "$OUT"

dotnet publish Jellyfin.Plugin.PlexTV/Jellyfin.Plugin.PlexTV.csproj -c Release \
    -p:JellyfinTarget="$JELLYFIN" -p:AssemblyVersion="$VERSION" -p:FileVersion="$VERSION" -o "$OUT-build"
cp "$OUT-build/Jellyfin.Plugin.PlexTV.dll" "$OUT/"
rm -rf "$OUT-build"
cp assets/logo.png "$OUT/logo.png"

# meta.json lets Jellyfin show the logo on the Plugins page.
cat > "$OUT/meta.json" <<JSON
{
  "category": "LiveTV",
  "guid": "0aaedbbe-a4fa-407d-b087-9eee7d54ffd6",
  "name": "Plex TV",
  "description": "Fetches Plex's free live TV channels and guide inside Jellyfin, serves the M3U/XMLTV, repackages each stream so Jellyfin records natively, hides channels that are not really streaming video, and leaves out channels your other tuners already have.",
  "overview": "Plex's free live TV channels and guide for Live TV, with stream health checks and a duplicate check.",
  "owner": "tescophil",
  "targetAbi": "${ABI}",
  "timestamp": "$(date -u +%Y-%m-%dT%H:%M:%SZ)",
  "version": "${VERSION}",
  "status": "Active",
  "autoUpdate": true,
  "imagePath": "logo.png",
  "assemblies": [ "Jellyfin.Plugin.PlexTV.dll" ]
}
JSON

# Release zip: files at the top level (what a Jellyfin plugin repository expects).
( cd "$OUT" && zip -r "../plex-tv_${VERSION}.zip" . )
echo
echo "Built dist/plex-tv_${VERSION}.zip for Jellyfin ${JELLYFIN}   (md5: $(md5sum "dist/plex-tv_${VERSION}.zip" | cut -d' ' -f1))"
echo "Manual install: copy the folder $OUT into Jellyfin's plugins directory and restart Jellyfin."
