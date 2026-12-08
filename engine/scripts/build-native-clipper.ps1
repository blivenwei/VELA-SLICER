# Build the native Clipper shim for win-x64 (ADR-047; DEP-017; ADR-049 step 3 adds Clipper 6.4.2, DEP-018, with the
# self-written patch native\snclipper\clipper1.patch; ADR-054 adds the Boost.Polygon segment Voronoi, DEP-015).
# Windows counterpart of build-native-clipper.sh. Outputs go to native\build\win-x64\ and are not committed:
#   snclipper.lib  - static library, linked into the NativeAOT executable (DirectPInvoke).
#   snclipper.dll  - for non-AOT C# callers (copied next to the app / runtimes\win-x64\native\).
#   build-native.txt - toolchain versions and SHA-256 of the outputs (send back with any report).
# Usage (PowerShell, from any directory):
#   powershell -ExecutionPolicy Bypass -File scripts\build-native-clipper.ps1
# Needs Visual Studio 2022 (or Build Tools) with the "MSVC v143 x64/x86 build tools" and a Windows SDK, and git on PATH
# (git apply is used to apply the Clipper1 patch to a temporary copy).
# If cl.exe is not on PATH, the script enters the VS developer environment (x64) found by vswhere.
# Instructions for the C# side: the win-x64 native library document under Book/70-*/ (release folder).
# This file is ASCII only on purpose: Windows PowerShell 5.1 reads BOM-less scripts in the ANSI code page.

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3
$ScriptName = 'build-native-clipper'
. (Join-Path $PSScriptRoot 'native-win-common.ps1')

$Root = $NativeRoot
$Src = Join-Path $Root 'third_party\Clipper2-PolyClipping-884ba82'
$Src1 = Join-Path $Root 'third_party\Clipper1-6.4.2'
$Boost = Join-Path $Root 'third_party\boost-polygon-1.92.0'
$Shim = Join-Path $Root 'native\snclipper'
$Out = $NativeOut
$Obj = Join-Path $Out 'obj'

# 1. Verify the vendored sources against SHA256SUMS (exit 3 on any mismatch).
#    (Boost.Polygon has no SHA256SUMS; its integrity hash is in third_party\boost-polygon-1.92.0\SOURCE.md.)
Test-Sums $Src
Test-Sums $Src1
Write-Host 'sources: SHA256SUMS OK'

# 1b. Clipper1: copy the C++ sources with CR removed to native\build\win-x64\clipper1-src and apply the self-written patch
#     (the repository never holds the modified full text). Bytes are copied as-is apart from CR, so no code page is involved.
$C1 = Join-Path $Out 'clipper1-src'
if (Test-Path $C1) { Remove-Item -Recurse -Force $C1 }
New-Item -ItemType Directory -Force -Path $C1 | Out-Null
foreach ($f in @('clipper.cpp', 'clipper.hpp')) {
    $bytes = [IO.File]::ReadAllBytes((Join-Path $Src1 "cpp\$f"))
    $kept = New-Object System.Collections.Generic.List[byte] ($bytes.Length)
    foreach ($b in $bytes) { if ($b -ne 13) { $kept.Add($b) } }
    [IO.File]::WriteAllBytes((Join-Path $C1 $f), $kept.ToArray())
}
$ErrorActionPreference = 'Continue'
Push-Location $Root
& git apply -p1 --directory=native/build/win-x64/clipper1-src native/snclipper/clipper1.patch
$applyRc = $LASTEXITCODE
Pop-Location
$ErrorActionPreference = 'Stop'
if ($applyRc -ne 0) { Fail "native\snclipper\clipper1.patch does not apply ($applyRc)" 6 }

# 2. Enter the x64 developer environment when needed.
Enter-MsvcX64

# 3. Compile. /MT = static VC runtime (NativeAOT links its runtime the same way; UCRT is made dynamic at link time).
#    /fp:precise without /fp:contract = no FMA contraction (same rounding as -ffp-contract=off on macOS).
#    /utf-8: the shims have UTF-8 comments. No /GL: LTCG objects in a .lib are tied to one exact toolset version.
New-Item -ItemType Directory -Force -Path $Obj | Out-Null
Get-ChildItem $Obj -Filter *.obj -ErrorAction SilentlyContinue | Remove-Item -Force
$common = @('/nologo', '/c', '/std:c++17', '/O2', '/DNDEBUG', '/EHsc', '/MT', '/fp:precise', '/GS', '/Gy', '/utf-8', '/W3')
# Clipper2 (PolyClipping, D-GEO-009 section 4; flags from its CPP/CMakeLists.txt): C++17, CLIPPER2_MAX_DECIMAL_PRECISION=8 (public define),
# no CLIPPER2_HI_PRECISION / USINGZ, upstream warning level /W4 /WX for the library sources, and no FP contraction
# (/fp:precise; /fp:contract and /fp:fast are refused below). The shim gets the same define so the headers compile the same way.
$c2 = @('/DCLIPPER2_MAX_DECIMAL_PRECISION=8', "/I$Src\include")
if (($common + $c2) | Where-Object { $_ -match '^/fp:(contract|fast)' }) { Fail 'FP contraction flags must not be used for Clipper2 (D-GEO-009 section 4)' 7 }
foreach ($f in @("$Src\src\clipper.engine.cpp", "$Src\src\clipper.offset.cpp", "$Src\src\clipper.rectclip.cpp")) {
    Invoke-Tool 'cl.exe' (($common | Where-Object { $_ -ne '/W3' }) + @('/W4', '/WX') + $c2 + @("/Fo$(Join-Path $Obj ([IO.Path]::GetFileNameWithoutExtension($f) + '.obj'))", $f)) $f
}
Invoke-Tool 'cl.exe' ($common + $c2 + @("/Fo$(Join-Path $Obj 'snclipper.obj')", "$Shim\snclipper.cpp")) "$Shim\snclipper.cpp"

# Clipper1 (namespace ClipperLib, no clash with Clipper2Lib); object names are prefixed so they cannot collide with Clipper2's.
# /wd4828: the upstream clipper.cpp has Latin-1 bytes in comments (not valid UTF-8); code is unaffected.
foreach ($pair in @(@("$C1\clipper.cpp", 'c1_clipper.obj'), @("$Shim\snclipper1.cpp", 'snclipper1.obj'))) {
    Invoke-Tool 'cl.exe' ($common + @('/wd4828', "/I$C1", "/Fo$(Join-Path $Obj $pair[1])", $pair[0])) $pair[0]
}
# Boost.Polygon segment Voronoi (DEP-015, header-only; ADR-054). The MSVC Boost.Config headers are vendored with the rest.
Invoke-Tool 'cl.exe' ($common + @("/I$Boost", "/Fo$(Join-Path $Obj 'snvoronoi.obj')", "$Shim\snvoronoi.cpp")) "$Shim\snvoronoi.cpp"
$objs = Get-ChildItem $Obj -Filter *.obj | ForEach-Object { $_.FullName }

# 4. Static library for NativeAOT and DLL for non-AOT callers (exports from snclipper.def).
$outs = New-NativeLibs 'snclipper' $objs "$Shim\snclipper.def" $Obj 'snclipper.obj'

# 5. Record what was built. ABI stamp: the NativeAOT publish of SlicerNet.Cli checks it (same line as SnClipperAbi in
#    SlicerNet.Cli.csproj and build-native-clipper.sh; change all three when the shim interface or a library version changes).
Write-NativeRecord 'snclipper' $outs 'snclipper 5: clipper2 2.0.1+pc884ba82; clipper1 6.4.2+sn1; voronoi boost.polygon 1.92.0+repair' 'build-native.txt'
Write-Host "built $($outs[0]) and $($outs[1])"
