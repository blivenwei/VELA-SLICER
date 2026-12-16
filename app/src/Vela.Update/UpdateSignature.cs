using System.Security.Cryptography;
using System.Text;
namespace Vela.Update;

/// <summary>
/// The release manifest's signature (D-PKG-003 3, ADR-062 1.3): ECDSA P-256 over the manifest's exact bytes with SHA-256, the
/// signature in IEEE P1363 form (r‖s, what .NET's <see cref="ECDsa.SignData(byte[], HashAlgorithmName)"/> gives). The .sig file is one
/// line: <c>vela-update-sig/1 &lt;key id&gt; &lt;base64 signature&gt;</c>, the key id being the first 16 hex digits of the SHA-256 of
/// the public key (SubjectPublicKeyInfo DER). Only keys of <see cref="UpdateKeys.Trusted"/> are accepted.
/// </summary>
public static class UpdateSignature
{
    public const string Format = "vela-update-sig/1";
    private const int MaxSignatureFile = 4096;

    public static string KeyId(byte[] subjectPublicKeyInfo) => Convert.ToHexStringLower(SHA256.HashData(subjectPublicKeyInfo))[..16];

    public static string KeyId(string publicKeyBase64) => KeyId(Convert.FromBase64String(publicKeyBase64));

    /// <summary>Signs <paramref name="manifest"/> with a P-256 key: the .sig file's text.</summary>
    public static string Sign(byte[] manifest, ECDsa key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.KeySize != 256) throw new ArgumentException("The signing key must be ECDSA P-256.", nameof(key));
        var signature = key.SignData(manifest, HashAlgorithmName.SHA256);
        return Format + " " + KeyId(key.ExportSubjectPublicKeyInfo()) + " " + Convert.ToBase64String(signature) + "\n";
    }

    /// <summary>True when <paramref name="signatureFile"/> is a valid signature of <paramref name="manifest"/> by one of
    /// <paramref name="trustedKeys"/> (base64 SubjectPublicKeyInfo); <paramref name="keyId"/> names the key that signed.</summary>
    public static bool Verify(byte[] manifest, string? signatureFile, IEnumerable<string> trustedKeys, out string? keyId)
    {
        keyId = null;
        if (signatureFile is null || signatureFile.Length > MaxSignatureFile) return false;
        var parts = signatureFile.Trim().TrimStart('﻿').Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3 || parts[0] != Format || parts[1].Length != 16) return false;
        byte[] signature;
        try { signature = Convert.FromBase64String(parts[2]); }
        catch (FormatException) { return false; }
        if (signature.Length != 64) return false;
        foreach (var trusted in trustedKeys)
        {
            byte[] spki;
            try { spki = Convert.FromBase64String(trusted); }
            catch (FormatException) { continue; }
            if (KeyId(spki) != parts[1]) continue;
            try
            {
                using var key = ECDsa.Create();
                key.ImportSubjectPublicKeyInfo(spki, out _);
                if (key.KeySize != 256) continue;
                if (key.VerifyData(manifest, signature, HashAlgorithmName.SHA256)) { keyId = parts[1]; return true; }
            }
            catch (CryptographicException) { }
        }
        return false;
    }

    public static bool Verify(byte[] manifest, byte[] signatureFile, IEnumerable<string> trustedKeys, out string? keyId)
    {
        if (signatureFile.Length > MaxSignatureFile) { keyId = null; return false; }
        return Verify(manifest, Encoding.UTF8.GetString(signatureFile), trustedKeys, out keyId);
    }

    /// <summary>The key id logged for a manifest accepted without a signature.</summary>
    public const string Unsigned = "unsigned";

    /// <summary>True when a signature is required: the build trusts at least one key (D-PKG-003 3, owner 12-15).</summary>
    public static bool Required(IReadOnlyCollection<string> trustedKeys) => trustedKeys.Count > 0;

    /// <summary>
    /// Whether the app takes <paramref name="manifest"/> (D-PKG-003 3, owner 12-15): with no trusted key in this build
    /// (<see cref="UpdateKeys.Release"/> empty) every manifest read from the project's GitHub release is accepted unsigned
    /// (<paramref name="keyId"/> = <see cref="Unsigned"/>; any .sig is ignored) and only the per-file SHA-256 checks guard the files;
    /// once a key is written there, a valid signature by one of <paramref name="trustedKeys"/> is required again.
    /// </summary>
    public static bool Accepts(byte[] manifest, string? signatureFile, IReadOnlyCollection<string> trustedKeys, out string? keyId)
    {
        if (!Required(trustedKeys)) { keyId = Unsigned; return true; }
        return Verify(manifest, signatureFile, trustedKeys, out keyId);
    }
}

/// <summary>
/// The public keys the software accepts release manifests from (D-PKG-003 3): the maintainer's key and an offline backup key, base64
/// SubjectPublicKeyInfo of ECDSA P-256 keys made with packaging/update-signing-key.ps1 (its -New prints the line to paste here). The
/// private keys are never in any repository. Empty (the owner's decision of 12-15: the program is open source, users who distrust the
/// in-app update download from GitHub themselves): manifests are not signed and are accepted unsigned (<see cref="UpdateSignature.Accepts"/>);
/// writing a key here makes the signature required again.
/// </summary>
public static class UpdateKeys
{
    /// <summary>The release keys: primary first, then the backup.</summary>
    public static readonly IReadOnlyList<string> Release = Array.AsReadOnly(new string[]
    {
        // Paste the keys from "update-signing-key.ps1 -New" here (primary, then backup), e.g.
        // "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE...",
    });

#if VELA_UPDATE_TEST_HOOKS
    /// <summary>Test builds only (build-packages.ps1 -UpdateTestHooks): one more trusted key from this variable.</summary>
    public const string TestKeyVariable = "VELA_UPDATE_TEST_PUBLIC_KEY";
#endif

    /// <summary>The keys a manifest's signature is checked against.</summary>
    public static IReadOnlyList<string> Trusted
    {
        get
        {
#if VELA_UPDATE_TEST_HOOKS
            if (Environment.GetEnvironmentVariable(TestKeyVariable) is { Length: > 0 } test) return [.. Release, test.Trim()];
#endif
            return Release;
        }
    }

    /// <summary>True in a test build (the release builds never have the hooks).</summary>
    public static bool TestHooks =>
#if VELA_UPDATE_TEST_HOOKS
        true;
#else
        false;
#endif
}
