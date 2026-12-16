# Writes the licence files into a program folder (run by bundle\Vela.Bundle.csproj after the build and by build-packages.ps1):
#   <Out>\LICENSE.txt               this program's licence (AGPL-3.0)
#   <Out>\THIRD-PARTY-NOTICES.txt   every third-party component the folder ships: name, version, licence, copyright, source
#   <Out>\licenses\<component>\...  their licence texts
# NuGet packages are read from the restore output (obj\project.assets.json of Vela.Desktop and SlicerNet.Cli): a package counts
# when it puts a runtime or native file into the program; its .nuspec gives the licence (SPDX expression, file or URL), the
# authors, copyright and project page, and the licence text is copied from the package. The bundled native and runtime parts
# that are not NuGet packages (engine\third_party, the plugin runtime, fonts, the .NET runtime of a self-contained publish, the
# Microsoft Visual C++ runtime DLLs the packages carry) are
# listed below by hand with their licence files in this repository. Components whose licence text could not be found are listed
# at the end of THIRD-PARTY-NOTICES.txt and on the console.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File packaging\collect-licenses.ps1 -Out <program folder> [-SelfContained] [-Platform windows|macos]
# Windows PowerShell 5.1 or PowerShell 7; -Platform macos (build-macos.sh, D-PKG-005) needs PowerShell 7 and lists the osx-arm64
# files: the NuGet packages' osx-arm64 parts, the macOS plugin runtime, no Visual C++ runtime and no WebView2 bootstrapper.

param(
    [Parameter(Mandatory = $true)][string]$Out,
    [switch]$SelfContained,
    [ValidateSet('windows', 'macos')][string]$Platform = 'windows'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2
$Root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$Out = (Resolve-Path $Out).Path
$licenses = Join-Path $Out 'licenses'
if (Test-Path $licenses) { Remove-Item -Recurse -Force $licenses }
New-Item -ItemType Directory -Force -Path $licenses | Out-Null
Copy-Item -LiteralPath (Join-Path $Root 'LICENSE') -Destination (Join-Path $Out 'LICENSE.txt') -Force

$entries = New-Object System.Collections.Generic.List[object]
$missing = New-Object System.Collections.Generic.List[string]

function Safe([string]$name) { return ($name -replace '[^A-Za-z0-9._-]', '_') }
# Paths below are written with '\'; J joins them with this system's separator.
$Sep = [IO.Path]::DirectorySeparatorChar
function J([string]$base, [string]$rel) { return Join-Path $base ($rel.Replace('\', $Sep)) }
$Mac = $Platform -eq 'macos'
$Rid = if ($Mac) { 'osx-arm64' } else { 'win-x64' }
# A native library's file name on this platform (the notices say which file a component is in).
function Lib([string]$name) { if ($Mac) { return 'lib' + $name + '.dylib' } else { return $name + '.dll' } }

# Standard texts of the SPDX licences that packages name only by expression (no text in the package): the text is the licence's
# standard wording with the copyright line from the package's .nuspec.
$spdxTemplates = @{
    'MIT' = @'
MIT License

{0}

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated documentation files
(the "Software"), to deal in the Software without restriction, including without limitation the rights to use, copy, modify, merge,
publish, distribute, sublicense, and/or sell copies of the Software, and to permit persons to whom the Software is furnished to do
so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE
FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN
CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
'@
    'MS-PL' = @'
Microsoft Public License (MS-PL)

{0}

This license governs use of the accompanying software. If you use the software, you accept this license. If you do not accept the
license, do not use the software.

1. Definitions
The terms "reproduce," "reproduction," "derivative works," and "distribution" have the same meaning here as under U.S. copyright law.
A "contribution" is the original software, or any additions or changes to the software.
A "contributor" is any person that distributes its contribution under this license.
"Licensed patents" are a contributor's patent claims that read directly on its contribution.

2. Grant of Rights
(A) Copyright Grant- Subject to the terms of this license, including the license conditions and limitations in section 3, each
contributor grants you a non-exclusive, worldwide, royalty-free copyright license to reproduce its contribution, prepare derivative
works of its contribution, and distribute its contribution or any derivative works that you create.
(B) Patent Grant- Subject to the terms of this license, including the license conditions and limitations in section 3, each
contributor grants you a non-exclusive, worldwide, royalty-free license under its licensed patents to make, have made, use, sell,
offer for sale, import, and/or otherwise dispose of its contribution in the software or derivative works of the contribution in the
software.

3. Conditions and Limitations
(A) No Trademark License- This license does not grant you rights to use any contributors' name, logo, or trademarks.
(B) If you bring a patent claim against any contributor over patents that you claim are infringed by the software, your patent
license from such contributor to the software ends automatically.
(C) If you distribute any portion of the software, you must retain all copyright, patent, trademark, and attribution notices that
are present in the software.
(D) If you distribute any portion of the software in source code form, you may do so only under this license by including a
complete copy of this license with your distribution. If you distribute any portion of the software in compiled or object code
form, you may only do so under a license that complies with this license.
(E) The software is licensed "as-is." You bear the risk of using it. The contributors give no express warranties, guarantees or
conditions. You may have additional consumer rights under your local laws which this license cannot change. To the extent
permitted under your local laws, the contributors exclude the implied warranties of merchantability, fitness for a particular
purpose and non-infringement.
'@
}
$generated = New-Object System.Collections.Generic.List[string]
$work = Join-Path ([IO.Path]::GetTempPath()) ('vela-licences-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $work | Out-Null

function Add-Entry([string]$name, [string]$version, [string]$license, [string]$copyright, [string]$url, [string]$usedFor, [string[]]$files) {
    $folder = Join-Path $licenses (Safe $name)
    $copied = @()
    foreach ($f in $files) {
        if (-not $f) { continue }
        if (-not (Test-Path -LiteralPath $f)) { throw "licence file missing: $f" }
        New-Item -ItemType Directory -Force -Path $folder | Out-Null
        $target = Join-Path $folder (Split-Path $f -Leaf)
        Copy-Item -LiteralPath $f -Destination $target -Force
        $copied += 'licenses' + $Sep + (Safe $name) + $Sep + (Split-Path $f -Leaf)
    }
    if ($copied.Count -eq 0) { $missing.Add("$name $version ($license)") }
    $entries.Add([pscustomobject]@{ Name = $name; Version = $version; License = $license; Copyright = $copyright; Url = $url; UsedFor = $usedFor; Files = $copied })
}

# ---- NuGet packages that ship files into the program ----
$assetsFiles = @((J $Root 'app\src\Vela.Desktop\obj\project.assets.json'), (J $Root 'engine\src\SlicerNet.Cli\obj\project.assets.json'))
$seen = @{}
foreach ($assetsFile in $assetsFiles) {
    if (-not (Test-Path -LiteralPath $assetsFile)) { throw "restore output missing: $assetsFile (build or restore first)" }
    $assets = Get-Content -LiteralPath $assetsFile -Raw -Encoding UTF8 | ConvertFrom-Json
    $folders = @($assets.packageFolders.PSObject.Properties | ForEach-Object { $_.Name })
    # One platform per package: the program ships no other platform's files (Windows keeps runtimes\win-x64 alone, macOS osx-arm64).
    foreach ($target in @($assets.targets.PSObject.Properties | Where-Object { $_.Name -eq 'net10.0' -or $_.Name -eq "net10.0/$Rid" })) {
        foreach ($lib in $target.Value.PSObject.Properties) {
            if ($lib.Value.type -ne 'package' -or $seen.ContainsKey($lib.Name)) { continue }
            $ships = $false
            foreach ($kind in 'runtime', 'native') {
                $p = $lib.Value.PSObject.Properties[$kind]
                if ($p -and @($p.Value.PSObject.Properties | Where-Object { $_.Name -notlike '*/_._' }).Count -gt 0) { $ships = $true }
            }
            $p = $lib.Value.PSObject.Properties['runtimeTargets']
            if ($p -and @($p.Value.PSObject.Properties | Where-Object { $_.Name -match $(if ($Mac) { '^runtimes/(osx|osx-arm64|unix)/' } else { '^runtimes/win(-x64)?/' }) -and $_.Name -notlike '*/_._' }).Count -gt 0) { $ships = $true }
            if (-not $ships) { continue }
            $seen[$lib.Name] = $true
            $id, $version = $lib.Name -split '/', 2
            $rel = $assets.libraries.($lib.Name).path
            $dir = $folders | ForEach-Object { Join-Path $_ $rel } | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
            if (-not $dir) { $missing.Add("$id $version (package folder not found)"); continue }
            $nuspec = Get-ChildItem -LiteralPath $dir -Filter *.nuspec | Select-Object -First 1
            [xml]$x = Get-Content -LiteralPath $nuspec.FullName -Raw -Encoding UTF8
            $m = $x.package.metadata
            $license = ''; $files = @()
            $lic = $m.SelectSingleNode("*[local-name()='license']")
            if ($lic) {
                if ($lic.type -eq 'file') { $license = 'see licence file'; $files += Join-Path $dir $lic.InnerText.Replace('/', $Sep) }
                else { $license = $lic.InnerText }
            }
            $licUrl = $m.SelectSingleNode("*[local-name()='licenseUrl']")
            if (-not $license -and $licUrl) { $license = 'see ' + $licUrl.InnerText }
            if (-not $license) { $license = 'not stated in the package' }
            if (-not $files) {
                $files += @(Get-ChildItem -LiteralPath $dir -File | Where-Object { $_.Name -match '^(?i)(licen[cs]e|copying|notice|third-party-notices)' } | ForEach-Object { $_.FullName })
            }
            $node = { param($n) $v = $m.SelectSingleNode("*[local-name()='$n']"); if ($v) { $v.InnerText } else { '' } }
            $copyright = & $node 'copyright'; if (-not $copyright) { $copyright = 'authors: ' + (& $node 'authors') }
            $url = & $node 'projectUrl'; if (-not $url) { $url = 'https://www.nuget.org/packages/' + $id + '/' + $version }
            if (-not $files -and $spdxTemplates.ContainsKey($license)) {
                $holder = $copyright; if ($holder -notmatch '(?i)copyright') { $holder = 'Copyright (c) ' + (& $node 'authors') }
                $text = Join-Path $work ($id + '.LICENSE.txt')
                [IO.File]::WriteAllText($text, ($spdxTemplates[$license] -f $holder))
                $files += $text
                $generated.Add("$id $version ($license)")
            }
            Add-Entry $id $version $license $copyright $url 'NuGet package' $files
        }
    }
}

# ---- Bundled parts that are not NuGet packages ----
$tp = J $Root 'engine\third_party'
$pr = J $Root 'app\third_party\plugin-runtime'
Add-Entry 'Clipper2' '4be4655' 'BSL-1.0' 'Copyright (c) Angus Johnson' 'https://github.com/AngusJohnson/Clipper2' ('Clipper2Lib.dll; slicecore' + $Sep + (Lib 'snclipper')) @((J $tp 'Clipper2-4be4655\LICENSE'))
Add-Entry 'Clipper2-PolyClipping' '884ba82' 'BSL-1.0' 'Copyright (c) Angus Johnson' 'https://github.com/AngusJohnson/Clipper2' ('slicecore' + $Sep + (Lib 'snclipper')) @((J $tp 'Clipper2-PolyClipping-884ba82\LICENSE'))
Add-Entry 'Clipper' '6.4.2' 'BSL-1.0' 'Copyright (c) Angus Johnson' 'https://sourceforge.net/projects/polyclipping/' 'slicecore (ported code)' @((J $tp 'Clipper1-6.4.2\License.txt'))
Add-Entry 'Boost.Polygon' '1.92.0' 'BSL-1.0' 'Copyright Intel Corporation and the Boost authors' 'https://www.boost.org/' ('slicecore' + $Sep + (Lib 'snclipper')) @((J $tp 'boost-polygon-1.92.0\LICENSE_1_0.txt'))
Add-Entry 'Draco' '1.5.7' 'Apache-2.0' 'Copyright The Draco Authors (Google LLC)' 'https://github.com/google/draco' ('slicecore' + $Sep + (Lib 'sndraco')) @((J $tp 'draco-1.5.7\LICENSE'))
Add-Entry 'MCUT' '1.2.0' 'GPL-3.0 (option A of its dual licence)' 'Copyright (c) Floyd M. Chitalu' 'https://github.com/cutdigital/mcut' ('slicecore' + $Sep + (Lib 'snmcut')) @((J $tp 'mcut-1.2.0\LICENSE.txt'), (J $tp 'mcut-1.2.0\LICENSE.GPL.txt'))
# nanosvg carries its zlib licence in the header only: write that block out.
$nanoHeader = (Get-Content -LiteralPath (J $tp 'nanosvg\nanosvg.h') -Encoding UTF8 -TotalCount 40) -join "`n"
$nanoEnd = $nanoHeader.IndexOf('*/')
if ($nanoEnd -lt 0) { throw 'nanosvg.h: licence header not found' }
$nanoLicence = Join-Path ([IO.Path]::GetTempPath()) 'nanosvg-LICENSE.txt'
[IO.File]::WriteAllText($nanoLicence, $nanoHeader.Substring(0, $nanoEnd + 2) + "`n")
Add-Entry 'nanosvg' 'SoftFever fork' 'Zlib' 'Copyright (c) 2013-14 Mikko Mononen' 'https://github.com/SoftFever/nanosvg' ('slicecore' + $Sep + (Lib 'snsvg')) @($nanoLicence)
Remove-Item -LiteralPath $nanoLicence
# wgpu-native (wgpu_native.dll, from Silk.NET.WebGPU.Native.WGPU): the package carries no text for wgpu-native's own licence (MIT OR
# Apache-2.0), so both texts are kept beside this script, taken from the wgpu-native commit the package's DLL is built from
# (licenses\wgpu-native\SOURCE.txt says which).
$wgpu = J $PSScriptRoot 'licenses\wgpu-native'
Add-Entry 'wgpu-native' 'v25.0.2.2 (in Silk.NET.WebGPU.Native.WGPU 2.23.0)' 'MIT OR Apache-2.0' 'Copyright (c) 2021 The gfx-rs developers' 'https://github.com/gfx-rs/wgpu-native' ((Lib 'wgpu_native') + ' (3D preview)') @((Join-Path $wgpu 'LICENSE.MIT'), (Join-Path $wgpu 'LICENSE.APACHE'), (Join-Path $wgpu 'SOURCE.txt'))
if ($Mac) {
    # python-build-standalone's relocatable CPython and uv for aarch64-apple-darwin (app third_party/plugin-runtime/SOURCES.txt).
    Add-Entry 'Python (python-build-standalone)' '3.12.16 (20261211)' 'PSF-2.0 (with the licences of its bundled libraries)' 'Copyright (c) Python Software Foundation' 'https://github.com/astral-sh/python-build-standalone' 'Contents/Resources/python (plugin runtime)' @((Join-Path $pr 'LICENSE-python-macos.txt'))
    Add-Entry 'uv' '0.13.9' 'MIT OR Apache-2.0' 'Copyright (c) Astral Software Inc.' 'https://github.com/astral-sh/uv' 'Contents/Resources/python/uv' @((Join-Path $pr 'LICENSE-uv-MIT.txt'), (Join-Path $pr 'LICENSE-uv-APACHE.txt'))
} else {
    Add-Entry 'Python (embeddable)' '3.12.10' 'PSF-2.0' 'Copyright (c) Python Software Foundation' 'https://www.python.org/' 'python\ (plugin runtime)' @((Join-Path $pr 'LICENSE-python.txt'))
    Add-Entry 'uv' '(see python\uv.exe)' 'MIT OR Apache-2.0' 'Copyright (c) Astral Software Inc.' 'https://github.com/astral-sh/uv' 'python\uv.exe' @((Join-Path $pr 'LICENSE-uv-MIT.txt'), (Join-Path $pr 'LICENSE-uv-APACHE.txt'))
}
Add-Entry 'Noto Sans SC (font)' '' 'OFL-1.1' 'see the licence file' '' 'Assets\Fonts' @((J $Root 'app\src\Vela.Desktop\Assets\Fonts\NotoSansSC-OFL.txt'))
Add-Entry 'Nanum Gothic (font)' '' 'OFL-1.1' 'see the licence file' '' 'Assets\Fonts' @((J $Root 'app\src\Vela.Desktop\Assets\Fonts\NanumGothic-OFL.txt'))
Add-Entry 'Sarabun (font)' '' 'OFL-1.1' 'see the licence file' '' 'Assets\Fonts' @((J $Root 'app\src\Vela.Desktop\Assets\Fonts\Sarabun-OFL.txt'))
Add-Entry 'Handy models' '' 'see NOTICE' 'see NOTICE' '' 'handy_models\' @((J $Root 'app\src\Vela.Desktop\Assets\HandyModels\NOTICE.txt'))
# The Microsoft Visual C++ runtime DLLs build-packages.ps1 puts beside the programs (not in the build output). They are Microsoft's
# and not under this program's licence: the notice names them and the terms they are distributed under.
$vcrt = @(if (-not $Mac) { Get-ChildItem -LiteralPath $Out, (Join-Path $Out 'slicecore') -File -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -match '^(?i)(vcruntime140(_1)?|msvcp140(_\w+)?|concrt140)\.dll$' } |
    ForEach-Object { $_.FullName.Substring($Out.Length + 1) } | Sort-Object })
if ($vcrt.Count) {
    $vcrtVersion = (Get-Item -LiteralPath (Join-Path $Out $vcrt[0])).VersionInfo.FileVersion
    $vcrtNotice = Join-Path $work 'NOTICE.txt'
    [IO.File]::WriteAllLines($vcrtNotice, @(
        'Microsoft Visual C++ runtime',
        '',
        "Files: $($vcrt -join ', ')",
        "Version: $vcrtVersion",
        '',
        'Copyright (c) Microsoft Corporation. All rights reserved.',
        '',
        'These files are Microsoft''s Visual C++ runtime, copied unmodified from the Visual Studio redistribution folder',
        'VC\Redist\MSVC\<version>\x64\Microsoft.VC145.CRT and distributed with this program as Distributable Code under the',
        'Microsoft Software License Terms for Visual Studio (Distributable List: https://aka.ms/vs/18/redistribution). They are',
        'not covered by this program''s licence (AGPL-3.0); Microsoft''s licence terms for the Microsoft Visual C++ 2015-2022',
        'runtime apply to them. The same runtime is available from Microsoft as the Visual C++ Redistributable:',
        'https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist'), (New-Object System.Text.UTF8Encoding($false)))
    Add-Entry 'Microsoft Visual C++ Runtime' $vcrtVersion 'Microsoft Software License Terms (Visual Studio Distributable Code)' 'Copyright (c) Microsoft Corporation' 'https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist' ($vcrt -join ', ') @($vcrtNotice)
}
# Microsoft's WebView2 Evergreen Bootstrapper: build-packages.ps1 puts it into the installer (not into the program folder), which runs
# it when the WebView2 Runtime is missing; the app downloads the same file from Microsoft when the user asks it to (D-PKG-002).
if (-not $Mac) {
$wv2Notice = Join-Path (New-Item -ItemType Directory -Force -Path (Join-Path $work 'webview2')).FullName 'NOTICE.txt'
[IO.File]::WriteAllLines($wv2Notice, @(
    'Microsoft Edge WebView2 Runtime - Evergreen Bootstrapper',
    '',
    'File: MicrosoftEdgeWebview2Setup.exe (in the installer only; not in the program folder)',
    '',
    'Copyright (c) Microsoft Corporation. All rights reserved.',
    '',
    'The Windows installer of this program carries Microsoft''s WebView2 Runtime Evergreen Bootstrapper, unmodified and signed by',
    'Microsoft, and runs it with /silent /install when the Microsoft Edge WebView2 Runtime is not installed. The bootstrapper downloads',
    'the WebView2 Runtime from Microsoft. Microsoft documents packaging the bootstrapper with an app as a supported way to deploy the',
    'runtime ("download the bootstrapper and package it with your WebView2 app", https://learn.microsoft.com/microsoft-edge/webview2/',
    'concepts/distribution). When the runtime is missing on a PC that runs the portable package, the program, at the user''s request,',
    'downloads the same bootstrapper from Microsoft (https://go.microsoft.com/fwlink/p/?LinkId=2124703) and runs it.',
    '',
    'The bootstrapper and the WebView2 Runtime are Microsoft''s and are not covered by this program''s licence (AGPL-3.0); Microsoft''s',
    'licence terms for the WebView2 Runtime apply to them. Microsoft owns all legal right, title and interest in and to the WebView2',
    'Runtime Bootstrapper and related documentation. Download page and terms: https://developer.microsoft.com/microsoft-edge/webview2/'),
    (New-Object System.Text.UTF8Encoding($false)))
Add-Entry 'Microsoft Edge WebView2 Runtime Bootstrapper' '' 'Microsoft licence terms for the WebView2 Runtime' 'Copyright (c) Microsoft Corporation' 'https://developer.microsoft.com/microsoft-edge/webview2/' 'the installer (runs it when the WebView2 Runtime is missing); the app downloads it on request' @($wv2Notice)
}
if ($SelfContained) {
    $dotnet = (Get-Command dotnet -ErrorAction Stop).Source
    $dotnetRoot = Split-Path (Resolve-Path $dotnet).Path -Parent
    $files = @(Get-ChildItem -LiteralPath $dotnetRoot -File | Where-Object { $_.Name -match '^(?i)(license|thirdpartynotices)' } | ForEach-Object { $_.FullName })
    Add-Entry 'Microsoft .NET runtime' ((& dotnet --version) -as [string]) 'MIT' 'Copyright (c) .NET Foundation and Contributors' 'https://github.com/dotnet/runtime' 'the .NET runtime in this folder and in slicecore\' $files
}

# ---- THIRD-PARTY-NOTICES.txt ----
$lines = New-Object System.Collections.Generic.List[string]
$lines.Add('Vela Slicer.NET - third-party notices')
$lines.Add('')
$lines.Add('Vela Slicer.NET is licensed under the GNU Affero General Public License v3.0 (LICENSE.txt). It is a derivative work of')
$lines.Add('OrcaSlicer, Bambu Studio and PrusaSlicer (AGPL-3.0); their printer presets and resources in resources' + $Sep + ' are under the same licence.')
$lines.Add('This folder also contains the third-party components below. Their licence texts are in licenses' + $Sep + '<component>' + $Sep + '.')
$lines.Add('')
foreach ($e in ($entries | Sort-Object Name)) {
    $lines.Add(('-' * 78))
    $lines.Add($e.Name + $(if ($e.Version) { ' ' + $e.Version } else { '' }))
    $lines.Add('  Licence:   ' + $e.License)
    if ($e.Copyright) { $lines.Add('  Copyright: ' + $e.Copyright) }
    if ($e.Url) { $lines.Add('  Source:    ' + $e.Url) }
    $lines.Add('  Used for:  ' + $e.UsedFor)
    $lines.Add('  Text:      ' + $(if ($e.Files.Count) { $e.Files -join ', ' } else { 'not included (the package carries no licence text)' }))
}
$lines.Add(('-' * 78))
if ($generated.Count) {
    $lines.Add('')
    $lines.Add('These packages state their licence only by SPDX identifier; their licence file is that licence''s standard text with the')
    $lines.Add('copyright line from the package:')
    foreach ($g in $generated) { $lines.Add('  ' + $g) }
}
if ($missing.Count) {
    $lines.Add('')
    $lines.Add('Licence text not found in the package (licence as stated above):')
    foreach ($m in $missing) { $lines.Add('  ' + $m) }
}
[IO.File]::WriteAllLines((Join-Path $Out 'THIRD-PARTY-NOTICES.txt'), $lines, (New-Object System.Text.UTF8Encoding($false)))
Remove-Item -Recurse -Force $work
Write-Host ("licences: {0} components, {1} texts from the SPDX identifier, {2} without a licence text" -f $entries.Count, $generated.Count, $missing.Count)
foreach ($m in $missing) { Write-Host ('  no licence text: ' + $m) }
