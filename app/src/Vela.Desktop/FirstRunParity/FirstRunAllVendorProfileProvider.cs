using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Contracts;

namespace Vela.Desktop.FirstRunParity;

public sealed record FirstRunCombinedProfileMetadata(JsonElement Profile, IReadOnlyList<string> Vendors,
    IReadOnlyList<FirstRunProfileInput> Inputs, IReadOnlyList<string> Diagnostics)
{
    public string InventoryScope => "packaged-all-vendor";
    public bool IsResolvedSliceConfiguration => false;
    public bool UserVendorOverlayIncluded => false;
}

public sealed class FirstRunAllVendorProfileProvider(string resourceRoot)
{
    private readonly string resources = Path.GetFullPath(resourceRoot);
    public KernelResult<FirstRunCombinedProfileMetadata> Read(IReadOnlyDictionary<string, FirstRunInstalledProfileState>? installed = null,
        string region = "Asia-Pacific", CancellationToken ct = default)
    {
        if (!FirstRunDraft.Regions.Contains(region, StringComparer.Ordinal)) return new(ErrorCode.InvalidArgument, null);
        try
        {
            var models = new JsonArray(); var machines = new JsonObject(); var filaments = new JsonObject(); var processes = new JsonArray();
            var inputs = new Dictionary<string, FirstRunProfileInput>(StringComparer.Ordinal);
            var diagnostics = new List<string>(); var vendors = new List<string>();
            var modelKeys = new HashSet<string>(StringComparer.Ordinal);
            string profiles = Path.Combine(resources, "profiles");
            string[] files = Directory.GetFiles(profiles, "*.json", SearchOption.TopDirectoryOnly);
            if (files.Length > 1024) return new(ErrorCode.ConfigurationInvalid, null, "Packaged vendor count exceeds supported size.");
            // Library first supplies the source fallback's generic materials; Snapmaker heads printer models.
            foreach (string path in files.OrderBy(path => Path.GetFileNameWithoutExtension(path) == "OrcaFilamentLibrary" ? 0 :
                Path.GetFileNameWithoutExtension(path) == "Snapmaker" ? 1 : 2).ThenBy(path => Path.GetFileNameWithoutExtension(path), StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                string vendor = Path.GetFileNameWithoutExtension(path);
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if (stream.Length > 2 * 1024 * 1024) return new(ErrorCode.ConfigurationInvalid, null, "Vendor index exceeds supported size.");
                    byte[] bytes = new byte[checked((int)stream.Length)]; stream.ReadExactly(bytes);
                    inputs[path] = new(path, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
                    int bom = bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
                    using var index = JsonDocument.Parse(bytes.AsMemory(bom));
                    if (index.RootElement.ValueKind != JsonValueKind.Object ||
                        !(index.RootElement.TryGetProperty("machine_model_list", out _) || index.RootElement.TryGetProperty("filament_list", out _)))
                    { diagnostics.Add(vendor + ": non-vendor JSON skipped."); continue; }
                }
                FirstRunInstalledProfileState? state = installed is not null && installed.TryGetValue(vendor, out var selected) ? selected : null;
                var result = new FirstRunProfileProvider(resources).ReadVendor(vendor, state, machines);
                if (!result.IsSuccess || result.Value is null) return new(result.ErrorCode, null, vendor + ": " + result.Message);
                var data = result.Value;
                foreach (var input in data.Inputs)
                {
                    if (inputs.TryGetValue(input.Path, out var previous) && previous.Sha256 != input.Sha256)
                        return new(ErrorCode.ConfigurationInvalid, null, "Packaged profile changed during the combined read.");
                    inputs[input.Path] = input;
                }
                var profile = JsonNode.Parse(data.Profile.GetRawText())!.AsObject();
                foreach (var model in profile["model"]!.AsArray())
                {
                    string key = vendor + "\0" + model!["model"]!.GetValue<string>();
                    if (!modelKeys.Add(key)) return new(ErrorCode.ConfigurationInvalid, null, "Duplicate vendor model identity.");
                    models.Add(model.DeepClone());
                }
                foreach (var machine in profile["machine"]!.AsObject())
                {
                    if (machines.ContainsKey(machine.Key)) diagnostics.Add(vendor + ": machine name overwritten by later vendor: " + machine.Key);
                    machines[machine.Key] = machine.Value!.DeepClone();
                }
                foreach (var filament in profile["filament"]!.AsObject())
                {
                    if (filaments.ContainsKey(filament.Key)) { diagnostics.Add(vendor + ": duplicate filament retained from first vendor: " + filament.Key); continue; }
                    filaments[filament.Key] = filament.Value!.DeepClone();
                }
                foreach (var process in profile["process"]!.AsArray()) processes.Add(process!.DeepClone());
                vendors.Add(vendor); diagnostics.AddRange(data.Diagnostics.Select(message => vendor + ": " + message));
            }
            ct.ThrowIfCancellationRequested();
            // AppConfig's enabled filament section is global by preset name, independent of
            // which vendor supplied the retained first occurrence of its guide metadata.
            foreach (var filament in filaments)
                filament.Value!["selected"] = installed?.Values.Any(state => state.Filaments.Contains(filament.Key, StringComparer.Ordinal)) == true ? 1 : 0;
            if (models.Count == 1) models[0]!["nozzle_selected"] = models[0]!["nozzle_diameter"]!.DeepClone();
            var combined = new JsonObject { ["model"] = models, ["machine"] = machines, ["filament"] = filaments, ["process"] = processes, ["region"] = region };
            return new(ErrorCode.Success, new(JsonSerializer.SerializeToElement(combined), Array.AsReadOnly(vendors.ToArray()),
                Array.AsReadOnly(inputs.Values.ToArray()), Array.AsReadOnly(diagnostics.ToArray())));
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or NotSupportedException or OverflowException)
        { return new(ErrorCode.ConfigurationInvalid, null, ex.Message); }
    }
}
