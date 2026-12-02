#!/usr/bin/env bash
# Builds dist/PrinterShare.app (universal arm64 + x86_64) and signs it.
#   SIGN_IDENTITY unset        -> ad-hoc signature (runs on this Mac only)
#   SIGN_IDENTITY="Developer ID Application: Your Name (TEAMID)" -> distributable; then notarize (see README)
set -euo pipefail
cd "$(dirname "$0")/.."
swift build -c release --arch arm64 --arch x86_64
BIN="$(swift build -c release --arch arm64 --arch x86_64 --show-bin-path)/PrinterShare"
APP=dist/PrinterShare.app
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp "$BIN" "$APP/Contents/MacOS/PrinterShare"
cp Resources/Info.plist "$APP/Contents/Info.plist"
codesign --force --options runtime --timestamp=none \
  --entitlements Resources/PrinterShare.entitlements \
  --sign "${SIGN_IDENTITY:--}" "$APP"
codesign --verify --strict --verbose=2 "$APP"
lipo -info "$APP/Contents/MacOS/PrinterShare"
echo "Built $APP"
