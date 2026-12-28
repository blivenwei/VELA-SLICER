using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Mdl.ThreeMf;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Slicing;

/// <summary>副本的来源（物体下标，实例下标）与整数平移：副本 = 来源 + (Dx, Dy)，nm。</summary>
internal readonly record struct CopySource(int Obj, int Inst, long Dx, long Dy);

/// <summary>
/// 相同的对象（D-PERF-011 2.1）：物体内容相同、实例变换只差 XY 平移的（物体，实例），除序号最小的一个以外都记为它的副本；
/// P3–P6 与支撑只对来源求一次，副本取来源的平移。〔Bambu Studio 2.9.2.62 Print.cpp is_print_object_the_same、copy_layers_from_shared_object 同一做法〕
/// </summary>
internal sealed class ObjectCopies
{
    /// <summary>仅供测试：置真时不认副本，全部各算各的。生产代码不设置。</summary>
    internal static readonly AsyncLocal<bool> Disabled = new();

    /// <summary>放置后的顶点与"来源 + 平移"每轴最多差的 nm（世界坐标取整的余差）；同支撑复用组的判据。</summary>
    private const long ToleranceNm = Support.ObstacleField.ShiftToleranceNm;

    private readonly Dictionary<(int Obj, int Inst), CopySource> _sources;

    private ObjectCopies(Dictionary<(int Obj, int Inst), CopySource> sources) => _sources = sources;

    /// <summary>各副本的来源；来源本身不在表中。</summary>
    internal IReadOnlyDictionary<(int Obj, int Inst), CopySource> Sources => _sources;

    internal CopySource? SourceOf(int obj, int inst) => _sources.TryGetValue((obj, inst), out CopySource s) ? s : null;

    /// <summary>
    /// 从场景与放置后（含任务平移）的网格找出副本；没有时为 null。<paramref name="meshes"/> 与 <paramref name="jobs"/> 同序，同一（物体，实例）的零件相连。
    /// </summary>
    internal static ObjectCopies? Find(List<(int Obj, int Inst, int Part, ModelObject O, Instance I, Part P)> jobs, PlacedMesh[] meshes, Point3 taskOffset)
    {
        if (Disabled.Value)
        {
            return null;
        }

        var sources = new Dictionary<(int, int), CopySource>();
        var seen = new Dictionary<(int Parts, int Vertices, int Triangles), List<(int First, long ShiftX, long ShiftY)>>();
        for (int first = 0; first < jobs.Count;)
        {
            (int o, int i, _, ModelObject obj, Instance inst, _) = jobs[first];
            int start = first, vertices = 0, triangles = 0;
            for (; first < jobs.Count && jobs[first].Obj == o && jobs[first].Inst == i; first++)
            {
                vertices += meshes[first].Vertices.Length;
                triangles += meshes[first].Triangles.Length;
            }

            if (!inst.Printable || inst.BedDropNm is not null || !HasFrame(obj))
            {
                continue;
            }

            (long shiftX, long shiftY) = CentredSliceFrame.InstanceShift(obj, inst, CentredSliceFrame.TaskShift(inst, taskOffset));
            (int, int, int) key = (first - start, vertices, triangles);
            if (!seen.TryGetValue(key, out List<(int First, long ShiftX, long ShiftY)>? candidates))
            {
                candidates = [];
                seen.Add(key, candidates);
            }

            bool found = false;
            foreach ((int c, long sourceX, long sourceY) in candidates)
            {
                (int co, int ci, _, ModelObject cObj, Instance cInst, _) = jobs[c];
                long dx = shiftX - sourceX, dy = shiftY - sourceY;
                if (SameButXy(cInst.Transform, inst.Transform) && SameButXy(cObj.Instances[0].Transform, obj.Instances[0].Transform)
                    && SameContent(cObj, obj) && Shifted(meshes.AsSpan(c, first - start), meshes.AsSpan(start, first - start), dx, dy))
                {
                    sources.Add((o, i), new CopySource(co, ci, dx, dy));
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                candidates.Add((start, shiftX, shiftY));
            }
        }

        return sources.Count == 0 ? null : new ObjectCopies(sources);
    }

    // 有原版居中坐标系的物体：全部零件为毫米网格，且有可打印零件（CentredSliceFrame.CenterOffset 非 null）。
    private static bool HasFrame(ModelObject obj)
    {
        bool printable = false;
        foreach (Part p in obj.Parts)
        {
            if (p.Mesh.NmPerUnit != 1_000_000)
            {
                return false;
            }

            printable |= p.Kind == PartKind.Printable && p.TriangleCount > 0;
        }

        return printable;
    }

    private static bool SameButXy(AffineRaw a, AffineRaw b) => a with { M30 = 0, M31 = 0 } == b with { M30 = 0, M31 = 0 };

    /// <summary>物体内容逐项相等：设置、高度范围、层高曲线、耳朵点与各零件；名字与编号不比。</summary>
    internal static bool SameContent(ModelObject a, ModelObject b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a.Parts.Count != b.Parts.Count || a.HeightRanges.Count != b.HeightRanges.Count
            || !SameSettings(a.Settings, b.Settings, part: false) || !SameItems(a.LayerHeightProfile, b.LayerHeightProfile) || !SameItems(a.BrimPoints, b.BrimPoints))
        {
            return false;
        }

        for (int r = 0; r < a.HeightRanges.Count; r++)
        {
            HeightRange x = a.HeightRanges[r], y = b.HeightRanges[r];
            if (x.MinNm != y.MinNm || x.MaxNm != y.MaxNm || !SameItems(x.Settings, y.Settings))
            {
                return false;
            }
        }

        for (int p = 0; p < a.Parts.Count; p++)
        {
            if (!SamePart(a.Parts[p], b.Parts[p]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SamePart(Part a, Part b) =>
        a.Kind == b.Kind && a.KindText == b.KindText && a.SurfaceEmboss == b.SurfaceEmboss && a.SurfaceEmbossDepthMm.Equals(b.SurfaceEmbossDepthMm)
        && SameSettings(a.Settings, b.Settings, part: true) && a.ComponentChain().AsSpan().SequenceEqual(b.ComponentChain()) && a.Subset.SameAs(b.Subset) && SameMesh(a.Mesh, b.Mesh);

    private static bool SameMesh(MeshSource a, MeshSource b) =>
        ReferenceEquals(a, b)
        || (a.NmPerUnit == b.NmPerUnit && a.TranslationInMm == b.TranslationInMm
            && a.Triangles.AsSpan().SequenceEqual(b.Triangles)
            && MemoryMarshal.AsBytes(a.Coordinates.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(b.Coordinates.AsSpan()))
            && SamePaint(a.PaintColor, b.PaintColor) && SameOtherPaint(a.OtherPaint, b.OtherPaint));

    private static bool SamePaint(string?[]? a, string?[]? b) =>
        ReferenceEquals(a, b) || (a is not null && b is not null && a.AsSpan().SequenceEqual(b));

    private static bool SameOtherPaint(SortedDictionary<string, string?[]>? a, SortedDictionary<string, string?[]>? b)
    {
        if ((a?.Count ?? 0) != (b?.Count ?? 0))
        {
            return false;
        }

        foreach ((string name, string?[] strings) in a ?? [])
        {
            if (!b!.TryGetValue(name, out string?[]? other) || !SamePaint(strings, other))
            {
                return false;
            }
        }

        return true;
    }

    // 结构键（名字、GUID、来源文件与编号等，不进配置层）各份不同，不比；零件的变换与网格另比。
    private static bool SameSettings(IReadOnlyList<KeyValuePair<string, string>> a, IReadOnlyList<KeyValuePair<string, string>> b, bool part) =>
        a.Where(kv => !ModelSettingsKeys.IsStructure(kv.Key, part)).SequenceEqual(b.Where(kv => !ModelSettingsKeys.IsStructure(kv.Key, part)));

    private static bool SameItems<T>(IReadOnlyList<T> a, IReadOnlyList<T> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (int k = 0; k < a.Count; k++)
        {
            if (!EqualityComparer<T>.Default.Equals(a[k], b[k]))
            {
                return false;
            }
        }

        return true;
    }

    // 各零件的顶点一一对应：Z 相等，XY 与来源加平移之差每轴不超过容差。
    private static bool Shifted(ReadOnlySpan<PlacedMesh> source, ReadOnlySpan<PlacedMesh> copy, long dx, long dy)
    {
        for (int m = 0; m < source.Length; m++)
        {
            Point3[] a = source[m].Vertices, b = copy[m].Vertices;
            if (a.Length != b.Length)
            {
                return false;
            }

            for (int v = 0; v < a.Length; v++)
            {
                if (a[v].Z != b[v].Z || Math.Abs(b[v].X - a[v].X - dx) > ToleranceNm || Math.Abs(b[v].Y - a[v].Y - dy) > ToleranceNm)
                {
                    return false;
                }
            }
        }

        return true;
    }
}
