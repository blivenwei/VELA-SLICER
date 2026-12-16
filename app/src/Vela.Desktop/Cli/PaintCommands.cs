using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>A part's mesh as the app holds it (triangle order = paint triangle numbers) and its colour paint set or read triangle by
/// triangle, so scripts can colour a model by region.</summary>
internal static class PaintCommands
{
    [CliCommand("object", Name = "mesh_export", Description = "Write a model part's mesh as the app holds it to a binary STL: triangle k of the file is "
        + "paint triangle k (object.paint_set / paint_get). Part coordinates unless --world. Replies with the triangle count and the part's world transform "
        + "(where it is shown, moves not yet synchronised with the engine included). --all writes every model part of the object(s) in one call into "
        + "--dir as o<object>_p<part>.stl and lists them.", Tags = ["read"])]
    [CliArg("object", "Object index (object.list); with --all also several (1,3,5-9) or all.", Required = true)]
    [CliArg("part", "Part index within the object; may be left out when the object has one model part.")]
    [CliArg("path", "The .stl file to write (replaced if it exists); not with --all.")]
    [CliArg("world", "Write world coordinates (instance 0) instead of part coordinates.", Flag = true)]
    [CliArg("all", "Every model part of the object(s), one file each, into --dir.", Flag = true)]
    [CliArg("dir", "With --all: the folder the files go to (created if missing; files of the same name replaced).")]
    private static async Task<CliReply> MeshExport(CliContext c)
    {
        if (c.Flag("all"))
        {
            var (all, failed) = c.Workspace();
            return failed ?? await MeshExportAll(c, all!);
        }
        if (c.Arg("dir") is not null) return CliContext.Usage("--dir goes with --all; one part is written to --path.");
        if (c.Arg("path") is null) return CliContext.Usage("Missing --path for object.mesh_export.");
        var (window, part, error) = Part(c);
        if (error is not null) return error;
        string path;
        try { path = Path.GetFullPath(c.Arg("path")!); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return CliContext.Usage("path: " + ex.Message); }
        var world = c.Flag("world");
        var mesh = part!;
        var t = ShownTransform(window!, mesh);
        try { await Task.Run(() => WriteStl(path, mesh, world, t)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return CliContext.Failed(ErrorCode.IoError, "write_failed", ex.Message); }
        return CliContext.Ok(new JsonObject
        {
            ["path"] = path, ["object"] = mesh.ObjectIndex, ["part"] = mesh.VolumeIndex, ["triangles"] = mesh.Mesh.Indices.Length / 3,
            ["vertices"] = mesh.Mesh.Vertices.Length / 3, ["world"] = world,
            ["transform"] = new JsonArray(t.Select(x => (JsonNode?)Math.Round((double)x, 6)).ToArray()),
            ["revision"] = window!.CliEditor.Document.Snapshot().Revision,
        });
    }

    internal static async Task<CliReply> MeshExportAll(CliContext c, MainWindow w)
    {
        if (c.Arg("path") is not null || c.Arg("part") is not null) return CliContext.Usage("--all writes every part into --dir: leave out --path and --part.");
        if (c.Arg("dir") is not { } rawDir) return CliContext.Usage("--all needs --dir.");
        string dir;
        try { dir = Path.GetFullPath(rawDir); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return CliContext.Usage("dir: " + ex.Message); }
        var snapshot = w.CliEditor.Document.Snapshot();
        var scene = snapshot.Geometry?.Json;
        var count = scene is { } json && json.TryGetProperty("objects", out var objectsJson) ? objectsJson.GetArrayLength() : 0;
        var objects = IndexList.Parse(c.Arg("object")!, count, "--object");
        if (!objects.IsSuccess) return CliContext.Usage(objects.Message!);
        var world = c.Flag("world");
        var meshes = snapshot.Geometry?.Meshes ?? [];
        var jobs = new List<(RenderMesh Mesh, float[] Transform, string Path)>();
        foreach (var o in objects.Value!)
            foreach (var mesh in meshes.Where(m => m.ObjectIndex == o && m.IsModelPart && m.InstanceIndex == 0).GroupBy(m => m.VolumeIndex).Select(g => g.First()).OrderBy(m => m.VolumeIndex))
                jobs.Add((mesh, ShownTransform(w, mesh), Path.Combine(dir, "o" + o.ToString(CultureInfo.InvariantCulture) + "_p" + mesh.VolumeIndex.ToString(CultureInfo.InvariantCulture) + ".stl")));
        if (jobs.Count == 0) return CliContext.Refused(ErrorCode.InvalidArgument, "no_part", "The object(s) have no model part in the scene.");
        try
        {
            Directory.CreateDirectory(dir);
            await Task.Run(() => Parallel.ForEach(jobs, job => WriteStl(job.Path, job.Mesh, world, job.Transform)));
        }
        catch (AggregateException ex) when (ex.InnerExceptions.All(x => x is IOException or UnauthorizedAccessException))
        { return CliContext.Failed(ErrorCode.IoError, "write_failed", ex.InnerExceptions[0].Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return CliContext.Failed(ErrorCode.IoError, "write_failed", ex.Message); }
        string? Name(int o, int v)
        {
            var obj = scene!.Value.GetProperty("objects")[o];
            if (v < 0) return obj.TryGetProperty("name", out var n) ? n.GetString() : null;
            return obj.TryGetProperty("volumes", out var vols) && v < vols.GetArrayLength() && vols[v].TryGetProperty("name", out var vn) ? vn.GetString() : null;
        }
        return CliContext.Ok(new JsonObject
        {
            ["dir"] = dir, ["world"] = world, ["count"] = jobs.Count, ["triangles"] = jobs.Sum(j => j.Mesh.Mesh.Indices.Length / 3),
            ["files"] = new JsonArray(jobs.Select(j => (JsonNode?)new JsonObject
            {
                ["path"] = j.Path, ["object"] = j.Mesh.ObjectIndex, ["part"] = j.Mesh.VolumeIndex,
                ["object_name"] = Name(j.Mesh.ObjectIndex, -1), ["part_name"] = Name(j.Mesh.ObjectIndex, j.Mesh.VolumeIndex),
                ["triangles"] = j.Mesh.Mesh.Indices.Length / 3,
                ["transform"] = new JsonArray(j.Transform.Select(x => (JsonNode?)Math.Round((double)x, 6)).ToArray()),
            }).ToArray()),
            ["transforms_pending"] = w.TransformsPending,
            ["revision"] = snapshot.Revision,
        });
    }

    /// <summary>The part's world transform as it is shown (a move held by the application and not yet synchronised included); the
    /// engine's when it is not among the shown meshes (the assembly view shows other ones).</summary>
    internal static float[] ShownTransform(MainWindow w, RenderMesh confirmed)
    {
        if (!w.AssemblyViewActive)
            foreach (var shown in w.ShownMeshes)
                if (shown.ObjectIndex == confirmed.ObjectIndex && shown.VolumeIndex == confirmed.VolumeIndex && shown.InstanceIndex == confirmed.InstanceIndex)
                    return shown.Transform.AsSpan().ToArray();
        return confirmed.Transform.AsSpan().ToArray();
    }

    [CliCommand("object", Name = "paint_set", Description = "Colour-paint a model part triangle by triangle as one undoable step (like the end of a stroke). "
        + "--path is a text file with one filament number per triangle, in object.mesh_export order (whitespace or comma separated; 0 = unpainted). "
        + "The whole part's colour paint is replaced unless --keep (then 0 leaves a triangle as it is). Numbers above the last filament the paint tool offers are refused.",
        Tags = ["mutating"])]
    [CliArg("object", "Object index (object.list).", Required = true)]
    [CliArg("part", "Part index within the object; may be left out when the object has one model part.")]
    [CliArg("path", "Text file of filament numbers, one per triangle.", Required = true)]
    [CliArg("keep", "0 keeps a triangle's current paint instead of clearing it.", Flag = true)]
    private static async Task<CliReply> PaintSet(CliContext c)
    {
        var (window, part, error) = Part(c);
        if (error is not null) return error;
        byte[] states;
        try { states = await Task.Run(() => ReadStates(Path.GetFullPath(c.Arg("path")!))); }
        catch (FormatException ex) { return CliContext.Usage("path: " + ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return CliContext.Failed(ErrorCode.IoError, "read_failed", ex.Message); }
        if (CliContext.Admit(window!) is { } refused) return refused;
        var before = window!.CliEditor.Document.Snapshot().Revision;
        var started = System.Diagnostics.Stopwatch.StartNew();
        var result = await window.CliSetPaintStatesAsync(part!.ObjectIndex, part.VolumeIndex, states, c.Flag("keep"));
        if (!result.IsSuccess)
            return result.ErrorCode == ErrorCode.InvalidArgument ? CliContext.Refused(result.ErrorCode, "paint_refused", result.Message ?? "Refused.")
                : CliContext.Failed(new KernelResult(result.ErrorCode, result.Message), "paint_failed");
        var snapshot = window.CliEditor.Document.Snapshot();
        return CliContext.Ok(new JsonObject
        {
            ["object"] = part.ObjectIndex, ["part"] = part.VolumeIndex, ["triangles"] = states.Length, ["changed"] = result.Value,
            ["counts"] = Counts(states.Select(x => (int)x)), ["revision_before"] = before, ["revision"] = snapshot.Revision,
            ["can_undo"] = window.CliEditor.Document.CanUndo, ["ms"] = started.ElapsedMilliseconds,
        });
    }

    [CliCommand("object", Name = "paint_get", Description = "A model part's colour paint, one number per triangle in object.mesh_export order, written to --path "
        + "(0 unpainted, -1 painted in pieces, else the filament). Replies with the count per number.", Tags = ["read"])]
    [CliArg("object", "Object index (object.list).", Required = true)]
    [CliArg("part", "Part index within the object; may be left out when the object has one model part.")]
    [CliArg("path", "Text file to write; left out: only the counts.")]
    private static async Task<CliReply> PaintGet(CliContext c)
    {
        var (window, part, error) = Part(c);
        if (error is not null) return error;
        var states = window!.CliEditor.PaintStates(part!.ObjectIndex, part.VolumeIndex);
        if (states is null) return CliContext.Refused(ErrorCode.InvalidArgument, "no_part", "No such model part in the scene.");
        string? path = null;
        if (c.Arg("path") is { } raw)
        {
            try
            {
                path = Path.GetFullPath(raw);
                var text = string.Join('\n', states.Select(x => x.ToString(CultureInfo.InvariantCulture))) + "\n";
                await File.WriteAllTextAsync(path, text, Encoding.ASCII);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { return CliContext.Failed(ErrorCode.IoError, "write_failed", ex.Message); }
        }
        return CliContext.Ok(new JsonObject { ["object"] = part.ObjectIndex, ["part"] = part.VolumeIndex, ["triangles"] = states.Length, ["path"] = path, ["counts"] = Counts(states) });
    }

    private static JsonObject Counts(IEnumerable<int> states)
    {
        var counts = new JsonObject();
        foreach (var group in states.GroupBy(x => x).OrderBy(x => x.Key)) counts[group.Key.ToString(CultureInfo.InvariantCulture)] = group.Count();
        return counts;
    }

    private static (MainWindow? Window, RenderMesh? Part, CliReply? Error) Part(CliContext c)
    {
        var (window, error) = c.Workspace();
        if (error is not null) return (null, null, error);
        var o = c.Int("object"); var p = c.Int("part");
        if (!o.IsSuccess) return (null, null, CliContext.Usage(o.Message!));
        if (!p.IsSuccess) return (null, null, CliContext.Usage(p.Message!));
        var meshes = window!.CliEditor.Document.Snapshot().Geometry?.Meshes ?? [];
        var parts = meshes.Where(m => m.ObjectIndex == o.Value && m.IsModelPart && m.InstanceIndex == 0).GroupBy(m => m.VolumeIndex).Select(g => g.First()).ToArray();
        if (parts.Length == 0) return (null, null, CliContext.Refused(ErrorCode.InvalidArgument, "no_part", "Object " + o.Value + " has no model part in the scene."));
        if (p.Value is null && parts.Length > 1)
            return (null, null, CliContext.Usage("Object " + o.Value + " has " + parts.Length + " model parts; give --part (" + string.Join(", ", parts.Select(x => x.VolumeIndex)) + ")."));
        var part = p.Value is { } index ? parts.FirstOrDefault(x => x.VolumeIndex == index) : parts[0];
        return part is null ? (null, null, CliContext.Refused(ErrorCode.InvalidArgument, "no_part", "Object " + o.Value + " has no model part " + p.Value + "."))
            : (window, part, null);
    }

    internal static byte[] ReadStates(string path)
    {
        var text = File.ReadAllText(path, Encoding.ASCII);
        var states = new List<byte>(text.Length / 2);
        foreach (var word in text.Split([' ', '\t', '\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!byte.TryParse(word, NumberStyles.None, CultureInfo.InvariantCulture, out var state))
                throw new FormatException("\"" + (word.Length > 20 ? word[..20] : word) + "\" is not a filament number 0..255 (triangle " + states.Count + ").");
            states.Add(state);
        }
        if (states.Count == 0) throw new FormatException("The file lists no triangle.");
        return states.ToArray();
    }

    internal static void WriteStl(string path, RenderMesh part, bool world, float[]? transform = null)
    {
        var v = part.Mesh.Vertices.AsSpan(); var idx = part.Mesh.Indices.AsSpan(); ReadOnlySpan<float> t = transform is not null ? transform : part.Transform.AsSpan();
        var count = idx.Length / 3;
        var bytes = new byte[84 + count * 50];
        Encoding.ASCII.GetBytes("slicer-cli object.mesh_export").CopyTo(bytes, 0);
        BitConverter.TryWriteBytes(bytes.AsSpan(80), (uint)count);
        Span<float> p = stackalloc float[9];
        for (var k = 0; k < count; k++)
        {
            for (var corner = 0; corner < 3; corner++)
            {
                var i = (int)idx[k * 3 + corner] * 3;
                float x = v[i], y = v[i + 1], z = v[i + 2];
                if (world)
                    (x, y, z) = (t[0] * x + t[1] * y + t[2] * z + t[3], t[4] * x + t[5] * y + t[6] * z + t[7], t[8] * x + t[9] * y + t[10] * z + t[11]);
                p[corner * 3] = x; p[corner * 3 + 1] = y; p[corner * 3 + 2] = z;
            }
            var ax = p[3] - p[0]; var ay = p[4] - p[1]; var az = p[5] - p[2];
            var bx = p[6] - p[0]; var by = p[7] - p[1]; var bz = p[8] - p[2];
            var nx = ay * bz - az * by; var ny = az * bx - ax * bz; var nz = ax * by - ay * bx;
            var length = MathF.Sqrt(nx * nx + ny * ny + nz * nz);
            if (length > 0) { nx /= length; ny /= length; nz /= length; }
            var at = bytes.AsSpan(84 + k * 50);
            BitConverter.TryWriteBytes(at, nx); BitConverter.TryWriteBytes(at[4..], ny); BitConverter.TryWriteBytes(at[8..], nz);
            for (var j = 0; j < 9; j++) BitConverter.TryWriteBytes(at[(12 + j * 4)..], p[j]);
        }
        File.WriteAllBytes(path, bytes);
    }
}
