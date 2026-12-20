using System.Security.Cryptography;
using System.Text.Json;
using Vela.Application.Tco.Switches;
using Vela.Contracts;

namespace Vela.Application;

public sealed partial class EditorSession
{
    private TcoSwitchService? tcoSwitches;

    public TcoSwitchService TcoSwitches => LazyInitializer.EnsureInitialized(ref tcoSwitches, () => new TcoSwitchService(
        new WorkerTcoSwitchCatalogSource(() => worker),
        new TcoSwitchSettingsStore(Path.Combine(DataRoot.Root, TcoSwitchSettingsStore.FileName)),
        () => TcoContractsLocator.Locate() is var located && located.IsSuccess ? TcoFactoryTableSet.Load(located.Value!)
            : new(located.ErrorCode, null, located.Message),
        new TcoPrinterParametersStore(Path.Combine(DataRoot.Root, TcoPrinterParametersStore.FileName)),
        () => SelectedPrinterIsU1(Document.Snapshot()))
    {
        // the switches are parameters of the project; tco-switches.json only gives new projects their values.
        ProjectValuesSource = () => TcoProjectSwitchValues(Document.Snapshot().ConfigurationJson),
        ProjectValuesWriter = (edits, ct) => SetTcoSwitchValuesAsync(edits, ct),
    });

    /// <summary>The switches the engine stores with the project: the 13 U1-TCO switches, the trial switch and the debug-only tower switch. Removed switches
    /// (<see cref="TcoSwitchMatrix.RetiredSwitches"/>: wide tower lines with a fast purge start, always on since 12-18, D-TCO-038 section 8; shorter
    /// retraction at head change, first tower layer fill and top surface line reorder, removed 12-18) are not listed: an old project's value is neither
    /// read nor written back. The other host switches (tower object avoid, automatic gradients) and the machine calibration stay local.</summary>
    internal static readonly IReadOnlySet<string> TcoProjectSwitchKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "u1tco_heater_planner", "u1tco_prime_flow", "u1tco_prime_first_speed", "u1tco_unload_flow_cap", "u1tco_lane_tower", "u1tco_prime_by_material",
        "u1tco_purge_exact", "u1tco_tower_change_layers_only", "u1tco_hidden_prime", "u1tco_dock_prime", "u1tco_adaptive_mesh", "u1tco_progress_markers",
        "u1tco_time_model", "u1tco_skip_tower_ironing", "u1tco_bambu_tree_support",
        "u1tco_tower_official_241", "u1tco_tower_unified_wall_filament",
    };

    internal static IReadOnlyDictionary<string, string>? TcoProjectSwitchValues(string configurationJson)
    {
        if (string.IsNullOrEmpty(configurationJson) || configurationJson == "{}") return null;
        using var config = JsonDocument.Parse(configurationJson);
        if (config.RootElement.ValueKind != JsonValueKind.Object) return null;
        Dictionary<string, string>? values = null;
        foreach (var property in config.RootElement.EnumerateObject())
            if (TcoProjectSwitchKeys.Contains(property.Name) && property.Value.ValueKind == JsonValueKind.String)
                (values ??= new(StringComparer.Ordinal))[property.Name] = property.Value.GetString()!;
        return values;
    }

    /// <summary>True when the project's settings carry any of this app's switches (u1tco_ keys), i.e. it was saved by this app; an
    /// unreadable file counts as one (the safer old-project defaults).</summary>
    internal static bool ProjectHasTcoSwitches(string path)
    {
        try
        {
            using var zip = System.IO.Compression.ZipFile.OpenRead(path);
            var entry = zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, "Metadata/project_settings.config", StringComparison.OrdinalIgnoreCase));
            if (entry is null) return false;
            using var reader = new StreamReader(entry.Open());
            return reader.ReadToEnd().Contains("\"u1tco_", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>The local defaults sent with a project open or a new scene's first preset selection; null when the switch list cannot be
    /// read. Never throws: a failure leaves the engine's own defaults.</summary>
    internal async Task<Dictionary<string, string>?> TcoSwitchDefaultsAsync(CancellationToken ct, bool openedProject = false)
    {
        try { return await TcoSwitches.GetDefaultsAsync(ct, openedProject).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { System.Diagnostics.Trace.TraceWarning("TCO switch defaults unavailable: " + ex.Message); return null; }
    }

    /// <summary>Whether the scene's printer preset is a Snapmaker U1; null when the scene names no printer.</summary>
    internal static bool? SelectedPrinterIsU1(SceneSnapshot scene)
    {
        // A user preset keeps its own name; its printer_model still says which machine it is.
        var preset = scene.Presets?.Request.Printer is { Length: > 0 } named ? named : null;
        if (preset is not null && IsU1Printer(preset)) return true;
        string? id = null, model = null;
        try
        {
            using var config = JsonDocument.Parse(scene.ConfigurationJson);
            if (config.RootElement.ValueKind == JsonValueKind.Object)
            {
                string? Text(string key) => config.RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
                    && v.GetString()!.Trim('"') is { Length: > 0 } s ? s : null;
                id = Text("printer_settings_id"); model = Text("printer_model");
            }
        }
        catch (JsonException) { }
        if ((id is not null && IsU1Printer(id)) || (model is not null && IsU1Printer(model))) return true;
        return preset is null && id is null && model is null ? null : false;
    }

    internal Task<TcoSliceRequest?> BuildTcoSliceRequestAsync(CancellationToken ct) => TcoSwitches.BuildSliceRequestAsync(SessionId, ct);
}

/// <summary>Finds the SDK contracts/ directory holding calibration_v*.json. When <c>{deployment}/native/orca-sdk/build-sdk-binding.json</c>
/// exists, the binding is authoritative: it must verify (<see cref="SdkDeploymentBinding.Read"/>) and every calibration_v*.json in
/// <c>{deployment}/contracts</c> must be listed in its Core manifest with the same bytes and SHA-256. A present binding that fails never
/// falls back: another table would silently change validation and time estimates. Without a binding: <see cref="EnvironmentVariable"/>, then
/// contracts/ (or native/contracts/) next to the application. {deployment} is VELA_DEPLOYMENT_DIR or the application directory.</summary>
public static class TcoContractsLocator
{
    public const string EnvironmentVariable = "VELA_TCO_CONTRACTS_DIR";
    public const string DeploymentEnvironmentVariable = "VELA_DEPLOYMENT_DIR";
    private const string FactoryTablePattern = "calibration_v*.json";
    private const long MaximumManifestBytes = 24L * 1024 * 1024, MaximumTableBytes = 2L * 1024 * 1024;

    public static string? Resolve() => Locate() is { IsSuccess: true } located ? located.Value : null;

    public static KernelResult<string> Locate()
    {
        var deployment = Environment.GetEnvironmentVariable(DeploymentEnvironmentVariable) is { Length: > 0 } configured
            ? Path.GetFullPath(configured) : AppContext.BaseDirectory;
        return Locate(deployment, Environment.GetEnvironmentVariable(EnvironmentVariable), AppContext.BaseDirectory);
    }

    /// <summary>Testable core: <paramref name="deploymentRoot"/> holds native/orca-sdk and contracts/; <paramref name="configured"/> is the
    /// environment fallback; <paramref name="applicationDirectory"/> the app-local one.</summary>
    public static KernelResult<string> Locate(string deploymentRoot, string? configured, string applicationDirectory)
    {
        try
        {
            var root = Path.GetFullPath(deploymentRoot);
            var sdk = Path.Combine(root, "native", "orca-sdk");
            if (File.Exists(Path.Combine(sdk, "build-sdk-binding.json")))
                return FromBinding(sdk, Path.Combine(root, "contracts"));
            if (!string.IsNullOrWhiteSpace(configured))
                return Directory.Exists(configured) ? new(ErrorCode.Success, Path.GetFullPath(configured))
                    : new(ErrorCode.IoError, null, EnvironmentVariable + " does not name a directory: " + configured);
            foreach (var candidate in new[] { Path.Combine(applicationDirectory, "contracts"), Path.Combine(applicationDirectory, "native", "contracts") })
                if (File.Exists(Path.Combine(candidate, TcoFactoryTableSet.DefaultFileName))) return new(ErrorCode.Success, Path.GetFullPath(candidate));
            return new(ErrorCode.IoError, null, "SDK contracts/ directory not found: no SDK deployment binding, "
                + EnvironmentVariable + " unset, no app-local contracts/.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return new(ErrorCode.IoError, null, ex.Message); }
    }

    private static KernelResult<string> FromBinding(string sdk, string contracts)
    {
        var binding = SdkDeploymentBinding.Read(sdk);
        if (!binding.IsSuccess) return new(binding.ErrorCode, null, "SDK deployment binding refused: " + binding.Message);
        try
        {
            // Re-read the manifest the binding verified, require the same bytes, then use its contracts/ rows.
            byte[] manifest = ReadBounded(Path.Combine(sdk, "core-manifest.json"), MaximumManifestBytes);
            if (Convert.ToHexStringLower(SHA256.HashData(manifest)) != binding.Value!.CoreManifestSha256)
                return new(ErrorCode.ProtocolMismatch, null, "Core manifest changed after the deployment binding was verified.");
            int bom = manifest.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
            var expected = new Dictionary<string, (string Sha256, long Bytes)>(StringComparer.OrdinalIgnoreCase);
            using (var document = JsonDocument.Parse(manifest.AsMemory(bom), new JsonDocumentOptions { MaxDepth = 64 }))
            {
                foreach (var entry in document.RootElement.GetProperty("files").EnumerateArray())
                {
                    var path = entry.GetProperty("path").GetString();
                    if (path is null || !path.StartsWith("contracts/", StringComparison.Ordinal) || path.IndexOf('/', 10) >= 0) continue;
                    var name = path[10..];
                    if (!System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(FactoryTablePattern, name, ignoreCase: true)) continue;
                    if (!expected.TryAdd(name, (entry.GetProperty("sha256").GetString()!, entry.GetProperty("bytes").GetInt64())))
                        return new(ErrorCode.ProtocolMismatch, null, "Core manifest lists " + name + " twice.");
                }
            }
            if (!expected.ContainsKey(TcoFactoryTableSet.DefaultFileName))
                return new(ErrorCode.ProtocolMismatch, null, "Core manifest has no contracts/" + TcoFactoryTableSet.DefaultFileName + ".");
            if (!Directory.Exists(contracts)) return new(ErrorCode.IoError, null, "Bound SDK contracts directory is not deployed: " + contracts);
            if ((File.GetAttributes(contracts) & FileAttributes.ReparsePoint) != 0)
                return new(ErrorCode.ProtocolMismatch, null, "Bound SDK contracts directory is a reparse point.");
            var deployed = Directory.EnumerateFiles(contracts, FactoryTablePattern).Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (!deployed.SetEquals(expected.Keys))
                return new(ErrorCode.ProtocolMismatch, null, "Deployed factory tables differ from the Core manifest contracts/ rows.");
            foreach (var (name, row) in expected)
            {
                byte[] bytes = ReadBounded(Path.Combine(contracts, name), MaximumTableBytes);
                if (bytes.LongLength != row.Bytes || Convert.ToHexStringLower(SHA256.HashData(bytes)) != row.Sha256)
                    return new(ErrorCode.ProtocolMismatch, null, "Deployed " + name + " differs from the Core manifest.");
            }
            return new(ErrorCode.Success, Path.GetFullPath(contracts));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return new(ErrorCode.IoError, null, ex.Message); }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException)
        { return new(ErrorCode.ProtocolMismatch, null, "Core manifest contracts/ rows are unreadable: " + ex.Message); }
    }

    private static byte[] ReadBounded(string path, long limit)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new IOException("Reparse path refused: " + path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > limit) throw new IOException("Byte budget exceeded: " + path);
        var bytes = new byte[input.Length]; input.ReadExactly(bytes); return bytes;
    }
}
