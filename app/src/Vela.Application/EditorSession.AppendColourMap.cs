using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>A project's filament list as appending reads it: colour, type and preset per 1-based slot (index 0 = slot 1).</summary>
public sealed record AppendFilamentTable(string[] Colours, string[] Types, string[] Presets)
{
    public static AppendFilamentTable Of(JsonElement configuration)
    {
        string[] Items(string key) => configuration.ValueKind == JsonValueKind.Object && configuration.TryGetProperty(key, out var value)
            ? value.ValueKind == JsonValueKind.String ? value.GetString()!.Split([';', ','], StringSplitOptions.TrimEntries)
            : value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()! : x.ToString()).ToArray() : []
            : [];
        // Every item keeps its slot (an empty colour too): the engine counts the filament_colour items (SessionConfig.FilamentCount).
        return new(Items("filament_colour"), Items("filament_type"), Items("filament_settings_id"));
    }

    public static AppendFilamentTable Of(string configurationJson)
    {
        using var doc = JsonDocument.Parse(configurationJson);
        return Of(doc.RootElement);
    }

    public int Count => Colours.Length;
    public string Type(int i) => i < Types.Length ? Types[i] : "";
    public string Preset(int i) => i < Presets.Length ? Presets[i] : "";
}

// Before objects are appended, the source filaments that would fall outside the project's are mapped onto the project's own by colour,
// in the conversion's merge dialog. The engine's append-filament-usage says which filament numbers the appended objects use; only a
// physical source number above the project's filaments asks. Default mapping: 2.4.1's compute_color_match. Cancel drops the whole
// append before the engine changes anything (no undo step).
public sealed partial class EditorSession
{
    public const string AppendColourMapCancelled = "The objects were not added: the filament mapping was cancelled.";

    /// <summary>The mapping (1-based project filament per source filament) the append carries, a stop (cancelled or invalid request),
    /// or neither (append as before, without a mapping).</summary>
    private readonly record struct AppendColourMapAnswer(int[]? Map, KernelResult? Stop);

    /// <summary>Whether appending <paramref name="input"/> (an owned copy of the user's file, or a clipboard snapshot with
    /// <paramref name="members"/>) brings physical source filaments above the target's, and if so the user's mapping.
    /// <paramref name="sourceFilaments"/>: a model-mode clipboard entry's filament list; null reads the file's. Runs off the UI thread;
    /// cancellable.</summary>
    private async Task<AppendColourMapAnswer> AskAppendColourMapAsync(string input, string? userPath, PlateMember[]? members,
        AppendFilamentTable? sourceFilaments, AppendFilamentTable target, CancellationToken ct)
    {
        if (!EngineServes(ProjectWorkflowProtocol.FilamentUsageCommand)) return default;
        var targets = target.Count;
        if (targets == 0) return default;
        if (sourceFilaments is not null)
        {
            if (sourceFilaments.Count <= targets) return default;
        }
        else
        {
            if (!string.Equals(Path.GetExtension(input), ".3mf", StringComparison.OrdinalIgnoreCase)) return default;
            ForeignProjectSettings? foreign;
            try { foreign = await Task.Run(() => ReadForeignProjectSettings(input), ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return default; }   // the append reports a broken file
            if (foreign is null) return default;
            if (foreign.Colours.Length > 0 && foreign.Colours.Length <= targets && foreign.Filaments.Length <= targets) return default;
        }

        var response = await worker.RequestNativeAsync(ProjectWorkflowProtocol.FilamentUsageCommand, new
        {
            path = input, members = members?.Select(m => new { objectIndex = m.ObjectIndex, instanceIndex = m.InstanceIndex }).ToArray(),
        }, Guid.NewGuid(), ct);
        if (response.ErrorCode == ErrorCode.Cancelled || ct.IsCancellationRequested) return new(null, new(ErrorCode.Cancelled));
        // Any other failure: append as before; the append reads the same file and reports in its own words.
        if (response.ErrorCode != ErrorCode.Success || response.Data is not { ValueKind: JsonValueKind.Object } data) return default;

        string Text(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
        AppendFilamentTable source;
        if (sourceFilaments is not null) source = sourceFilaments;
        else if (data.TryGetProperty("sources", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            var rows = list.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object).ToArray();
            source = new(rows.Select(r => Text(r, "colour")).ToArray(), rows.Select(r => Text(r, "type")).ToArray(), rows.Select(r => Text(r, "preset")).ToArray());
        }
        else return default;
        var count = Math.Min(source.Count, 64);
        var used = new Dictionary<int, (int Parts, long Faces)>();
        if (data.TryGetProperty("filaments", out var filaments) && filaments.ValueKind == JsonValueKind.Array)
            foreach (var f in filaments.EnumerateArray())
                if (f.ValueKind == JsonValueKind.Object && f.TryGetProperty("id", out var id) && id.TryGetInt32(out var n))
                    used[n] = (f.TryGetProperty("parts", out var p) && p.TryGetInt32(out var parts) ? parts : 0,
                        f.TryGetProperty("faces", out var c) && c.TryGetInt64(out var faces) ? faces : 0);
        if (!used.Keys.Any(n => n > targets && n <= count)) return default;

        var sources = Enumerable.Range(0, count).Select(i => new U1MergeSource(i + 1, source.Colours[i], source.Type(i), source.Preset(i),
            used.TryGetValue(i + 1, out var u) ? u.Parts : 0, used.TryGetValue(i + 1, out var v) ? v.Faces : 0)).ToArray();
        var onto = Enumerable.Range(0, targets).Select(i => new U1MergeTarget(i + 1, target.Colours[i], target.Type(i))).ToArray();
        var defaults = U1FilamentMerge.NearestTargets(sources, onto);
        int[]? chosen = defaults;
        if (FilamentMergeProvider is { } ask)
        {
            chosen = await ask(new(userPath ?? "", "", targets, sources, defaults) { Targets = onto });
            ct.ThrowIfCancellationRequested();
            if (chosen is null) return new(null, new(ErrorCode.Cancelled, AppendColourMapCancelled));
        }
        if (U1FilamentMerge.Validate(chosen, count, targets) is { } invalid) return new(null, new(ErrorCode.InvalidArgument, invalid));
        return new(chosen!.Select(h => h + 1).ToArray(), null);
    }

    /// <summary>The effective configuration of a complete project's plate that project-append checks a mapping against; null when it
    /// cannot be read (the append then goes without a mapping).</summary>
    private async Task<AppendFilamentTable?> ReadPlateFilamentsAsync(ProjectReadAuthority authority, ulong plateId, CancellationToken ct)
    {
        var configured = await worker.RequestAsync("project-configuration", new ProjectPlateRequest(SessionId, authority.AuthorityId, authority.NativeRevision, plateId), ct);
        if (configured.ErrorCode == ErrorCode.Cancelled) throw new OperationCanceledException(ct);
        return configured.ErrorCode == ErrorCode.Success && configured.Data is { ValueKind: JsonValueKind.Object } data
            && data.TryGetProperty("configuration", out var config) && config.ValueKind == JsonValueKind.Object ? AppendFilamentTable.Of(config) : null;
    }
}
