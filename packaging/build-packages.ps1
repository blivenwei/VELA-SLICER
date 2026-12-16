# Builds the Windows release packages, as OrcaSlicer's release does (.github/workflows/build_orca.yml: an NSIS installer and a
# portable zip of the same program folder):
#   out\packages\Vela-Slicer.NET_Windows_<version>_portable.zip     the program folder, files at the top level of the zip
#   out\packages\Vela-Slicer.NET_Windows_Installer_<version>.exe    NSIS installer of the same files (needs NSIS, see -Nsis)
#   out\packages\Vela-Slicer.NET_Windows_<version>_update.json   the in-app update's manifest (D-PKG-003, ADR-062): every file of the
#                                                                 program folder with size and SHA-256, the two packages, the notes
#   out\packages\Vela-Slicer.NET_Windows_<version>_update.json.sig  its signature (only with -UpdateSigningKey; releases are not signed
#                                                                 while the app trusts no key, D-PKG-003 3)
#   out\packages\*.sha256
# <version> is the desktop app's version (Vela.Desktop.exe product version without the "+commit" suffix); the program folder gets a
# release.json with it (written after the checks of step 5), so the packaged app shows that version, not "dev".
#
#   pwsh packaging\build-packages.ps1 [-Nsis <folder with makensis.exe>] [-OutDir <folder>] [-PortableOnly] [-VcRuntime <.vsix>] [-WebView2Setup <.exe>]
#        [-UpdateSigningKey <key file>] [-PreviousManifest <last release's _update.json>] [-InstallerRequired | -InstallerChangeIsCompatible]
#        [-MinFrom <x.y.z>] [-NotesFile <notes.md>]
#
# In-app update (D-PKG-003, ADR-062): the program folder also gets Vela.Updater.exe (published self-contained as one trimmed file, so a
# copy runs from the temporary folder), update-manifest.json (this version's file list, so the installed copy knows its own files) and
# install-files.txt (what the uninstaller deletes; the update keeps it current). The release manifest beside the packages lists the same
# files plus the packages; it is signed with -UpdateSigningKey <encrypted key file> (password from VELA_UPDATE_KEY_PASSWORD or asked; the
# key file must be outside the source tree; make keys with update-signing-key.ps1) and the signature is checked at once against the public
# keys in app\src\Vela.Update\UpdateSignature.cs. Without a key no .sig is written: the owner decided on 12-15 not to sign releases
# (the program is open source; users who distrust the in-app update download from GitHub), and an app whose UpdateKeys.Release is empty
# accepts the unsigned manifest of the project's own GitHub release and updates file by file after checking every file's SHA-256. Once a
# key is written into UpdateKeys.Release, building without -UpdateSigningKey stops (that app would refuse the unsigned manifest).
# installer_required: needed when the major version rises or the installer script changed since -PreviousManifest; a changed (or unknown)
# installer stops the build unless -InstallerRequired or -InstallerChangeIsCompatible says which.
# -UpdateTestHooks (test builds only, never for release): the app and the updater read a local release feed and an extra trusted key from
# the environment (VELA_UPDATE_TEST_FEED, VELA_UPDATE_TEST_PUBLIC_KEY), see Vela.Update.
#
# The program is published self-contained for win-x64 (the .NET runtime is in the package; slicecore\ is the engine published
# without NativeAOT, so no C++ toolchain is needed). NSIS 3 is needed only for the installer: pass its folder with -Nsis, or set
# NSIS_HOME, or have makensis.exe on PATH. The script installs nothing; publishing with a runtime identifier rewrites the
# projects' packages.lock.json files, so the script puts them back afterwards.
#
# User data never goes into the packages: without a data_dir folder beside Vela.Desktop.exe the app keeps it in
# %APPDATA%\Vela Slicer.NET; create an empty data_dir folder beside it to keep the data there (portable use).
#
# VC++ runtime: as OrcaSlicer (CMakeLists.txt: InstallRequiredSystemLibraries, installed beside orca-slicer.exe), the packages
# carry the Microsoft Visual C++ runtime DLLs app-local, so the target PC needs no VC++ 2015-2022 redistributable. The files come
# unmodified from Visual Studio's redist folder VC\Redist\MSVC\14.52.37025\x64\Microsoft.VC145.CRT, which Microsoft publishes as
# the Visual Studio component package below (pinned by SHA-256, as Orca pins NSIS); the DLLs are the same files, byte for byte,
# as in OrcaSlicer 2.5.2's portable zip. The script downloads it to <OutDir>\downloads (once) or takes it from -VcRuntime, checks
# its hash, each DLL's hash and Microsoft signature, and puts the same eight DLLs Orca ships beside Vela.Desktop.exe. The PE
# import tables of the program's files are then checked: a runtime DLL outside the eight stops the build, and slicecore\ gets
# the ones the engine imports, if any (today none).
# python\ is the python.org embeddable distribution and carries its own vcruntime140.dll and vcruntime140_1.dll.
# WebView2 Runtime (D-PKG-001 3.3): the online model pages and the sign-in windows need Microsoft Edge WebView2, which Windows 11 and
# most Windows 10 PCs have. The installer carries Microsoft's Evergreen Bootstrapper (MicrosoftEdgeWebview2Setup.exe, about 2 MB,
# pinned by SHA-256 and checked for Microsoft's signature; downloaded to <OutDir>\downloads or taken from -WebView2Setup) and runs
# it with /silent /install when the runtime's registry key is missing (the bootstrapper downloads the runtime, so it needs the
# internet; a failure does not stop the installation). The portable zip does not carry it: the app offers to download and run it
# (D-PKG-002), and WebView2-说明.txt in the zip says so.
# Nothing Microsoft-made is committed to the repository.
#
# Plugins (owner 2026-12-14 "发布包和绿色版不用带插件了，现在有在线插件安装"): the packages carry no plugins. The app is published
# with -p:U1BundlePlugins=false, so the program has no plugins\ seed folder and preinstalls nothing; users install plugins from the
# plugin manager's Online plugins page (github.com/velaslicer-plugins). The plugin runtime (python\) stays. A local build of this
# repository still seeds the Snapmaker Space plugin. The checks below stop the build if a plugins\ folder reaches the program.

param(
    [string]$Nsis = '',
    [string]$OutDir = '',
    [switch]$PortableOnly,
    # The Visual Studio component package with the VC++ runtime (Microsoft.VC.14.52.CRT.Redist.X64.base.vsix), already downloaded;
    # default: download it from Microsoft. Its SHA-256 must match the pinned one either way.
    [string]$VcRuntime = '',
    # Microsoft's WebView2 Evergreen Bootstrapper (MicrosoftEdgeWebview2Setup.exe), already downloaded; default: download it from
    # Microsoft. Its SHA-256 must match the pinned one either way. Not used with -PortableOnly.
    [string]$WebView2Setup = '',
    # Test build only: a per-user installer that writes no registry and no shortcuts (default folder %TEMP%\Vela Slicer.NET), so
    # install and uninstall can be checked with /S /D=<folder> without administrator rights. Not for release.
    [switch]$SmokeTestInstaller,
    # In-app update (see the header).
    [string]$UpdateSigningKey = $env:VELA_UPDATE_SIGNING_KEY,
    [string]$PreviousManifest = '',
    [switch]$InstallerRequired,
    [switch]$InstallerChangeIsCompatible,
    [string]$MinFrom = '1.0.1',
    [string]$NotesFile = '',
    [switch]$UpdateTestHooks
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3
function Fail([string]$msg) { Write-Host "build-packages: $msg" -ForegroundColor Red; exit 1 }
if (-not $IsWindows) { Fail 'Windows only.' }

$Root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
. (Join-Path $PSScriptRoot 'update-signing.ps1')
if ($InstallerRequired -and $InstallerChangeIsCompatible) { Fail 'give -InstallerRequired or -InstallerChangeIsCompatible, not both' }
if ($MinFrom -notmatch '^\d+\.\d+\.\d+$') { Fail "-MinFrom '$MinFrom' is not x.y.z" }
if ($UpdateSigningKey) {
    if (-not (Test-Path -LiteralPath $UpdateSigningKey)) { Fail "signing key not found: $UpdateSigningKey" }
    $UpdateSigningKey = (Resolve-Path -LiteralPath $UpdateSigningKey).Path
    if ($UpdateSigningKey.StartsWith($Root + '\', [StringComparison]::OrdinalIgnoreCase)) { Fail 'the signing key must not be inside the source tree' }
    $signingPassword = Read-UpdateKeyPassword $UpdateSigningKey
    try { $signingPublic = [VelaUpdateSigning]::PublicKey((Get-Content -Raw -LiteralPath $UpdateSigningKey), $signingPassword) }
    catch { Fail "the signing key could not be opened (wrong password?): $($_.Exception.InnerException.Message)" }
    $trustedKeys = @(Get-TrustedUpdateKeys (Join-Path $Root 'app\src\Vela.Update\UpdateSignature.cs'))
    if ($UpdateTestHooks) { $trustedKeys += $signingPublic[0] }   # test builds trust the test key through VELA_UPDATE_TEST_PUBLIC_KEY
    if ($trustedKeys -notcontains $signingPublic[0]) { Fail "key $($signingPublic[1]) is not among the keys the app trusts (UpdateKeys.Release in app\src\Vela.Update\UpdateSignature.cs)" }
}
elseif (-not $UpdateTestHooks -and (Get-TrustedUpdateKeys (Join-Path $Root 'app\src\Vela.Update\UpdateSignature.cs')).Count -gt 0) {   # the function returns the list as one object
    Fail 'the app trusts a release key (UpdateKeys.Release in app\src\Vela.Update\UpdateSignature.cs): pass -UpdateSigningKey, an unsigned manifest would be refused'
}
if ($PreviousManifest -and -not (Test-Path -LiteralPath $PreviousManifest)) { Fail "previous manifest not found: $PreviousManifest" }
if ($NotesFile -and -not (Test-Path -LiteralPath $NotesFile)) { Fail "notes file not found: $NotesFile" }
if ($OutDir -eq '') { $OutDir = Join-Path $Root 'out\packages' }
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$OutDir = (Resolve-Path $OutDir).Path

# ---- VC++ runtime (see the header) ----
$VcrtVersion = '14.52.37025'   # VC\Redist\MSVC\<this>; the DLLs' file version is 14.52.37029.0
$VcrtPackage = 'Microsoft.VC.14.52.CRT.Redist.X64.base.vsix'
$VcrtUrl = 'https://download.visualstudio.microsoft.com/download/pr/aad09a18-fd5d-45d3-91e5-9fc87e932d9f/40d09d7e3ee369b84c7fb47cb76e773c54f2614e24d72fbcbf38a3821f67f86b/Microsoft.VC.14.52.CRT.Redist.X64.base.vsix'
$VcrtSha256 = '40d09d7e3ee369b84c7fb47cb76e773c54f2614e24d72fbcbf38a3821f67f86b'
$VcrtFolder = "Contents/VC/Redist/MSVC/$VcrtVersion/x64/Microsoft.VC145.CRT/"
# The DLLs CMake's InstallRequiredSystemLibraries installs beside orca-slicer.exe (the eight in OrcaSlicer 2.5.2's portable zip),
# with their SHA-256: only these may be bundled.
$VcrtDlls = [ordered]@{
    'concrt140.dll'            = '8efda0374a4b4df975feeefbea3d86cafdd36802a0144c3d261295bd268071c7'
    'msvcp140.dll'             = '59d325227321d52b9a523ea401ce6787a5d59f78229a0ff3a6f124e5d3445685'
    'msvcp140_1.dll'           = '1c6522f4d005539109aa040f063659704bfda94a224142f50942573cfbcf7ec9'
    'msvcp140_2.dll'           = '56318c983acc3914f8523be61f6b1f1c91e6c1ae4b6c531169882aa59baaec6b'
    'msvcp140_atomic_wait.dll' = '8b10c6bd4c3c427ce7c8be96ef0fef0f8187bc236962be62a03caef834b37dcd'
    'msvcp140_codecvt_ids.dll' = '695dbb4921cc1536429d238488cbee73581357a2fa05bb5c87b0f6ae48efcaca'
    'vcruntime140.dll'         = 'eb1ee979bf02324712346e5bdbfc59c785388bc50d18cc2688aae4b0734915a0'
    'vcruntime140_1.dll'       = 'a14b4a42a2c6df04d6d53a8340816023d953406f7f3d94996c7cab30c414ff63'
}
# ---- WebView2 Evergreen Bootstrapper (see the header) ----
# go.microsoft.com/fwlink/p/?LinkId=2124703 (the link Microsoft gives for it, the one OrcaSlicer's WebView.cpp downloads) redirected
# here on 2026-12-14; Microsoft replaces the file behind the link from time to time, so the file is pinned by its own address and hash.
$Wv2Name = 'MicrosoftEdgeWebview2Setup.exe'
$Wv2Version = '1.3.327.25'
$Wv2Url = 'https://msedge.sf.dl.delivery.mp.microsoft.com/filestreamingservice/files/6bc1cc9e-830a-4e02-b84e-12837808139d/MicrosoftEdgeWebview2Setup.exe'
$Wv2Sha256 = 'aa0d34bc63ae42c4f6164c2ee6ecfdf573004a2d073234ef23394a8d8ada2577'

# Names of the VC++ runtime (not the Universal CRT, api-ms-win-crt-* / ucrtbase.dll, which is part of Windows 10 and 11).
$VcrtName = '^(?i)(vcruntime140(_1|_threads)?|msvcp140(_\w+)?|concrt140|vccorlib140|vcomp140|vcamp140)\.dll$'

# The DLL names a PE file imports (import and delay-import tables); $null when the file is not a PE image.
function Get-PeImports([string]$path) {
    $d = [IO.File]::ReadAllBytes($path)
    if ($d.Length -lt 64 -or $d[0] -ne 0x4D -or $d[1] -ne 0x5A) { return $null }
    $pe = [BitConverter]::ToInt32($d, 0x3c)
    if ($pe -lt 0 -or $pe + 24 -gt $d.Length -or [BitConverter]::ToUInt32($d, $pe) -ne 0x4550) { return $null }
    $sections = [BitConverter]::ToUInt16($d, $pe + 6)
    $optSize = [BitConverter]::ToUInt16($d, $pe + 20)
    $opt = $pe + 24
    $dirs = $opt + $(if ([BitConverter]::ToUInt16($d, $opt) -eq 0x20b) { 112 } else { 96 })
    $sec = @(for ($i = 0; $i -lt $sections; $i++) {
        $s = $opt + $optSize + 40 * $i
        [pscustomobject]@{ Va = [BitConverter]::ToUInt32($d, $s + 12); Size = [Math]::Max([BitConverter]::ToUInt32($d, $s + 8), [BitConverter]::ToUInt32($d, $s + 16)); Raw = [BitConverter]::ToUInt32($d, $s + 20) }
    })
    $offset = { param([uint32]$rva) foreach ($s in $sec) { if ($rva -ge $s.Va -and $rva -lt $s.Va + $s.Size) { return [int64]($rva - $s.Va + $s.Raw) } }; return -1 }
    $names = New-Object System.Collections.Generic.List[string]
    foreach ($table in @(@{ Index = 1; Step = 20; Name = 12 }, @{ Index = 13; Step = 32; Name = 4 })) {
        $rva = [BitConverter]::ToUInt32($d, $dirs + 8 * $table.Index)
        if ($rva -eq 0) { continue }
        $o = & $offset $rva
        while ($o -ge 0 -and $o + $table.Step -le $d.Length) {
            $nameRva = [BitConverter]::ToUInt32($d, $o + $table.Name)
            if ($nameRva -eq 0) { break }
            $n = & $offset $nameRva
            if ($n -lt 0) { break }
            $end = [Array]::IndexOf($d, [byte]0, [int]$n)
            $names.Add([Text.Encoding]::ASCII.GetString($d, $n, $end - $n))
            $o += $table.Step
        }
    }
    return , $names.ToArray()
}

# The pinned VC++ runtime DLLs, checked, in a folder of their own: name -> path.
function Get-VcRuntimeFiles {
    $package = $VcRuntime
    if (-not $package) {
        $downloads = Join-Path $OutDir 'downloads'
        New-Item -ItemType Directory -Force -Path $downloads | Out-Null
        $package = Join-Path $downloads $VcrtPackage
        if (-not (Test-Path -LiteralPath $package) -or (Get-FileHash -Algorithm SHA256 -LiteralPath $package).Hash -ne $VcrtSha256) {
            Write-Host "downloading $VcrtPackage from Microsoft"
            Invoke-WebRequest -Uri $VcrtUrl -OutFile "$package.part" -UseBasicParsing
            Move-Item -Force "$package.part" $package
        }
    }
    if (-not (Test-Path -LiteralPath $package)) { Fail "VC++ runtime package not found: $package" }
    $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $package).Hash.ToLowerInvariant()
    if ($hash -ne $VcrtSha256) { Fail "$package has SHA-256 $hash, expected $VcrtSha256" }
    $dir = Join-Path $OutDir 'vcruntime'
    if (Test-Path $dir) { Remove-Item -Recurse -Force $dir }
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($package)
    $files = [ordered]@{}
    try {
        foreach ($name in $VcrtDlls.Keys) {
            $entry = $zip.GetEntry($VcrtFolder + $name)
            if (-not $entry) { Fail "$VcrtPackage has no $VcrtFolder$name" }
            $target = Join-Path $dir $name
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $target)
            $h = (Get-FileHash -Algorithm SHA256 -LiteralPath $target).Hash.ToLowerInvariant()
            if ($h -ne $VcrtDlls[$name]) { Fail "$name in $VcrtPackage has SHA-256 $h, expected $($VcrtDlls[$name])" }
            $sig = Get-AuthenticodeSignature -LiteralPath $target
            if ($sig.Status -ne 'Valid' -or "$($sig.SignerCertificate?.Subject)" -notmatch '(^|, )O=Microsoft Corporation(,|$)') {
                Fail "$name is not validly signed by Microsoft ($($sig.Status), $($sig.SignerCertificate?.Subject))"
            }
            $files[$name] = $target
        }
    } finally { $zip.Dispose() }
    return $files
}

# The pinned WebView2 bootstrapper, checked (hash, Microsoft signature, version): its path.
function Get-WebView2Bootstrapper {
    $file = $WebView2Setup
    if (-not $file) {
        $downloads = Join-Path $OutDir 'downloads'
        New-Item -ItemType Directory -Force -Path $downloads | Out-Null
        $file = Join-Path $downloads $Wv2Name
        if (-not (Test-Path -LiteralPath $file) -or (Get-FileHash -Algorithm SHA256 -LiteralPath $file).Hash -ne $Wv2Sha256) {
            Write-Host "downloading $Wv2Name from Microsoft"
            try { Invoke-WebRequest -Uri $Wv2Url -OutFile "$file.part" -UseBasicParsing }
            catch { Fail "could not download $Wv2Name ($($_.Exception.Message)); if Microsoft has replaced it, take the new one from https://go.microsoft.com/fwlink/p/?LinkId=2124703 and update the pinned address, version and SHA-256 (or pass -WebView2Setup)" }
            Move-Item -Force "$file.part" $file
        }
    }
    if (-not (Test-Path -LiteralPath $file)) { Fail "WebView2 bootstrapper not found: $file" }
    $hash = (Get-FileHash -Algorithm SHA256 -LiteralPath $file).Hash.ToLowerInvariant()
    if ($hash -ne $Wv2Sha256) { Fail "$file has SHA-256 $hash, expected $Wv2Sha256" }
    $sig = Get-AuthenticodeSignature -LiteralPath $file
    if ($sig.Status -ne 'Valid' -or "$($sig.SignerCertificate?.Subject)" -notmatch '(^|, )O=Microsoft Corporation(,|$)') {
        Fail "$file is not validly signed by Microsoft ($($sig.Status), $($sig.SignerCertificate?.Subject))"
    }
    $v = (Get-Item -LiteralPath $file).VersionInfo.FileVersion
    if ($v -ne $Wv2Version) { Fail "$file has version $v, expected $Wv2Version" }
    Write-Host "WebView2 bootstrapper $Wv2Version for the installer"
    return (Resolve-Path -LiteralPath $file).Path
}

# Puts the eight pinned VC++ runtime DLLs beside Vela.Desktop.exe, as OrcaSlicer installs them beside orca-slicer.exe, then
# checks every file of the program folder against them (PE import tables). A file belongs to the program in the nearest of
# these folders above it: slicecore\ (slicecore.exe), python\ (python.exe), else the top folder (Vela.Desktop.exe,
# slicer-cli.exe; the app loads every other native DLL in its own process). The top folder has all eight; slicecore\ gets the
# ones its files import (today none: the engine's native DLLs link the runtime statically); python\ keeps its own copies. A
# runtime DLL outside the eight, or one a folder already had (other than python\'s), stops the build.
function Add-VcRuntime([string]$stage) {
    $files = Get-VcRuntimeFiles
    foreach ($n in $files.Keys) {
        $target = Join-Path $stage $n
        if (Test-Path -LiteralPath $target) { Fail "$n is already in the program folder: it would replace the bundled VC++ runtime" }
        Copy-Item -LiteralPath $files[$n] -Destination $target
    }
    $roots = @('slicecore', 'python')
    $need = @{}
    foreach ($f in Get-ChildItem -LiteralPath $stage -Recurse -File | Where-Object { $_.Extension -in '.dll', '.exe', '.pyd' }) {
        $rel = $f.FullName.Substring($stage.Length + 1)
        $root = $roots | Where-Object { $rel.StartsWith($_ + '\', [StringComparison]::OrdinalIgnoreCase) } | Select-Object -First 1
        if (-not $root) { $root = '' }
        $imports = Get-PeImports $f.FullName
        if (-not $imports) { continue }
        foreach ($i in $imports) {
            if ($i -match $VcrtName) {
                if (-not $need.ContainsKey($root)) { $need[$root] = @{} }
                $need[$root][$i.ToLowerInvariant()] = $rel
            }
        }
    }
    $extra = @()
    foreach ($root in ($need.Keys | Sort-Object)) {
        $folder = if ($root) { Join-Path $stage $root } else { $stage }
        foreach ($n in $need[$root].Keys) {
            if (-not $files.Contains($n)) { Fail "$($need[$root][$n]) imports $n, which is not among the bundled VC++ runtime DLLs" }
            if ($root -eq '' -or $root -eq 'python') {
                if (-not (Test-Path -LiteralPath (Join-Path $folder $n))) { Fail "$($need[$root][$n]) imports $n, which $root\ does not have" }
                continue
            }
            # slicecore\: the DLL and the runtime DLLs it imports in turn.
            $queue = New-Object System.Collections.Generic.Queue[string]
            $queue.Enqueue($n)
            while ($queue.Count) {
                $m = $queue.Dequeue()
                $target = Join-Path $folder $m
                if (Test-Path -LiteralPath $target) { continue }
                if (-not $files.Contains($m)) { Fail "$root\$n imports $m, which is not among the bundled VC++ runtime DLLs" }
                Copy-Item -LiteralPath $files[$m] -Destination $target
                $extra += "$root\$m"
                foreach ($i in (Get-PeImports $target)) { if ($i -match $VcrtName) { $queue.Enqueue($i.ToLowerInvariant()) } }
            }
        }
    }
    Write-Host "VC++ runtime $VcrtVersion app-local: $($files.Keys -join ', ')$(if ($extra) { '; also ' + ($extra -join ', ') })"
}

$makensis = $null
if (-not $PortableOnly) {
    $candidates = @()
    if ($Nsis) { $candidates += Join-Path $Nsis 'makensis.exe' }
    if ($env:NSIS_HOME) { $candidates += Join-Path $env:NSIS_HOME 'makensis.exe' }
    $onPath = Get-Command makensis.exe -ErrorAction SilentlyContinue
    if ($onPath) { $candidates += $onPath.Source }
    $makensis = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    if (-not $makensis) { Fail 'makensis.exe not found: pass -Nsis <NSIS folder>, set NSIS_HOME, or use -PortableOnly.' }
    $wv2Setup = Get-WebView2Bootstrapper
}
$wv2Readme = Join-Path $PSScriptRoot 'WebView2-说明.txt'
if (-not (Test-Path -LiteralPath $wv2Readme)) { Fail "missing $wv2Readme" }

$desktop = Join-Path $Root 'app\src\Vela.Desktop\Vela.Desktop.csproj'
$updater = Join-Path $Root 'app\src\Vela.Updater\Vela.Updater.csproj'
$testHooks = @(if ($UpdateTestHooks) { '-p:VelaUpdateTestHooks=true' })
$engine = Join-Path $Root 'engine\src\SlicerNet.Cli\SlicerNet.Cli.csproj'
$profiles = Join-Path $Root 'app\resources\profiles'
foreach ($need in @($desktop, $updater, $engine, (Join-Path $profiles 'Snapmaker.json'), (Join-Path $Root 'app\contracts'), (Join-Path $Root 'LICENSE'))) {
    if (-not (Test-Path -LiteralPath $need)) { Fail "missing $need (run from the open-source tree)" }
}

$stageRoot = Join-Path $OutDir 'stage'
$stage = Join-Path $stageRoot 'Vela Slicer.NET'
if (Test-Path $stageRoot) { Remove-Item -Recurse -Force $stageRoot }
New-Item -ItemType Directory -Force -Path $stage | Out-Null

# Publishing for win-x64 rewrites packages.lock.json; keep the committed ones.
$locks = @(Get-ChildItem -Path (Join-Path $Root 'app'), (Join-Path $Root 'engine') -Recurse -Filter packages.lock.json -File |
    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' })
$saved = @{}
foreach ($l in $locks) { $saved[$l.FullName] = [IO.File]::ReadAllBytes($l.FullName) }
try {
    # 1. The desktop app with slicer-cli, self-contained.
    #    Without the repository's plugins (see "Plugins" at the top).
    & dotnet publish $desktop -c Release -r win-x64 --self-contained true -p:U1BundlePlugins=false @testHooks -nodeReuse:false -o $stage
    if ($LASTEXITCODE -ne 0) { Fail 'dotnet publish Vela.Desktop failed' }
    #    The updater (D-PKG-003 4): one self-contained trimmed file, so a copy of it runs from the temporary folder.
    $updaterOut = Join-Path $OutDir 'updater'
    if (Test-Path $updaterOut) { Remove-Item -Recurse -Force $updaterOut }
    & dotnet publish $updater -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:PublishTrimmed=true -p:DebugType=none @testHooks -nodeReuse:false -o $updaterOut
    if ($LASTEXITCODE -ne 0) { Fail 'dotnet publish Vela.Updater failed' }
    Copy-Item -LiteralPath (Join-Path $updaterOut 'Vela.Updater.exe') -Destination (Join-Path $stage 'Vela.Updater.exe') -Force
    # 2. The engine in slicecore\, self-contained, JIT (no NativeAOT), with the printer presets in slicecore\profiles\.
    & dotnet publish $engine -c Release -r win-x64 --self-contained true -p:PublishAot=false "-p:SnProfilesRoot=$profiles" -nodeReuse:false -o (Join-Path $stage 'slicecore')
    if ($LASTEXITCODE -ne 0) { Fail 'dotnet publish SlicerNet.Cli failed' }
} finally {
    foreach ($k in $saved.Keys) { [IO.File]::WriteAllBytes($k, $saved[$k]) }
}

# 3. The Visual C++ runtime, app-local as OrcaSlicer ships it (see the VC++ runtime section at the top).
Add-VcRuntime $stage

# 4. Presets and resources, calibration tables (as bundle\Vela.Bundle.csproj lays them out), then the licences: LICENSE.txt,
#    THIRD-PARTY-NOTICES.txt and licenses\ (collect-licenses.ps1, including the .NET runtime this publish carries).
Copy-Item -Path (Join-Path $Root 'app\resources') -Destination (Join-Path $stage 'resources') -Recurse
New-Item -ItemType Directory -Force -Path (Join-Path $stage 'contracts') | Out-Null
Copy-Item -Path (Join-Path $Root 'app\contracts\*.json') -Destination (Join-Path $stage 'contracts')
Get-ChildItem $stage -Recurse -Filter *.pdb -File | Remove-Item -Force
& (Join-Path $PSScriptRoot 'collect-licenses.ps1') -Out $stage -SelfContained

# 5. Checks: the program, the engine and the plugin runtime are there; no plugins, no user data and no portable marker.
# The updater runs from the temporary folder: it must need no DLL of the program folder (no VC++ runtime import).
$updaterImports = @(Get-PeImports (Join-Path $stage 'Vela.Updater.exe'))
if ($updaterImports | Where-Object { $_ -match $VcrtName }) { Fail "Vela.Updater.exe imports the VC++ runtime ($($updaterImports -join ', ')); it must run on its own" }
foreach ($need in @('Vela.Desktop.exe', 'Vela.Updater.exe', 'slicer-cli.exe', 'hostfxr.dll', 'vcruntime140.dll', 'vcruntime140_1.dll', 'msvcp140.dll', 'concrt140.dll',
        'slicecore\slicecore.exe', 'slicecore\hostfxr.dll',
        'slicecore\profiles\Snapmaker.json', 'resources\profiles\Snapmaker.json', 'python\Lib\slicer\__init__.py', 'python\uv.exe')) {
    if (-not (Test-Path -LiteralPath (Join-Path $stage $need))) { Fail "the program folder has no $need" }
}
foreach ($need in @('LICENSE.txt', 'THIRD-PARTY-NOTICES.txt', 'licenses\Draco\LICENSE', 'licenses\MCUT\LICENSE.GPL.txt', 'licenses\uv\LICENSE-uv-MIT.txt',
        'licenses\Microsoft_Visual_C___Runtime\NOTICE.txt', 'licenses\wgpu-native\LICENSE.MIT', 'licenses\wgpu-native\LICENSE.APACHE',
        'licenses\Microsoft_Edge_WebView2_Runtime_Bootstrapper\NOTICE.txt')) {
    if (-not (Test-Path -LiteralPath (Join-Path $stage $need))) { Fail "the program folder has no $need" }
}
# Every component's licence text is there (collect-licenses.ps1 lists the ones it could not find at the end of the notices).
if (Select-String -LiteralPath (Join-Path $stage 'THIRD-PARTY-NOTICES.txt') -SimpleMatch 'Licence text not found' -Quiet) {
    Fail 'THIRD-PARTY-NOTICES.txt lists components without a licence text (see the collect-licenses output above)'
}
# Windows x64 only (publish -r win-x64): no other platform's native files.
$foreign = @(Get-ChildItem -LiteralPath $stage -Recurse -Directory | Where-Object { $_.Parent.Name -eq 'runtimes' -and $_.Name -notin @('win-x64', 'win') })
if ($foreign.Count) { Fail "the program folder has other platforms' files: $($foreign.FullName -join ', ')" }
foreach ($never in @('plugins', 'data_dir', 'user-data', '.update', 'Vela.Worker.exe', 'update-manifest.json', 'install-files.txt')) {
    if (Test-Path -LiteralPath (Join-Path $stage $never)) { Fail "the program folder must not contain $never" }
}
$sliceCoreVersion = (& (Join-Path $stage 'slicecore\slicecore.exe') --version).Trim()
if ($LASTEXITCODE -ne 0 -or $sliceCoreVersion -notmatch '\+[0-9a-f]{40}$') {
    Fail "slicecore --version is '$sliceCoreVersion': the engine has no source commit (build from a git checkout or a snapshot with engine\SOURCE_REVISION); the app would not accept its slices for export"
}
$productVersion = (Get-Item (Join-Path $stage 'Vela.Desktop.exe')).VersionInfo.ProductVersion
$version = ($productVersion -split '\+')[0]
if ($version -notmatch '^\d+\.\d+\.\d+$') { Fail "unexpected Vela.Desktop.exe product version '$productVersion'" }
$name = "Vela-Slicer.NET_Windows_$version"

# release.json: marks the folder as a released package, so "About", the start screen, --self-check and the diagnostic bundle
# show the plain version instead of "dev <version>+<commit>" (owner 12-14). Schema vela.release/2 (Vela.Application
# ProductRelease): the version, the engine commit slicecore reports (the self-check compares the running engine with it), the
# app commit when the build had one (a snapshot built without git history has none) and the packaging time. A source build
# (dotnet build Vela.sln) has no release.json and stays "dev".
$engineCommit = ($sliceCoreVersion -split '\+')[-1]
$appCommit = if ($productVersion -match '\+([0-9a-f]{40})$') { $Matches[1] } else { $null }
$release = [ordered]@{ schema = 'vela.release/2'; version = $version; engine_commit = $engineCommit }
if ($appCommit) { $release.app_commit = $appCommit }
$release.packaged_utc = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ', [Globalization.CultureInfo]::InvariantCulture)
[IO.File]::WriteAllText((Join-Path $stage 'release.json'), (($release | ConvertTo-Json) + "`n"), (New-Object System.Text.UTF8Encoding($false)))
Write-Host "release.json: $version, engine $engineCommit$(if ($appCommit) { ", app $appCommit" } else { ', no app commit' })"

# 5b. In-app update (D-PKG-003, ADR-062).
#     installer_required: the installer script's fingerprint against the previous release (see the header).
$nsiText = ([IO.File]::ReadAllText((Join-Path $PSScriptRoot 'installer.nsi'), [Text.Encoding]::UTF8) -replace "`r`n", "`n")
$installerFingerprint = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($nsiText))).ToLowerInvariant()
$previous = $null
if ($PreviousManifest) { $previous = Get-Content -Raw -LiteralPath $PreviousManifest | ConvertFrom-Json }
$needsInstaller = $false
if ($previous) {
    if ([int]($version -split '\.')[0] -gt [int](($previous.version) -split '\.')[0]) { $needsInstaller = $true }
    if ($previous.installer_fingerprint -ne $installerFingerprint) {
        if (-not ($InstallerRequired -or $InstallerChangeIsCompatible)) { Fail "installer.nsi changed since $($previous.version): pass -InstallerRequired (users reinstall) or -InstallerChangeIsCompatible (a file update is enough)" }
    }
} elseif (-not ($InstallerRequired -or $InstallerChangeIsCompatible)) {
    Fail 'no -PreviousManifest: pass -InstallerRequired or -InstallerChangeIsCompatible (or the last release''s _update.json with -PreviousManifest)'
}
if ($InstallerRequired) { $needsInstaller = $true }
#     The notes, from "## English" / "## 中文" / "## 繁體中文" sections of -NotesFile.
$notes = [ordered]@{}
if ($NotesFile) {
    $section = $null
    foreach ($line in [IO.File]::ReadAllLines($NotesFile, [Text.Encoding]::UTF8)) {
        if ($line -match '^##\s+(.+?)\s*$') {
            $language = switch -regex ($Matches[1]) { '^English' { 'en' } '^(中文|简体)' { 'zh_CN' } '^(繁體|繁体)' { 'zh_TW' } default { $null } }
            # Another "##" heading inside a language's section ("## Known issues") stays in that section.
            if ($language) { $section = $language; $notes[$section] = ''; continue }
        }
        if ($section) { $notes[$section] += $line + "`n" }
    }
    foreach ($k in @($notes.Keys)) { $notes[$k] = $notes[$k].Trim() }
}
#     install-files.txt: every file the uninstaller deletes (this list and update-manifest.json included), then the folders, deepest first;
#     UTF-16LE with a byte order mark (NSIS FileReadUTF16LE).
$programFiles = @(Get-ChildItem $stage -Recurse -File | ForEach-Object { $_.FullName.Substring($stage.Length + 1) })
$programDirs = @(Get-ChildItem $stage -Recurse -Directory | ForEach-Object { $_.FullName.Substring($stage.Length + 1) })
$installList = @($programFiles + 'install-files.txt' + 'update-manifest.json' | Sort-Object -Unique) +
    @($programDirs | Sort-Object { ($_ -split '\\').Count }, { $_ } -Descending | ForEach-Object { $_ + '\' })
[IO.File]::WriteAllText((Join-Path $stage 'install-files.txt'), (($installList -join "`r`n") + "`r`n"), (New-Object System.Text.UnicodeEncoding($false, $true)))
#     The file list: every file of the program folder but update-manifest.json itself, '/' separated, sorted.
$manifestFiles = @(Get-ChildItem $stage -Recurse -File | ForEach-Object {
    [ordered]@{ path = $_.FullName.Substring($stage.Length + 1).Replace('\', '/'); size = $_.Length; sha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $_.FullName).Hash.ToLowerInvariant() }
} | Sort-Object { $_.path } -Culture ([Globalization.CultureInfo]::InvariantCulture))
function New-UpdateManifest([object]$portable, [object]$installer) {
    $m = [ordered]@{ schema = 'vela.update/1'; product = 'Vela Slicer.NET'; version = $version
        released_utc = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ', [Globalization.CultureInfo]::InvariantCulture)
        installer_required = $needsInstaller; min_from = $MinFrom; installer_fingerprint = $installerFingerprint; notes = $notes }
    if ($portable) { $m.portable = $portable }
    if ($installer) { $m.installer = $installer }
    $m.files = $manifestFiles
    return ($m | ConvertTo-Json -Depth 6) + "`n"
}
#     update-manifest.json in the program folder: the same list without the packages (it is inside them).
[IO.File]::WriteAllText((Join-Path $stage 'update-manifest.json'), (New-UpdateManifest $null $null), (New-Object System.Text.UTF8Encoding($false)))
Write-Host "update manifest: $($manifestFiles.Count) files, installer_required=$needsInstaller, min_from=$MinFrom"

# 6. Portable zip: the folder's contents at the top level, as OrcaSlicer's portable zip.
$zip = Join-Path $OutDir "${name}_portable.zip"
if (Test-Path $zip) { Remove-Item -Force $zip }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
# The portable zip alone gets the WebView2 note (the installer installs the runtime itself), with CRLF and a BOM for old Notepads.
$wv2Note = Join-Path $OutDir 'WebView2-说明.txt'
$noteText = ([IO.File]::ReadAllText($wv2Readme, [Text.Encoding]::UTF8) -replace "`r?`n", "`r`n").TrimStart([char]0xFEFF)
[IO.File]::WriteAllText($wv2Note, $noteText, (New-Object System.Text.UTF8Encoding($true)))
$archive = [IO.Compression.ZipFile]::Open($zip, [IO.Compression.ZipArchiveMode]::Update)
try { [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $wv2Note, 'WebView2-说明.txt', [IO.Compression.CompressionLevel]::Optimal) }
finally { $archive.Dispose() }
$outputs = @($zip)

# 7. Installer: the same files; the uninstaller deletes exactly these and then the folders it made, when empty.
if (-not $PortableOnly) {
    $files = @(Get-ChildItem $stage -Recurse -File | ForEach-Object { $_.FullName.Substring($stage.Length + 1) } | Sort-Object)
    $dirs = @(Get-ChildItem $stage -Recurse -Directory | ForEach-Object { $_.FullName.Substring($stage.Length + 1) })
    $install = New-Object System.Collections.Generic.List[string]
    foreach ($group in ($files | Group-Object { Split-Path $_ -Parent } | Sort-Object Name)) {
        $install.Add('SetOutPath "$INSTDIR' + $(if ($group.Name) { '\' + $group.Name } else { '' }) + '"')
        foreach ($f in $group.Group) { $install.Add('File "' + (Join-Path $stage $f) + '"') }
    }
    $uninstall = New-Object System.Collections.Generic.List[string]
    foreach ($f in $files) { $uninstall.Add('Delete "$INSTDIR\' + $f + '"') }
    foreach ($d in ($dirs | Sort-Object { ($_ -split '\\').Count }, { $_ } -Descending)) { $uninstall.Add('RMDir "$INSTDIR\' + $d + '"') }
    if (($files + $dirs) | Where-Object { $_ -match '["$`]' }) { Fail 'a file name contains a character NSIS strings cannot hold' }
    $work = Join-Path $OutDir 'nsis'
    New-Item -ItemType Directory -Force -Path $work | Out-Null
    $utf8 = New-Object System.Text.UTF8Encoding($true)
    [IO.File]::WriteAllLines((Join-Path $work 'files-install.nsh'), $install, $utf8)
    [IO.File]::WriteAllLines((Join-Path $work 'files-uninstall.nsh'), $uninstall, $utf8)
    [IO.File]::WriteAllLines((Join-Path $work 'files.txt'), $files, $utf8)
    $exe = Join-Path $OutDir "Vela-Slicer.NET_Windows_Installer_$version$(if ($SmokeTestInstaller) { '_smoketest' }).exe"
    $nsisArgs = @('/V2', '/INPUTCHARSET', 'UTF8', "/DVERSION=$version", "/DSTAGE=$stage", "/DOUTFILE=$exe",
        "/DFILES_INSTALL=$(Join-Path $work 'files-install.nsh')", "/DFILES_UNINSTALL=$(Join-Path $work 'files-uninstall.nsh')",
        "/DLICENSE_FILE=$(Join-Path $stage 'LICENSE.txt')", "/DWEBVIEW2_SETUP=$wv2Setup")
    if ($SmokeTestInstaller) { $nsisArgs += '/DSMOKE_TEST' }
    & $makensis @nsisArgs (Join-Path $PSScriptRoot 'installer.nsi')
    if ($LASTEXITCODE -ne 0) { Fail "makensis failed ($LASTEXITCODE)" }
    $outputs += $exe
}

# 8. The release manifest with the two packages, and its signature, checked against the app's own keys.
function Asset([string]$file) { if (-not $file) { return $null }; [ordered]@{ name = (Split-Path $file -Leaf); size = (Get-Item -LiteralPath $file).Length; sha256 = (Get-FileHash -Algorithm SHA256 -LiteralPath $file).Hash.ToLowerInvariant() } }
$updateJson = Join-Path $OutDir "${name}_update.json"
$manifestText = New-UpdateManifest (Asset $zip) (Asset $(if ($PortableOnly) { $null } else { $exe }))
$manifestBytes = (New-Object System.Text.UTF8Encoding($false)).GetBytes($manifestText)
[IO.File]::WriteAllBytes($updateJson, $manifestBytes)
$outputs += $updateJson
$sigFile = "$updateJson.sig"
if (Test-Path -LiteralPath $sigFile) { Remove-Item -Force -LiteralPath $sigFile }
if ($UpdateSigningKey) {
    $sigLine = [VelaUpdateSigning]::Sign($manifestBytes, (Get-Content -Raw -LiteralPath $UpdateSigningKey), $signingPassword)
    $signedBy = [VelaUpdateSigning]::Verify($manifestBytes, $sigLine, [string[]]$trustedKeys)
    if (-not $signedBy) { Fail 'the new signature does not verify with the keys the app trusts' }
    [IO.File]::WriteAllText($sigFile, $sigLine, (New-Object System.Text.ASCIIEncoding))
    $outputs += $sigFile
    Write-Host "update manifest signed with key $signedBy$(if ($UpdateTestHooks) { ' (test build)' })"
} else {
    Write-Host 'update manifest not signed (the app trusts no key: it takes the manifest of the project''s GitHub release unsigned and checks every file''s SHA-256)'
}

foreach ($o in $outputs) {
    $hash = (Get-FileHash -Algorithm SHA256 $o).Hash.ToLowerInvariant()
    "$hash  $(Split-Path $o -Leaf)" | Set-Content -Encoding ascii "$o.sha256"
    Write-Host "$(Split-Path $o -Leaf)  $hash"
}
Write-Host "version $version, engine $sliceCoreVersion, program folder $stage"
