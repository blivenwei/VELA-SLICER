# Maintainer tool (D-PLG-001 3 依赖): puts uv.exe of an uv release into third_party\plugin-runtime\ when moving to another uv
# version. The build never downloads: it uses the committed uv.exe and checks it against the pin in
# src\Vela.Desktop\Plugins\PythonRuntime.targets. The release zip is checked against the .sha256 file GitHub publishes with it.
# After running this, update U1UvVersion / U1UvSha256 there, the line in third_party\plugin-runtime\SHA256SUMS and SOURCES.txt,
# and the two licence files (LICENSE-MIT, LICENSE-APACHE of the uv repository at that tag).
#
#   pwsh scripts\Get-Uv.ps1 -Version 0.13.9
#   pwsh scripts\Get-Uv.ps1 -Version 0.13.9 -Platform macos-arm64   (macOS builds: keeps the release archive itself,
#        uv-<version>-aarch64-apple-darwin.tar.gz, unchanged; the build unpacks uv from it. Update U1UvSha256 in the osx group.)
#
# ASCII only. Windows PowerShell 5.1 or PowerShell 7.
param([Parameter(Mandatory = $true)][string]$Version, [ValidateSet('win-x64', 'macos-arm64')][string]$Platform = 'win-x64')
$ErrorActionPreference = 'Stop'
$Root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$target = Join-Path $Root 'third_party\plugin-runtime'
$work = Join-Path ([IO.Path]::GetTempPath()) ("uv-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $target, $work | Out-Null
$asset = if ($Platform -eq 'macos-arm64') { 'uv-aarch64-apple-darwin.tar.gz' } else { 'uv-x86_64-pc-windows-msvc.zip' }
$base = "https://github.com/astral-sh/uv/releases/download/$Version/$asset"
$zip = Join-Path $work 'uv.zip'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
Write-Host "downloading $base"
Invoke-WebRequest -Uri $base -OutFile $zip -UseBasicParsing
$expected = ((Invoke-WebRequest -Uri "$base.sha256" -UseBasicParsing).Content -split '\s+')[0].ToLowerInvariant()
$actual = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actual -ne $expected) { Write-Host "SHA-256 mismatch: expected $expected, got $actual"; Remove-Item -LiteralPath $work -Recurse -Force; exit 3 }
if ($Platform -eq 'macos-arm64') {
    $name = "uv-$Version-aarch64-apple-darwin.tar.gz"
    Copy-Item -LiteralPath $zip -Destination (Join-Path $target $name) -Force
    Remove-Item -LiteralPath $work -Recurse -Force
    Write-Host "$name SHA-256 $actual"
    Write-Host "Update PythonRuntime.targets (osx group), SHA256SUMS and SOURCES.txt."
    exit 0
}
Expand-Archive -LiteralPath $zip -DestinationPath $work
Copy-Item -LiteralPath (Join-Path $work 'uv.exe') -Destination (Join-Path $target 'uv.exe') -Force
Remove-Item -LiteralPath $work -Recurse -Force
$sha = (Get-FileHash -LiteralPath (Join-Path $target 'uv.exe') -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Host "uv.exe ($Version) SHA-256 $sha (release zip $actual)"
Write-Host "Update PythonRuntime.targets, SHA256SUMS and SOURCES.txt."
exit 0
