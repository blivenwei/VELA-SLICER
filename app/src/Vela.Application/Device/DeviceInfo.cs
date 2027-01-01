using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;

namespace Vela.Application.Device;

public sealed record WebcamInfo(string Name, bool Enabled, string Service, string? StreamUrl, string? SnapshotUrl, int? TargetFps,
    bool FlipHorizontal, bool FlipVertical, int Rotation);

public sealed record GcodeFileEntry(string Path, long Size, DateTimeOffset? Modified);

public sealed record ConsoleMessage(DateTimeOffset? Time, string Type, string Message)
{
    public bool IsError => Message.StartsWith("!!", StringComparison.Ordinal) || Message.StartsWith("Error", StringComparison.OrdinalIgnoreCase);
}

public sealed record DeviceThumbnail(string Filename, byte[] Bytes, int Width, int Height);

public sealed record GcodeFileMetadata(string Filename, double? EstimatedSeconds, int? LayerCount, double? FilamentTotalMm, string? Slicer,
    ImmutableArray<(int Width, int Height, string RelativePath)> Thumbnails);

/// <summary>Everything the device page shows besides the polled status; null members were not (yet) read or failed to read.</summary>
public sealed record DeviceInfo(string? Hostname, string? SoftwareVersion, string? MoonrakerVersion, string? KlippyState,
    ImmutableArray<WebcamInfo>? Webcams, ImmutableArray<GcodeFileEntry>? Files, ImmutableArray<ConsoleMessage>? Messages,
    GcodeFileMetadata? Metadata, DeviceThumbnail? Thumbnail)
{
    public static DeviceInfo Empty { get; } = new(null, null, null, null, null, null, null, null, null);

    public static ImmutableArray<WebcamInfo> ParseWebcams(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("webcams", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new JsonException("Webcam list has no webcams array.");
        var builder = ImmutableArray.CreateBuilder<WebcamInfo>();
        foreach (var cam in list.EnumerateArray().Take(16))
        {
            if (cam.ValueKind != JsonValueKind.Object) continue;
            builder.Add(new(Text(cam, "name") ?? "camera", Flag(cam, "enabled") ?? true, Text(cam, "service") ?? "mjpegstreamer",
                Text(cam, "stream_url"), Text(cam, "snapshot_url"), (int?)Number(cam, "target_fps"),
                Flag(cam, "flip_horizontal") ?? false, Flag(cam, "flip_vertical") ?? false, (int?)Number(cam, "rotation") ?? 0));
        }
        return builder.ToImmutable();
    }

    public static ImmutableArray<GcodeFileEntry> ParseFiles(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Array) throw new JsonException("File list is not an array.");
        var builder = ImmutableArray.CreateBuilder<GcodeFileEntry>();
        foreach (var file in result.EnumerateArray().Take(2000))
            if (file.ValueKind == JsonValueKind.Object && Text(file, "path") is { } path)
                builder.Add(new(path, (long?)Number(file, "size") ?? 0, Time(file, "modified")));
        return [.. builder.OrderByDescending(f => f.Modified ?? DateTimeOffset.MinValue)];
    }

    public static ImmutableArray<ConsoleMessage> ParseGcodeStore(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("gcode_store", out var list) || list.ValueKind != JsonValueKind.Array)
            throw new JsonException("gcode_store has no list.");
        var builder = ImmutableArray.CreateBuilder<ConsoleMessage>();
        foreach (var item in list.EnumerateArray().TakeLast(1000))
            if (item.ValueKind == JsonValueKind.Object && Text(item, "message") is { } message)
                builder.Add(new(Time(item, "time"), Text(item, "type") ?? "response", message.Length > 2000 ? message[..2000] : message));
        return builder.ToImmutable();
    }

    /// <summary>Default start-sequence length when the printer has no usable history (nine U1 prints: 212–245 s, median 229).</summary>
    public const double DefaultStartSequenceSeconds = 230;

    /// <summary>Start-sequence length from <c>server/history/list</c>: the median of total_duration − print_duration over the latest
    /// 10 completed jobs that printed (U1 print_duration starts at the first layer). Null without such a job. Every job counts as a
    /// plain start here.</summary>
    public static double? ParseStartSequenceSeconds(JsonElement result) =>
        StartSequenceModel.Learn(result) is { BaseSamples: > 0 } model ? model.BaseSeconds : null;

    public static GcodeFileMetadata ParseMetadata(string filename, JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object) throw new JsonException("File metadata is not an object.");
        var thumbs = ImmutableArray.CreateBuilder<(int, int, string)>();
        if (result.TryGetProperty("thumbnails", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var t in list.EnumerateArray().Take(16))
                if (t.ValueKind == JsonValueKind.Object && Text(t, "relative_path") is { } path && Number(t, "width") is { } w && Number(t, "height") is { } h)
                    thumbs.Add(((int)w, (int)h, path));
        return new(filename, Number(result, "estimated_time"), (int?)Number(result, "layer_count"), Number(result, "filament_total"), Text(result, "slicer"), thumbs.ToImmutable());
    }

    /// <summary>The thumbnail to show: the smallest one at least 200 px wide, else the largest. Its path is relative
    /// to the G-code file's directory; the result is relative to the gcodes root.</summary>
    public static string? PickThumbnail(GcodeFileMetadata metadata)
    {
        if (metadata.Thumbnails.IsDefaultOrEmpty) return null;
        var ordered = metadata.Thumbnails.OrderBy(t => t.Width).ToList();
        var pick = ordered.FirstOrDefault(t => t.Width >= 200);
        if (pick.RelativePath is null) pick = ordered[^1];
        int slash = metadata.Filename.LastIndexOf('/');
        return slash > 0 ? metadata.Filename[..(slash + 1)] + pick.RelativePath : pick.RelativePath;
    }

    private static string? Text(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } s ? s : null;

    private static bool? Flag(JsonElement parent, string name) =>
        parent.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : null;

    private static double? Number(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var n) && double.IsFinite(n)) return n;
        return value.ValueKind == JsonValueKind.String && double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out n) && double.IsFinite(n) ? n : null;
    }

    private static DateTimeOffset? Time(JsonElement parent, string name) => Number(parent, name) is { } seconds ? FileTime(seconds) : null;

    /// <summary>A Moonraker file time (st_mtime, seconds) as the file list reads it; null unless after the epoch and before the year
    /// 3000. The upload answer's stamp uses the same conversion, so the two compare equal.</summary>
    public static DateTimeOffset? FileTime(double seconds) =>
        seconds is > 0 and < 32503680000 ? DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000)) : null;
}

public sealed record HeaterLimit(string Heater, double? MinTemp, double? MaxTemp, double? MinExtrudeTemp);

/// <summary>Limits from <c>configfile.settings</c>, read once per connection; the command gate refuses what it cannot bound.</summary>
public sealed record PrinterLimits(ImmutableDictionary<string, HeaterLimit> Heaters, double? MaxVelocity, double? MaxZVelocity)
{
    /// <summary>Lets a print go on after a head change with the purge cooled first; null: this printer resumes by itself.</summary>
    public Control.CoolingResume? Resume { get; init; }
    public HeaterLimit? For(string heater) => Heaters.TryGetValue(heater, out var limit) ? limit : null;

    public static PrinterLimits? FromConfigfile(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.Object
            || !status.TryGetProperty("configfile", out var file) || file.ValueKind != JsonValueKind.Object
            || !file.TryGetProperty("settings", out var settings) || settings.ValueKind != JsonValueKind.Object) return null;
        double? Read(string section, string key)
        {
            if (!settings.TryGetProperty(section, out var s) || s.ValueKind != JsonValueKind.Object || !s.TryGetProperty(key, out var v)) return null;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n) && double.IsFinite(n)) return n;
            return v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out n) && double.IsFinite(n) ? n : null;
        }
        var heaters = ImmutableDictionary.CreateBuilder<string, HeaterLimit>(StringComparer.Ordinal);
        foreach (var heater in PrinterStatusSnapshot.HeaterObjects)
            if (Read(heater, "max_temp") is { } max)
                heaters[heater] = new(heater, Read(heater, "min_temp"), max, heater == "heater_bed" ? null : Read(heater, "min_extrude_temp") ?? 170);
        return new(heaters.ToImmutable(), Read("printer", "max_velocity"), Read("printer", "max_z_velocity")) { Resume = Control.CoolingResume.FromSettings(settings) };
    }
}
