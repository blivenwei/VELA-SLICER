using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Vela.Contracts;
namespace Vela.Application;

public readonly record struct BedRect(double MinX, double MinY, double MaxX, double MaxY)
{
    public double Width => MaxX - MinX;
    public double Height => MaxY - MinY;
    public BedRect Offset(double dx, double dy) => new(MinX + dx, MinY + dy, MaxX + dx, MaxY + dy);
    public bool Contains(BedRect r, double eps = 0.01) => r.MinX >= MinX - eps && r.MinY >= MinY - eps && r.MaxX <= MaxX + eps && r.MaxY <= MaxY + eps;
    public bool Overlaps(BedRect r) => r.MinX < MaxX && r.MaxX > MinX && r.MinY < MaxY && r.MaxY > MinY;
}
public sealed record U1Bed(BedRect Area, BedRect? Tower);
public enum U1PlacementKind { Inside, Moved, OutOfBed }
/// <summary>Where a conversion put the imported models: already on the U1 bed, moved as a group by Dx/Dy mm, or left in place
/// because the group is larger than the bed.</summary>
public sealed record U1Placement(U1PlacementKind Kind, double Dx = 0, double Dy = 0);

// Conversion placement: a foreign printer's plate 1 can lie outside the U1's 270x270 area (an H2S bed is 340x320), which fails
// slicing with X-BOUNDS. The C# stack has no move command, so the group is moved in the file: the importer takes each instance's
// placement from its root build item transform, and a copy with the offset item translations is imported instead. A multi-plate
// project keeps every plate, each moved to its cell of the U1 grid (U1PlateConversion.cs).
public sealed partial class EditorSession
{
    private IReadOnlyList<U1PlatePlacement>? pendingU1Placement;
    // The U1 machine profiles' printable_area and the U1 processes' prime tower (prime_tower_width 30, prime_tower_brim_width 5),
    // used when the session does not hold a U1 configuration yet.
    private static readonly BedRect U1Area = new(0.5, 1, 270.5, 271);
    private const double U1TowerWidth = 30, U1TowerBrim = 5;

    public static BedRect? PrintableArea(string configurationJson)
    {
        using var config = JsonDocument.Parse(configurationJson);
        if (!config.RootElement.TryGetProperty("printable_area", out var area) || area.ValueKind != JsonValueKind.String) return null;
        return AreaBounds(area.GetString()!);
    }

    public static BedRect? AreaBounds(string area)
    {
        var points = area.Split(',').Select(p => p.Split('x')).Where(p => p.Length == 2)
            .Select(p => double.TryParse(p[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x) && double.TryParse(p[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y) ? (x, y) : (double.NaN, double.NaN))
            .Where(p => !double.IsNaN(p.Item1)).ToArray();
        return points.Length < 3 ? null : new(points.Min(p => p.Item1), points.Min(p => p.Item2), points.Max(p => p.Item1), points.Max(p => p.Item2));
    }

    /// <summary>The U1 bed a conversion places on: the session's U1 configuration, else the U1 profile values. The tower takes the
    /// default spot (x 13, y half the bed depth, as ApplyU1PresetsAsync sets it) with its brim; its depth depends on the purge
    /// volumes, so it is taken up to the back edge. Only a multi-filament project with the tower enabled gets one.</summary>
    public static U1Bed U1BedFor(string configurationJson, int filamentCount)
    {
        var area = U1Area; double width = U1TowerWidth, brim = U1TowerBrim; var enabled = true;
        using (var config = JsonDocument.Parse(configurationJson))
        {
            var root = config.RootElement;
            string? S(string key) => root.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            double? D(string key) => double.TryParse(S(key)?.Split(',')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
            if (IsU1Printer(S("printer_settings_id")))
            {
                area = PrintableArea(configurationJson) ?? area;
                width = D("prime_tower_width") is > 0 and var w ? w : width;
                brim = D("prime_tower_brim_width") is >= 0 and var b ? b : brim;
                enabled = S("enable_prime_tower") is not ("0" or "false");
            }
        }
        if (!enabled || filamentCount < 2) return new(area, null);
        const double x = 13; var y = area.Height * 0.5;
        return new(area, new BedRect(x - brim, y - brim, x + width + brim, area.MaxY));
    }

    /// <summary>The placement of a group with XY bounds <paramref name="group"/>: Inside when it is on the bed already; OutOfBed
    /// when it is wider or deeper than the bed; else Moved by the offset that centres it on the bed, or, when the centred group
    /// would cover the tower and fits right of it, centres it in the space right of the tower.</summary>
    public static U1Placement PlanU1Placement(BedRect group, U1Bed bed)
    {
        const double eps = 0.01;
        var area = bed.Area;
        if (area.Contains(group, eps)) return new(U1PlacementKind.Inside);
        if (group.Width > area.Width + eps || group.Height > area.Height + eps) return new(U1PlacementKind.OutOfBed);
        var dx = (area.MinX + area.MaxX - group.MinX - group.MaxX) * 0.5;
        var dy = (area.MinY + area.MaxY - group.MinY - group.MaxY) * 0.5;
        if (bed.Tower is { } tower && group.Offset(dx, dy).Overlaps(tower) && area.MaxX - tower.MaxX >= group.Width)
            dx = tower.MaxX + (area.MaxX - tower.MaxX - group.Width) * 0.5 - group.MinX;
        return new(U1PlacementKind.Moved, Math.Round(dx, 3), Math.Round(dy, 3));
    }

    public static BedRect? PartsBounds(IEnumerable<RenderMesh> meshes)
    {
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var mesh in meshes)
        {
            var m = mesh.Transform; var v = mesh.Mesh.Vertices;
            for (var i = 0; i + 2 < v.Length; i += 3)
            {
                double x = m[0] * v[i] + m[1] * v[i + 1] + m[2] * v[i + 2] + m[3], y = m[4] * v[i] + m[5] * v[i + 1] + m[6] * v[i + 2] + m[7];
                minX = Math.Min(minX, x); minY = Math.Min(minY, y); maxX = Math.Max(maxX, x); maxY = Math.Max(maxY, y);
            }
        }
        return minX <= maxX ? new(minX, minY, maxX, maxY) : null;
    }

    /// <summary>Writes a copy of the 3MF <paramref name="source"/> to <paramref name="target"/> (a new file) whose root build
    /// items of plate 1 (all items when the file lists no plates) are translated by dx/dy; every other entry is copied unchanged.
    /// Returns the number of items moved.</summary>
    public static int OffsetBuildItems(string source, string target, double dx, double dy) =>
        U1PlateConversion.OffsetPlateBuildItems(source, target, [(dx, dy)], null);

    /// <summary>The converted plates' placement on the U1: each instance belongs to its source plate by position
    /// (<see cref="U1PlateConversion.PlateOf"/>); every plate moves to the same cell of the U1 grid plus its placement shift
    /// (<see cref="U1PlateConversion.PlanPlates"/>). When anything must move, a copy of <paramref name="input"/> with offset build items
    /// is imported in its place; its meshes are returned for reuse. Placements null: not checked; a failed move reports every plate
    /// OutOfBed.</summary>
    private async Task<(IReadOnlyList<U1PlatePlacement>? Placements, string? Moved, string? MovedSha, WorkerResponse? Reply, Dictionary<(int, int), MeshData> Meshes)>
        PlaceForU1Async(ForeignProjectSettings source, string previousConfiguration, string input, CancellationToken ct, IProgress<ProjectOpenProgress>? progress = null)
    {
        var meshes = new Dictionary<(int, int), MeshData>();
        var summary = await worker.RequestAsync("scene", new { });
        if (summary.ErrorCode != ErrorCode.Success || summary.Data is not { ValueKind: JsonValueKind.Object } scene) return (null, null, null, null, meshes);
        var instances = new Dictionary<(int, int), List<RenderMesh>>();
        var objects = scene.GetProperty("objects");
        var meter = new OpenStageMeter(ProjectOpenStage.Meshes, PrintableVolumeWeights(objects), progress);
        meter.Start();
        (IReadOnlyList<U1PlatePlacement>?, string?, string?, WorkerResponse?, Dictionary<(int, int), MeshData>) Unchecked()
        { meter.Finish(); return (null, null, null, null, meshes); }
        for (var o = 0; o < objects.GetArrayLength(); o++)
        {
            var volumes = objects[o].GetProperty("volumes");
            for (var v = 0; v < volumes.GetArrayLength(); v++)
            {
                var volume = volumes[v];
                if (volume.GetProperty("type").GetInt32() != 0) continue;
                ct.ThrowIfCancellationRequested();
                var temp = Vela.Contracts.AppTemp.NewFilePath("vela-", ".orcamesh");
                try
                {
                    var copied = await worker.RequestAsync("mesh", new { objectIndex = o, volumeIndex = v, outputPath = temp });
                    if (copied.ErrorCode != ErrorCode.Success) return Unchecked();
                    meter.Advance(OpenStageMeter.MeshCopyShare);
                    var geometry = meshes[(o, v)] = await ReadMeshCopyAsync(temp, meter.Advance);
                    var local = Matrix(volume.GetProperty("transform"));
                    var i = 0;
                    foreach (var instance in objects[o].GetProperty("instances").EnumerateArray())
                    {
                        if (!instances.TryGetValue((o, i), out var parts)) instances[(o, i)] = parts = [];
                        parts.Add(new(geometry, Multiply(Matrix(instance.GetProperty("transform")), local), 0));
                        i++;
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException) { return Unchecked(); }
                finally { if (File.Exists(temp)) File.Delete(temp); }
                meter.Complete();
            }
        }
        var bounds = instances.Values.Select(PartsBounds).OfType<BedRect>().ToArray();
        if (bounds.Length == 0) return (null, null, null, null, meshes);
        var bed = U1BedFor(previousConfiguration, Math.Max(source.Colours.Length, source.Filaments.Length));
        var sourceBed = source.Bed ?? SceneBed(scene);
        IReadOnlyList<U1PlatePlan> plans;
        Func<int, bool> occupied = _ => true;
        if (source.Plates > 1 && sourceBed is { } grid)
        {
            var plates = new BedRect?[source.Plates];
            foreach (var b in bounds)
                if (U1PlateConversion.PlateOf(b, source.Plates, grid) is >= 0 and var k)
                    plates[k] = plates[k] is { } union ? new BedRect(Math.Min(union.MinX, b.MinX), Math.Min(union.MinY, b.MinY), Math.Max(union.MaxX, b.MaxX), Math.Max(union.MaxY, b.MaxY)) : b;
            plans = U1PlateConversion.PlanPlates(plates, grid, bed);
            occupied = plate => plate - 1 < plates.Length && plates[plate - 1] is not null;
        }
        else
        {
            var group = new BedRect(bounds.Min(b => b.MinX), bounds.Min(b => b.MinY), bounds.Max(b => b.MaxX), bounds.Max(b => b.MaxY));
            var plan = PlanU1Placement(group, bed);
            plans = [new(1, plan, plan.Kind == U1PlacementKind.Moved ? plan.Dx : 0, plan.Kind == U1PlacementKind.Moved ? plan.Dy : 0)];
        }
        var names = new Dictionary<int, string>();
        try
        {
            using var zip = System.IO.Compression.ZipFile.OpenRead(input);
            foreach (var (id, name, _) in U1PlateConversion.ReadPlates(zip)) names.TryAdd(id, name);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { }
        // The report lists the U1 plates (at most 36).
        IReadOnlyList<U1PlatePlacement> Report(Func<U1PlatePlan, U1Placement> placement) => plans.Take(U1PlateConversion.MaxPlates)
            .Select(p => new U1PlatePlacement(p.Plate, names.GetValueOrDefault(p.Plate, ""), placement(p), occupied(p.Plate))).ToArray();
        var placements = Report(p => p.Placement);
        if (plans.All(p => p.Dx == 0 && p.Dy == 0)) return (placements, null, null, null, meshes);
        var failed = Report(_ => new(U1PlacementKind.OutOfBed));
        var moved = assets.ReserveInput(Path.GetFileName(input));
        var keep = false;
        try
        {
            var offsets = plans.Select(p => (p.Dx, p.Dy)).ToArray();
            if (await Task.Run(() => U1PlateConversion.OffsetPlateBuildItems(input, moved, offsets, source.Plates > 1 ? sourceBed : null), ct) == 0)
                return (failed, null, null, null, meshes);
            assets.CompleteOutput(moved);
            string sha;
            await using (var stream = new FileStream(moved, FileMode.Open, FileAccess.Read, FileShare.Read))
                sha = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(stream, ct));
            // An import failure leaves native on the first import (import_model publishes nothing on failure). No nozzle rules: another
            // printer's settings are not composed per head, the conversion selects the U1 presets next.
            var reply = await worker.RequestNativeAsync("import", WithSourceFile(new { autoGenerateGradients = AutoGenerateGradients, path = moved, plateIndex = 0, allPlates = source.Plates > 1 },
                ImportSourceOf(input)), Guid.NewGuid(), ct);
            if (reply.ErrorCode != ErrorCode.Success) return (failed, null, null, null, meshes);
            keep = true;
            return (placements, moved, sha, reply, meshes);
        }
        // A full disk is not an off-bed placement: it goes up as a plain failure (ProjectInputFailure).
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or FormatException or OverflowException
            && !(ex is IOException io && ProjectInputFailure.IsDiskFull(io)))
        { return (failed, null, null, null, meshes); }
        finally { if (!keep) { try { assets.Release(moved); } catch (IOException) { } } }
    }

    // The printable area native read with the imported project (scene summary plates bedMin / bedMax).
    private static BedRect? SceneBed(JsonElement scene)
    {
        if (!scene.TryGetProperty("plates", out var layout) || layout.ValueKind != JsonValueKind.Object
            || !layout.TryGetProperty("bedMin", out var min) || !layout.TryGetProperty("bedMax", out var max)) return null;
        try { return new BedRect(min[0].GetDouble(), min[1].GetDouble(), max[0].GetDouble(), max[1].GetDouble()); }
        catch (Exception ex) when (ex is InvalidOperationException or IndexOutOfRangeException or FormatException) { return null; }
    }
}
