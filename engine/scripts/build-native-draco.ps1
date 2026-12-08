# Build the native Draco decoder shim for win-x64 (DEP-020: draco 1.5.7; ADR-052). Windows counterpart of build-native-draco.sh.
# Outputs go to native\build\win-x64\ and are not committed: sndraco.lib (NativeAOT, DirectPInvoke), sndraco.dll (non-AOT callers),
# build-sndraco.txt (toolchain and SHA-256), sndraco-abi.txt (checked by SlicerNet.Cli.csproj SnDracoAbi).
# Usage: powershell -ExecutionPolicy Bypass -File scripts\build-native-draco.ps1
# Feature macros come from native\sndraco\draco\draco_features.h (upstream CMake defaults).
# ASCII only on purpose (Windows PowerShell 5.1 reads BOM-less scripts in the ANSI code page).

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3
$ScriptName = 'build-native-draco'
. (Join-Path $PSScriptRoot 'native-win-common.ps1')

$Src = Join-Path $NativeRoot 'third_party\draco-1.5.7'
$Shim = Join-Path $NativeRoot 'native\sndraco'
$Obj = Join-Path $NativeOut 'obj-draco'

Test-Sums $Src
Write-Host 'sources: SHA256SUMS OK'
Enter-MsvcX64

New-Item -ItemType Directory -Force -Path $Obj | Out-Null
Get-ChildItem $Obj -Filter *.obj -ErrorAction SilentlyContinue | Remove-Item -Force
$common = @('/nologo', '/c', '/std:c++17', '/O2', '/DNDEBUG', '/EHsc', '/MT', '/fp:precise', '/GS', '/Gy', '/utf-8', "/I$Shim", "/I$Src\src")
# Every .cc under src; object name = path below src\draco with separators turned into underscores (as build-native-draco.sh).
$draco = Join-Path $Src 'src\draco'
$files = @(Get-ChildItem -Recurse -File -Path (Join-Path $Src 'src') -Filter *.cc | ForEach-Object { $_.FullName })
[Array]::Sort($files, [StringComparer]::Ordinal)
foreach ($f in $files) {
    $rel = $f.Substring($draco.Length + 1)
    $o = Join-Path $Obj (([IO.Path]::ChangeExtension($rel, '.obj')) -replace '[\\/]', '_')
    Invoke-Tool 'cl.exe' ($common + @('/w', "/Fo$o", $f)) $rel
}
Invoke-Tool 'cl.exe' ($common + @('/W3', "/Fo$(Join-Path $Obj 'sndraco.obj')", "$Shim\sndraco.cpp")) 'sndraco.cpp'
$objs = Get-ChildItem $Obj -Filter *.obj | ForEach-Object { $_.FullName }

$outs = New-NativeLibs 'sndraco' $objs "$Shim\sndraco.def" $Obj 'sndraco.obj'
# Same line as SnDracoAbi in SlicerNet.Cli.csproj and build-native-draco.sh.
Write-NativeRecord 'sndraco' $outs 'sndraco 1: draco 1.5.7' 'build-sndraco.txt'
Write-Host "built $($outs[0]) and $($outs[1])"
