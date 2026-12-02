#!/usr/bin/env bash
# Builds dist/PrinterShare.app (via build-app.sh) and packages it as dist/PrinterShare-<version>.dmg
# with an Applications shortcut for drag-to-install. Pass SIGN_IDENTITY to sign app + dmg (see README).
set -euo pipefail
cd "$(dirname "$0")/.."
./scripts/build-app.sh
VERSION=$(/usr/libexec/PlistBuddy -c "Print CFBundleShortVersionString" Resources/Info.plist)
DMG="dist/PrinterShare-$VERSION.dmg"
STAGE="$(mktemp -d)/PrinterShare"
mkdir -p "$STAGE"
cp -R dist/PrinterShare.app "$STAGE/"
ln -s /Applications "$STAGE/Applications"
rm -f "$DMG"
hdiutil create -volname "PrinterShare $VERSION" -srcfolder "$STAGE" -fs HFS+ -format UDZO -ov "$DMG" >/dev/null
rm -rf "$(dirname "$STAGE")"
if [[ -n "${SIGN_IDENTITY:-}" ]]; then codesign --force --sign "$SIGN_IDENTITY" --timestamp "$DMG"; fi
hdiutil verify "$DMG" >/dev/null && echo "Built $DMG ($(du -h "$DMG" | cut -f1))"
