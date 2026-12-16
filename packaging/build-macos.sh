#!/usr/bin/env bash
# Builds the macOS test package (D-PKG-004 phase 1, D-PKG-005), run on an Apple-silicon Mac from the open-source tree:
#   out/macos/Vela-Slicer.NET_macOS_arm64_<version>.dmg (+ .sha256)   a disk image with "Vela Slicer.NET.app", a link to
#                                                                     /Applications and "First open.txt"
# As OrcaSlicer's macOS release (build_release_macos.sh, .github/workflows/build_orca.yml, scripts/create_dmg.sh): an .app bundle,
# every Mach-O file signed one by one and then the bundle, then hdiutil UDZO. Owner 2026-12-15: no Apple Developer account, so the
# signature is ad hoc ("codesign -s -", which Apple silicon requires for any code to run) and the package is not notarized:
# Gatekeeper stops the first open of a downloaded copy (see the note in the image). Without the hardened runtime (only notarized
# builds need it) the .NET JIT and the plugins' unsigned libraries need no entitlements. Apple silicon (osx-arm64) only.
#
#   bash packaging/build-macos.sh [--out <folder>]
#
# Needs: the .NET SDK of global.json (DOTNET=<dotnet> or dotnet on PATH), Xcode command line tools (codesign, hdiutil, plutil),
# PowerShell 7 (pwsh on PATH or PWSH=<pwsh>) for packaging/collect-licenses.ps1. Installs nothing. Publishing with a runtime
# identifier rewrites the projects' packages.lock.json files; the script puts them back afterwards.
#
# Bundle layout (Contents/):
#   MacOS/        Vela.Desktop (the app, self-contained .NET), slicer-cli, their libraries,
#                 slicecore/ (the engine, self-contained JIT, printer presets in slicecore/profiles/), contracts/, release.json
#                 (no folder with a dot in its name: codesign takes it for a nested bundle)
#   Resources/    vela.icns; LICENSE.txt, THIRD-PARTY-NOTICES.txt, licenses/ (its folders are named after packages, Avalonia.X11 ...);
#                 resources/ (presets, web pages: data, no code); python/ (the plugin runtime: codesign cannot seal a
#                 folder with a dot in its name, lib/python3.12, inside MacOS/; OrcaSlicer moves its Python the same way,
#                 build_release_macos.sh); the app's data folders I18n/ handy_models/ calibration/ param_tips/
#   Info.plist    identifier, version, icon, minimum macOS 12, NSLocalNetworkUsageDescription (macOS 15+ asks before the app may
#                 reach printers on the local network), App Transport Security open for web content as OrcaSlicer's
#                 (cmake/modules/MacOSXBundleInfo.plist.in)
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/.." && pwd)"
OUT="$ROOT/out/macos"
while [ $# -gt 0 ]; do
  case "$1" in
    --out) OUT="$2"; shift 2 ;;
    *) echo "build-macos: unknown argument $1" >&2; exit 2 ;;
  esac
done
fail() { echo "build-macos: $*" >&2; exit 1; }
[ "$(uname -s)" = Darwin ] || fail "macOS only."
[ "$(uname -m)" = arm64 ] || fail "Apple silicon (arm64) only."
DOTNET="${DOTNET:-$(command -v dotnet || true)}"
[ -x "$DOTNET" ] || fail "dotnet not found: set DOTNET or put it on PATH"
PWSH="${PWSH:-$(command -v pwsh || true)}"
[ -x "$PWSH" ] || fail "pwsh (PowerShell 7) not found: set PWSH or put it on PATH (packaging/collect-licenses.ps1)"
for tool in codesign hdiutil plutil file iconutil; do command -v "$tool" > /dev/null || fail "$tool not found (Xcode command line tools)"; done

APPNAME="Vela Slicer.NET"
DESKTOP="$ROOT/app/src/Vela.Desktop/Vela.Desktop.csproj"
ENGINE="$ROOT/engine/src/SlicerNet.Cli/SlicerNet.Cli.csproj"
PROFILES="$ROOT/app/resources/profiles"
ICON="$ROOT/app/src/Vela.Desktop/Assets/Icon/vela.icns"
for need in "$DESKTOP" "$ENGINE" "$PROFILES/Snapmaker.json" "$ROOT/app/contracts" "$ROOT/LICENSE" "$ICON"; do
  [ -e "$need" ] || fail "missing $need (run from the open-source tree)"
done
VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$ROOT/app/Directory.Build.props" | head -1)"
[[ "$VERSION" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || fail "unexpected version '$VERSION' in app/Directory.Build.props"

mkdir -p "$OUT"
OUT="$(cd "$OUT" && pwd)"
STAGE="$OUT/stage"
APP="$STAGE/$APPNAME.app"
rm -rf "$STAGE"
mkdir -p "$APP/Contents/MacOS" "$APP/Contents/Resources"
MACOS="$APP/Contents/MacOS"
RES="$APP/Contents/Resources"

# Publishing for osx-arm64 rewrites packages.lock.json; keep the committed ones.
LOCKS="$OUT/locks.tar"
( cd "$ROOT" && find app engine -name packages.lock.json -not -path '*/bin/*' -not -path '*/obj/*' -print0 | tar -cf "$LOCKS" --null -T - )
restore_locks() { ( cd "$ROOT" && tar -xf "$LOCKS" ) && rm -f "$LOCKS"; }
trap restore_locks EXIT

# 1. The desktop app with slicer-cli, self-contained, without the repository's plugins (users install them from the Online plugins page).
"$DOTNET" publish "$DESKTOP" -c Release -r osx-arm64 --self-contained true -p:U1BundlePlugins=false -nodeReuse:false -o "$MACOS"
# 2. The engine in slicecore/, self-contained, JIT (as on Windows), with the printer presets in slicecore/profiles/.
"$DOTNET" publish "$ENGINE" -c Release -r osx-arm64 --self-contained true -p:PublishAot=false "-p:SnProfilesRoot=$PROFILES" -nodeReuse:false -o "$MACOS/slicecore"
restore_locks
trap - EXIT
find "$MACOS" \( -name '*.pdb' -o -name '*.dSYM' \) -prune -exec rm -rf {} +
# The WebView2 package puts its Windows loader into runtimes/win-*/ for every RID; macOS uses WKWebView (D-PKG-005 1).
rm -rf "$MACOS"/runtimes/win-* "$MACOS"/slicecore/runtimes/win-*
rmdir "$MACOS/runtimes" 2> /dev/null || true

# 3. The plugin runtime moves to Resources/python (see the layout above); the app looks for it there. So do the app's data folders
#    (translations, handy models, calibration models, parameter tip pictures): macOS keeps data in Resources and code in MacOS; the
#    app finds each beside the program or in Contents/Resources (PlatformFileNames.DataFolder).
if [ -d "$MACOS/python" ]; then mv "$MACOS/python" "$RES/python"; fi
for data in I18n handy_models calibration param_tips; do
  if [ -d "$MACOS/$data" ]; then rm -rf "$RES/$data"; mv "$MACOS/$data" "$RES/$data"; fi
done

# 4. Presets and resources, calibration tables, licences (collect-licenses.ps1 -Platform macos).
cp -R "$ROOT/app/resources" "$RES/resources"
mkdir -p "$MACOS/contracts"
cp "$ROOT/app/contracts/"*.json "$MACOS/contracts/"
"$PWSH" -NoProfile -File "$ROOT/packaging/collect-licenses.ps1" -Out "$RES" -SelfContained -Platform macos
# The icon goes through Apple's iconutil (D-PKG-005 5.4): the committed vela.icns (tools/AppIcon/make_icon.py) holds PNG entries only,
# 16 and 32 px as icp4/icp5 and no 'info' entry; iconutil writes the layout Apple's own tools write (and OrcaSlicer ships): ic04/ic05
# ARGB for 16/32 px, the PNG sizes up to 1024 px and the 'info' entry. The iconset is taken from the PNG entries by
# icns-iconset.ps1, not by "iconutil -c iconset" (that one turns the 16/32 px PNG entries into coloured noise), and the result is checked.
ICONSET="$OUT/vela.iconset"
rm -rf "$ICONSET"
"$PWSH" -NoProfile -File "$ROOT/packaging/icns-iconset.ps1" -Split "$ICON" -IconSet "$ICONSET" || fail "could not split $ICON"
iconutil -c icns "$ICONSET" -o "$RES/vela.icns" || fail "iconutil could not write vela.icns"
"$PWSH" -NoProfile -File "$ROOT/packaging/icns-iconset.ps1" -Check "$RES/vela.icns" || fail "vela.icns: the 16/32 px images are wrong"
rm -rf "$ICONSET"

# No folder with a dot in its name under MacOS/ (codesign would take it for a nested bundle and refuse the app).
if find "$MACOS" -mindepth 1 -type d -name '*.*' | grep -q .; then fail "MacOS/ has folders with a dot in their name: $(find "$MACOS" -mindepth 1 -type d -name '*.*' | head -3)"; fi

# 5. Checks: the program, the engine, the plugin runtime and the licences are there; no plugins, no user data, no Windows files.
for need in Vela.Desktop slicer-cli slicecore/slicecore slicecore/profiles/Snapmaker.json; do
  [ -e "$MACOS/$need" ] || fail "the program has no $need"
done
for need in LICENSE.txt THIRD-PARTY-NOTICES.txt resources/profiles/Snapmaker.json python/bin/python3.12 python/uv python/lib/libpython3.12.dylib python/Lib/slicer/__init__.py; do
  [ -e "$RES/$need" ] || fail "the bundle resources have no $need"
done
! grep -q 'Licence text not found' "$RES/THIRD-PARTY-NOTICES.txt" || fail "THIRD-PARTY-NOTICES.txt lists components without a licence text"
for never in plugins data_dir user-data .update Vela.Worker; do
  [ ! -e "$MACOS/$never" ] || fail "the program must not contain $never"
done
if find "$APP" -iname '*.exe' -o -iname '*.dll' -path '*/runtimes/win*' | grep -q .; then fail "the bundle has Windows executables"; fi
SLICECORE_VERSION="$("$MACOS/slicecore/slicecore" --version | tr -d '\r')"
[[ "$SLICECORE_VERSION" =~ \+([0-9a-f]{40})$ ]] || fail "slicecore --version is '$SLICECORE_VERSION': the engine has no source commit (build from a git checkout or a snapshot with engine/SOURCE_REVISION)"
ENGINE_COMMIT="${BASH_REMATCH[1]}"

# release.json (schema vela.release/2, as build-packages.ps1): the packaged app shows the plain version.
APP_COMMIT="$(git -C "$ROOT" log -1 --format=%H 2>/dev/null || true)"
{
  echo '{'
  echo "  \"schema\": \"vela.release/2\","
  echo "  \"version\": \"$VERSION\","
  echo "  \"engine_commit\": \"$ENGINE_COMMIT\","
  echo "  \"packaged_utc\": \"$(date -u +%Y-%m-%dT%H:%M:%SZ)\""
  echo '}'
} > "$MACOS/release.json"

# 6. Info.plist.
cat > "$APP/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
	<key>CFBundleDevelopmentRegion</key>
	<string>en</string>
	<key>CFBundleExecutable</key>
	<string>Vela.Desktop</string>
	<key>CFBundleIconFile</key>
	<string>vela</string>
	<key>CFBundleIdentifier</key>
	<string>io.github.blivenwei.VelaSlicer</string>
	<key>CFBundleInfoDictionaryVersion</key>
	<string>6.0</string>
	<key>CFBundleName</key>
	<string>$APPNAME</string>
	<key>CFBundleDisplayName</key>
	<string>$APPNAME</string>
	<key>CFBundlePackageType</key>
	<string>APPL</string>
	<key>CFBundleShortVersionString</key>
	<string>$VERSION</string>
	<key>CFBundleVersion</key>
	<string>$VERSION</string>
	<key>LSMinimumSystemVersion</key>
	<string>12.0</string>
	<key>LSApplicationCategoryType</key>
	<string>public.app-category.graphics-design</string>
	<key>NSHighResolutionCapable</key>
	<true/>
	<key>NSSupportsAutomaticGraphicsSwitching</key>
	<true/>
	<key>NSHumanReadableCopyright</key>
	<string>AGPL-3.0. Derived from OrcaSlicer, Bambu Studio and PrusaSlicer.</string>
	<key>NSLocalNetworkUsageDescription</key>
	<string>Vela Slicer.NET finds and connects to your 3D printers on the local network to show their status and send prints. / Vela Slicer.NET 需要访问本地网络，才能发现并连接你的 3D 打印机、显示状态和发送打印。</string>
	<key>NSBonjourServices</key>
	<array>
		<string>_http._tcp</string>
		<string>_snapmaker._tcp</string>
	</array>
	<key>NSAppTransportSecurity</key>
	<dict>
		<key>NSAllowsArbitraryLoads</key>
		<true/>
		<key>NSAllowsArbitraryLoadsInWebContent</key>
		<true/>
		<key>NSAllowsLocalNetworking</key>
		<true/>
	</dict>
</dict>
</plist>
EOF
plutil -lint "$APP/Contents/Info.plist" > /dev/null || fail "Info.plist is not valid"
printf 'APPL????' > "$APP/Contents/PkgInfo"

# 7. Ad-hoc signature. codesign seals a bundle only when everything in Contents/MacOS is signed code, and the .NET program keeps
#    its managed .dll files and data folders there (as Avalonia's macOS packaging does): every file under MacOS/ is signed (other
#    files keep their signature in extended attributes), every Mach-O file under Resources/ (the plugin runtime's libraries and
#    executables) too, then the bundle, whose signature covers the main executable.
chmod +x "$MACOS/Vela.Desktop" "$MACOS/slicer-cli" "$MACOS/slicecore/slicecore"
signed=0
while IFS= read -r -d '' f; do
  [ "$f" = "$MACOS/Vela.Desktop" ] && continue
  case "$f" in "$MACOS"/*) ;; *) file -b "$f" | grep -q 'Mach-O' || continue ;; esac
  # codesign now and then refuses a file with "timestamps differ ... check your system clock"; a second try goes through.
  ok=0
  for try in 1 2 3; do
    if codesign --force --sign - --timestamp=none "$f" 2> "$OUT/codesign.log"; then ok=1; break; fi
    sleep 1
  done
  [ "$ok" = 1 ] || { cat "$OUT/codesign.log" >&2; fail "codesign failed on $f"; }
  signed=$((signed + 1))
done < <(find "$APP/Contents/MacOS" "$APP/Contents/Resources" -type f -print0)
codesign --force --sign - --timestamp=none "$APP"
codesign --verify --deep --strict "$APP" || fail "the bundle signature does not verify"
echo "signed $signed files and the bundle (ad hoc)"

# 8. Disk image: the app, a link to /Applications and the first-open note (hdiutil retried as OrcaSlicer's create_dmg.sh does).
DMGROOT="$OUT/dmg"
rm -rf "$DMGROOT"
mkdir -p "$DMGROOT"
cp -R "$APP" "$DMGROOT/"
ln -s /Applications "$DMGROOT/Applications"
cat > "$DMGROOT/First open.txt" <<'EOF'
Vela Slicer.NET for macOS (Apple silicon) — first open

This test build is signed ad hoc and not notarized by Apple (no Apple developer account), so macOS stops the first open:
1. Drag "Vela Slicer.NET" into Applications and open it once; macOS says it cannot check the app. Click "Done".
2. Open System Settings > Privacy & Security, scroll to "Security", and click "Open Anyway" next to "Vela Slicer.NET"; confirm
   with your password or Touch ID. From then on the app opens normally.
Or, in Terminal:  xattr -dr com.apple.quarantine "/Applications/Vela Slicer.NET.app"
When the app first looks for printers, macOS asks whether it may find devices on your local network: click "Allow".
EOF
DMG="$OUT/Vela-Slicer.NET_macOS_arm64_$VERSION.dmg"
rm -f "$DMG"
for i in 1 2 3 4 5; do
  if hdiutil create -volname "$APPNAME" -srcfolder "$DMGROOT" -ov -format UDZO -fs APFS "$DMG"; then break; fi
  [ "$i" -lt 5 ] || fail "hdiutil create failed"
  sleep 3
done
codesign --force --sign - --timestamp=none "$DMG"
rm -rf "$DMGROOT"
( cd "$OUT" && shasum -a 256 "$(basename "$DMG")" > "$(basename "$DMG").sha256" )
echo "version $VERSION, engine $SLICECORE_VERSION${APP_COMMIT:+, tree $APP_COMMIT}"
echo "app: $APP"
cat "$DMG.sha256"
