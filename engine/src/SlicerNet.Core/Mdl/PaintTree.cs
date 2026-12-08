using System;
using System.Collections.Generic;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Mdl;

/// <summary>涂色细分树的一个点（零件局部坐标，文件单位，binary64）。</summary>
public readonly record struct PaintPoint(double X, double Y, double Z)
{
    internal static PaintPoint Mid(PaintPoint a, PaintPoint b) => new((a.X + b.X) * 0.5, (a.Y + b.Y) * 0.5, (a.Z + b.Z) * 0.5);
}

/// <summary>一个叶三角形：状态与三个顶点（细分后，顶点次序同原版）。</summary>
public readonly record struct PaintFacet(int State, PaintPoint A, PaintPoint B, PaintPoint C);

/// <summary>涂色串的解码〔Lix 3bd21e04：<c>Model.cpp</c> 读串；<c>TriangleSelector.cpp</c> 反序列化、细分〕。串自末字符起每个字符即一个 4 比特码；坏串整个三角形按未涂处理。</summary>
public static class PaintTree
{
    /// <summary>状态上限（原版 <c>ExtruderMax</c>）。</summary>
    public const int MaxState = 255;

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Part, bool[]> UsedCache = new();

    /// <summary>零件用到的涂色状态〔Lix 3bd21e04：<c>ModelVolume::get_extruders</c>〕：下标 s 为真表示状态 s 有面；下标 0 为有未涂的面（此时零件自身耗材计入）。按零件缓存。</summary>
    public static IReadOnlyList<bool> UsedStates(Part part)
    {
        ArgumentNullException.ThrowIfNull(part);
        return UsedCache.GetValue(part, static p =>
        {
            if (p.Mesh.PaintColor is null)
            {
                return [true];
            }

            // 与 AllFacets 逐面取状态相同（没有串、坏串的整个三角形为状态 0），只是不算叶的几何：免得大工程（猫头鹰工程 1874 万叶）建约 2.7 GB 的叶表。
            var used = new bool[MaxState + 1];
            int max = 0;
            MeshSource mesh = p.Mesh;
            string?[] paint = mesh.PaintColor;
            int[] tris = p.Subset.IsAll ? AllTriangles(mesh.TriangleCount) : p.Subset.Resolve(mesh.TriangleCount);
            var states = new List<int>();
            foreach (int t in tris)
            {
                states.Clear();
                if (paint[t] is not { } text || !ScanLeaves(text, states))
                {
                    used[0] = true;
                    continue;
                }

                foreach (int s in states)
                {
                    used[s] = true;
                    max = Math.Max(max, s);
                }
            }

            return used.AsSpan(0, max + 1).ToArray();
        });
    }

    /// <summary>串能否完整解码。</summary>
    public static bool IsValid(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return ScanLeaves(text, null);
    }

    /// <summary>
    /// 不算几何地读一个串：校验，并在 <paramref name="states"/> 非 null 时按码流次序追加各叶的状态（与 <see cref="Walk"/> 取叶的先序次序相同）。
    /// 坏串返回 false，此时 <paramref name="states"/> 可能已追加了一部分，由调用方丢弃。
    /// </summary>
    private static bool ScanLeaves(string text, List<int>? states)
    {
        // 常数空间：只数还要读的结点（原版载入时的校验同样只数不建树）。
        int pos = text.Length - 1;
        long pending = 1;
        while (pending > 0)
        {
            if (pos < 0)
            {
                return false;
            }

            int code = Nibble(text[pos--]);
            int sides = code & 0b11;
            pending--;
            if (sides != 0)
            {
                if ((code >> 2) == 3 && sides != 3)
                {
                    return false;
                }

                pending += sides + 1;
                continue;
            }

            int state = code >> 2;
            if (state == 3 && !LeafState(text, ref pos, out state))
            {
                return false;
            }

            states?.Add(state);
        }

        return true;
    }

    /// <summary>高 2 位为 <c>11</c> 的叶状态：3 + 后续码，码为 15 时加 15 再读；超过上限或码用尽为坏串。</summary>
    private static bool LeafState(string text, ref int pos, out int state)
    {
        state = 3;
        if (pos < 0)
        {
            return false;
        }

        int n = Nibble(text[pos--]);
        while (n == 0b1111 && state <= MaxState)
        {
            state += 15;
            if (pos < 0)
            {
                return false;
            }

            n = Nibble(text[pos--]);
        }

        state += n;
        return state <= MaxState;
    }

    /// <summary>
    /// 把一个三角形（顶点 a、b、c 按文件三角形的 v1、v2、v3）的涂色串解码为叶三角形，追加到 <paramref name="output"/>。
    /// 坏串时不追加，返回 false。
    /// </summary>
    public static bool TryDecode(string text, PaintPoint a, PaintPoint b, PaintPoint c, List<PaintFacet> output)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(output);
        var leaves = new List<PaintFacet>();
        if (!IsValid(text) || !Walk(text, a, b, c, leaves))
        {
            return false;
        }

        output.AddRange(leaves);
        return true;
    }

    /// <summary>
    /// 零件的多色涂色叶三角形（只取状态 ≥ 1；状态 0 为未涂）。网格源没有 <c>paint_color</c> 时为空表。
    /// 导入时已去掉坏串（<see cref="MeshSource.PaintColor"/>）。
    /// </summary>
    public static List<PaintFacet> ColorFacets(Part part)
    {
        ArgumentNullException.ThrowIfNull(part);
        return PaintedFacets(part, part.Mesh.PaintColor);
    }

    /// <summary>
    /// 零件某个涂色通道的叶三角形（只取状态 ≥ 1）；<paramref name="attribute"/> 为 <c>paint_color</c> 或 <see cref="MeshSource.OtherPaint"/> 的键
    /// （<c>paint_supports</c> / <c>paint_seam</c> / <c>paint_fuzzy_skin</c>）。没有该通道时为空表。
    /// </summary>
    public static List<PaintFacet> Facets(Part part, string attribute)
    {
        ArgumentNullException.ThrowIfNull(part);
        return PaintedFacets(part, Strings(part.Mesh, attribute));
    }

    /// <summary>网格源某个涂色通道的逐三角形串；没有时为 null。</summary>
    public static string?[]? Strings(MeshSource mesh, string attribute)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        return attribute == "paint_color" ? mesh.PaintColor
            : mesh.OtherPaint is { } other && other.TryGetValue(attribute, out string?[]? strings) ? strings : null;
    }

    private static List<PaintFacet> PaintedFacets(Part part, string?[]? paint)
    {
        var output = new List<PaintFacet>();
        MeshSource mesh = part.Mesh;
        if (paint is null)
        {
            return output;
        }

        int[] tris = part.Subset.IsAll ? AllTriangles(mesh.TriangleCount) : part.Subset.Resolve(mesh.TriangleCount);
        var leaves = new List<PaintFacet>();
        foreach (int t in tris)
        {
            if (paint[t] is not { } text)
            {
                continue;
            }

            leaves.Clear();
            if (TryDecode(text, Vertex(mesh, mesh.Triangles[3 * t]), Vertex(mesh, mesh.Triangles[(3 * t) + 1]), Vertex(mesh, mesh.Triangles[(3 * t) + 2]), leaves))
            {
                foreach (PaintFacet f in leaves)
                {
                    if (f.State != 0)
                    {
                        output.Add(f);
                    }
                }
            }
        }

        return output;
    }

    /// <summary>零件全部表面按涂色状态分成的叶三角形（含状态 0），供顶底投影〔Lix 3bd21e04：<c>TriangleSelector.cpp</c> <c>get_facets_strict</c>〕。T 形接点的拆分与顶点合并在
    /// <c>Slicing.Paint.PaintStrict</c>。</summary>
    public static List<PaintFacet> AllFacets(Part part) => AllFacets(part, "paint_color");

    /// <summary><see cref="AllFacets(Part)"/> 的任一通道版（<see cref="Facets"/> 的通道名）。</summary>
    public static List<PaintFacet> AllFacets(Part part, string attribute)
    {
        ArgumentNullException.ThrowIfNull(part);
        MeshSource mesh = part.Mesh;
        string?[]? paint = Strings(mesh, attribute);
        int[] tris = part.Subset.IsAll ? AllTriangles(mesh.TriangleCount) : part.Subset.Resolve(mesh.TriangleCount);
        var output = new List<PaintFacet>(tris.Length);
        foreach (int t in tris)
        {
            PaintPoint a = Vertex(mesh, mesh.Triangles[3 * t]);
            PaintPoint b = Vertex(mesh, mesh.Triangles[(3 * t) + 1]);
            PaintPoint c = Vertex(mesh, mesh.Triangles[(3 * t) + 2]);
            if (paint?[t] is not { } text || !TryDecode(text, a, b, c, output))
            {
                output.Add(new PaintFacet(0, a, b, c));
            }
        }

        return output;
    }

    /// <summary>与 <see cref="AllFacets(Part, string)"/> 相同的叶、相同的次序，逐个交给 <paramref name="visit"/>，不建整个零件的叶表（大工程的叶表约 1.5 GB）。</summary>
    internal static void VisitAllFacets(Part part, string attribute, Action<PaintFacet> visit)
    {
        ArgumentNullException.ThrowIfNull(part);
        ArgumentNullException.ThrowIfNull(visit);
        MeshSource mesh = part.Mesh;
        string?[]? paint = Strings(mesh, attribute);
        int[] tris = part.Subset.IsAll ? AllTriangles(mesh.TriangleCount) : part.Subset.Resolve(mesh.TriangleCount);
        var leaves = new List<PaintFacet>();
        foreach (int t in tris)
        {
            PaintPoint a = Vertex(mesh, mesh.Triangles[3 * t]);
            PaintPoint b = Vertex(mesh, mesh.Triangles[(3 * t) + 1]);
            PaintPoint c = Vertex(mesh, mesh.Triangles[(3 * t) + 2]);
            leaves.Clear();
            if (paint?[t] is not { } text || !TryDecode(text, a, b, c, leaves))
            {
                visit(new PaintFacet(0, a, b, c));
                continue;
            }

            foreach (PaintFacet f in leaves)
            {
                visit(f);
            }
        }
    }

    /// <summary>
    /// <see cref="VisitAllFacets"/> 的叶数，不算几何（只读码流）；供调用方一次分配。只作容量用：调用方不依赖它与实际叶数相等。
    /// </summary>
    internal static int AllFacetCount(Part part, string attribute)
    {
        ArgumentNullException.ThrowIfNull(part);
        MeshSource mesh = part.Mesh;
        string?[]? paint = Strings(mesh, attribute);
        int[] tris = part.Subset.IsAll ? AllTriangles(mesh.TriangleCount) : part.Subset.Resolve(mesh.TriangleCount);
        long count = 0;
        var states = new List<int>();
        foreach (int t in tris)
        {
            states.Clear();
            count += paint?[t] is { } text && ScanLeaves(text, states) ? states.Count : 1;
        }

        return (int)Math.Min(count, Array.MaxLength / 3);
    }

    private static int[] AllTriangles(int n)
    {
        var a = new int[n];
        for (int i = 0; i < n; i++)
        {
            a[i] = i;
        }

        return a;
    }

    private static PaintPoint Vertex(MeshSource mesh, int v) => new(mesh.Coordinates[3 * v], mesh.Coordinates[(3 * v) + 1], mesh.Coordinates[(3 * v) + 2]);

    /// <summary>十六进制码值；原版只认 0–9、A–F，其他字符取 0。</summary>
    private static int Nibble(char ch) => ch switch
    {
        >= '0' and <= '9' => ch - '0',
        >= 'A' and <= 'F' => 10 + (ch - 'A'),
        _ => 0,
    };

    /// <summary>一个分割结点：其子三角形与下一个要读的子号（码流按子号从大到小排列）。</summary>
    private sealed class Frame(PaintPoint[]?[] children)
    {
        public PaintPoint[]?[] Children { get; } = children;

        public int Next { get; set; } = children.Length - 1;
    }

    /// <summary>先序遍历细分树；<paramref name="leaves"/> 为 null 时只校验、不算几何。叶的状态：码高 2 位为 <c>11</c> 时 3 + 后续码，码为 15 时加 15 再读；分割码：低 2 位为分割边数 s，s
    /// &lt; 3 时高 2 位为特殊边，不得为 3。</summary>
    private static bool Walk(string text, PaintPoint a, PaintPoint b, PaintPoint c, List<PaintFacet>? leaves)
    {
        int pos = text.Length - 1;
        bool geometry = leaves is not null;
        var stack = new Stack<Frame>();
        PaintPoint[]? current = geometry ? [a, b, c] : null;
        while (true)
        {
            if (pos < 0)
            {
                return false;
            }

            int code = Nibble(text[pos--]);
            int sides = code & 0b11;
            if (stack.Count > 0)
            {
                Frame top = stack.Peek();
                current = top.Children[top.Next];
            }

            if (sides != 0)
            {
                if ((code >> 2) == 3 && sides != 3)
                {
                    return false;
                }

                int special = sides == 3 ? 0 : code >> 2;
                stack.Push(new Frame(geometry ? Split(current!, sides, special) : new PaintPoint[sides + 1][]));
                continue;
            }

            int state = code >> 2;
            if (state == 3 && !LeafState(text, ref pos, out state))
            {
                return false;
            }

            if (geometry)
            {
                leaves!.Add(new PaintFacet(state, current![0], current[1], current[2]));
            }

            // 叶已取：回到最近一个还有子未读的分割结点；全部读完即结束（串中多余的码不读）。
            while (stack.Count > 0)
            {
                Frame top = stack.Peek();
                top.Next--;
                if (top.Next >= 0)
                {
                    break;
                }

                stack.Pop();
            }

            if (stack.Count == 0)
            {
                return true;
            }
        }
    }

    /// <summary>按原版细分一个三角形〔<c>TriangleSelector.cpp</c> <c>perform_split</c>〕：顶点自特殊边起轮换为 v0、v1、v2，新点为边中点。</summary>
    private static PaintPoint[][] Split(PaintPoint[] t, int sides, int special)
    {
        PaintPoint v0 = t[special], v1 = t[(special + 1) % 3], v2 = t[(special + 2) % 3];
        switch (sides)
        {
            case 1:
            {
                PaintPoint m = PaintPoint.Mid(v2, v1);
                return [[v0, v1, m], [m, v2, v0]];
            }

            case 2:
            {
                PaintPoint m01 = PaintPoint.Mid(v1, v0);
                PaintPoint m02 = PaintPoint.Mid(v0, v2);
                return [[v0, m01, m02], [m01, v1, m02], [v1, v2, m02]];
            }

            default:
            {
                PaintPoint m01 = PaintPoint.Mid(v1, v0);
                PaintPoint m12 = PaintPoint.Mid(v2, v1);
                PaintPoint m20 = PaintPoint.Mid(v0, v2);
                return [[v0, m01, m20], [m01, v1, m12], [m12, v2, m20], [m01, m12, m20]];
            }
        }
    }
}
