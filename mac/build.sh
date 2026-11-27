#!/bin/bash
# Builds dist/ClaudeUsageIsland.app (universal: Apple Silicon + Intel) and dist/ClaudeUsageIsland-mac.zip.
# Needs the Xcode command line tools (xcode-select --install).
set -euo pipefail
cd "$(dirname "$0")"

APP=dist/ClaudeUsageIsland.app
rm -rf dist
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"

for arch in arm64 x86_64; do
    swiftc -O -swift-version 5 -parse-as-library -target "$arch-apple-macos12.0" \
        -o "dist/ClaudeUsageIsland-$arch" ClaudeUsageIsland.swift
done
lipo -create -output "$APP/Contents/MacOS/ClaudeUsageIsland" dist/ClaudeUsageIsland-arm64 dist/ClaudeUsageIsland-x86_64
rm dist/ClaudeUsageIsland-arm64 dist/ClaudeUsageIsland-x86_64

swift make_icon.swift dist/AppIcon.iconset
iconutil -c icns dist/AppIcon.iconset -o "$APP/Contents/Resources/AppIcon.icns"
rm -rf dist/AppIcon.iconset

cp Info.plist "$APP/Contents/Info.plist"
codesign --force --sign - "$APP"

(cd dist && ditto -c -k --keepParent ClaudeUsageIsland.app ClaudeUsageIsland-mac.zip)
echo "Built mac/$APP and mac/dist/ClaudeUsageIsland-mac.zip"
