# Maintainer tool (D-PLG-001 3): puts a CPython Windows embeddable package into third_party\plugin-runtime\ when moving the plugin
# runtime to another Python version. The build never downloads: it uses the committed zip and checks it against the pin in
# src\Vela.Desktop\Plugins\PythonRuntime.targets. After running this, update U1PythonVersion / U1PythonSha256 there, the line in
# third_party\plugin-runtime\SHA256SUMS and SOURCES.txt, and replace LICENSE-python.txt with the package's LICENSE.txt.
#
#   pwsh scripts\Get-PythonEmbed.ps1 -Version 3.12.10
#
# ASCII only. Windows PowerShell 5.1 or PowerShell 7.
param([Parameter(Mandatory = $true)][string]$Version)
$ErrorActionPreference = 'Stop'
$Root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$target = Join-Path $Root 'third_party\plugin-runtime'
New-Item -ItemType Directory -Force -Path $target | Out-Null
$name = "python-$Version-embed-amd64.zip"
$url = "https://www.python.org/ftp/python/$Version/$name"
$zip = Join-Path $target $name
Write-Host "downloading $url"
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
Invoke-WebRequest -Uri $url -OutFile "$zip.part" -UseBasicParsing
Move-Item -LiteralPath "$zip.part" -Destination $zip -Force
$sha = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Host "$name SHA-256 $sha"
Write-Host "Compare it with the python.org release page, then update PythonRuntime.targets, SHA256SUMS and SOURCES.txt."
exit 0
