#!/bin/bash
# Builds ChopUnpack.app from a `dotnet publish` folder.
# Usage: make_app.sh <publish-dir> <output.app> <version> <icon.icns>
set -euo pipefail

PUBLISH_DIR="$1"
APP="$2"
VERSION="$3"
ICNS="$4"

if [ ! -x "$PUBLISH_DIR/ChopUnpack" ]; then
  echo "error: $PUBLISH_DIR/ChopUnpack not found (did dotnet publish succeed?)" >&2
  exit 1
fi

rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp -R "$PUBLISH_DIR"/. "$APP/Contents/MacOS/"
cp "$ICNS" "$APP/Contents/Resources/ChopUnpack.icns"
chmod +x "$APP/Contents/MacOS/ChopUnpack"

# Debugger/crash-dump helpers that the app never loads (about 3 MB).
rm -f "$APP/Contents/MacOS/libmscordaccore.dylib" "$APP/Contents/MacOS/libmscordbi.dylib"

# Info.plist wants a plain numeric version (1.2.3); strip any "-suffix"
PLIST_VERSION="${VERSION%%-*}"

cat > "$APP/Contents/Info.plist" <<PLIST
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleName</key><string>ChopUnpack</string>
  <key>CFBundleDisplayName</key><string>ChopUnpack</string>
  <key>CFBundleIdentifier</key><string>io.github.1-c.ChopUnpack</string>
  <key>CFBundleExecutable</key><string>ChopUnpack</string>
  <key>CFBundleIconFile</key><string>ChopUnpack</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleInfoDictionaryVersion</key><string>6.0</string>
  <key>CFBundleShortVersionString</key><string>${PLIST_VERSION}</string>
  <key>CFBundleVersion</key><string>${PLIST_VERSION}</string>
  <key>LSMinimumSystemVersion</key><string>13.0</string>
  <key>NSHighResolutionCapable</key><true/>
  <key>NSHumanReadableCopyright</key><string>Copyright (c) 2026 1-c. MIT License.</string>
</dict>
</plist>
PLIST

# Apple Silicon refuses unsigned code, so give the bundle an ad-hoc signature (no certificate involved).
if command -v codesign >/dev/null 2>&1; then
  codesign --force --deep --sign - "$APP"
  codesign --verify --deep --strict "$APP"
fi

echo "built $APP"
