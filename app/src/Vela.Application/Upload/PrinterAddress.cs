using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Vela.Contracts;

namespace Vela.Application.Upload;

public sealed record PrinterAddress(string Host, int Port, string? ApiKey = null)
{
    public const int DefaultPort = 7125;

    public Uri BaseUri => new UriBuilder(Uri.UriSchemeHttp, Host, Port, "/").Uri;
    public string PrinterKey => BaseUri.GetLeftPart(UriPartial.Authority).ToLowerInvariant() + "/";
    /// <summary>The printer agent of this entry; null = the registry's default agent (Snapmaker U1), which is what every address
    /// saved before the agent split means. Not part of <see cref="PrinterKey"/>.</summary>
    public string? AgentId { get; init; }

    public static KernelResult<PrinterAddress> Parse(string? hostText, string? portText, string? apiKey)
    {
        var host = (hostText ?? "").Trim();
        if (host.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) host = host[7..];
        else if (host.Contains("://", StringComparison.Ordinal)) return new(ErrorCode.InvalidArgument, null, "Only http printer addresses are supported.");
        host = host.TrimEnd('/');
        int? embeddedPort = null;
        var colon = host.LastIndexOf(':');
        if (colon > 0 && host.IndexOf(':') == colon)
        {
            if (!int.TryParse(host[(colon + 1)..], out var parsed)) return new(ErrorCode.InvalidArgument, null, "Invalid port.");
            embeddedPort = parsed; host = host[..colon];
        }
        if (host.Length == 0 || Uri.CheckHostName(host) is UriHostNameType.Unknown or UriHostNameType.IPv6)
            return new(ErrorCode.InvalidArgument, null, "Invalid printer host name or IPv4 address.");
        int port;
        if (string.IsNullOrWhiteSpace(portText)) port = embeddedPort ?? DefaultPort;
        else if (!int.TryParse(portText.Trim(), out port)) return new(ErrorCode.InvalidArgument, null, "Invalid port.");
        if (port is < 1 or > 65535) return new(ErrorCode.InvalidArgument, null, "Port must be between 1 and 65535.");
        var key = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
        if (key is not null && key.Any(c => char.IsControl(c) || c > 0x7E)) return new(ErrorCode.InvalidArgument, null, "The API key must be printable ASCII.");
        return new(ErrorCode.Success, new PrinterAddress(host.ToLowerInvariant(), port, key));
    }
}

/// <summary>Single-printer address file in the user data directory. On Windows and macOS the API key is encrypted for the
/// current user (<see cref="Security.UserSecretProtection"/>: DPAPI CurrentUser scope / AES with a key file only the macOS user may read) and stored
/// as <c>apiKeyProtected</c>; a legacy plaintext <c>apiKey</c> is migrated on load. On other systems the key is never written to disk
/// and lives only in this process.
/// <para><paramref name="loopbackOnly"/> (a test instance without the opt-in, <see cref="RealPrinterAccess"/>): the store hands
/// on only an address of this computer. A stored address of another computer reads as "no printer configured", and while the
/// file holds one (or cannot be read) nothing is saved or removed: the file stays byte for byte what it was.</para></summary>
public sealed class PrinterAddressStore(string path, bool loopbackOnly = false)
{
    public const string FileName = "printer-address.json";
    private static readonly byte[] Entropy = "VelaSlicer.printer-api-key.v1"u8.ToArray();
    private static readonly Dictionary<string, string> MemoryKeys = new(StringComparer.Ordinal);
    /// <summary>The store of this process's data folder, with this process's printer rule (<see cref="RealPrinterAccess.Withheld"/>).</summary>
    public static PrinterAddressStore Default() => new(Path.Combine(DataRoot.Root, FileName), RealPrinterAccess.Withheld);
    public string FilePath { get; } = Path.GetFullPath(path);
    public static bool PersistsApiKey => Security.UserSecretProtection.IsAvailable;
    public bool LoopbackOnly { get; } = loopbackOnly;
    private int withheldLogged;

    /// <summary>Whether this store hands <paramref name="address"/> on, loads and saves it: every address, except in a test
    /// instance without the opt-in, where only this computer is allowed. Whoever makes an address from a text or a file asks
    /// here before using it (the address dialog, the job-history check).</summary>
    public bool Allows(PrinterAddress address) => !LoopbackOnly || RealPrinterAccess.IsLoopback(address);

    private static readonly KernelResult RefusedAddress = new(ErrorCode.Unsupported, RealPrinterAccess.RefusedText);
    private static readonly KernelResult RefusedFile = new(ErrorCode.Unsupported,
        "The data folder holds the address of a real printer (or an address file that cannot be read): a test instance does not replace or remove it.");

    /// <summary>With <see cref="LoopbackOnly"/>: whether the file may be written or deleted, which is only when there is none or
    /// it holds an address of this computer. A file that cannot be read is left alone like one of another computer.</summary>
    private bool MayReplaceFile()
    {
        if (!LoopbackOnly) return true;
        try
        {
            if (!File.Exists(FilePath)) return true;
            var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(FilePath));
            return stored is not null && PrinterAddress.Parse(stored.Host, stored.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), null) is { IsSuccess: true } parsed
                && RealPrinterAccess.IsLoopback(parsed.Value!);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return false; }
    }

    private sealed record Stored(
        [property: JsonPropertyName("host")] string? Host,
        [property: JsonPropertyName("port")] int Port,
        [property: JsonPropertyName("apiKeyProtected"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ApiKeyProtected = null,
        [property: JsonPropertyName("apiKey"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LegacyApiKey = null,
        // Written only for a non-default agent, so files of default printers stay byte-identical.
        [property: JsonPropertyName("agent"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Agent = null);

    /// <summary>Success with a non-null Message means the address loaded but the stored key was dropped
    /// (undecryptable or legacy plaintext that could not be migrated); the user must re-enter it.</summary>
    public KernelResult<PrinterAddress?> Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new(ErrorCode.Success, null);
            var stored = JsonSerializer.Deserialize<Stored>(File.ReadAllText(FilePath));
            if (stored is null) return new(ErrorCode.ConfigurationInvalid, null, "Printer address file is empty.");
            var parsed = PrinterAddress.Parse(stored.Host, stored.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), null);
            if (!parsed.IsSuccess) return new(ErrorCode.ConfigurationInvalid, null, parsed.Message);
            // A test instance: a printer that is not this computer reads as "no printer configured". Decided before the key is
            // touched: nothing is decrypted and the plaintext-key migration below does not write the file.
            if (!Allows(parsed.Value!))
            {
                if (Interlocked.Exchange(ref withheldLogged, 1) == 0)
                    Diagnostics.AppLog.Warning("test-hook", "test instance: the saved printer address is not this computer and is not loaded (" + FileName + " is left as it is)");
                return new(ErrorCode.Success, null);
            }
            var agent = string.IsNullOrWhiteSpace(stored.Agent) ? null : stored.Agent.Trim();
            if (agent is not null) parsed = new(parsed.ErrorCode, parsed.Value! with { AgentId = agent }, parsed.Message);
            string? key = null, warning = null;
            if (!PersistsApiKey || (!OperatingSystem.IsWindows() && stored.ApiKeyProtected is null && stored.LegacyApiKey is null))
            {
                lock (MemoryKeys) MemoryKeys.TryGetValue(FilePath, out key);
                if (stored.ApiKeyProtected is not null || stored.LegacyApiKey is not null)
                    warning = "A stored API key is ignored on this system; keys are kept in memory only.";
            }
            else if (stored.ApiKeyProtected is { } protectedKey)
            {
                try { key = Encoding.UTF8.GetString(Security.UserSecretProtection.Unprotect(Convert.FromBase64String(protectedKey), Entropy)); }
                catch (Exception ex) when (ex is CryptographicException or FormatException)
                {
                    warning = OperatingSystem.IsWindows() ? "The stored API key could not be decrypted for this Windows user; enter it again."
                        : "The stored API key could not be decrypted (key file unusable or another user); enter it again.";
                }
            }
            else if (stored.LegacyApiKey is { Length: > 0 } legacy)
            {
                key = legacy;
                var migrated = Save(parsed.Value! with { ApiKey = legacy });
                if (!migrated.IsSuccess) warning = "The plaintext API key could not be re-saved encrypted: " + migrated.Message;
            }
            if (key is not null && PrinterAddress.Parse(parsed.Value!.Host, parsed.Value.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), key) is { IsSuccess: true } keyed)
                return new(ErrorCode.Success, keyed.Value! with { AgentId = agent }, warning);
            return new(ErrorCode.Success, parsed.Value, warning ?? (key is null ? null : "The stored API key is invalid; enter it again."));
        }
        catch (JsonException ex) { return new(ErrorCode.ConfigurationInvalid, null, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, null, ex.Message); }
    }

    public KernelResult Clear()
    {
        if (!MayReplaceFile()) return RefusedFile;
        try
        {
            if (File.Exists(FilePath)) File.Delete(FilePath);
            if (!OperatingSystem.IsWindows()) lock (MemoryKeys) MemoryKeys.Remove(FilePath);
            return new(ErrorCode.Success);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, ex.Message); }
    }

    public KernelResult Save(PrinterAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        // A test instance saves only an address of this computer, and only over no file or over such an address.
        if (!Allows(address)) return RefusedAddress;
        if (!MayReplaceFile()) return RefusedFile;
        try
        {
            string? protectedKey = null;
            if (PersistsApiKey && address.ApiKey is { } key)
            {
                try { protectedKey = Convert.ToBase64String(Security.UserSecretProtection.Protect(Encoding.UTF8.GetBytes(key), Entropy)); }
                catch (CryptographicException ex) when (!OperatingSystem.IsWindows())
                { Diagnostics.AppLog.Warning("upload", "API key kept for this session only: " + ex.Message); }   // macOS key file unusable
            }
            if (!OperatingSystem.IsWindows())
                lock (MemoryKeys) { if (protectedKey is null && address.ApiKey is { } memory) MemoryKeys[FilePath] = memory; else MemoryKeys.Remove(FilePath); }
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temporary = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(new Stored(address.Host, address.Port, protectedKey, null, address.AgentId), new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, FilePath, overwrite: true);
            return new(ErrorCode.Success);
        }
        catch (CryptographicException ex) { return new(ErrorCode.IoError, "API key encryption failed: " + ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, ex.Message); }
    }
}
