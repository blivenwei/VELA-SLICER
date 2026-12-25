using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Vela.Contracts;

namespace Vela.Application.Device.Cloud;

/// <summary>
/// The signed-in Snapmaker account (region, token, profile) in <c>&lt;data&gt;\snapmaker-cloud-account.bin</c>, encrypted for the current
/// user (<see cref="Security.UserSecretProtection"/>: Windows DPAPI, macOS AES with a key file only the user may read); other systems, or a macOS
/// key file that cannot be used, keep it for the session only. Written through a temporary file. A file that cannot be decrypted (another
/// user, damaged) reads as signed out.
/// <para><paramref name="savedWithheld"/> (a test instance without the opt-in, <see cref="Upload.RealPrinterAccess"/>): the saved
/// sign-in is not read, the file is left as it is, and the app starts signed out. Signing in by hand in that process is not
/// prevented: it holds for the window it is made in and is saved like any sign-in.</para>
/// </summary>
public sealed class SnapmakerAccountStore(string filePath, bool savedWithheld = false)
{
    public const string FileName = "snapmaker-cloud-account.bin";
    private static readonly byte[] Entropy = "Vela.SnapmakerCloudAccount.v1"u8.ToArray();
    private readonly object gate = new();
    private SnapmakerAccount? memory;

    /// <summary>The store of this process's data folder, with this process's printer rule.</summary>
    public static SnapmakerAccountStore Default() => new(Path.Combine(DataRoot.Root, FileName), Upload.RealPrinterAccess.Withheld);

    public bool SavedWithheld { get; } = savedWithheld;

    public string FilePath { get; } = Path.GetFullPath(filePath);

    private sealed class Stored
    {
        [JsonPropertyName("region")] public string Region { get; set; } = "";
        [JsonPropertyName("token")] public string Token { get; set; } = "";
        [JsonPropertyName("userid")] public string UserId { get; set; } = "";
        [JsonPropertyName("nickname")] public string Nickname { get; set; } = "";
        [JsonPropertyName("account")] public string Account { get; set; } = "";
        [JsonPropertyName("icon")] public string Icon { get; set; } = "";
    }

    public SnapmakerAccount? Load()
    {
        lock (gate)
        {
            if (!OperatingSystem.IsWindows() && memory is not null) return memory;
            if (SavedWithheld) return null;
            if (!Security.UserSecretProtection.IsAvailable) return null;
            try
            {
                if (!File.Exists(FilePath)) return null;
                var plain = Security.UserSecretProtection.Unprotect(File.ReadAllBytes(FilePath), Entropy);
                var s = JsonSerializer.Deserialize<Stored>(plain);
                return s is null || s.Token.Length == 0 ? null
                    : new SnapmakerAccount(SnapmakerCloudEndpoints.Parse(s.Region), s.Token, s.UserId, s.Nickname, s.Account, s.Icon);
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException or JsonException)
            {
                Diagnostics.AppLog.Warning("snapmaker-account", "stored sign-in unreadable: " + ex.GetType().Name);
                return null;
            }
        }
    }

    public KernelResult Save(SnapmakerAccount account)
    {
        lock (gate)
        {
            if (!OperatingSystem.IsWindows()) memory = account;
            if (!Security.UserSecretProtection.IsAvailable) return new(ErrorCode.Success);
            try
            {
                var plain = JsonSerializer.SerializeToUtf8Bytes(new Stored
                {
                    Region = SnapmakerCloudEndpoints.Key(account.Region), Token = account.Token, UserId = account.UserId,
                    Nickname = account.Nickname, Account = account.Account, Icon = account.Icon,
                });
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllBytes(temporary, Security.UserSecretProtection.Protect(plain, Entropy));
                File.Move(temporary, FilePath, overwrite: true);
                return new(ErrorCode.Success);
            }
            catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
            {
                // macOS: the sign-in still holds for this session (kept in memory above).
                if (!OperatingSystem.IsWindows()) { Diagnostics.AppLog.Warning("snapmaker-account", "sign-in kept for this session only: " + ex.Message); return new(ErrorCode.Success); }
                return new(ErrorCode.IoError, ex.GetType().Name);
            }
        }
    }

    public KernelResult Clear()
    {
        lock (gate)
        {
            memory = null;
            try { if (File.Exists(FilePath)) File.Delete(FilePath); return new(ErrorCode.Success); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, ex.GetType().Name); }
        }
    }
}
