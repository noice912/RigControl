#!/bin/bash
# Makes artifacts/RigControl.app for Apple silicon, signed for this Mac only (ad hoc). See docs/MAC.md.
set -euo pipefail
cd "$(dirname "$0")/../.."
app=artifacts/RigControl.app; work=artifacts/mac-app; version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props)
[ -d src/ui/node_modules ] || (cd src/ui && npm ci --no-audit --no-fund)
rm -rf "$app" "$work"; mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources" "$work/icon.iconset"
dotnet publish src/RigControl.Desktop -c Release -r osx-arm64 --self-contained true -o "$app/Contents/MacOS"
find "$app" -name '*.pdb' -delete
swift tools/mac/icon.swift "$work/icon.iconset"
iconutil -c icns "$work/icon.iconset" -o "$app/Contents/Resources/RigControl.icns"
cp LICENSE LICENSE-EXCEPTION-DISCORD.md THIRD-PARTY-NOTICES.md "$app/Contents/Resources/"; cp -R LICENSES "$app/Contents/Resources/"
cat > "$app/Contents/Info.plist" <<P
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>CFBundleIdentifier</key><string>io.github.rigcontrol</string>
<key>CFBundleName</key><string>RigControl</string>
<key>CFBundleExecutable</key><string>RigControl</string>
<key>CFBundleIconFile</key><string>RigControl</string>
<key>CFBundlePackageType</key><string>APPL</string>
<key>CFBundleShortVersionString</key><string>$version</string>
<key>CFBundleVersion</key><string>${version%%-*}</string>
<key>LSMinimumSystemVersion</key><string>12.0</string>
<key>LSApplicationCategoryType</key><string>public.app-category.utilities</string>
<key>NSHighResolutionCapable</key><true/>
<key>NSAppleEventsUsageDescription</key><string>RigControl asks Music and Spotify which song is playing, for your Discord status.</string>
<key>NSAudioCaptureUsageDescription</key><string>RigControl's equaliser changes the sound this Mac plays. It takes the sound in and plays it again at once; nothing is recorded or sent.</string>
<key>NSLocalNetworkUsageDescription</key><string>RigControl talks to the lights and the 3D printer you pair on your home network.</string>
</dict></plist>
P
codesign --force --deep --sign - "$app"
codesign --verify --deep --strict "$app"
echo "Made $app ($version)"
