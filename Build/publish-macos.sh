#!/bin/bash
set -euo pipefail
repo_root="$(cd "$(dirname "$0")/.." && pwd)"
if [[ "$(uname -s)" != Darwin ]]; then
    echo "Run this script on macOS with Xcode Command Line Tools and the .NET 10 SDK installed." >&2
    exit 1
fi
runtime_id="${1:-osx-$(uname -m)}"
if [[ "$runtime_id" == osx-x86_64 ]]; then runtime_id=osx-x64; fi
case "$runtime_id" in osx-arm64|osx-x64) ;; *) echo "Use osx-arm64 or osx-x64." >&2; exit 1 ;; esac
output_dir="${2:-$repo_root/artifacts/$runtime_id}"
mkdir -p "$repo_root/.artifacts" "$output_dir"
output_dir="$(cd "$output_dir" && pwd)"
staging_dir="$(mktemp -d "$repo_root/.artifacts/macos.XXXXXX")"
trap 'rm -rf "$staging_dir"' EXIT
bundle="$staging_dir/Mirror.app"
mkdir -p "$bundle/Contents/MacOS" "$bundle/Contents/Resources"
dotnet publish "$repo_root/Source/Mirror/Mirror.csproj" -c Release -r "$runtime_id" \
    --self-contained true -p:PublishSingleFile=false -p:PublishTrimmed=false \
    -p:DebugType=None -p:DebugSymbols=false -o "$bundle/Contents/MacOS"
# Verify native assets before signing; a valid signature does not imply that a
# dylib contains the architecture of its app host.
native_arch=arm64
if [[ "$runtime_id" == osx-x64 ]]; then native_arch=x86_64; fi
lipo -verify_arch "$native_arch" "$bundle/Contents/MacOS/Mirror"
for library in "$bundle/Contents/MacOS/"*.dylib; do
    lipo -verify_arch "$native_arch" "$library"
done
for decoder in radadec binkadec; do
    decoder_path="$bundle/Contents/MacOS/Decoders/$decoder"
    if [[ -f "$decoder_path" ]]; then
        lipo -verify_arch "$native_arch" "$decoder_path"
        chmod +x "$decoder_path"
    fi
done
cp "$repo_root/Build/Info.plist" "$bundle/Contents/Info.plist"
# Keep bundle metadata in step with the version shown in the app.
app_version="$(sed -n 's/.*const string VERSION = "\([^"]*\)";.*/\1/p' "$repo_root/Libraries/Mirror/Mirror.Resources/Globals.cs")"
/usr/libexec/PlistBuddy -c "Set :CFBundleVersion $app_version" "$bundle/Contents/Info.plist"
/usr/libexec/PlistBuddy -c "Set :CFBundleShortVersionString $app_version" "$bundle/Contents/Info.plist"
iconset="$staging_dir/Mirror.iconset"
mkdir -p "$iconset"
for size in 16 32 128 256 512; do
    sips -z "$size" "$size" "$repo_root/Source/Mirror/Assets/Icon/App.Icon.png" --out "$iconset/icon_${size}x${size}.png" >/dev/null
    double=$((size * 2))
    sips -z "$double" "$double" "$repo_root/Source/Mirror/Assets/Icon/App.Icon.png" --out "$iconset/icon_${size}x${size}@2x.png" >/dev/null
done
iconutil -c icns "$iconset" -o "$bundle/Contents/Resources/Mirror.icns"
chmod +x "$bundle/Contents/MacOS/Mirror"
# Ad hoc signing enables local use on Apple Silicon. Public distribution needs
# a separate Developer ID signing and notarization process.
codesign --force --deep --sign - "$bundle"
codesign --verify --deep --strict "$bundle"
# Replace only this script's generated bundle and archive.
rm -rf "$output_dir/Mirror.app"
ditto "$bundle" "$output_dir/Mirror.app"
rm -f "$output_dir/Mirror-$runtime_id.zip"
ditto -c -k --sequesterRsrc --keepParent "$output_dir/Mirror.app" "$output_dir/Mirror-$runtime_id.zip"
echo "Built: $output_dir/Mirror.app"
echo "Release archive: $output_dir/Mirror-$runtime_id.zip"
