using System.Security.Cryptography;
using System.Text;
using Vela.Contracts;

namespace Vela.Application.OnlineModels;

/// <summary>
/// The token of an online model source, encrypted for the current Windows user (DPAPI) in the user data directory. Off Windows
/// the token is kept for the session only.
/// </summary>
public sealed class OnlineAccountStore(string filePath)
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Orca.SnapmakerAccount.v1");
    private string? memory;

    public static OnlineAccountStore Default() => new(Path.Combine(DataRoot.Root, "snapmaker-account.bin"));

    public string? Load()
    {
        if (!OperatingSystem.IsWindows()) return memory;
        try { return File.Exists(filePath) ? Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(filePath), Entropy, DataProtectionScope.CurrentUser)) : null; }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            Diagnostics.AppLog.Warning("space", "stored Snapmaker sign-in unreadable: " + ex.Message);
            return null;
        }
    }

    public KernelResult Save(string token)
    {
        if (!OperatingSystem.IsWindows()) { memory = token; return new(ErrorCode.Success); }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            var temporary = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temporary, ProtectedData.Protect(Encoding.UTF8.GetBytes(token), Entropy, DataProtectionScope.CurrentUser));
            File.Move(temporary, filePath, overwrite: true);
            return new(ErrorCode.Success);
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, ex.Message); }
    }

    public KernelResult Clear()
    {
        memory = null;
        try { if (File.Exists(filePath)) File.Delete(filePath); return new(ErrorCode.Success); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, ex.Message); }
    }
}
