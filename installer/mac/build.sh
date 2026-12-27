#!/bin/bash
# Builds OpenMix.app for macOS: publishes the self-contained host, adds the CoreBluetooth helper app, the game
# import tools (AssetStudioModCLI, Il2CppDumper, a private .NET runtime) and the app icon/Info.plist, signs it
# and zips it for distribution.
#
#   installer/mac/build.sh [--arch arm64|x64] [--with-adb] [--sign <identity>] [--tools-dir <dir>]
#
#   --arch       CPU architecture to build for (default: this Mac's)
#   --with-adb   bundle Android platform-tools (adb) so "Copy from my phone" works offline; otherwise setup can
#                install adb on demand from Google (same as on Windows)
#   --sign       codesign identity; default "-" (ad-hoc, fine for this Mac). A "Developer ID Application: ..."
#                identity signs with the hardened runtime so the app can be notarized for distribution.
#   --tools-dir  use tools you already staged (AssetStudioCLI/, Il2CppDumper/, dotnet/) instead of downloading
#
# Requirements: dotnet 9 SDK (https://dot.net), Xcode command line tools (swiftc, codesign, iconutil), curl, unzip.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
VERSION="0.1.0"
ARCH="$(uname -m)"
[[ "$ARCH" == "amd64" ]] && ARCH="x64"
WITH_ADB=0
SIGN_ID="-"
TOOLS_DIR=""

while [ $# -gt 0 ]; do
    case "$1" in
        --arch) ARCH="$2"; shift 2 ;;
        --with-adb) WITH_ADB=1; shift ;;
        --sign) SIGN_ID="$2"; shift 2 ;;
        --tools-dir) TOOLS_DIR="$2"; shift 2 ;;
        -h|--help) sed -n '2,16p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
        *) echo "unknown option: $1 (try --help)" >&2; exit 2 ;;
    esac
done

if [ "$ARCH" != "arm64" ] && [ "$ARCH" != "x64" ]; then
    echo "--arch must be arm64 or x64" >&2; exit 2
fi
RID="osx-$ARCH"
# The CoreBluetooth helper is compiled by OpenMix.Board with swiftc; when cross-building x64 on an Apple Silicon Mac
# it needs an explicit target, or it would be left arm64-only inside the x64 bundle.
if [ "$ARCH" = "x64" ]; then export OPENMIX_SWIFT_TARGET="-target x86_64-apple-macos12.0"; else unset OPENMIX_SWIFT_TARGET 2>/dev/null || true; fi

if ! command -v dotnet >/dev/null 2>&1 && [ -x "$HOME/.dotnet/dotnet" ]; then
    export PATH="$HOME/.dotnet:$PATH"
fi
for tool in dotnet curl unzip python3 codesign xcrun; do
    command -v "$tool" >/dev/null 2>&1 || { echo "error: '$tool' is required (install the .NET 9 SDK and Xcode command line tools)" >&2; exit 1; }
done
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

OUT="$ROOT/build/mac"
CACHE="$OUT/cache"
PUB="$OUT/publish-$RID"
APP="$OUT/OpenMix.app"
TOOLS="${TOOLS_DIR:-$OUT/tools}"
mkdir -p "$OUT" "$CACHE"

say() { printf '\n== %s\n' "$*"; }

# fetch_zip <file-name> <url> <sha256> : cached download, verified against the pinned hash
fetch_zip() {
    local name="$1" url="$2" sha="$3"
    local file="$CACHE/$name"
    if [ ! -f "$file" ]; then
        echo "downloading $name ..." >&2
        curl -fsSL --retry 3 -o "$file.part" "$url"
        mv "$file.part" "$file"
    fi
    local got
    got="$(shasum -a 256 "$file" | awk '{print toupper($1)}')"
    if [ "$got" != "$(echo "$sha" | tr 'a-f' 'A-F')" ]; then
        echo "error: checksum mismatch for $name (got $got)" >&2; rm -f "$file"; exit 1
    fi
    echo "$file"
}

if [ -n "$TOOLS_DIR" ]; then
    for f in AssetStudioCLI/AssetStudioModCLI.dll Il2CppDumper/Il2CppDumper.dll dotnet/dotnet; do
        [ -e "$TOOLS/$f" ] || { echo "error: --tools-dir $TOOLS is missing $f" >&2; exit 1; }
    done
else
    say "Fetching import tools into $TOOLS"
    mkdir -p "$TOOLS/AssetStudioCLI" "$TOOLS/Il2CppDumper" "$TOOLS/dotnet"

    # AssetStudioModCLI 0.20.0 (MIT): the portable net9 build ships the macOS native libraries too.
    if [ ! -f "$TOOLS/AssetStudioCLI/AssetStudioModCLI.dll" ]; then
        z="$(fetch_zip AssetStudioModCLI_net9_portable.zip \
            "https://github.com/aelurum/AssetStudio/releases/download/v0.20.0/AssetStudioModCLI_net9_portable.zip" \
            "ca629da367f52aa031391af3b34a3fb995ac5f61e0aa17a270a2003737a6b0f9")"
        rm -rf "$TOOLS/AssetStudioCLI"; mkdir -p "$TOOLS/AssetStudioCLI"
        unzip -q -o "$z" -d "$TOOLS/AssetStudioCLI"
        # Windows/Linux native libraries aren't needed inside the Mac app.
        rm -rf "$TOOLS/AssetStudioCLI/runtimes/linux-"* "$TOOLS/AssetStudioCLI/runtimes/win-"*
        rm -f "$TOOLS/AssetStudioCLI/AssetStudioModCLI.exe"
    fi

    # Il2CppDumper 6.7.46 (MIT): the net7 zip is the framework-dependent build; RunTool runs it via dotnet with
    # roll-forward onto the private net9 runtime.
    if [ ! -f "$TOOLS/Il2CppDumper/Il2CppDumper.dll" ]; then
        z="$(fetch_zip Il2CppDumper-net7-v6.7.46.zip \
            "https://github.com/Perfare/Il2CppDumper/releases/download/v6.7.46/Il2CppDumper-net7-v6.7.46.zip" \
            "C7F365347CE6BD816CDF774830E44AC46AEA59C391C94F388605667394D6ABA2")"
        rm -rf "$TOOLS/Il2CppDumper"; mkdir -p "$TOOLS/Il2CppDumper"
        unzip -q -o "$z" -d "$TOOLS/Il2CppDumper"
        rm -f "$TOOLS/Il2CppDumper/Il2CppDumper.exe"
    fi
    # Non-interactive config, as in installer/build.ps1: the stock config.json waits for a key press at exit
    # ("Press any key to exit..."), which crashes when the app has no console. Rewritten every build so cached
    # tools folders are fixed too (a --tools-dir copy keeps its stock config; SceneDump patches a copy at run time).
    cat > "$TOOLS/Il2CppDumper/config.json" <<'JSON'
{
  "DumpMethod": true,
  "DumpField": true,
  "DumpProperty": true,
  "DumpAttribute": true,
  "DumpFieldOffset": true,
  "DumpMethodOffset": true,
  "DumpTypeDefIndex": true,
  "GenerateDummyDll": true,
  "GenerateStruct": false,
  "DummyDllAddToken": true,
  "RequireAnyKey": false,
  "ForceIl2CppVersion": false,
  "ForceVersion": 16,
  "ForceDump": false,
  "NoRedirectedPointer": false
}
JSON

    # Private .NET 9 runtime for those two tools (the app itself is published self-contained). The runtime version
    # is pinned (the installer script itself is Microsoft's, fetched over HTTPS via dot.net, and verifies the payload
    # against Microsoft's release metadata).
    DOTNET_RUNTIME_VERSION="9.0.23"
    if [ ! -x "$TOOLS/dotnet/dotnet" ]; then
        echo "installing private .NET $DOTNET_RUNTIME_VERSION runtime into tools/dotnet ..."
        if [ ! -f "$CACHE/dotnet-install.sh" ]; then
            curl -fsSL -o "$CACHE/dotnet-install.sh" https://dot.net/v1/dotnet-install.sh
        fi
        bash "$CACHE/dotnet-install.sh" --runtime dotnet --version "$DOTNET_RUNTIME_VERSION" --architecture "$ARCH" \
            --install-dir "$TOOLS/dotnet" --no-path >/dev/null
    fi

    if [ "$WITH_ADB" = "1" ] && [ ! -x "$TOOLS/platform-tools/adb" ]; then
        z="$(fetch_zip platform-tools_r35.0.0-darwin.zip \
            "https://dl.google.com/android/repository/platform-tools_r35.0.0-darwin.zip" \
            "85C75AC31556DC95712CF1BDEC592098E6C5067DC485356591D85932178BF8CD")"
        rm -rf "$TOOLS/platform-tools"; mkdir -p "$TOOLS/platform-tools"
        unzip -q -o "$z" "platform-tools/adb" "platform-tools/NOTICE.txt" "platform-tools/source.properties" -d "$TOOLS/_adb_tmp"
        mv "$TOOLS/_adb_tmp/platform-tools/"* "$TOOLS/platform-tools/"; rm -rf "$TOOLS/_adb_tmp"
        chmod +x "$TOOLS/platform-tools/adb"
    fi
fi

say "Publishing OpenMix ($RID, self-contained)"
rm -rf "$PUB"
dotnet publish "$ROOT/src/OpenMix.Host/OpenMix.Host.csproj" -c Release -r "$RID" --self-contained true --nologo -o "$PUB"
[ -d "$PUB/ble-helper.app" ] || { echo "error: ble-helper.app wasn't built (is Xcode command line tools' swiftc available?)" >&2; exit 1; }
[ -f "$PUB/wwwroot/setup.html" ] || { echo "error: wwwroot missing from publish output" >&2; exit 1; }

say "Assembling OpenMix.app"
rm -rf "$APP"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
cp -R "$PUB/." "$APP/Contents/MacOS/"
cp "$ROOT/installer/mac/Info.plist" "$APP/Contents/Info.plist"
/usr/libexec/PlistBuddy -c "Set :CFBundleShortVersionString $VERSION" -c "Set :CFBundleVersion $VERSION" "$APP/Contents/Info.plist" >/dev/null
python3 "$ROOT/installer/mac/ico2icns.py" "$ROOT/src/OpenMix.Host/app.ico" "$APP/Contents/Resources/AppIcon.icns"
mkdir -p "$APP/Contents/Resources/licenses"
cp "$ROOT/LICENSE" "$ROOT/THIRD_PARTY.md" "$APP/Contents/Resources/"
cp "$ROOT"/licenses/* "$APP/Contents/Resources/licenses/"

# Bundled tools go in Contents/Resources/tools, not next to the executable: codesign only tolerates signed code in
# Contents/MacOS, and --deep trips over the .NET runtime's "Microsoft.NETCore.App" folder (it looks like a bundle).
mkdir -p "$APP/Contents/Resources/tools"
cp -R "$TOOLS/AssetStudioCLI" "$APP/Contents/Resources/tools/AssetStudioCLI"
cp -R "$TOOLS/Il2CppDumper" "$APP/Contents/Resources/tools/Il2CppDumper"
cp -R "$TOOLS/dotnet" "$APP/Contents/Resources/tools/dotnet"
if [ -d "$TOOLS/platform-tools" ]; then cp -R "$TOOLS/platform-tools" "$APP/Contents/Resources/tools/platform-tools"; fi
chmod +x "$APP/Contents/MacOS/OpenMix" "$APP/Contents/Resources/tools/dotnet/dotnet" \
         "$APP/Contents/MacOS/ble-helper.app/Contents/MacOS/ble-helper" 2>/dev/null || true
if [ -f "$APP/Contents/Resources/tools/platform-tools/adb" ]; then chmod +x "$APP/Contents/Resources/tools/platform-tools/adb"; fi

# .NET publish marks every file owner-executable; codesign then mistakes .dll/.json files for nested code. Keep +x
# only on real Mach-O files (the apphost, helper, runtime dylibs and tools' executables).
while IFS= read -r -d '' f; do
    if file -b "$f" | grep -q 'Mach-O'; then chmod 755 "$f"; else chmod 644 "$f"; fi
done < <(find "$APP/Contents/MacOS" "$APP/Contents/Resources/tools" -type f -print0)

say "Signing ($([ "$SIGN_ID" = "-" ] && echo "ad-hoc" || echo "$SIGN_ID"))"
ENT="$ROOT/installer/mac/entitlements.plist"
if [ "$SIGN_ID" != "-" ]; then
    # Resources/tools sits outside Contents/MacOS, which --deep doesn't reach: sign its Mach-O files first. The .NET
    # muxer (like the apphost) generates code at run time, so under the hardened runtime it gets the JIT entitlements.
    while IFS= read -r -d '' f; do
        if file -b "$f" | grep -q 'Mach-O'; then
            codesign --force --options runtime --timestamp --sign "$SIGN_ID" "$f" >/dev/null
        fi
    done < <(find "$APP/Contents/Resources/tools" -type f -print0)
    codesign --force --options runtime --timestamp --entitlements "$ENT" --sign "$SIGN_ID" "$APP/Contents/Resources/tools/dotnet/dotnet" >/dev/null
    codesign --force --deep --options runtime --timestamp --entitlements "$ENT" --sign "$SIGN_ID" "$APP" >/dev/null
else
    codesign --force --deep --sign - "$APP" >/dev/null
fi
codesign --verify --strict "$APP"
codesign --verify --deep --strict "$APP"
echo "signature OK"

say "Packaging"
ZIP="$OUT/OpenMix-$VERSION-macOS-$ARCH.zip"
rm -f "$ZIP"
(cd "$OUT" && ditto -c -k --keepParent "OpenMix.app" "$ZIP")

echo
echo "Built: $APP"
echo "Zip:   $ZIP ($(du -h "$ZIP" | cut -f1))"
if [ "$SIGN_ID" != "-" ]; then
    echo "Notarize (needs your Apple Developer ID credentials):"
    echo "  xcrun notarytool submit \"$ZIP\" --keychain-profile <profile> --wait && xcrun stapler staple \"$APP\""
fi
