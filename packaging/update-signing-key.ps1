# Makes or shows a signing key of the in-app update (D-PKG-003 3, ADR-062 1.3).
#
#   pwsh packaging\update-signing-key.ps1 -New <key file>     a new ECDSA P-256 key, encrypted with a password you choose (asked twice)
#   pwsh packaging\update-signing-key.ps1 -Show <key file>    the public key and key id of an existing key file (asks its password)
#
# The maintainer makes two keys once: the primary key used for every release and a backup key kept offline. Both public keys go into
# app\src\Vela.Update\UpdateSignature.cs (UpdateKeys.Release: primary first, then backup) BEFORE the first release that should be
# updatable; a release only accepts manifests signed by keys it carries. Keep each key file and its password apart:
#   - the key file on an encrypted USB stick (and a second copy on another stick or in an encrypted archive), never in a repository,
#     cloud-synced folder or CI secret;
#   - the password in a password manager.
# If the primary key is lost, sign the next release with the backup key and ship a new key pair in that release. If both are lost, the
# installed copies accept no more in-place updates: users install the next version by hand once (the app still tells them it exists).
param(
    [string]$New = '',
    [string]$Show = ''
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3
. (Join-Path $PSScriptRoot 'update-signing.ps1')

if ($New) {
    if (Test-Path -LiteralPath $New) { throw "$New exists already; choose another file name (a key is never overwritten)." }
    $password = Read-UpdateKeyPassword $New -Twice
    $key = [VelaUpdateSigning]::NewKey($password)
    [IO.File]::WriteAllText($New, $key[0], (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "key file:   $New"
    Write-Host "key id:     $($key[2])"
    Write-Host "public key (paste into UpdateKeys.Release in app\src\Vela.Update\UpdateSignature.cs):"
    Write-Host "        `"$($key[1])`","
    Write-Host 'Back up the key file now (two places, offline) and keep the password in your password manager.'
} elseif ($Show) {
    $password = Read-UpdateKeyPassword $Show
    $pub = [VelaUpdateSigning]::PublicKey((Get-Content -Raw -LiteralPath $Show), $password)
    Write-Host "key id:     $($pub[1])"
    Write-Host "public key: $($pub[0])"
} else {
    Write-Host 'usage: update-signing-key.ps1 -New <key file> | -Show <key file>'
    exit 2
}
