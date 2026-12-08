using System.Globalization;
using Vela.Contracts;

namespace Vela.Application.DimensionCalibration;

/// <summary>A head offered by the wizard: the slots the engine really prints with it.</summary>
public sealed record DimCalHeadOption(int Head, IReadOnlyList<int> Slots);

/// <summary>The wizard's checks and the piece file, as pure functions of a configuration: which slot each head really prints,
/// whether a head's piece has its outer wall printed by that head, the hints, the layout scaled by the shrinkage, the geometry-only
/// 3MF, and the compensation a piece was sliced with.</summary>
public static class DimCalPieceBuilder
{
    public const string DoesNotFit = "The pieces do not fit on the plate.";
    public const string OuterWall = "outer-wall", MappedWhenSlicing = "mapped-when-slicing";
    public const string ContourKey = "xy_contour_compensation", HoleKey = "xy_hole_compensation", FootKey = "elefant_foot_compensation";
    public const string BrimHint = "brim", TowerHint = "tower";

    public static IReadOnlyList<DimCalHeadOption> HeadOptions(IReadOnlyDictionary<string, string> config)
    {
        var (slots, heads) = DimCalConfig.Counts(config);
        if (MappingProblem(config) is not null) return Enumerable.Range(1, 4).Select(h => new DimCalHeadOption(h, [])).ToArray();
        return Enumerable.Range(1, 4).Select(h => new DimCalHeadOption(h, h > heads ? []
            : Enumerable.Range(1, slots).Where(f => DimCalConfig.EffectiveHead(config, f) == h).ToArray())).ToArray();
    }

    public static string? MappingProblem(IReadOnlyDictionary<string, string> config)
    {
        var (slots, _) = DimCalConfig.Counts(config);
        return Enumerable.Range(1, slots).Any(f => DimCalConfig.EffectiveHead(config, f) is null) ? MappedWhenSlicing : null;
    }

    /// <summary>The wizard's check of one head: <see cref="OuterWall"/> when the process gives the outer wall to another slot (with that
    /// slot); null otherwise. The compensations and the shrinkage are not checked: the piece prints with the values in force, which its
    /// slice record keeps and the entry adds back.</summary>
    public static (string Problem, int? Other)? HeadProblem(IReadOnlyDictionary<string, string> config, int slot)
    {
        if (config.TryGetValue("outer_wall_filament_id", out var outer) && int.TryParse(outer.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var wall)
            && wall > 0 && wall != slot)
            return (OuterWall, wall);
        return null;
    }

    /// <summary>The contour, hole and elephant foot compensation a head's piece object was sliced with: <paramref name="objectConfig"/>
    /// is the configuration sent for the slice with the object's own settings on top; a key the engine reports it wrote into the object
    /// (<paramref name="engine"/> applied) is taken from its report, the others from that configuration in the head's column (absent: 0);
    /// with a raft the elephant foot is 0. Null when a value does not read (not finite, the head's columns differ, a negative elephant
    /// foot).</summary>
    public static DimCalPendingCompensation? InForce(int head, int slot, IReadOnlyDictionary<string, string> objectConfig, DimCalObjectOutcome? engine)
    {
        var reported = engine is { Applied: true } ? engine.Values : null;
        var fromEngine = false;
        double? Value(string key)
        {
            string? text;
            if (reported is not null && reported.TryGetValue(key, out var written)) { text = written; fromEngine = true; }
            else text = objectConfig.ContainsKey(key) ? DimCalConfig.HeadValue(objectConfig, key, head) : "0";
            return text is not null && double.TryParse(text.Trim().Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;
        }
        if (Value(ContourKey) is not { } contour || Value(HoleKey) is not { } hole || Value(FootKey) is not { } foot || foot < 0) return null;
        var raft = objectConfig.ContainsKey("raft_layers") ? DimCalConfig.HeadValue(objectConfig, "raft_layers", head) : "0";
        if (raft is null || !int.TryParse(raft.Trim().Trim('"'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var rafts)) return null;
        return new(head, slot, contour, hole, rafts > 0 ? 0 : foot, fromEngine ? DimCalPendingCompensation.Engine : DimCalPendingCompensation.Config);
    }

    /// <summary>What the wizard says but does not change: a brim spoils the bottom width; a prime tower or lane tower is printed with the
    /// pieces.</summary>
    public static IReadOnlyList<string> Hints(IReadOnlyDictionary<string, string> config)
    {
        var hints = new List<string>();
        if (config.TryGetValue("brim_type", out var brim) && brim.Trim().Trim('"') is { Length: > 0 } b && b != "no_brim") hints.Add(BrimHint);
        if (On("enable_prime_tower") || On("u1tco_lane_tower")) hints.Add(TowerHint);
        return hints;
        bool On(string key) => config.TryGetValue(key, out var v) && DimCalNumbers.Normalize(v) == "1";
    }

    public static DimCalProcessInfo Process(IReadOnlyDictionary<string, string> config, int slot, int head) => new(
        config.TryGetValue("print_settings_id", out var name) ? DimCalConfig.Unquote(name) : "",
        DimCalNumbers.Normalize(DimCalConfig.HeadValue(config, "layer_height", head)),
        DimCalNumbers.Normalize(DimCalConfig.HeadValue(config, "outer_wall_line_width", head)),
        DimCalNumbers.Normalize(DimCalConfig.HeadValue(config, "wall_loops", head)),
        DimCalNumbers.Normalize(DimCalConfig.FilamentValue(config, "filament_flow_ratio", slot)));

    /// <summary>The pieces of <paramref name="heads"/> and where their centres go: each head one general piece of height first layer + n
    /// × layer ≥ 4 mm; footprints scaled by the largest of 1 and 100 / <c>filament_shrink</c> of the chosen slots (the engine scales the
    /// instance about its origin, the piece's centre); at least <c>extruder_clearance_radius</c> + 1 mm apart, plus twice the skirt
    /// (distance and loops) and the brim width when they are on; rows of two, centred.</summary>
    public static KernelResult<(DimCalPieceObject[] Objects, (double X, double Y)[] Centres)> Plan(IReadOnlyDictionary<string, string> config,
        IReadOnlyList<(int Head, int Slot)> heads, Func<int, string> objectName)
    {
        if (heads.Count == 0) return new(ErrorCode.InvalidArgument, default, "No head chosen.");
        var height = DimCalPiece.FeatureHeight(DimCalPiece.Number(config, "initial_layer_print_height", 0.2), DimCalPiece.Number(config, "layer_height", 0.2));
        var parts = DimCalPiece.GeneralParts(height);
        var objects = heads.Select(h => new DimCalPieceObject(objectName(h.Head), parts)).ToArray();
        if (DimCalPiece.Bed(config) is not { } bed) return new(ErrorCode.ConfigurationInvalid, default, "The printable area cannot be read.");
        var scale = heads.Select(h => DimCalNumbers.Percent(DimCalConfig.FilamentValue(config, "filament_shrink", h.Slot)) is { } p && p > 0 ? 100 / p : 1).Append(1).Max();
        var box = parts.Select(p => p.Mesh.Bounds()).Aggregate((a, c) => (Math.Min(a.MinX, c.MinX), Math.Min(a.MinY, c.MinY), Math.Max(a.MaxX, c.MaxX), Math.Max(a.MaxY, c.MaxY)));
        var size = ((box.Item3 - box.Item1) * scale, (box.Item4 - box.Item2) * scale);
        var sizes = Enumerable.Repeat(size, objects.Length).ToArray();
        var skirt = DimCalPiece.Number(config, "skirt_loops", 0) > 0
            ? DimCalPiece.Number(config, "skirt_distance", 0) + DimCalPiece.Number(config, "skirt_loops", 0) * DimCalPiece.Number(config, "initial_layer_line_width", DimCalPiece.Number(config, "line_width", 0.42))
            : 0;
        var brim = Hints(config).Contains(BrimHint) ? DimCalPiece.Number(config, "brim_width", 0) : 0;
        var gap = DimCalPiece.Number(config, "extruder_clearance_radius", 72.5) + 1 + 2 * (Math.Max(0, skirt) + Math.Max(0, brim));
        if (DimCalPiece.Layout(sizes, bed, gap) is not { } positions) return new(ErrorCode.InvalidArgument, default, DoesNotFit);
        if (DimCalPiece.BedOutline(config) is { } outline && positions.Select((p, k) => (p, s: sizes[k]))
                .Any(x => !DimCalPiece.BoxInside(outline, x.p.X, x.p.Y, x.p.X + x.s.Item1, x.p.Y + x.s.Item2)))
            return new(ErrorCode.InvalidArgument, default, DoesNotFit);
        return new(ErrorCode.Success, (objects, positions.Select((p, k) => (p.X + sizes[k].Item1 / 2, p.Y + sizes[k].Item2 / 2)).ToArray()));
    }

    public static async Task<KernelResult<string>> WriteAsync(string directory, string sessionId, IReadOnlyList<DimCalPieceObject> objects,
        IReadOnlyList<(double X, double Y)> centres, CancellationToken ct)
    {
        string? temporary = null;
        try
        {
            return await Task.Run(() =>
            {
                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, sessionId + ".3mf");
                temporary = Path.Combine(directory, "." + Guid.NewGuid().ToString("N") + ".partial");
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    DimCalPiece.Write3mf(output, objects, centres, ct);
                    output.Flush(flushToDisk: true);
                }
                ct.ThrowIfCancellationRequested();
                File.Move(temporary, path); temporary = null;
                return new KernelResult<string>(ErrorCode.Success, path);
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, null, ex.Message); }
        finally
        {
            if (temporary is not null)
                try { File.Delete(temporary); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { System.Diagnostics.Trace.WriteLine(ex.Message); }
        }
    }
}
