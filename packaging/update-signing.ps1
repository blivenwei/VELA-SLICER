# The release-manifest signature of the in-app update (D-PKG-003 3, ADR-062): ECDSA P-256 over the manifest's bytes with SHA-256, the
# signature in IEEE P1363 form, written as one line "vela-update-sig/1 <key id> <base64>" (key id: first 16 hex digits of the SHA-256 of
# the public key, SubjectPublicKeyInfo DER). The same format as the app's Vela.Update.UpdateSignature. Dot-sourced by build-packages.ps1
# and update-signing-key.ps1; the C# part is compiled by PowerShell itself (Add-Type) because PowerShell cannot call the span-based
# key import and export methods of .NET.
#
# Private keys: an encrypted PKCS#8 PEM file (AES-256-CBC, PBKDF2-SHA256, 600 000 rounds), made by update-signing-key.ps1 -New. Never
# inside a repository; build-packages.ps1 refuses a key file below the source tree.

if (-not ('VelaUpdateSigning' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
public static class VelaUpdateSigning
{
    public const string Format = "vela-update-sig/1";
    public static string KeyId(byte[] spki)
    {
        var hash = SHA256.HashData(spki);
        return Convert.ToHexString(hash).ToLowerInvariant().Substring(0, 16);
    }
    // A new P-256 key: [0] the encrypted private key (PEM), [1] the public key (base64 SubjectPublicKeyInfo), [2] its key id.
    public static string[] NewKey(string password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < 12) throw new ArgumentException("The password must have at least 12 characters.");
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pem = key.ExportEncryptedPkcs8PrivateKeyPem(password, new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 600000));
        var spki = key.ExportSubjectPublicKeyInfo();
        return new[] { pem, Convert.ToBase64String(spki), KeyId(spki) };
    }
    static ECDsa Load(string pem, string password)
    {
        var key = ECDsa.Create();
        if (pem.Contains("ENCRYPTED PRIVATE KEY")) key.ImportFromEncryptedPem(pem, password);
        else key.ImportFromPem(pem);
        if (key.KeySize != 256) throw new CryptographicException("The key is not ECDSA P-256.");
        return key;
    }
    // [0] the public key (base64), [1] its key id.
    public static string[] PublicKey(string pem, string password)
    {
        using var key = Load(pem, password);
        var spki = key.ExportSubjectPublicKeyInfo();
        return new[] { Convert.ToBase64String(spki), KeyId(spki) };
    }
    public static string Sign(byte[] data, string pem, string password)
    {
        using var key = Load(pem, password);
        var signature = key.SignData(data, HashAlgorithmName.SHA256);
        return Format + " " + KeyId(key.ExportSubjectPublicKeyInfo()) + " " + Convert.ToBase64String(signature) + "\n";
    }
    // The key id that signed, or null when no trusted key verifies the signature.
    public static string Verify(byte[] data, string signatureLine, string[] trustedKeys)
    {
        var parts = signatureLine.Trim().Split(' ');
        if (parts.Length != 3 || parts[0] != Format) return null;
        var signature = Convert.FromBase64String(parts[2]);
        foreach (var trusted in trustedKeys)
        {
            var spki = Convert.FromBase64String(trusted);
            if (KeyId(spki) != parts[1]) continue;
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(spki, out _);
            if (key.VerifyData(data, signature, HashAlgorithmName.SHA256)) return parts[1];
        }
        return null;
    }
}
'@
}

# The release keys the app trusts: the base64 strings in app\src\Vela.Update\UpdateSignature.cs (UpdateKeys.Release).
function Get-TrustedUpdateKeys([string]$sourceFile) {
    if (-not (Test-Path -LiteralPath $sourceFile)) { throw "missing $sourceFile" }
    $text = Get-Content -Raw -LiteralPath $sourceFile
    $start = $text.IndexOf('Release = Array.AsReadOnly(new string[]')
    if ($start -lt 0) { throw "$sourceFile has no UpdateKeys.Release list" }
    $end = $text.IndexOf('});', $start)
    $block = $text.Substring($start, $end - $start)
    # Only quoted strings on lines that are not comments.
    $keys = @()
    foreach ($line in ($block -split "`n")) {
        if ($line.TrimStart().StartsWith('//')) { continue }
        foreach ($m in [regex]::Matches($line, '"(MF[A-Za-z0-9+/=]{80,})"')) { $keys += $m.Groups[1].Value }
    }
    return , $keys
}

# The password of a key file: $env:VELA_UPDATE_KEY_PASSWORD (scripts, tests) or asked.
function Read-UpdateKeyPassword([string]$keyFile, [switch]$Twice) {
    if ($env:VELA_UPDATE_KEY_PASSWORD) { return $env:VELA_UPDATE_KEY_PASSWORD }
    $first = [Net.NetworkCredential]::new('', (Read-Host -AsSecureString "Password for $keyFile")).Password
    if ($Twice) {
        $second = [Net.NetworkCredential]::new('', (Read-Host -AsSecureString 'Repeat the password')).Password
        if ($first -ne $second) { throw 'The passwords differ.' }
    }
    return $first
}
