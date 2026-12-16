using System.Security.Cryptography;
using System.Text;
using Vela.Contracts;

namespace Vela.Application.OnlineModels;

/// <summary>
/// The token of an online model source, encrypted for the current user (<see cref="Security.UserSecretProtection"/>: Windows DPAPI,
/// macOS AES with a key file only the user may read) in the user data directory. Other systems, or a macOS key file that cannot be used, keep the token for
/// the session only.
/// </summary>
public sealed class OnlineAccountStore(string filePath)
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Orca.SnapmakerAccount.v1");
    private string? memory;

    public static OnlineAccountStore Default() => new(Path.Combine(DataRoot.Root, "snapmaker-account.bin"));

    public string? Load()
    {
        if (!OperatingSystem.IsWindows() && memory is not null) return memory;
        if (!Security.UserSecretProtection.IsAvailable) return null;
        try { return File.Exists(filePath) ? Encoding.UTF8.GetString(Security.UserSecretProtection.Unprotect(File.ReadAllBytes(filePath), Entropy)) : null; }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            Diagnostics.AppLog.Warning("space", "stored Snapmaker sign-in unreadable: " + ex.Message);
            return null;
        }
    }

    public KernelResult Save(string token)
    {
        if (!OperatingSystem.IsWindows()) memory = token;
        if (!Security.UserSecretProtection.IsAvailable) return new(ErrorCode.Success);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            var temporary = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temporary, Security.UserSecretProtection.Protect(Encoding.UTF8.GetBytes(token), Entropy));
            File.Move(temporary, filePath, overwrite: true);
            return new(ErrorCode.Success);
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            if (!OperatingSystem.IsWindows()) { Diagnostics.AppLog.Warning("space", "sign-in kept for this session only: " + ex.Message); return new(ErrorCode.Success); }
            return new(ErrorCode.IoError, ex.Message);
        }
    }

    public KernelResult Clear()
    {
        memory = null;
        try { if (File.Exists(filePath)) File.Delete(filePath); return new(ErrorCode.Success); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, ex.Message); }
    }
}
