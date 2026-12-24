#!/bin/bash
# Builds a universal ChopUnpack.app (Apple silicon + Intel in one bundle) from two `dotnet publish` folders.
# Usage: make_app.sh <publish-arm64> <publish-x64> <universal-launcher> <output.app> <version> <icon.icns>
set -euo pipefail

ARM="$1"
X64="$2"
LAUNCHER="$3"
APP="$4"
VERSION="$5"
ICNS="$6"

for d in "$ARM" "$X64"; do
  if [ ! -f "$d/ChopUnpack.dll" ] || [ ! -f "$d/libhostfxr.dylib" ]; then
    echo "error: $d is not a self-contained publish folder (did dotnet publish succeed?)" >&2
    exit 1
  fi
done

rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS/arm64" "$APP/Contents/MacOS/x64" "$APP/Contents/Resources"
cp -R "$ARM"/. "$APP/Contents/MacOS/arm64/"
cp -R "$X64"/. "$APP/Contents/MacOS/x64/"
cp "$LAUNCHER" "$APP/Contents/MacOS/ChopUnpack"
chmod +x "$APP/Contents/MacOS/ChopUnpack" "$APP/Contents/MacOS/arm64/ChopUnpack" "$APP/Contents/MacOS/x64/ChopUnpack"
cp "$ICNS" "$APP/Contents/Resources/ChopUnpack.icns"

# Debugger/crash-dump helpers that the app never loads.
rm -f "$APP"/Contents/MacOS/*/libmscordaccore.dylib "$APP"/Contents/MacOS/*/libmscordbi.dylib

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

# Apple Silicon refuses unsigned code, so give every piece of code an ad-hoc signature (no certificate involved),
# the nested ones first and the bundle last.
if command -v codesign >/dev/null 2>&1; then
  while IFS= read -r f; do
    if file "$f" | grep -q "Mach-O"; then
      codesign --force --sign - "$f"
    fi
  done < <(find "$APP/Contents/MacOS" -type f)
  codesign --force --sign - "$APP"
  codesign --verify --deep --strict "$APP"
fi

echo "built $APP"
