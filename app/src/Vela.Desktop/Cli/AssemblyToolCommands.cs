using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>Tools for putting a model together from many objects and parts (D-AUT-005): many moves and turns as one step, and the
/// pairs that overlap.</summary>
internal static class AssemblyToolCommands
{
    [CliCommand("object", Name = "transform", Description = "Move and turn many objects and parts in one call, as ONE undo step (much faster than one "
        + "object.move / object.rotate per change). The steps come from --path (a JSON file) or --steps (the JSON itself): a list (or {\"steps\": [...]}) of "
        + "{\"object\": N, \"part\": K (optional), \"rotate\": [X,Y,Z] degrees about the world axes, X then Y then Z, about \"about\": [x,y,z] or the "
        + "target's bounding box centre, \"matrix\": 16 numbers (row-major 4x4 world transform applied after the current pose), \"by\": [dx,dy,dz] "
        + "or \"to\": [x,y,z] (where the bounding box centre goes; null leaves an axis)}, applied in that order, each step on the result of the ones "
        + "before. A whole object means every instance of it. The bed rule of a move applies once at the end, as in the original (an object above the "
        + "bed drops onto it, none sinks completely); every target whose box ended up elsewhere than asked is listed with \"adjusted\".", Tags = ["mutating"])]
    [CliArg("path", "A JSON file with the steps.")]
    [CliArg("steps", "The steps as JSON text (instead of --path).")]
    [CliArg("wait", "Synchronise with the engine before replying.", Flag = true)]
    private static async Task<CliReply> Transform(CliContext c)
    {
        var (window, error) = c.Workspace();
        return error ?? await TransformOn(c, window!);
    }

    internal static async Task<CliReply> TransformOn(CliContext c, MainWindow w)
    {
        string text;
        if ((c.Arg("path") is null) == (c.Arg("steps") is null)) return CliContext.Usage("Give one of --path, --steps.");
        if (c.Arg("path") is { } file)
        {
            try { text = await File.ReadAllTextAsync(Path.GetFullPath(file)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { return CliContext.Failed(ErrorCode.IoError, "read_failed", ex.Message); }
        }
        else text = c.Arg("steps")!;
        var parsed = ParseSteps(text);
        if (!parsed.IsSuccess) return CliContext.Usage(parsed.Message!);
        var steps = parsed.Value!;
        if (w.AssemblyViewActive) return CliContext.Refused(ErrorCode.Unsupported, "assembly_view", "The assembly view is open; batch moves edit the Prepare model (close the assembly view first).");
        if (ObjectTransformCommands.Prepare(w, steps[0].Object, steps[0].Part) is { } refused) return refused;
        foreach (var step in steps.Skip(1))
        {
            var target = w.CliCheckTarget(step.Object, step.Part);
            if (!target.IsSuccess)
                return target.ErrorCode == ErrorCode.InvalidArgument ? CliContext.Failed(target.ErrorCode, "not_found", target.Message!)
                    : CliContext.Refused(target.ErrorCode, "plate_locked", target.Message!);
        }
        if (w.ShownSceneJson is not { } scene) return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No model is loaded.");
        var started = Stopwatch.StartNew();
        var targets = steps.Select(s => (s.Object, s.Part)).Distinct().ToArray();
        var before = targets.ToDictionary(t => t, t => w.CliShownBounds(t.Object, t.Part));
        BatchTransformPlan plan;
        try { plan = BatchTransforms.Plan(scene, w.ShownMeshes, steps); }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or KeyNotFoundException) { return CliContext.Usage(ex.Message); }
        var revision = w.CliEditor.Document.Revision;
        if (CliContext.Admit(w) is { } busy) return busy;
        var (changed, refusal) = plan.Edits.Count == 0 ? (false, null) : w.CliApplyTransforms(plan.Edits);
        if (refusal is not null) return CliContext.Refused(ErrorCode.Unsupported, "transform_refused", refusal);
        if (w.ModelEditOperation is { IsCompleted: false } operation) await operation;
        var synced = false;
        if (c.Flag("wait") && changed)
        {
            var flushed = await w.FlushTransformsAsync();
            if (!flushed.IsSuccess) return CliContext.Failed(flushed.ErrorCode, "sync_failed", flushed.Message ?? "The engine refused the change; the objects are back where they were.");
            synced = true;
        }
        var list = new JsonArray();
        var adjustedCount = 0;
        foreach (var t in targets)
        {
            var bounds = w.CliShownBounds(t.Object, t.Part);
            var expected = plan.Expected[(t.Object, t.Part ?? -1)];
            var adjusted = Adjusted(bounds, expected.Min);
            if (adjusted is not null) adjustedCount++;
            list.Add(new JsonObject
            {
                ["object"] = t.Object, ["part"] = t.Part,
                ["min"] = bounds["min"]?.DeepClone(), ["max"] = bounds["max"]?.DeepClone(),
                ["min_before"] = before[t]["min"]?.DeepClone(), ["max_before"] = before[t]["max"]?.DeepClone(),
                ["adjusted"] = adjusted,
            });
        }
        return CliContext.Ok(new JsonObject
        {
            ["changed"] = changed, ["steps"] = steps.Count, ["undo_steps"] = changed ? 1 : 0, ["targets"] = list, ["adjusted"] = adjustedCount,
            ["synced"] = synced, ["revision_before"] = revision, ["revision"] = w.CliEditor.Document.Revision,
            ["transforms_pending"] = w.TransformsPending, ["can_undo"] = w.CliEditor.Document.CanUndo, ["ms"] = started.ElapsedMilliseconds,
        });
    }

    private static JsonObject? Adjusted(JsonObject actual, double[] expectedMin)
    {
        if (actual["min"] is not JsonArray min) return null;
        var by = new double[3];
        for (var a = 0; a < 3; a++) by[a] = min[a]!.GetValue<double>() - expectedMin[a];
        return ObjectTransformCommands.AdjustedBy(by);
    }

    internal static KernelResult<IReadOnlyList<BatchTransformStep>> ParseSteps(string text)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(text); }
        catch (JsonException ex) { return new(ErrorCode.InvalidArgument, null, "The steps are not JSON: " + ex.Message); }
        var array = root as JsonArray ?? (root as JsonObject)?["steps"] as JsonArray;
        if (array is null) return new(ErrorCode.InvalidArgument, null, "The steps are a JSON list, or an object with a \"steps\" list.");
        if (array.Count == 0) return new(ErrorCode.InvalidArgument, null, "The list has no step.");
        if (array.Count > 100_000) return new(ErrorCode.InvalidArgument, null, "At most 100000 steps in one call.");
        var known = new HashSet<string>(["object", "part", "rotate", "about", "matrix", "by", "to"], StringComparer.Ordinal);
        var steps = new List<BatchTransformStep>(array.Count);
        for (var i = 0; i < array.Count; i++)
        {
            string Where() => "step " + i + ": ";
            if (array[i] is not JsonObject step) return new(ErrorCode.InvalidArgument, null, Where() + "not an object.");
            if (step.Select(x => x.Key).FirstOrDefault(k => !known.Contains(k)) is { } unknown) return new(ErrorCode.InvalidArgument, null, Where() + "unknown key \"" + unknown + "\".");
            if (!Integer(step["object"], out var o) || o < 0) return new(ErrorCode.InvalidArgument, null, Where() + "\"object\" must be an object index.");
            int? part = null;
            if (step["part"] is not null)
            {
                if (!Integer(step["part"], out var p) || p < 0) return new(ErrorCode.InvalidArgument, null, Where() + "\"part\" must be a part index.");
                part = p;
            }
            if (!Numbers(step["rotate"], 3, false, out var rotate)) return new(ErrorCode.InvalidArgument, null, Where() + "\"rotate\" takes [X,Y,Z] degrees.");
            if (!Numbers(step["about"], 3, false, out var about)) return new(ErrorCode.InvalidArgument, null, Where() + "\"about\" takes [x,y,z] mm.");
            if (!Numbers(step["matrix"], 16, false, out var matrix)) return new(ErrorCode.InvalidArgument, null, Where() + "\"matrix\" takes 16 numbers (row-major 4x4).");
            if (!Numbers(step["by"], 3, true, out var by)) return new(ErrorCode.InvalidArgument, null, Where() + "\"by\" takes [dx,dy,dz] mm (null skips an axis).");
            if (!Numbers(step["to"], 3, true, out var to)) return new(ErrorCode.InvalidArgument, null, Where() + "\"to\" takes [x,y,z] mm (null skips an axis).");
            if (about is not null && rotate is null) return new(ErrorCode.InvalidArgument, null, Where() + "\"about\" goes with \"rotate\".");
            if (by is not null && to is not null) return new(ErrorCode.InvalidArgument, null, Where() + "give \"by\" or \"to\", not both.");
            if (rotate is null && matrix is null && by is null && to is null) return new(ErrorCode.InvalidArgument, null, Where() + "nothing to do (rotate, matrix, by or to).");
            if (matrix is not null && (Math.Abs(matrix[12]!.Value) > 1e-9 || Math.Abs(matrix[13]!.Value) > 1e-9 || Math.Abs(matrix[14]!.Value) > 1e-9 || Math.Abs(matrix[15]!.Value - 1) > 1e-9))
                return new(ErrorCode.InvalidArgument, null, Where() + "\"matrix\" must be affine (last row 0,0,0,1).");
            steps.Add(new(o, part, rotate?.Select(x => x!.Value).ToArray(), about?.Select(x => x!.Value).ToArray(), matrix?.Select(x => x!.Value).ToArray(), by, to));
        }
        return new(ErrorCode.Success, steps);
    }

    private static bool Integer(JsonNode? node, out int value)
    {
        value = 0;
        return node is JsonValue v && v.TryGetValue<double>(out var d) && Math.Floor(d) == d && d is >= int.MinValue and <= int.MaxValue && (value = (int)d) == d;
    }

    private static bool Numbers(JsonNode? node, int count, bool nullable, out double?[]? values)
    {
        values = null;
        if (node is null) return true;
        if (node is not JsonArray array || array.Count != count) return false;
        values = new double?[count];
        for (var i = 0; i < count; i++)
        {
            if (array[i] is null) { if (!nullable) return false; continue; }
            if (array[i] is not JsonValue v || !v.TryGetValue<double>(out var d) || !double.IsFinite(d)) return false;
            values[i] = d;
        }
        return !nullable || values.Any(x => x is not null);
    }

    [CliCommand("object", Name = "interference", Description = "Which parts (or objects) overlap each other, read only: per overlapping pair the overlap volume "
        + "(mm³), its thickness (the thinnest of the three axis directions, mm: how deep the two go into each other) and the box it lies in, largest "
        + "first. Shown positions (moves not yet synchronised included). Every pair of model parts, also within one object, unless --by object "
        + "(an object's parts count as one solid). Ray parity on a grid of --cell mm: closed meshes give the overlap to about one cell.", Tags = ["read"])]
    [CliArg("objects", "The objects to check: indices and ranges (1,3,5-9) or all (default).")]
    [CliArg("by", "part (default) | object.")]
    [CliArg("tolerance", "Overlaps no thicker than this (mm) are counted under within_tolerance, not listed (default 0).")]
    [CliArg("cell", "Grid cell in mm (default 0.25; larger is faster).")]
    private static async Task<CliReply> Interference(CliContext c)
    {
        var (window, error) = c.Workspace();
        return error ?? await InterferenceOn(c, window!);
    }

    internal static async Task<CliReply> InterferenceOn(CliContext c, MainWindow w)
    {
        var tolerance = c.Number("tolerance"); var cell = c.Number("cell");
        if ((tolerance.Message ?? cell.Message) is { } bad) return CliContext.Usage(bad);
        if (tolerance.Value is < 0) return CliContext.Usage("--tolerance must be 0 or more.");
        if (cell.Value is { } given && !(given >= 0.01)) return CliContext.Usage("--cell must be at least 0.01 mm.");
        var byObject = c.Arg("by") switch { null or "part" => (bool?)false, "object" => true, _ => null };
        if (byObject is null) return CliContext.Usage("--by takes part or object.");
        if (w.ShownSceneJson is not { } scene || !scene.TryGetProperty("objects", out var objectsJson)) return CliContext.Failed(ErrorCode.InvalidArgument, "not_found", "No model is loaded.");
        var picked = IndexList.Parse(c.Arg("objects") ?? "all", objectsJson.GetArrayLength(), "--objects");
        if (!picked.IsSuccess) return CliContext.Usage(picked.Message!);
        var chosen = picked.Value!.ToHashSet();
        var names = new Dictionary<(int, int), string?>();
        for (var o = 0; o < objectsJson.GetArrayLength(); o++)
        {
            var obj = objectsJson[o];
            names[(o, -1)] = obj.TryGetProperty("name", out var n) ? n.GetString() : null;
            if (obj.TryGetProperty("volumes", out var vols))
                for (var v = 0; v < vols.GetArrayLength(); v++) names[(o, v)] = vols[v].TryGetProperty("name", out var vn) ? vn.GetString() : null;
        }
        var meshes = w.ShownMeshes.Where(m => m.IsModelPart && chosen.Contains(m.ObjectIndex)).ToArray();
        var started = Stopwatch.StartNew();
        var size = cell.Value ?? 0.25;
        var (bodies, keys, pairs) = await Task.Run(() =>
        {
            var groups = meshes.GroupBy(m => byObject.Value ? (m.ObjectIndex, m.InstanceIndex, -1) : (m.ObjectIndex, m.InstanceIndex, m.VolumeIndex)).OrderBy(g => g.Key).ToArray();
            var list = groups.Select(g => new InterferenceBody(g.Key.Item1, g.Key.Item3, g.Select(World).ToArray())).ToArray();
            return (list, groups.Select(g => g.Key).ToArray(), MeshInterference.Find(list, size));
        });
        JsonObject Who(int index) => new()
        {
            ["object"] = keys[index].Item1, ["instance"] = keys[index].Item2, ["part"] = keys[index].Item3 < 0 ? null : keys[index].Item3,
            ["object_name"] = names.GetValueOrDefault((keys[index].Item1, -1)), ["part_name"] = keys[index].Item3 < 0 ? null : names.GetValueOrDefault((keys[index].Item1, keys[index].Item3)),
        };
        static JsonArray Box(double[] v) => new(v.Select(x => (JsonNode?)Math.Round(x, 3)).ToArray());
        var limit = tolerance.Value ?? 0;
        var listed = pairs.Where(p => p.Thickness > limit).OrderByDescending(p => p.Volume).ToArray();
        return CliContext.Ok(new JsonObject
        {
            ["by"] = byObject.Value ? "object" : "part", ["bodies"] = bodies.Length, ["cell"] = size, ["tolerance"] = limit,
            ["pairs"] = new JsonArray(listed.Select(p => (JsonNode?)new JsonObject
            {
                ["a"] = Who(p.A), ["b"] = Who(p.B), ["volume_mm3"] = Math.Round(p.Volume, 3), ["thickness_mm"] = Math.Round(p.Thickness, 3),
                ["min"] = Box(p.Min), ["max"] = Box(p.Max),
            }).ToArray()),
            ["count"] = listed.Length, ["within_tolerance"] = pairs.Count - listed.Length,
            ["transforms_pending"] = w.TransformsPending, ["ms"] = started.ElapsedMilliseconds,
        });
    }

    /// <summary>A mesh's triangles in world coordinates, 9 floats each.</summary>
    private static float[] World(RenderMesh mesh)
    {
        var v = mesh.Mesh.Vertices.AsSpan(); var idx = mesh.Mesh.Indices.AsSpan(); var t = mesh.Transform.AsSpan();
        var o = new float[idx.Length * 3];
        for (var k = 0; k < idx.Length; k++)
        {
            var i = (int)idx[k] * 3;
            float x = v[i], y = v[i + 1], z = v[i + 2];
            o[k * 3] = t[0] * x + t[1] * y + t[2] * z + t[3];
            o[k * 3 + 1] = t[4] * x + t[5] * y + t[6] * z + t[7];
            o[k * 3 + 2] = t[8] * x + t[9] * y + t[10] * z + t[11];
        }
        return o;
    }
}
