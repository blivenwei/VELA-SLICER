# Build the native mcut shim for win-x64 (DEP-019: mcut 1.2.0, Lix deps_src copy). Windows counterpart of build-native-mcut.sh.
# Outputs go to native\build\win-x64\ and are not committed: snmcut.lib (NativeAOT, DirectPInvoke), snmcut.dll (non-AOT callers),
# build-snmcut.txt (toolchain and SHA-256), snmcut-abi.txt (checked by SlicerNet.Cli.csproj SnMcutAbi).
# Usage: powershell -ExecutionPolicy Bypass -File scripts\build-native-mcut.ps1
# Macros as the Lix static mcut build: only MCUT_WITH_COMPUTE_HELPER_THREADPOOL=1 (no MCUT_SHARED_LIB / export macros).
# native\snmcut\snmcut_stdio.h is force-included into the mcut sources only: mcut printf goes to stderr (Worker stdout carries the protocol).
# ASCII only on purpose (Windows PowerShell 5.1 reads BOM-less scripts in the ANSI code page).

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3
$ScriptName = 'build-native-mcut'
. (Join-Path $PSScriptRoot 'native-win-common.ps1')

$Src = Join-Path $NativeRoot 'third_party\mcut-1.2.0'
$Shim = Join-Path $NativeRoot 'native\snmcut'
$Obj = Join-Path $NativeOut 'obj-mcut'

Test-Sums $Src
Write-Host 'sources: SHA256SUMS OK'
Enter-MsvcX64

New-Item -ItemType Directory -Force -Path $Obj | Out-Null
Get-ChildItem $Obj -Filter *.obj -ErrorAction SilentlyContinue | Remove-Item -Force
# /fp:precise without /fp:contract = no FMA contraction (same as -ffp-contract=off on macOS). /w on vendor sources only (as -w).
$common = @('/nologo', '/c', '/O2', '/DNDEBUG', '/DMCUT_WITH_COMPUTE_HELPER_THREADPOOL=1', '/EHsc', '/MT', '/fp:precise', '/GS', '/Gy', '/utf-8', '/bigobj', "/I$Src\include")
$redir = "/FI$Shim\snmcut_stdio.h"
foreach ($f in @('mcut', 'kernel', 'hmesh', 'math', 'bvh', 'frontend', 'preproc')) {
    Invoke-Tool 'cl.exe' ($common + @('/std:c++17', '/w', $redir, "/Fo$(Join-Path $Obj "$f.obj")", "$Src\source\$f.cpp")) "$f.cpp"
}
Invoke-Tool 'cl.exe' ($common + @('/TC', '/w', $redir, "/Fo$(Join-Path $Obj 'shewchuk.obj')", "$Src\source\shewchuk.c")) 'shewchuk.c'
Invoke-Tool 'cl.exe' ($common + @('/std:c++17', '/W3', "/Fo$(Join-Path $Obj 'snmcut.obj')", "$Shim\snmcut.cpp")) 'snmcut.cpp'
$objs = Get-ChildItem $Obj -Filter *.obj | ForEach-Object { $_.FullName }

$outs = New-NativeLibs 'snmcut' $objs "$Shim\snmcut.def" $Obj 'snmcut.obj'
# Same line as SnMcutAbi in SlicerNet.Cli.csproj and build-native-mcut.sh.
Write-NativeRecord 'snmcut' $outs 'snmcut 2: mcut 1.2.0' 'build-snmcut.txt'
Write-Host "built $($outs[0]) and $($outs[1])"
