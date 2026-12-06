#!/usr/bin/env bash
# Builds dist/DeskPanel-<version>-x86_64.AppImage (needs the .NET 10 SDK, curl; run it on Linux or in WSL).
#   ./build-linux.sh [version]
set -euo pipefail
cd "$(dirname "$(readlink -f "$0")")"
VERSION="${1:-$(sed -n 's/.*versionName = "\([^"]*\)".*/\1/p' android/app/build.gradle.kts | head -1)}"
DIST="$PWD/dist"
APPDIR="$DIST/DeskPanel.AppDir"
TOOL="$DIST/tools/appimagetool-x86_64.AppImage"
OUT="$DIST/DeskPanel-$VERSION-x86_64.AppImage"

command -v dotnet >/dev/null || { echo "dotnet SDK 10 not found (https://dotnet.microsoft.com/download)"; exit 1; }
rm -rf "$APPDIR"; mkdir -p "$APPDIR/usr/bin" "$DIST/tools"

dotnet publish agent/DeckAgent.Linux -c Release -r linux-x64 --self-contained \
    -p:DebugType=none -p:DebugSymbols=false -o "$APPDIR/usr/bin" --nologo -v q

install -m 755 packaging/linux/AppRun "$APPDIR/AppRun"
install -m 644 packaging/linux/deskpanel.desktop "$APPDIR/deskpanel.desktop"
install -m 644 packaging/linux/deskpanel.png "$APPDIR/deskpanel.png"
chmod 755 "$APPDIR/usr/bin/deskpanel"
# the phone app is served by the agent at /app
[ -f dist/agent/DeskPanel.apk ] && cp dist/agent/DeskPanel.apk "$APPDIR/usr/bin/DeskPanel.apk" || echo "note: no dist/agent/DeskPanel.apk, the phone app download is not included"

# official appimagetool from the AppImage project, downloaded once
if [ ! -x "$TOOL" ]; then
    curl -fL -o "$TOOL" "https://github.com/AppImage/appimagetool/releases/download/1.9.0/appimagetool-x86_64.AppImage"
    chmod +x "$TOOL"
fi
# --appimage-extract-and-run: works without FUSE (WSL, containers)
ARCH=x86_64 "$TOOL" --appimage-extract-and-run "$APPDIR" "$OUT"
sha256sum "$OUT" | sed "s#$DIST/##"
echo "built: $OUT"
