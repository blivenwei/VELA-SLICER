# Build the native SVG parser shim for win-x64 (DEP-021: nanosvg, Lix 3bd21e04 deps_src copy; ADR-053). Windows counterpart of build-native-svg.sh.
# Outputs go to native\build\win-x64\ and are not committed: snsvg.lib (NativeAOT, DirectPInvoke), snsvg.dll (non-AOT callers),
# build-snsvg.txt (toolchain and SHA-256), snsvg-abi.txt (checked by SlicerNet.Cli.csproj SnSvgAbi).
# Usage: powershell -ExecutionPolicy Bypass -File scripts\build-native-svg.ps1
# ASCII only on purpose (Windows PowerShell 5.1 reads BOM-less scripts in the ANSI code page).

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3
$ScriptName = 'build-native-svg'
. (Join-Path $PSScriptRoot 'native-win-common.ps1')

$Src = Join-Path $NativeRoot 'third_party\nanosvg'
$Shim = Join-Path $NativeRoot 'native\snsvg'
$Obj = Join-Path $NativeOut 'obj-svg'

Test-Sums $Src
Write-Host 'sources: SHA256SUMS OK'
Enter-MsvcX64

New-Item -ItemType Directory -Force -Path $Obj | Out-Null
Get-ChildItem $Obj -Filter *.obj -ErrorAction SilentlyContinue | Remove-Item -Force
# nanosvg.h is upstream as-is; /w on this one translation unit (as -w on macOS). snsvg.cpp defines NANOSVG_IMPLEMENTATION.
Invoke-Tool 'cl.exe' @('/nologo', '/c', '/std:c++17', '/O2', '/DNDEBUG', '/EHsc', '/MT', '/fp:precise', '/GS', '/Gy', '/utf-8', '/w', "/I$Src",
    "/Fo$(Join-Path $Obj 'snsvg.obj')", "$Shim\snsvg.cpp") 'snsvg.cpp'
$objs = @(Join-Path $Obj 'snsvg.obj')

$outs = New-NativeLibs 'snsvg' $objs "$Shim\snsvg.def" $Obj 'snsvg.obj'
# Same line as SnSvgAbi in SlicerNet.Cli.csproj and build-native-svg.sh.
Write-NativeRecord 'snsvg' $outs 'snsvg 1: nanosvg lix-3bd21e04' 'build-snsvg.txt'
Write-Host "built $($outs[0]) and $($outs[1])"
