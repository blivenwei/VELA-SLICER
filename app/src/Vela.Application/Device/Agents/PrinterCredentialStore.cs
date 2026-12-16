using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vela.Application.Device.Agents;

/// <summary>A printer of a plugin agent the user connected to, with its credential (access code). The credential is stored like the
/// Moonraker API key (<see cref="Upload.PrinterAddressStore"/>): encrypted for the current user (Windows DPAPI, macOS AES with a key file only the user may read), memory only elsewhere; never logged,
/// never handed to the plugin except to connect.</summary>
public sealed record SavedAgentPrinter(string Id, string Name, string Model, string Address, string? Credential);

/// <summary>The printers a plugin agent connected before and which one to reconnect; one file per agent in the plugin's data folder.
/// The app keeps it, not the plugin: the plugin gets a credential only in a connect call.</summary>
public sealed class PrinterCredentialStore(string path)
{
    private static readonly byte[] Entropy = "U1Orca.printer-agent-credential.v1"u8.ToArray();
    private static readonly Dictionary<string, string> MemoryCodes = new(StringComparer.Ordinal);
    private readonly object sync = new();

    public static string FileName(string agentId) => "printer-agent." + agentId + ".json";

    public string FilePath { get; } = Path.GetFullPath(path);

    private sealed class Stored
    {
        [JsonPropertyName("last")] public string? Last { get; set; }
        [JsonPropertyName("printers")] public List<StoredPrinter> Printers { get; set; } = [];
    }

    private sealed class StoredPrinter
    {
        [JsonPropertyName("id")] public string Id { get; set; } = "";
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("model")] public string Model { get; set; } = "";
        [JsonPropertyName("address")] public string Address { get; set; } = "";
        [JsonPropertyName("credentialProtected"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? CredentialProtected { get; set; }
    }

    public IReadOnlyList<SavedAgentPrinter> Load()
    {
        lock (sync) return Read().Printers.Select(ToSaved).ToArray();
    }

    public SavedAgentPrinter? LoadLast()
    {
        lock (sync)
        {
            var stored = Read();
            return stored.Printers.FirstOrDefault(p => p.Id == stored.Last) is { } p ? ToSaved(p) : null;
        }
    }

    public SavedAgentPrinter? Find(string id)
    {
        lock (sync) return Read().Printers.FirstOrDefault(p => p.Id == id) is { } p ? ToSaved(p) : null;
    }

    public void Save(SavedAgentPrinter printer)
    {
        lock (sync)
        {
            var stored = Read();
            stored.Printers.RemoveAll(p => p.Id == printer.Id);
            stored.Printers.Add(new StoredPrinter { Id = printer.Id, Name = printer.Name, Model = printer.Model, Address = printer.Address, CredentialProtected = Protect(printer.Credential) });
            stored.Last = printer.Id;
            Write(stored);
        }
    }

    /// <summary>Drops the stored credential (refused or changed on the printer); the user is asked again.</summary>
    public void ForgetCredential(string id)
    {
        lock (sync)
        {
            var stored = Read();
            var p = stored.Printers.FirstOrDefault(x => x.Id == id);
            if (p is null) return;
            if (p.CredentialProtected is { } key) lock (MemoryCodes) MemoryCodes.Remove(key);
            p.CredentialProtected = null;
            Write(stored);
        }
    }

    private Stored Read()
    {
        try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<Stored>(File.ReadAllText(FilePath)) ?? new() : new(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    private void Write(Stored stored)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temporary = FilePath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(stored, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporary, FilePath, overwrite: true);
    }

    private static SavedAgentPrinter ToSaved(StoredPrinter p) => new(p.Id, p.Name, p.Model, p.Address, Unprotect(p.CredentialProtected));

    private static string? Protect(string? code)
    {
        if (string.IsNullOrEmpty(code)) return null;
        if (Security.UserSecretProtection.IsAvailable)
        {
            try { return Convert.ToBase64String(Security.UserSecretProtection.Protect(Encoding.UTF8.GetBytes(code), Entropy)); }
            catch (CryptographicException ex) when (!OperatingSystem.IsWindows())
            { Diagnostics.AppLog.Warning("printers", "access code kept for this session only: " + ex.Message); }
        }
        var key = "mem:" + Guid.NewGuid().ToString("N");
        lock (MemoryCodes) MemoryCodes[key] = code;
        return key;
    }

    private static string? Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return null;
        if (stored.StartsWith("mem:", StringComparison.Ordinal)) { lock (MemoryCodes) return MemoryCodes.GetValueOrDefault(stored); }
        if (!Security.UserSecretProtection.IsAvailable) return null;
        try { return Encoding.UTF8.GetString(Security.UserSecretProtection.Unprotect(Convert.FromBase64String(stored), Entropy)); }
        catch (Exception e) when (e is CryptographicException or FormatException) { return null; }
    }
}
