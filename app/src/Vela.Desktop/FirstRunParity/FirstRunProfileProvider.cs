using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Contracts;

namespace Vela.Desktop.FirstRunParity;

public sealed record FirstRunProfileInput(string Path, long Bytes, string Sha256);
public sealed record FirstRunInstalledProfileState(IReadOnlyDictionary<string, IReadOnlyList<string>> ModelNozzles,
    IReadOnlyCollection<string> Filaments, string Region = "Asia-Pacific");
public sealed record FirstRunProfileMetadata(JsonElement Profile, IReadOnlyList<FirstRunProfileInput> Inputs,
    IReadOnlyList<string> Diagnostics, bool InstalledStateProvided)
{
    public bool IsResolvedSliceConfiguration => false;
    public string InventoryScope => "packaged-single-vendor";
}

/// <summary>Packaged-vendor guide metadata, following LoadProfileFamily. Never resolves slicing settings.</summary>
public sealed class FirstRunProfileProvider
{
    private readonly string resources;
    public FirstRunProfileProvider(string resourceRoot) => resources = Path.GetFullPath(resourceRoot);
    public KernelResult<FirstRunProfileMetadata> ReadVendor(string vendor, FirstRunInstalledProfileState? installed = null)
        => ReadVendor(vendor, installed, null);
    internal KernelResult<FirstRunProfileMetadata> ReadVendor(string vendor, FirstRunInstalledProfileState? installed, JsonObject? priorMachines)
    {
        if (string.IsNullOrWhiteSpace(vendor) || vendor.IndexOfAny(['/', '\\', ':']) >= 0 || vendor is "." or "..")
            return new(ErrorCode.InvalidArgument, null);
        try
        {
            var inputs = new Dictionary<string, FirstRunProfileInput>(StringComparer.Ordinal);
            var documents = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
            long totalBytes = 0;
            var diagnostics = new List<string>();
            JsonObject Read(string path)
            {
                if (documents.TryGetValue(path, out var cached)) return cached;
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length > 2 * 1024 * 1024 || totalBytes + stream.Length > 32 * 1024 * 1024)
                    throw new InvalidDataException("Guide profile metadata exceeds supported size.");
                byte[] bytes = new byte[checked((int)stream.Length)]; stream.ReadExactly(bytes); totalBytes += bytes.Length;
                int utf8Bom = bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
                var json = JsonNode.Parse(bytes.AsSpan(utf8Bom), documentOptions: new JsonDocumentOptions { MaxDepth = 64 }) as JsonObject
                    ?? throw new InvalidDataException("Guide profile must be a JSON object.");
                inputs.Add(path, new(path, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()));
                documents.Add(path, json); return json;
            }
            string Below(string directory, string relative)
            {
                if (Path.IsPathRooted(relative) || OperatingSystem.IsWindows() && relative.Contains(':'))
                    throw new InvalidDataException("Profile path must be an ordinary relative file path.");
                string path = Path.GetFullPath(Path.Combine(directory, relative));
                if (!path.StartsWith(directory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new InvalidDataException("Profile path escapes the vendor package.");
                return path;
            }
            string profiles = Path.Combine(resources, "profiles"), directory = Path.Combine(profiles, vendor);
            var index = Read(Below(profiles, vendor + ".json"));
            IEnumerable<JsonObject> Entries(JsonObject owner, string key)
            {
                if (owner[key] is null) return Array.Empty<JsonObject>();
                var entries = owner[key] as JsonArray ?? throw new InvalidDataException("Malformed guide profile list: " + key);
                if (entries.Count > 10000) throw new InvalidDataException("Guide profile list exceeds supported count.");
                return entries.Select(entry => entry as JsonObject ?? throw new InvalidDataException("Guide profile list entry must be an object."));
            }
            string String(JsonObject obj, string key) => obj[key]?.GetValue<string>() ?? throw new InvalidDataException("Missing profile string: " + key);
            var models = new JsonArray(); var machines = new JsonObject(); var filaments = new JsonObject(); var processes = new JsonArray();
            foreach (JsonObject entry in Entries(index, "machine_model_list"))
            {
                string model = String(entry, "name"), subPath = String(entry, "sub_path");
                var metadata = Read(Below(directory, subPath));
                string nozzles = String(metadata, "nozzle_diameter").Replace(" ", "", StringComparison.Ordinal);
                string cover = Below(directory, model + "_cover.png");
                if (!File.Exists(cover)) cover = Below(Path.Combine(resources, "web", "image", "printer"), model + "_cover.png");
                bool selected = installed?.ModelNozzles.TryGetValue(model, out var active) == true && active.Any(nozzle => nozzles.Split(';').Contains(nozzle, StringComparer.Ordinal));
                models.Add(new JsonObject { ["model"] = model, ["name"] = String(metadata, "name"), ["vendor"] = vendor,
                    ["sub_path"] = subPath, ["nozzle_diameter"] = nozzles, ["materials"] = metadata["default_materials"]?.DeepClone(),
                    ["cover"] = new Uri(cover).AbsoluteUri, ["nozzle_selected"] = selected ? nozzles : "" });
            }
            // Single-vendor inventory is not the global guide inventory. Apply the original
            // one-model auto-selection only after the host has assembled its complete profile.
            foreach (JsonObject entry in Entries(index, "machine_list"))
            {
                var metadata = Read(Below(directory, String(entry, "sub_path")));
                if (metadata["instantiation"]?.GetValue<string>() != "true") continue;
                var nozzle = metadata["nozzle_diameter"] as JsonArray;
                machines.Add(String(entry, "name"), new JsonObject { ["model"] = String(metadata, "printer_model"),
                    ["nozzle"] = nozzle is { Count: > 0 } ? nozzle[0]!.DeepClone() : null });
            }
            string libraryDirectory = Path.Combine(profiles, "OrcaFilamentLibrary");
            var libraryIndex = Read(Below(profiles, "OrcaFilamentLibrary.json"));
            var filamentIndex = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (JsonObject entry in Entries(libraryIndex, "filament_list")) filamentIndex[String(entry, "name")] = String(entry, "sub_path");
            foreach (JsonObject entry in Entries(index, "filament_list")) filamentIndex[String(entry, "name")] = String(entry, "sub_path");
            (string Vendor, string Type) Info(string path, HashSet<string> visiting)
            {
                if (visiting.Count >= 64 || !visiting.Add(path)) throw new InvalidDataException("Guide filament inheritance cycle or depth exceeded.");
                try
                {
                    var metadata = Read(path);
                    string First(string key) => metadata[key] is JsonArray { Count: > 0 } array ? array[0]?.GetValue<string>() ?? "" : "";
                    string materialVendor = First("filament_vendor"), type = First("filament_type");
                    if (metadata["inherits"] is { } parent)
                    {
                        if (!filamentIndex.TryGetValue(parent.GetValue<string>(), out var subPath)) throw new InvalidDataException("Unknown filament inheritance parent.");
                        string parentPath = Below(directory, subPath);
                        if (!File.Exists(parentPath)) parentPath = Below(libraryDirectory, subPath);
                        var inherited = Info(parentPath, visiting);
                        if (materialVendor.Length == 0) materialVendor = inherited.Vendor;
                        if (type.Length == 0) type = inherited.Type;
                    }
                    return (materialVendor, type);
                }
                finally { visiting.Remove(path); }
            }
            foreach (JsonObject entry in Entries(index, "filament_list"))
            {
                string name = String(entry, "name"), subPath = String(entry, "sub_path");
                var metadata = Read(Below(directory, subPath));
                if (metadata["instantiation"]?.GetValue<string>() != "true") continue;
                try
                {
                    var info = Info(Below(directory, subPath), new(StringComparer.Ordinal));
                    if (info.Vendor.Length == 0 || info.Type.Length == 0) throw new InvalidDataException("Unresolved filament vendor/type.");
                    string modelList = "";
                    if (metadata["compatible_printers"] is JsonArray compatible)
                        foreach (var printer in compatible)
                            if (printer is not null && (machines[printer.GetValue<string>()] ?? priorMachines?[printer.GetValue<string>()]) is JsonObject machine && machine["nozzle"] is JsonValue)
                                modelList += "[" + machine["model"]!.GetValue<string>() + "++" + machine["nozzle"]!.GetValue<string>() + "]";
                    filaments.Add(name, new JsonObject { ["name"] = name, ["sub_path"] = subPath, ["vendor"] = info.Vendor,
                        ["type"] = info.Type, ["models"] = modelList, ["selected"] = installed?.Filaments.Contains(name, StringComparer.Ordinal) == true ? 1 : 0 });
                }
                catch (InvalidDataException ex) { diagnostics.Add(name + ": " + ex.Message); }
            }
            foreach (JsonObject entry in Entries(index, "process_list"))
            {
                var metadata = Read(Below(directory, String(entry, "sub_path")));
                if (metadata["instantiation"]?.GetValue<string>() == "true") processes.Add(entry.DeepClone());
            }
            var profile = new JsonObject { ["model"] = models, ["machine"] = machines, ["filament"] = filaments,
                ["process"] = processes, ["region"] = installed?.Region ?? "Asia-Pacific" };
            return new(ErrorCode.Success, new(JsonSerializer.SerializeToElement(profile), Array.AsReadOnly(inputs.Values.ToArray()),
                Array.AsReadOnly(diagnostics.ToArray()), installed is not null));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or NotSupportedException or OverflowException)
        { return new(ErrorCode.ConfigurationInvalid, null, ex.Message); }
    }
}
