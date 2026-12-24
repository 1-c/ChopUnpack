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
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources/arm64" "$APP/Contents/Resources/x64"
cp -R "$ARM"/. "$APP/Contents/Resources/arm64/"
cp -R "$X64"/. "$APP/Contents/Resources/x64/"
cp "$LAUNCHER" "$APP/Contents/MacOS/ChopUnpack"
chmod +x "$APP/Contents/MacOS/ChopUnpack" "$APP/Contents/Resources/arm64/ChopUnpack" "$APP/Contents/Resources/x64/ChopUnpack"
cp "$ICNS" "$APP/Contents/Resources/ChopUnpack.icns"

# Debugger/crash-dump helpers that the app never loads.
rm -f "$APP"/Contents/Resources/*/libmscordaccore.dylib "$APP"/Contents/Resources/*/libmscordbi.dylib \
      "$APP"/Contents/Resources/*/libdbgshim.dylib "$APP"/Contents/Resources/*/createdump

# Some native libraries (the graphics engine, for example) come as "fat" files that hold both an Apple-silicon and an
# Intel copy. Each folder only ever loads its own CPU's copy, so keep just that one.
thin() {
  local dir="$1" arch="$2" f archs
  while IFS= read -r f; do
    if file "$f" | grep -q "Mach-O"; then
      archs="$(lipo -archs "$f" 2>/dev/null || true)"
      case "$archs" in
        *" "*) lipo "$f" -thin "$arch" -output "$f.thin" && mv "$f.thin" "$f" ;;
      esac
    fi
  done < <(find "$dir" -type f)
}
if command -v lipo >/dev/null 2>&1; then
  thin "$APP/Contents/Resources/arm64" arm64
  thin "$APP/Contents/Resources/x64" x86_64
fi

echo "largest files in the app:"
find "$APP/Contents" -type f -exec du -k {} + | sort -rn | head -12 | awk '{printf "  %7.1f MB  %s\n", $1/1024, $2}'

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

# Apple Silicon refuses unsigned code, so give every executable and library an ad-hoc signature (no certificate
# involved) first, then seal the bundle, which records a hash of every other file.
sign() {
  # no timestamp server is involved for ad-hoc signatures; retry because a runner clock hiccup can fail one call
  for attempt in 1 2 3; do
    if codesign --force --timestamp=none --sign - "$1"; then return 0; fi
    sleep 2
  done
  return 1
}
if command -v codesign >/dev/null 2>&1; then
  while IFS= read -r f; do
    if file "$f" | grep -q "Mach-O"; then
      sign "$f"
    fi
  done < <(find "$APP/Contents" -type f)
  sign "$APP"
  codesign --verify --deep --strict "$APP"
fi

echo "built $APP"
