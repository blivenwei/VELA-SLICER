# Shared helpers for the win-x64 native build scripts (build-native-*.ps1). Dot-source it:
#   . (Join-Path $PSScriptRoot 'native-win-common.ps1')
# Each caller sets $ScriptName first (used in error messages). Exit codes: 3 sources do not match SHA256SUMS,
# 4 no MSVC x64 toolchain, 5 cl / lib / link failed (raised by Invoke-Tool).
# ASCII only on purpose (Windows PowerShell 5.1 reads BOM-less scripts in the ANSI code page).

$NativeRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$NativeOut = Join-Path $NativeRoot 'native\build\win-x64'

function Fail([string]$msg, [int]$code = 1) {
    Write-Host "${ScriptName}: $msg" -ForegroundColor Red
    exit $code
}

# Verify vendored sources against <dir>\SHA256SUMS (shasum format: '<sha256>  <relative path>').
function Test-Sums([string]$dir) {
    $sums = Join-Path $dir 'SHA256SUMS'
    if (-not (Test-Path $sums)) { Fail "missing $sums" 3 }
    $bad = 0
    foreach ($line in Get-Content $sums) {
        if ($line.Trim() -eq '') { continue }
        $parts = $line -split '\s+', 2
        $want = $parts[0].ToLowerInvariant()
        $rel = $parts[1].TrimStart('*').Replace('/', '\')
        $file = Join-Path $dir $rel
        if (-not (Test-Path -LiteralPath $file)) { Write-Host "MISSING $rel"; $bad++; continue }
        $got = (Get-FileHash -Algorithm SHA256 -LiteralPath $file).Hash.ToLowerInvariant()
        if ($got -ne $want) { Write-Host "MISMATCH $rel"; $bad++ }
    }
    if ($bad -ne 0) {
        Fail "$dir does not match SHA256SUMS ($bad file(s)); check that git did not convert line endings (core.autocrlf)" 3
    }
}

# Locate vcvarsall.bat without the Visual Studio Installer (portable / copied VS trees have no vswhere registration):
# SN_VCVARSALL, then VSINSTALLDIR, then the usual VS 2022 folders.
function Find-VcVarsAll {
    if ($env:SN_VCVARSALL -and (Test-Path -LiteralPath $env:SN_VCVARSALL)) { return $env:SN_VCVARSALL }
    if ($env:VSINSTALLDIR) {
        $p = Join-Path $env:VSINSTALLDIR 'VC\Auxiliary\Build\vcvarsall.bat'
        if (Test-Path -LiteralPath $p) { return $p }
    }
    foreach ($base in @($env:ProgramFiles, ${env:ProgramFiles(x86)})) {
        if (-not $base) { continue }
        foreach ($ed in @('Enterprise', 'Professional', 'Community', 'BuildTools')) {
            $p = Join-Path $base "Microsoft Visual Studio\2022\$ed\VC\Auxiliary\Build\vcvarsall.bat"
            if (Test-Path -LiteralPath $p) { return $p }
        }
    }
    return $null
}

# Enter the x64 developer environment when cl.exe is not already on PATH: run vcvarsall.bat amd64 in cmd and import its
# environment into this process (cl / lib / link, INCLUDE, LIB; also what NativeAOT links with under IlcUseEnvironmentalTools).
function Enter-MsvcX64 {
    $env:VSLANG = '1033'   # English compiler messages where the English language pack is installed
    if (-not (Get-Command cl.exe -ErrorAction SilentlyContinue)) {
        $vcvars = Find-VcVarsAll
        if (-not $vcvars) { Fail 'cl.exe not on PATH and vcvarsall.bat not found; set SN_VCVARSALL to <VS 2022>\VC\Auxiliary\Build\vcvarsall.bat' 4 }
        $ErrorActionPreference = 'Continue'   # vcvarsall prints harmless messages on stderr (for example when vswhere is absent)
        $lines = & cmd.exe /d /c "`"$vcvars`" amd64 >nul 2>nul && set" 2>$null
        $ErrorActionPreference = 'Stop'
        foreach ($line in $lines) {
            $i = "$line".IndexOf('=')
            if ($i -gt 0) { [Environment]::SetEnvironmentVariable("$line".Substring(0, $i), "$line".Substring($i + 1), 'Process') }
        }
        if (-not (Get-Command cl.exe -ErrorAction SilentlyContinue)) { Fail "$vcvars amd64 did not put cl.exe on PATH (MSVC v143 x64 tools missing?)" 4 }
    }
    if ($env:VSCMD_ARG_TGT_ARCH -and $env:VSCMD_ARG_TGT_ARCH -ne 'x64') {
        Fail "developer environment targets '$($env:VSCMD_ARG_TGT_ARCH)', need x64 (use the x64 Native Tools prompt)" 4
    }
}

# Run cl / lib / link; exit 5 on failure. Tool output goes to the host, never into a function's return value.
function Invoke-Tool([string]$tool, [string[]]$toolArgs, [string]$what) {
    & $tool @toolArgs | Out-Host
    if ($LASTEXITCODE -ne 0) { Fail "$tool failed on $what ($LASTEXITCODE)" 5 }
}

# Static library (NativeAOT, DirectPInvoke) + DLL (non-AOT callers) from the same objects.
# The DLL links the VC runtime statically and the UCRT dynamically (no VC++ redistributable needed); exports come from the .def.
# /IMPLIB goes to the object directory: by default LINK writes <name>.lib next to the DLL, which would overwrite the static
# library (NativeAOT would then link the import library and need the DLL at run time).
function New-NativeLibs([string]$name, [string[]]$objs, [string]$def, [string]$objDir, [string]$probeObj) {
    $lib = Join-Path $NativeOut "$name.lib"
    $dll = Join-Path $NativeOut "$name.dll"
    Invoke-Tool 'lib.exe' (@('/nologo', "/OUT:$lib") + $objs) "$name.lib"
    Invoke-Tool 'link.exe' (@('/nologo', '/DLL', '/MACHINE:X64', '/OPT:REF', '/OPT:ICF', '/INCREMENTAL:NO', "/DEF:$def", "/OUT:$dll",
        "/IMPLIB:$(Join-Path $objDir "$name-dll-import.lib")", '/NODEFAULTLIB:libucrt.lib', 'ucrt.lib') + $objs) "$name.dll"
    $members = (& lib.exe /nologo /LIST $lib) -join "`n"
    if ($LASTEXITCODE -ne 0 -or $members -notmatch [regex]::Escape($probeObj)) { Fail "$lib is not the static library (members: $members)" 5 }
    return @($lib, $dll)
}

# build-<name>.txt (toolchain + SHA-256 of the outputs) and the ABI stamp <name>-abi.txt read by SlicerNet.Cli.csproj.
function Write-NativeRecord([string]$name, [string[]]$outputs, [string]$abi, [string]$infoFile) {
    $ErrorActionPreference = 'Continue'   # PowerShell 5.1 turns redirected native stderr into errors
    # Version number only: the banner is localized (non-ASCII) on Chinese Windows when no English language pack is installed.
    $clBanner = (& cl.exe 2>&1 | Select-Object -First 1 | ForEach-Object { "$_" }) -join ''
    if ($clBanner -match '(\d+\.\d+\.\d+(\.\d+)?)') { $clBanner = "Microsoft C/C++ x64 $($Matches[1])" }
    $commit = (& git -C $NativeRoot rev-parse HEAD 2>&1 | ForEach-Object { "$_" }) -join ''
    $ErrorActionPreference = 'Stop'
    $info = @("commit: $commit", "cl: $clBanner", "vs: $env:VSINSTALLDIR", "windows sdk: $env:WindowsSDKVersion")
    foreach ($o in $outputs) { $info += "$([IO.Path]::GetFileName($o)) sha256: $((Get-FileHash -Algorithm SHA256 $o).Hash.ToLowerInvariant())" }
    $info += "abi: $abi"
    $info | Set-Content -Encoding ASCII (Join-Path $NativeOut $infoFile)
    $abi | Set-Content -Encoding ASCII (Join-Path $NativeOut "$name-abi.txt")
    $info | ForEach-Object { Write-Host $_ }
}
