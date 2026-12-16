using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Vela.Application.Security;

/// <summary>
/// Encrypts small secrets (sign-in tokens, printer keys) for the current user before they are written to the data folder.
/// Windows: DPAPI, CurrentUser scope, <c>entropy</c> as DPAPI's optional entropy (the bytes written stay exactly what earlier versions
/// wrote and read). macOS: AES-256-GCM with a random key in the file <see cref="MacKeyFile"/> of the data folder (mode 0600),
/// <c>entropy</c> as associated data, the blob <c>"VSK1" | nonce(12) | tag(16) | ciphertext</c> (Chromium's scheme on macOS: one key,
/// the secrets in files). The key is not in the login keychain (<see cref="MacKeychain"/>) in phase 1 (D-PKG-005 3): the app is
/// ad-hoc signed (owner 12-15), its signature changes with every build, and the keychain would ask the user to allow access again
/// after each update, blocking the thread that asks; with a Developer ID signature (phase 2) the key moves to the keychain. Other systems: <see cref="IsAvailable"/> is false; callers
/// keep secrets in memory only. Failures throw <see cref="CryptographicException"/> (keychain locked or refused, wrong user, damaged
/// blob).
/// </summary>
public static class UserSecretProtection
{
    public const string MacKeyAccount = "user-secret-key.v1";
    /// <summary>The macOS key file in the data folder.</summary>
    public const string MacKeyFile = "user-secret-key.v1";
    private static readonly byte[] Magic = "VSK1"u8.ToArray();
    private const int NonceBytes = 12, TagBytes = 16, KeyBytes = 32;
    private static readonly object Gate = new();
    private static byte[]? macKey;

    /// <summary>Whether this system persists protected secrets (Windows, macOS).</summary>
    public static bool IsAvailable => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    /// <summary>Tests on macOS: the AES key to use instead of the data folder key file (a test host must not create the app key,
    /// nor read another test run's).</summary>
    internal static byte[]? MacKeyForTests { get; set; }

    public static byte[] Protect(byte[] plain, byte[] entropy)
    {
        ArgumentNullException.ThrowIfNull(plain);
        ArgumentNullException.ThrowIfNull(entropy);
        if (OperatingSystem.IsWindows()) return ProtectedData.Protect(plain, entropy, DataProtectionScope.CurrentUser);
        if (OperatingSystem.IsMacOS()) return SealMac(plain, entropy, MacKey());
        throw new PlatformNotSupportedException("No per-user secret store on this system.");
    }

    public static byte[] Unprotect(byte[] blob, byte[] entropy)
    {
        ArgumentNullException.ThrowIfNull(blob);
        ArgumentNullException.ThrowIfNull(entropy);
        if (OperatingSystem.IsWindows()) return ProtectedData.Unprotect(blob, entropy, DataProtectionScope.CurrentUser);
        if (OperatingSystem.IsMacOS()) return OpenMac(blob, entropy, MacKey());
        throw new PlatformNotSupportedException("No per-user secret store on this system.");
    }

    /// <summary>The AES-GCM part on its own (tests on any system).</summary>
    internal static byte[] SealMac(byte[] plain, byte[] entropy, byte[] key)
    {
        var blob = new byte[Magic.Length + NonceBytes + TagBytes + plain.Length];
        Magic.CopyTo(blob, 0);
        var nonce = blob.AsSpan(Magic.Length, NonceBytes);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagBytes);
        aes.Encrypt(nonce, plain, blob.AsSpan(Magic.Length + NonceBytes + TagBytes), blob.AsSpan(Magic.Length + NonceBytes, TagBytes), entropy);
        return blob;
    }

    internal static byte[] OpenMac(byte[] blob, byte[] entropy, byte[] key)
    {
        if (blob.Length < Magic.Length + NonceBytes + TagBytes || !blob.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            throw new CryptographicException("Not a protected secret of this app.");
        var plain = new byte[blob.Length - Magic.Length - NonceBytes - TagBytes];
        using var aes = new AesGcm(key, TagBytes);
        aes.Decrypt(blob.AsSpan(Magic.Length, NonceBytes), blob.AsSpan(Magic.Length + NonceBytes + TagBytes), blob.AsSpan(Magic.Length + NonceBytes, TagBytes), plain, entropy);
        return plain;
    }

    [SupportedOSPlatform("macos")]
    private static byte[] MacKey()
    {
        lock (Gate)
        {
            if (MacKeyForTests is { } forTests) return forTests;
            if (macKey is not null) return macKey;
            var path = Path.Combine(DataRoot.Root, MacKeyFile);
            try
            {
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    if (File.Exists(path))
                    {
                        var stored = File.ReadAllBytes(path);
                        if (stored.Length != KeyBytes) throw new CryptographicException(path + " is not a key of this app.");
                        return macKey = stored;
                    }
                    var created = RandomNumberGenerator.GetBytes(KeyBytes);
                    Directory.CreateDirectory(DataRoot.Root);
                    try
                    {
                        // Created owner-only and never replaced: another copy of the app that made it first wins (read on the next pass).
                        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite };
                        using (var stream = new FileStream(path, options)) stream.Write(created);
                        return macKey = created;
                    }
                    catch (IOException) when (File.Exists(path)) { }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new CryptographicException("The key file " + path + " could not be used: " + ex.Message, ex);
            }
            throw new CryptographicException("The key file " + path + " could not be created.");
        }
    }
}
