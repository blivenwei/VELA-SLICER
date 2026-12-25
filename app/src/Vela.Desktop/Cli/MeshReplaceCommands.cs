using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>object.mesh_replace (D-AUT-003): a model part's mesh replaced by a file in part (or world) coordinates, the part staying
/// where it is, as one undo step. Uses the engine's "Replace with STL" (settings kept, paint carried by triangle number) and puts the
/// part back where the file says when the old part had a source offset (undo, then replace once more shifted by it). Where the part
/// landed is measured within its object (the part's own transform before and after), so the engine putting the object back on the
/// bed, which moves the instances, is not taken for a misplacement of the part and hides none (engine D-UI-024 section 13.7).</summary>
internal static class MeshReplaceCommands
{
    /// <summary>Placement within this (mm) needs no second replace; after the second one it must be within <see cref="Refuse"/>.</summary>
    internal const double Close = 0.001, Refuse = 0.01;

    [CliCommand("object", Name = "mesh_replace", Description = "Replace a model part's mesh with an STL file as one undoable step, the part staying in place: "
        + "the file is in part coordinates (as object.mesh_export writes them) unless --world. The part keeps its settings and filament; its paint is "
        + "carried by triangle number, so a file with the triangles of mesh_export in the same order keeps the paint. A painted part whose triangle "
        + "count would change is refused and nothing stays changed.", Tags = ["mutating"])]
    [CliArg("object", "Object index (object.list).", Required = true)]
    [CliArg("part", "Part index within the object; may be left out when the object has one model part.")]
    [CliArg("path", "The STL file (binary or text).", Required = true)]
    [CliArg("world", "The file is in world coordinates (object.mesh_export --world), not part coordinates.", Flag = true)]
    [CliArg("paint", "The new mesh's colour paint, one filament number per triangle of the file (as object.paint_set takes it); set "
        + "after the replace as a second undo step. Needed when a painted part gets a different number of triangles.")]
    private static async Task<CliReply> MeshReplace(CliContext c)
    {
        var (window, error) = c.Workspace();
        return error ?? await MeshReplaceOn(c, window!);
    }

    internal static async Task<CliReply> MeshReplaceOn(CliContext c, MainWindow w)
    {
        var o = c.Int("object"); var p = c.Int("part");
        if (!o.IsSuccess || o.Value is not { } obj) return CliContext.Usage(o.Message ?? "--object is required.");
        if (!p.IsSuccess) return CliContext.Usage(p.Message!);
        float[] tris;
        try { tris = await Task.Run(() => ReadStl(Path.GetFullPath(c.Arg("path")!))); }
        catch (FormatException ex) { return CliContext.Usage("path: " + ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return CliContext.Failed(ErrorCode.IoError, "read_failed", ex.Message); }
        var part = Part(w, obj, p.Value, out var partError);
        if (part is null) return partError!;
        if (ObjectTransformCommands.Prepare(w, obj, part.VolumeIndex) is { } refused) return refused;
        if (!w.CliEditor.ReloadServed) return CliContext.Refused(ErrorCode.Unsupported, "unsupported", "This engine cannot replace parts.");
        if (IsCut(w, obj)) return CliContext.Refused(ErrorCode.InvalidArgument, "cut_object", "A cut object's parts cannot be replaced.");
        // the part within its object, as the scene holds it: what the placement is measured against
        if (PartMatrix(w, obj, part.VolumeIndex) is not { } oldPart) return CliContext.Failed(ErrorCode.InternalError, "no_transform", "The scene does not hold the part's transform.");
        if (Inverse3x4(oldPart) is null) return CliContext.Failed(ErrorCode.InvalidArgument, "singular_transform", "The part's transform cannot be inverted.");
        if (c.Flag("world"))
        {
            if (Inverse(part.Transform.AsSpan().ToArray()) is not { } inverse) return CliContext.Failed(ErrorCode.InvalidArgument, "singular_transform", "The part's transform cannot be inverted.");
            tris = Apply(inverse, tris);
        }
        var trianglesBefore = part.Mesh.Indices.Length / 3;
        byte[]? newPaint = null;
        if (c.Arg("paint") is { } paintFile)
        {
            try { newPaint = await Task.Run(() => PaintCommands.ReadStates(Path.GetFullPath(paintFile))); }
            catch (FormatException ex) { return CliContext.Usage("paint: " + ex.Message); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return CliContext.Failed(ErrorCode.IoError, "read_failed", ex.Message); }
            if (newPaint.Length != tris.Length / 9)
                return CliContext.Usage("--paint lists " + newPaint.Length + " triangles; the file has " + tris.Length / 9 + ".");
        }
        var painted = w.CliEditor.PaintStates(obj, part.VolumeIndex) is { } states && states.Any(s => s != 0);
        var revisionBefore = w.CliEditor.Document.Revision;
        var objectName = ObjectName(w, obj);
        var partName = PartName(w, obj, part.VolumeIndex);
        // the engine names the replaced part (and a one-part object) after the file: the file gets the part's own name
        var folder = Path.Combine(Path.GetTempPath(), "vela-mesh-replace", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, FileName(PartName(w, obj, part.VolumeIndex)));
        var placementFixed = false;
        try
        {
            WriteStl(file, tris);
            if (await Replace(w, obj, part.VolumeIndex, file) is { } failed) return failed;
            var (now, off) = Placement(w, obj, part.VolumeIndex, oldPart, tris);
            if (now is null)
                return (await Revert(w, CliContext.Failed(ErrorCode.InternalError, "part_gone", "The part was not in the scene after the replace; nothing was changed.")))!;
            if ((painted || newPaint is not null) && now.Mesh.Indices.Length / 3 != tris.Length / 9)
                return (await Revert(w, CliContext.Refused(ErrorCode.InvalidArgument, "triangles_changed", "The engine read " + now.Mesh.Indices.Length / 3
                    + " triangles from " + tris.Length / 9 + "; the part's paint would be misplaced, so nothing was changed.")))!;
            if (Length(off) > Close)
            {
                // the old part had a source offset: the engine shifted the new mesh by it. Undo and replace once more, moved back.
                if (await Revert(w, null) is { } stuck) return stuck;
                WriteStl(file, Shift(tris, off));
                if (await Replace(w, obj, part.VolumeIndex, file) is { } again) return again;
                placementFixed = true;
                (now, off) = Placement(w, obj, part.VolumeIndex, oldPart, tris);
                // all three axes: the engine putting an object whose lowest point changed back on the bed moves its instances, not the part within it
                if (now is null || Length(off) > Refuse)
                    return (await Revert(w, CliContext.Failed(ErrorCode.InternalError, "placement_mismatch", "The replaced part would not stay in place; nothing was changed.")))!;
            }
            var steps = 1;
            if (newPaint is not null)
            {
                if (CliContext.Admit(w) is { } busy) return (await Revert(w, busy))!;
                var set = await w.CliSetPaintStatesAsync(obj, part.VolumeIndex, newPaint, false);
                if (!set.IsSuccess)
                    return (await Revert(w, CliContext.Failed(set.ErrorCode, "paint_failed", (set.Message ?? "The paint could not be set") + "; nothing was changed.")))!;
                if (set.Value) steps = 2;
            }
            // the engine names the part (and a one-part object) after the file: the old names back, one step each
            var renamed = true;
            if (objectName is not null && ObjectName(w, obj) != objectName)
            {
                var r = await w.CliEditor.RenameAsync(obj, -1, objectName);
                if (r.IsSuccess) steps++; else renamed = false;
            }
            if (partName is not null && PartName(w, obj, part.VolumeIndex) != partName)
            {
                var r = await w.CliEditor.RenameAsync(obj, part.VolumeIndex, partName);
                if (r.IsSuccess) steps++; else renamed = false;
            }
            var reply = ObjectTransformCommands.Reply(w, obj, null);
            reply["part"] = part.VolumeIndex;
            reply["names_kept"] = renamed;
            reply["triangles_before"] = trianglesBefore;
            reply["triangles"] = now!.Mesh.Indices.Length / 3;
            reply["paint_kept"] = painted && newPaint is null;
            reply["paint_set"] = newPaint is not null;
            reply["placement_fixed"] = placementFixed;
            reply["steps"] = steps;
            reply["revision_before"] = revisionBefore;
            return CliContext.Ok(reply);
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Undoes the replace just made (one step). Returns <paramref name="answer"/> when it was undone (null: go on), else a failure
    /// saying the replaced part stays.</summary>
    private static async Task<CliReply?> Revert(MainWindow w, CliReply? answer)
    {
        var revision = w.CliEditor.Document.Revision;
        if (CliContext.Admit(w) is null && w.CliEditor.Document.CanUndo) await w.RunHistoryFromCli(false);
        if (w.CliEditor.Document.Revision != revision) return answer;
        return CliContext.Failed(ErrorCode.InternalError, "undo_failed", "The replace could not be undone; the replaced part stays (undo it with edit.undo).");
    }

    private static async Task<CliReply?> Replace(MainWindow w, int obj, int volume, string file)
    {
        if (CliContext.Admit(w) is { } busy) return busy;
        var plan = new ReloadPlan([], [new ReloadPart(obj, volume, file)]);
        var result = await w.RunReloadAsync(MainWindow.ReplaceFromText, [file], ct => w.CliEditor.ReloadVolumesAsync(plan, ct), SceneOperation.ReplaceWithStl);
        if (!result.IsSuccess) return CliContext.Failed(result.ErrorCode, "replace_failed", result.Message ?? "The part could not be replaced.");
        if (result.Value is not { Changed: true }) return CliContext.Failed(ErrorCode.InvalidArgument, "replace_failed", "The engine did not replace the part.");
        return null;
    }

    private static RenderMesh? Part(MainWindow w, int obj, int? volume, out CliReply? error)
    {
        var meshes = w.CliEditor.Document.Snapshot().Geometry?.Meshes ?? [];
        var parts = meshes.Where(m => m.ObjectIndex == obj && m.IsModelPart && m.InstanceIndex == 0).GroupBy(m => m.VolumeIndex).Select(g => g.First()).ToArray();
        error = null;
        if (parts.Length == 0) { error = CliContext.Refused(ErrorCode.InvalidArgument, "no_part", "Object " + obj + " has no model part in the scene."); return null; }
        if (volume is null && parts.Length > 1)
        {
            error = CliContext.Usage("Object " + obj + " has " + parts.Length + " model parts; give --part (" + string.Join(", ", parts.Select(x => x.VolumeIndex)) + ").");
            return null;
        }
        var part = volume is { } v ? parts.FirstOrDefault(x => x.VolumeIndex == v) : parts[0];
        if (part is null) error = CliContext.Refused(ErrorCode.InvalidArgument, "no_part", "Object " + obj + " has no model part " + volume + ".");
        return part;
    }

    private static string? ObjectName(MainWindow w, int obj) =>
        w.CliEditor.Document.Snapshot().Geometry?.Json is { ValueKind: JsonValueKind.Object } scene && scene.TryGetProperty("objects", out var objects)
        && objects.ValueKind == JsonValueKind.Array && obj >= 0 && obj < objects.GetArrayLength()
        && objects[obj].TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null;

    private static string? PartName(MainWindow w, int obj, int volume) =>
        w.CliEditor.Document.Snapshot().Geometry?.Json is { ValueKind: JsonValueKind.Object } scene && scene.TryGetProperty("objects", out var objects)
        && objects.ValueKind == JsonValueKind.Array && obj >= 0 && obj < objects.GetArrayLength()
        && objects[obj].TryGetProperty("volumes", out var volumes) && volumes.ValueKind == JsonValueKind.Array && volume >= 0 && volume < volumes.GetArrayLength()
        && volumes[volume].TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : null;

    /// <summary>A file name that gives the part its own name back: the name itself when it is a valid .stl file name, else with
    /// ".stl" added; characters a file name cannot hold become '_'.</summary>
    internal static string FileName(string? name)
    {
        var n = string.IsNullOrWhiteSpace(name) ? "part" : name.Trim();
        foreach (var bad in Path.GetInvalidFileNameChars()) n = n.Replace(bad, '_');
        if (n.Length > 120) n = n[..120];
        return n.EndsWith(".stl", StringComparison.OrdinalIgnoreCase) ? n : n + ".stl";
    }

    private static bool IsCut(MainWindow w, int obj) =>
        w.CliEditor.Document.Snapshot().Geometry?.Json is { ValueKind: JsonValueKind.Object } scene && scene.TryGetProperty("objects", out var objects)
        && objects.ValueKind == JsonValueKind.Array && obj >= 0 && obj < objects.GetArrayLength()
        && objects[obj].TryGetProperty("cut", out var cut) && cut.ValueKind == JsonValueKind.True;

    /// <summary>The part's transform within its object as the scene holds it (row-major 4x4, 16 numbers); null when the scene has none.</summary>
    private static double[]? PartMatrix(MainWindow w, int obj, int volume)
    {
        if (w.CliEditor.Document.Snapshot().Geometry?.Json is not { ValueKind: JsonValueKind.Object } scene || !scene.TryGetProperty("objects", out var objects)
            || objects.ValueKind != JsonValueKind.Array || obj < 0 || obj >= objects.GetArrayLength()
            || !objects[obj].TryGetProperty("volumes", out var volumes) || volumes.ValueKind != JsonValueKind.Array || volume < 0 || volume >= volumes.GetArrayLength()
            || !volumes[volume].TryGetProperty("transform", out var transform) || transform.ValueKind != JsonValueKind.Array || transform.GetArrayLength() != 16)
            return null;
        var m = new double[16];
        for (var k = 0; k < 16; k++)
        {
            if (transform[k].ValueKind != JsonValueKind.Number) return null;
            m[k] = transform[k].GetDouble();
            if (!double.IsFinite(m[k])) return null;
        }
        return m;
    }

    /// <summary>The part as it is now and how far it landed from the file (<see cref="Offset"/>), measured within its object:
    /// <paramref name="oldPart"/> is the part's transform within the object before the replace.</summary>
    internal static (RenderMesh? Now, double[] Offset) Placement(MainWindow w, int obj, int volume, double[] oldPart, float[] file)
    {
        var now = (w.CliEditor.Document.Snapshot().Geometry?.Meshes ?? []).FirstOrDefault(m => m.ObjectIndex == obj && m.VolumeIndex == volume && m.InstanceIndex == 0 && m.IsModelPart);
        if (now is null || PartMatrix(w, obj, volume) is not { } nowPart || Offset(oldPart, nowPart, now.Mesh.Vertices.AsSpan(), file) is not { } off) return (null, [0, 0, 0]);
        return (now, off);
    }

    /// <summary>How far a replaced part's mesh, taken back into the part coordinates it had before the replace, sits from the file
    /// (box centres): file + result = where the file would have to be for the part to land on it. Both transforms are the part's
    /// within its object (row-major, 12 or more numbers), so a move of the object's instances (the engine's drop to the bed) neither
    /// adds to the result nor hides a part of it. Null when <paramref name="oldPart"/> is singular.</summary>
    internal static double[]? Offset(double[] oldPart, double[] nowPart, ReadOnlySpan<float> vertices, float[] file)
    {
        if (Inverse3x4(oldPart) is not { } back) return null;
        double[] lo = [double.MaxValue, double.MaxValue, double.MaxValue], hi = [double.MinValue, double.MinValue, double.MinValue];
        var t = nowPart;
        for (var k = 0; k + 2 < vertices.Length; k += 3)
        {
            double x = vertices[k], y = vertices[k + 1], z = vertices[k + 2];
            var ox = t[0] * x + t[1] * y + t[2] * z + t[3]; var oy = t[4] * x + t[5] * y + t[6] * z + t[7]; var oz = t[8] * x + t[9] * y + t[10] * z + t[11];
            double[] p = [back[0] * ox + back[1] * oy + back[2] * oz + back[3], back[4] * ox + back[5] * oy + back[6] * oz + back[7], back[8] * ox + back[9] * oy + back[10] * oz + back[11]];
            for (var j = 0; j < 3; j++) { lo[j] = Math.Min(lo[j], p[j]); hi[j] = Math.Max(hi[j], p[j]); }
        }
        var a = Centre(file);
        return [a[0] - (lo[0] + hi[0]) / 2, a[1] - (lo[1] + hi[1]) / 2, a[2] - (lo[2] + hi[2]) / 2];
    }

    internal static double[] Centre(float[] xyz)
    {
        double[] lo = [double.MaxValue, double.MaxValue, double.MaxValue], hi = [double.MinValue, double.MinValue, double.MinValue];
        for (var k = 0; k + 2 < xyz.Length; k += 3)
            for (var j = 0; j < 3; j++) { lo[j] = Math.Min(lo[j], xyz[k + j]); hi[j] = Math.Max(hi[j], xyz[k + j]); }
        return [(lo[0] + hi[0]) / 2, (lo[1] + hi[1]) / 2, (lo[2] + hi[2]) / 2];
    }

    private static double Length(double[] v) => Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);

    internal static float[] Shift(float[] tris, double[] by)
    {
        var o = new float[tris.Length];
        for (var k = 0; k < tris.Length; k++) o[k] = (float)(tris[k] + by[k % 3]);
        return o;
    }

    /// <summary>The inverse of a row-major 3x4 affine (12 or more numbers); null when singular.</summary>
    internal static double[]? Inverse(float[] t) => Inverse3x4(Array.ConvertAll(t, x => (double)x));

    /// <summary>The same for doubles (the scene's own matrices).</summary>
    private static double[]? Inverse3x4(double[] t)
    {
        double a = t[0], b = t[1], c = t[2], d = t[4], e = t[5], f = t[6], g = t[8], h = t[9], i = t[10];
        var det = a * (e * i - f * h) - b * (d * i - f * g) + c * (d * h - e * g);
        if (!(Math.Abs(det) > 1e-12) || !double.IsFinite(det)) return null;
        double[] m = [(e * i - f * h) / det, (c * h - b * i) / det, (b * f - c * e) / det,
                      (f * g - d * i) / det, (a * i - c * g) / det, (c * d - a * f) / det,
                      (d * h - e * g) / det, (b * g - a * h) / det, (a * e - b * d) / det];
        double tx = t[3], ty = t[7], tz = t[11];
        return [m[0], m[1], m[2], -(m[0] * tx + m[1] * ty + m[2] * tz),
                m[3], m[4], m[5], -(m[3] * tx + m[4] * ty + m[5] * tz),
                m[6], m[7], m[8], -(m[6] * tx + m[7] * ty + m[8] * tz)];
    }

    internal static float[] Apply(double[] m, float[] xyz)
    {
        var o = new float[xyz.Length];
        for (var k = 0; k + 2 < xyz.Length; k += 3)
        {
            double x = xyz[k], y = xyz[k + 1], z = xyz[k + 2];
            o[k] = (float)(m[0] * x + m[1] * y + m[2] * z + m[3]);
            o[k + 1] = (float)(m[4] * x + m[5] * y + m[6] * z + m[7]);
            o[k + 2] = (float)(m[8] * x + m[9] * y + m[10] * z + m[11]);
        }
        return o;
    }

    /// <summary>Triangles of a binary or text STL as x,y,z per corner (9 numbers a triangle).</summary>
    internal static float[] ReadStl(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 84)
        {
            var n = BitConverter.ToUInt32(bytes, 80);
            if (bytes.Length == 84 + 50L * n)
            {
                if (n == 0) throw new FormatException("The file has no triangle.");
                var o = new float[n * 9];
                for (var k = 0; k < n; k++)
                    for (var j = 0; j < 9; j++) o[k * 9 + j] = BitConverter.ToSingle(bytes, 84 + k * 50 + 12 + j * 4);
                return Check(o);
            }
        }
        var values = new List<float>();
        foreach (var line in Encoding.ASCII.GetString(bytes).Split('\n'))
        {
            var words = line.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 4 && words[0] == "vertex")
                for (var j = 1; j < 4; j++)
                {
                    if (!float.TryParse(words[j], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)) throw new FormatException("\"" + words[j] + "\" is not a number.");
                    values.Add(x);
                }
        }
        if (values.Count == 0 || values.Count % 9 != 0) throw new FormatException("Not an STL file with whole triangles.");
        return Check([.. values]);
    }

    private static float[] Check(float[] o)
    {
        foreach (var x in o)
            if (!float.IsFinite(x) || Math.Abs(x) > 1e6f) throw new FormatException("A coordinate is not finite or beyond ±1e6 mm.");
        return o;
    }

    internal static void WriteStl(string path, float[] tris)
    {
        var count = tris.Length / 9;
        var bytes = new byte[84 + count * 50];
        Encoding.ASCII.GetBytes("slicer-cli object.mesh_replace").CopyTo(bytes, 0);
        BitConverter.TryWriteBytes(bytes.AsSpan(80), (uint)count);
        for (var k = 0; k < count; k++)
        {
            var p = tris.AsSpan(k * 9, 9);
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
