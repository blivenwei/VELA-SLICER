using System.Security.Cryptography;
using System.Text;

namespace Vela.Application;

/// <summary>
/// A secret kept in the user data folder (D-PKG-004 4: plugin sign-ins and printer-agent credentials). Windows: DPAPI for the current
/// user, as before. macOS and Linux: the plain text in a file only the user may read (mode 0600, written through a temporary file of
/// the same mode). The macOS Keychain is not used: the app is ad-hoc signed (owner 12-15, no Apple developer account), so its signature
/// changes with every build and the Keychain would ask the user to allow access again after each update; a headless session cannot
/// answer that at all. The file format starts with a marker, so a DPAPI file copied from Windows is "unreadable" (null), never
/// mistaken for a token.
/// </summary>
public static class LocalSecret
{
    private static readonly byte[] Marker = "VELA-LOCAL-SECRET/1\n"u8.ToArray();
    private const UnixFileMode OwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>The bytes to store for <paramref name="plain"/>.</summary>
    public static byte[] Protect(byte[] plain, byte[] entropy)
    {
        if (OperatingSystem.IsWindows()) return ProtectedData.Protect(plain, entropy, DataProtectionScope.CurrentUser);
        return [.. Marker, .. plain];
    }

    /// <summary>The secret from stored bytes; null when they are not this platform's format. Throws CryptographicException on
    /// Windows for a DPAPI blob of another user, like before.</summary>
    public static byte[]? Unprotect(byte[] stored, byte[] entropy)
    {
        if (OperatingSystem.IsWindows())
            return stored.AsSpan().StartsWith(Marker) ? null : ProtectedData.Unprotect(stored, entropy, DataProtectionScope.CurrentUser);
        return stored.AsSpan().StartsWith(Marker) ? stored[Marker.Length..] : null;
    }

    public static string Protect(string plain, byte[] entropy) => Convert.ToBase64String(Protect(Encoding.UTF8.GetBytes(plain), entropy));

    public static string? Unprotect(string stored, byte[] entropy) =>
        Unprotect(Convert.FromBase64String(stored), entropy) is { } plain ? Encoding.UTF8.GetString(plain) : null;

    /// <summary>Writes <paramref name="bytes"/> to <paramref name="path"/> through a temporary file in the same folder; off Windows the
    /// file is created with mode 0600 (never readable by others, not even for a moment).</summary>
    public static void WriteFile(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = OwnerOnly;
            using (var stream = new FileStream(temporary, options)) stream.Write(bytes);
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
