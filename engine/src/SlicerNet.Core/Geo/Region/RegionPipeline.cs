using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo.Region.Clipper;

namespace SlicerNet.Core.Geo.Region;

/// <summary>接触点集 K 的池化计算：出现在 ≥ 2 个不同环中的顶点坐标，升序无重复。全部（坐标，环号）按 (x, y, 环号) 排序后线性扫描，不用哈希容器（确定性）。</summary>
internal sealed class ContactSet
{
    private Entry[] _e = new Entry[64];
    private Entry[] _scratch = new Entry[64];
    private readonly List<Point2> _k = new();

    public ReadOnlySpan<Point2> K => System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_k);

    /// <summary>只在 K 会被用到时计算：K 只保护共线（含折返、重复）顶点不被 NormalizeRing 删除，没有这类顶点时结果与空 K 相同。精确：判定只用 Orient 与坐标相等。</summary>
    public void ComputeIfCollinear(RingBuffer rings)
    {
        ReadOnlySpan<Point2> v = rings.V;
        for (int r = 0; r < rings.RingCount; r++)
        {
            int s = rings.Start(r);
            int n = rings.Length(r);
            for (int i = 0; i < n; i++)
            {
                Point2 u = v[s + (i == 0 ? n - 1 : i - 1)], p = v[s + i], w = v[s + (i + 1 == n ? 0 : i + 1)];
                if (p == u || p == w || Predicates.Orient(u, p, w) == 0)
                {
                    Compute(rings);
                    return;
                }
            }
        }

        _k.Clear();
    }

    public void Compute(RingBuffer rings)
    {
        int n = rings.VertexCount;
        if (_e.Length < n)
        {
            _e = new Entry[n];
            _scratch = new Entry[n];
        }

        ReadOnlySpan<Point2> v = rings.V;
        for (int r = 0; r < rings.RingCount; r++)
        {
            int s = rings.Start(r);
            int len = rings.Length(r);
            for (int i = 0; i < len; i++)
            {
                _e[s + i] = new Entry(v[s + i], r);
            }
        }

        StableSort.Sort(_e.AsSpan(0, n), default(EntryComparer), _scratch.AsSpan(0, n));
        _k.Clear();
        int a = 0;
        while (a < n)
        {
            int b = a;
            bool multi = false;
            while (b < n && _e[b].P == _e[a].P)
            {
                multi |= _e[b].Ring != _e[a].Ring;
                b++;
            }

            if (multi)
            {
                _k.Add(_e[a].P);
            }

            a = b;
        }
    }

    private readonly record struct Entry(Point2 P, int Ring);

    private readonly struct EntryComparer : IComparer<Entry>
    {
        public int Compare(Entry x, Entry y)
        {
            int c = x.P.CompareTo(y.P);
            return c != 0 ? c : x.Ring.CompareTo(y.Ring);
        }
    }
}

internal sealed class FinishScratch
{
    private int[] _depthStart = new int[8];
    private Point2[] _ring = new Point2[64];

    public int[] Depth { get; private set; } = new int[16];

    public int[] Parent { get; private set; } = new int[16];

    public bool[] Keep { get; private set; } = new bool[16];

    public int[] NewIndex { get; private set; } = new int[16];

    public int[] Order { get; private set; } = new int[16];

    public int[] Depth2 { get; private set; } = new int[16];

    public int[] Parent2 { get; private set; } = new int[16];

    public void Ensure(int n)
    {
        if (n <= Depth.Length)
        {
            return;
        }

        int m = Math.Max(n, 2 * Depth.Length);
        Depth = new int[m];
        Parent = new int[m];
        Keep = new bool[m];
        NewIndex = new int[m];
        Order = new int[m];
        Depth2 = new int[m];
        Parent2 = new int[m];
    }

    public Span<int> DepthStart(int n)
    {
        if (n > _depthStart.Length)
        {
            _depthStart = new int[Math.Max(n, 2 * _depthStart.Length)];
        }

        return _depthStart.AsSpan(0, n);
    }

    public Span<Point2> RingScratch(int n)
    {
        if (n > _ring.Length)
        {
            _ring = new Point2[Math.Max(n, 2 * _ring.Length)];
        }

        return _ring.AsSpan(0, n);
    }
}

/// <summary>
/// 区域运算管线 P0–P6。闭合运算（布尔、规范化、偏置、开放折线偏置）一律走同一条管线：
/// P0 入口校验 → P1 输入规范化 / 幂等快速通道 → P2 规范局部平移 → P3 Clipper2 → 平移回全局 + 输出域检查
/// → P4a 精确缺陷检测（有缺陷：P4b 吸附 → P4c 重建 → 复核）→ P5 精确规范化 → P6 规范序。
/// 面积过滤与简化只作用于最终输出；中间规范化（偏置前并集、不同填充规则的预并集、裁剪体规范化）一律按 0。
/// </summary>
internal static class RegionPipeline
{
    private const long MaxDelta = 1L << 30;

    /// <summary>每次输出都执行 P5-6 后置检查。调试构建默认开启；测试取发布构建的值，只在精确管线专项测试里开启；发布构建默认关闭，P4 被触发时由 P4c 复核覆盖。</summary>
#if DEBUG
    internal static bool AlwaysPostCheck { get; set; } = true;
#else
    internal static bool AlwaysPostCheck { get; set; }
#endif

    // 调用方未给工作区时借用本线程的缓存工作区（工作区不含影响结果的状态，新建与复用输出逐字节相同），免去每次调用新建库实例与缓冲。
    // 管线内不回调调用方代码，正常不会重入；仍以占用标志兜底，占用时临时新建。
    [ThreadStatic]
    private static GeoWorkspace? t_fallback;

    [ThreadStatic]
    private static bool t_fallbackBusy;

    internal static GeoWorkspace RentFallback(out bool pooled)
    {
        if (t_fallbackBusy)
        {
            pooled = false;
            return new GeoWorkspace();
        }

        t_fallbackBusy = true;
        pooled = true;
        GeoWorkspace ws = t_fallback ??= new GeoWorkspace();
        ws.Diagnostics.Reset();
        return ws;
    }

    internal static void ReturnFallback(bool pooled)
    {
        if (pooled)
        {
            t_fallbackBusy = false;
        }
    }

    // ---- 闭合运算 ----

    public static PolygonSet Closed(RegionRequest req, RingInput subject, RingInput clip, bool wantTree, out PolygonTree? tree)
    {
        if (req.Options.Workspace is null)
        {
            GeoWorkspace own = RentFallback(out bool pooled);
            try
            {
                return ClosedCore(req with { Options = req.Options with { Workspace = own } }, subject, clip, wantTree, out tree);
            }
            finally
            {
                ReturnFallback(pooled);
            }
        }

        return ClosedCore(req, subject, clip, wantTree, out tree);
    }

    private static PolygonSet ClosedCore(RegionRequest req, RingInput subject, RingInput clip, bool wantTree, out PolygonTree? tree)
    {
        RegionOptions o = req.Options;
        GeoWorkspace ws = o.Workspace!;
        CancellationToken ct = o.CancellationToken;

        // P0 入口校验：参数 → 坐标 → 取消。
        ValidateParameters(req);
        ValidateDomain(subject, "subject");
        if (!clip.IsDefault)
        {
            ValidateDomain(clip, "clip");
        }

        ct.ThrowIfCancellationRequested();

        if (req.Op == RegionOpKind.Offset && req.Delta == 0)
        {
            // 零距离偏置：不调用库，等价于 Normalize。
            req = req with { Op = RegionOpKind.Normalize, FillSubject = FillRule.NonZero };
        }

        bool single = req.Op == RegionOpKind.Normalize || (req.Op == RegionOpKind.Union && clip.IsDefault);

        // P1 幂等快速通道。
        if (single && subject.Set is { } set && req.FillSubject != FillRule.Negative && FastPath(set, o, ws, req, subject, ct))
        {
            ws.Diagnostics.FastPathCount++;
            tree = wantTree ? PolygonTree.Build(set) : null;
            return set;
        }

        if (req.Op == RegionOpKind.Offset)
        {
            // 未声明规范化的输入先在管线内做一次单组 NonZero 并集（中间结果：不过滤、不简化）。
            if (o.AssumeCanonical)
            {
                LoadRaw(subject, ws.A);
            }
            else
            {
                PolygonSet basis = Closed(
                    req with { Op = RegionOpKind.Normalize, FillSubject = FillRule.NonZero, Options = o.Intermediate() with { Workspace = ws } },
                    subject, default, false, out _);
                LoadSet(basis, ws.A);
            }

            if (ws.A.RingCount == 0)
            {
                tree = wantTree ? PolygonTree.Empty : null;
                return PolygonSet.Empty;
            }

            // P3：闭合区域的原始偏置曲线由本模块构造（含平坦连接规则），库只做 Positive 规则的单组并集。
            long ad = Math.Abs(req.Delta);
            double arc = ArcFor(req, ad, ws);
            RawOffsetCurve.Build(ws.A, req.Delta, req.Join, req.MiterLimit, arc, ws.C);
            ws.Observer?.OnStage(RegionStage.Input, ws.C);
            Point2 origin = Origin(ws.C, null, 2);
            ClipperAdapter.Boolean(ws.Clipper, BooleanOp.Union, FillRule.Positive, ws.C, null, origin, false, ws.B, offset: true);
        }
        else
        {
            bool two = !clip.IsDefault && req.Op != RegionOpKind.Normalize;
            FillRule fill = req.FillSubject;
            if (two && req.FillSubject != req.FillClip)
            {
                // 主体与裁剪体的填充规则不同：先各自做一次单组并集（中间结果），再以 NonZero 做双组运算。
                RegionOptions mid = o.Intermediate() with { Workspace = ws };
                PolygonSet s = Closed(req with { Op = RegionOpKind.Normalize, Options = mid }, subject, default, false, out _);
                PolygonSet c = Closed(req with { Op = RegionOpKind.Normalize, FillSubject = req.FillClip, Options = mid }, clip, default, false, out _);
                LoadSet(s, ws.A);
                LoadSet(c, ws.Clip);
                fill = FillRule.NonZero;
            }
            else if (o.AssumeCanonical)
            {
                LoadRaw(subject, ws.A);
                ws.Clip.Clear();
                if (two)
                {
                    LoadRaw(clip, ws.Clip);
                }
            }
            else
            {
                NormalizeInput(subject, two ? clip : default, ws);

                // P1 简单输入直通：单组并集 / 规范化的输入经规范化后已严格简单、方向与深度一致时，卷绕数只取 0 或 1，
                // NonZero / EvenOdd / Positive 的结果就是输入本身，不经库（库会删除 1–2 nm² 的极小环）。之后照常走 P5–P6。
                if (single && req.FillSubject != FillRule.Negative && ws.A.RingCount > 0
                    && !Detect(ws, ws.A, "P1", req, subject, clip, default, ct, out _) && ws.Tree.Build(ws.A, ct) is null)
                {
                    ws.B.CopyFrom(ws.A);
                    ws.Diagnostics.SimpleInputCount++;
                    return Finish(req, ws, subject, clip, wantTree, out tree, default, knownSimple: true);
                }
            }

            if (ws.A.RingCount == 0 && (!two || ws.Clip.RingCount == 0))
            {
                tree = wantTree ? PolygonTree.Empty : null;
                return PolygonSet.Empty;
            }

            ws.Observer?.OnStage(RegionStage.Input, ws.A);
            Point2 origin = Origin(ws.A, two ? ws.Clip : null, 2);
            BooleanOp op = req.Op switch
            {
                RegionOpKind.Intersection => BooleanOp.Intersection,
                RegionOpKind.Difference => BooleanOp.Difference,
                RegionOpKind.Xor => BooleanOp.Xor,
                _ => BooleanOp.Union,
            };
            bool preserve = ws.PreserveCollinearOverride ?? false;
            ClipperAdapter.Boolean(ws.Clipper, op, fill, ws.A, two ? ws.Clip : null, origin, preserve, ws.B);
        }

        return Finish(req, ws, subject, clip, wantTree, out tree);
    }

    // ---- 开放折线偏置 ----

    public static PolygonSet OffsetPolylines(RegionRequest req, PolylineInput lines, bool wantTree, out PolygonTree? tree)
    {
        if (req.Options.Workspace is null)
        {
            GeoWorkspace own = RentFallback(out bool pooled);
            try
            {
                return OffsetPolylinesCore(req with { Options = req.Options with { Workspace = own } }, lines, wantTree, out tree);
            }
            finally
            {
                ReturnFallback(pooled);
            }
        }

        return OffsetPolylinesCore(req, lines, wantTree, out tree);
    }

    private static PolygonSet OffsetPolylinesCore(RegionRequest req, PolylineInput lines, bool wantTree, out PolygonTree? tree)
    {
        RegionOptions o = req.Options;
        GeoWorkspace ws = o.Workspace!;
        ValidateParameters(req);
        ValidateLines(lines, "subject");
        o.CancellationToken.ThrowIfCancellationRequested();

        ws.A.Clear();
        for (int i = 0; i < lines.Count; i++)
        {
            if (!ws.A.AddRing(lines.Line(i), 2, closed: false))
            {
                ws.Diagnostics.DroppedPolylineCount++; // 丢弃并计数，不是前置条件错误
            }
        }

        if (ws.A.RingCount == 0)
        {
            tree = wantTree ? PolygonTree.Empty : null;
            return PolygonSet.Empty;
        }

        // 本模块构造片段、库只做 Positive 规则的单组并集（与闭合区域同一路径；不调用库的 ClipperOffset）。
        long ad = Math.Abs(req.Delta);
        double arc = ArcFor(req, ad, ws);
        PolylineOffsetCurve.Build(ws.A, req.Delta, req.End, req.Join, req.MiterLimit, arc, req.ArcSide, ws.C);
        if (ws.C.RingCount == 0)
        {
            tree = wantTree ? PolygonTree.Empty : null;
            return PolygonSet.Empty;
        }

        Point2 origin = Origin(ws.C, null, 2);
        ClipperAdapter.Boolean(ws.Clipper, BooleanOp.Union, FillRule.Positive, ws.C, null, origin, false, ws.B, offset: true);
        return Finish(req, ws, default, default, wantTree, out tree, lines);
    }

    // ---- 开放折线裁剪 ----

    public static PolylineSet ClipPolylines(RegionRequest req, PolylineInput lines, RingInput clip)
    {
        if (req.Options.Workspace is null)
        {
            GeoWorkspace own = RentFallback(out bool pooled);
            try
            {
                return ClipPolylinesCore(req with { Options = req.Options with { Workspace = own } }, lines, clip);
            }
            finally
            {
                ReturnFallback(pooled);
            }
        }

        return ClipPolylinesCore(req, lines, clip);
    }

    private static PolylineSet ClipPolylinesCore(RegionRequest req, PolylineInput lines, RingInput clip)
    {
        RegionOptions o = req.Options;
        GeoWorkspace ws = o.Workspace!;
        ValidateParameters(req);
        ValidateLines(lines, "subject");
        ValidateDomain(clip, "clip");
        o.CancellationToken.ThrowIfCancellationRequested();

        // 裁剪体先经闭合管线规范化（中间结果：不过滤、不简化）。
        PolygonSet region = o.AssumeCanonical && clip.Set is { } given
            ? given
            : Closed(req with { Op = RegionOpKind.Normalize, FillSubject = req.FillClip, Options = o.Intermediate() with { Workspace = ws } },
                clip, default, false, out _);
        LoadSet(region, ws.C);
        PolylineSet clipped = ws.Open.Run(ws.C, lines, req.Keep, o.CancellationToken, out int dropped);
        ws.Diagnostics.DroppedPolylineCount += dropped;
        return clipped;
    }

    // ---- P4–P6 ----

    private static PolygonSet Finish(RegionRequest req, GeoWorkspace ws, RingInput subject, RingInput clip, bool wantTree,
        out PolygonTree? tree, PolylineInput lines = default, bool knownSimple = false)
    {
        CancellationToken ct = req.Options.CancellationToken;
        ws.Observer?.OnStage(RegionStage.Library, ws.B);

        // P4a
        RingBuffer cur = ws.B;
        bool triggered = false;
        if (!knownSimple && Detect(ws, cur, "P4a", req, subject, clip, lines, ct, out _))
        {
            Repair(req, ws, cur, ws.A, subject, clip, lines);
            cur = ws.A;
            triggered = true;
        }

        ws.Observer?.OnStage(RegionStage.Detect, cur);
        ct.ThrowIfCancellationRequested();

        // P5-1 删除零面积环。
        RemoveZeroArea(cur, ws.C);

        // P5-2 孔洞树；D-N 未触发 P4 时回到 P4b（P4 仍只执行一次）。
        Defect? dn = ws.Tree.Build(ws.C, ct);
        if (dn is { } nesting)
        {
            if (triggered)
            {
                throw Internal("P4c-recheck", nesting, req, subject, clip, lines);
            }

            Repair(req, ws, ws.C, ws.A, subject, clip, lines);
            RemoveZeroArea(ws.A, ws.C);
            if (ws.Tree.Build(ws.C, ct) is { } again)
            {
                throw Internal("P4c-recheck", again, req, subject, clip, lines);
            }
        }

        ct.ThrowIfCancellationRequested();

        // P5-3 面积过滤（树上，删除节点连带子树）：C → A。
        int n = ws.C.RingCount;
        FinishScratch sc = ws.Finish;
        sc.Ensure(n);
        Span<int> depth = sc.Depth.AsSpan(0, n);
        Span<int> parent = sc.Parent.AsSpan(0, n);
        Span<bool> keep = sc.Keep.AsSpan(0, n);
        ws.Tree.Depth[..n].CopyTo(depth);
        ws.Tree.Parent[..n].CopyTo(parent);
        long minOuter = req.Options.MinArea;
        long minHole = req.Options.EffectiveMinHoleArea;
        foreach (int r in ByDepth(depth, sc))
        {
            bool parentKept = parent[r] < 0 || keep[parent[r]];
            Int128 a2 = Int128.Abs(ws.Tree.Area2[r]);
            long threshold = (depth[r] & 1) == 0 ? minOuter : minHole;
            keep[r] = parentKept && a2 >= 2 * (Int128)threshold;
        }

        Span<int> newIndex = sc.NewIndex.AsSpan(0, n);
        ws.A.Clear();
        int kept = 0;
        for (int r = 0; r < n; r++)
        {
            if (keep[r])
            {
                newIndex[r] = kept++;
                ws.A.AddRing(ws.C.Ring(r));
            }
            else
            {
                newIndex[r] = -1;
            }
        }

        Span<int> depth2 = sc.Depth2.AsSpan(0, kept);
        Span<int> parent2 = sc.Parent2.AsSpan(0, kept);
        for (int r = 0; r < n; r++)
        {
            if (keep[r])
            {
                depth2[newIndex[r]] = depth[r];
                parent2[newIndex[r]] = parent[r] < 0 ? -1 : newIndex[parent[r]];
            }
        }

        // P5-4 K 与共线点删除：A → C。简化（t &gt; 0）需要完整的 K；否则只在存在共线顶点时计算。
        if (req.Options.SimplifyTolerance > 0)
        {
            ws.Contacts.Compute(ws.A);
        }
        else
        {
            ws.Contacts.ComputeIfCollinear(ws.A);
        }

        ws.C.Clear();
        Span<Point2> tmp = kept == 0 ? [] : sc.RingScratch(MaxRing(ws.A));
        for (int r = 0; r < kept; r++)
        {
            ReadOnlySpan<Point2> ring = ws.A.Ring(r);
            Span<Point2> work = tmp[..ring.Length];
            ring.CopyTo(work);
            int len = Canonical.NormalizeRing(work, knownSimple: true, ws.Contacts.K);
            if (len == 0 || !ws.C.AddRing(work[..len]))
            {
                throw Internal("P5-normalize", new Defect(DefectKind.Overlap, RationalPoint.Of(ring[0]), r, 0, r, 0), req, subject, clip, lines);
            }
        }

        cur = ws.C;

        // P5-5 精确简化。
        long t = req.Options.SimplifyTolerance;
        if (t > 0 && kept > 0)
        {
            ws.Simplifier.Run(ws.C, ws.Contacts.K, t, dryRun: false, ws.A, ct, out int keptCandidates);
            ws.Diagnostics.SimplifyKeptCount += keptCandidates;
            cur = ws.A;
        }

        ws.Observer?.OnStage(RegionStage.Normalize, cur);

        // P6 规范序。
        var rings = new Point2[kept][];
        for (int r = 0; r < kept; r++)
        {
            Point2[] arr = cur.Ring(r).ToArray();
            Canonical.Canonicalize(arr, (depth2[r] & 1) == 0 ? RingRole.Outer : RingRole.Hole);
            rings[r] = arr;
        }

        if (AlwaysPostCheck)
        {
            PostCheck(rings, depth2, ws, req, subject, clip, lines);
        }

        PolygonSet result = Build(rings, depth2, parent2, req.Options);
        tree = null;
        if (wantTree)
        {
            var area = new Int128[kept];
            for (int r = 0; r < kept; r++)
            {
                area[r] = Predicates.SignedArea2(rings[r]);
            }

            tree = PolygonTree.FromStructure(rings, parent2, depth2, area);
        }

        ws.Observer?.OnStage(RegionStage.Output, cur);
        return result;
    }

    private static int MaxRing(RingBuffer rings)
    {
        int m = 0;
        for (int r = 0; r < rings.RingCount; r++)
        {
            m = Math.Max(m, rings.Length(r));
        }

        return m;
    }

    // 按深度升序的稳定次序（等价于按深度的稳定排序）：计数排序，深度相同者保持环号升序。
    private static ReadOnlySpan<int> ByDepth(ReadOnlySpan<int> depth, FinishScratch sc)
    {
        int n = depth.Length;
        int max = 0;
        for (int i = 0; i < n; i++)
        {
            max = Math.Max(max, depth[i]);
        }

        Span<int> start = sc.DepthStart(max + 2);
        start.Clear();
        for (int i = 0; i < n; i++)
        {
            start[depth[i] + 1]++;
        }

        for (int d = 1; d < start.Length; d++)
        {
            start[d] += start[d - 1];
        }

        Span<int> order = sc.Order.AsSpan(0, n);
        for (int i = 0; i < n; i++)
        {
            order[start[depth[i]]++] = i;
        }

        return order;
    }

    private static PolygonSet Build(Point2[][] rings, ReadOnlySpan<int> depth, ReadOnlySpan<int> parent, RegionOptions o)
    {
        int n = rings.Length;
        var holes = new List<Point2[]>?[n];
        for (int r = 0; r < n; r++)
        {
            if ((depth[r] & 1) == 1)
            {
                (holes[parent[r]] ??= new List<Point2[]>()).Add(rings[r]);
            }
        }

        var polygons = new List<Polygon>();
        for (int r = 0; r < n; r++)
        {
            if ((depth[r] & 1) == 0)
            {
                Point2[][] hs = holes[r] is { } list ? [.. list] : [];
                StableSort.Sort(hs, RingArrayComparer.Instance);
                polygons.Add(Polygon.CreateTrusted(rings[r], hs));
            }
        }

        Polygon[] sorted = [.. polygons];
        StableSort.Sort(sorted, Comparer<Polygon>.Create(Polygon.Compare));
        return PolygonSet.CreateTrusted(sorted, new PipelineStamp(o.MinArea, o.EffectiveMinHoleArea, o.SimplifyTolerance));
    }

    private static void Repair(RegionRequest req, GeoWorkspace ws, RingBuffer src, RingBuffer dst, RingInput subject, RingInput clip, PolylineInput lines)
    {
        CancellationToken ct = req.Options.CancellationToken;
        ws.Diagnostics.RepairCount++;
        ws.Snap.Run(src, ct);
        try
        {
            ws.Rebuild.Run(ws.Snap.From, ws.Snap.To, dst, ct);
        }
        catch (InvariantViolationException ex)
        {
            throw Internal(ex.Stage + "-recheck", ex.Defect, req, subject, clip, lines);
        }

        ws.AfterRebuildFault?.Invoke(dst);
        ws.Observer?.OnStage(RegionStage.Repair, dst);
        if (Detect(ws, dst, "P4c-recheck", req, subject, clip, lines, ct, out Defect d))
        {
            throw Internal("P4c-recheck", d, req, subject, clip, lines);
        }
    }

    // 缺陷检测的唯一入口：检测器的内部错误（前置条件不满足、扫描器内部检查点）在任何阶段都报 E-GEO-INTERNAL，消息为"阶段-scan 种类"，不当作缺陷进入修复。
    private static bool Detect(GeoWorkspace ws, RingBuffer rings, string stage, in RegionRequest req, RingInput subject, RingInput clip, PolylineInput lines, CancellationToken ct, out Defect defect)
    {
        try
        {
            return ws.Scanner.TryFindFirstDefect(rings, ct, out defect);
        }
        catch (InvariantViolationException ex)
        {
            throw Internal(stage + "-" + ex.Stage, ex.Defect, req, subject, clip, lines, ex.Kind);
        }
    }

    private static void RemoveZeroArea(RingBuffer src, RingBuffer dst)
    {
        dst.Clear();
        for (int r = 0; r < src.RingCount; r++)
        {
            ReadOnlySpan<Point2> ring = src.Ring(r);
            if (Predicates.SignedArea2(ring) != Int128.Zero)
            {
                dst.AddRing(ring);
            }
        }
    }

    // P5-6 后置检查：DefectScanner 全检查、未拆分接触、K 外的共线点、方向与深度一致。
    private static void PostCheck(Point2[][] rings, ReadOnlySpan<int> depth, GeoWorkspace ws, RegionRequest req, RingInput subject, RingInput clip, PolylineInput lines)
    {
        var buf = new RingBuffer();
        foreach (Point2[] r in rings)
        {
            buf.AddRing(r);
        }

        if (buf.RingCount != rings.Length)
        {
            throw Internal("P5-postcheck", new Defect(DefectKind.Overlap, default, -1, -1, -1, -1), req, subject, clip, lines);
        }

        if (Detect(ws, buf, "P5-postcheck", req, subject, clip, lines, CancellationToken.None, out Defect d))
        {
            throw Internal("P5-postcheck", d, req, subject, clip, lines);
        }

        if (Canonical.HasUnsplitContact(rings))
        {
            throw Internal("P5-postcheck", new Defect(DefectKind.TJunction, default, -1, -1, -1, -1), req, subject, clip, lines);
        }

        Point2[] k = Canonical.ContactPoints(rings);
        for (int r = 0; r < rings.Length; r++)
        {
            if (!Canonical.IsCanonicalRing(rings[r], (depth[r] & 1) == 0 ? RingRole.Outer : RingRole.Hole, k))
            {
                throw Internal("P5-postcheck", new Defect(DefectKind.Nesting, RationalPoint.Of(rings[r][0]), r, -1, -1, -1), req, subject, clip, lines, "K-collinear");
            }
        }
    }

    // ---- P1 ----

    // 幂等快速通道的完整检查；带管线标记且参数相同时直接通过。
    private static bool FastPath(PolygonSet set, RegionOptions o, GeoWorkspace ws, in RegionRequest req, RingInput subject, CancellationToken ct)
    {
        if (set.Stamp is { } stamp && stamp == new PipelineStamp(o.MinArea, o.EffectiveMinHoleArea, o.SimplifyTolerance))
        {
            return true;
        }

        if (!set.IsCanonical())
        {
            return false;
        }

        LoadSet(set, ws.C);
        if (Detect(ws, ws.C, "P1-fastpath", req, subject, default, default, ct, out _))
        {
            return false;
        }

        if (ws.Tree.Build(ws.C, ct) is not null)
        {
            return false;
        }

        // 第 3 条：自建树与 PolygonSet 的分组一致——每个孔的父节点是它所在多边形的外轮廓，外轮廓的父节点是孔或根。
        int r = 0;
        for (int i = 0; i < set.Count; i++)
        {
            Polygon p = set[i];
            int outer = r++;
            if ((ws.Tree.Depth[outer] & 1) != 0 || Int128.Abs(ws.Tree.Area2[outer]) < 2 * (Int128)o.MinArea)
            {
                return false;
            }

            for (int h = 0; h < p.HoleCount; h++)
            {
                int hole = r++;
                if (ws.Tree.Parent[hole] != outer || Int128.Abs(ws.Tree.Area2[hole]) < 2 * (Int128)o.EffectiveMinHoleArea)
                {
                    return false;
                }
            }
        }

        // 第 5 条：简化在该集合上不删除任何顶点（使"简化到不动点"与快速通道一致）。
        if (o.SimplifyTolerance > 0)
        {
            ws.Contacts.Compute(ws.C);
            if (ws.Simplifier.Run(ws.C, ws.Contacts.K, o.SimplifyTolerance, dryRun: true, ws.A, ct, out _) > 0)
            {
                return false;
            }
        }

        return true;
    }

    // 输入规范化（未声明 AssumeCanonical）：K₀ 取全部操作数的原始环；逐环删除相邻重复点与非接触的共线冗余点；丢弃顶点数 &lt; 3 与全部顶点共线的环。主体写入 A，裁剪体写入 Clip。
    private static void NormalizeInput(RingInput subject, RingInput clip, GeoWorkspace ws)
    {
        RingBuffer raw = ws.C;
        raw.Clear();
        int subjectCount = AddRaw(subject, raw);
        if (!clip.IsDefault)
        {
            AddRaw(clip, raw);
        }

        ws.Contacts.ComputeIfCollinear(raw);
        ReadOnlySpan<Point2> k0 = ws.Contacts.K;
        ws.A.Clear();
        ws.Clip.Clear();
        for (int r = 0; r < raw.RingCount; r++)
        {
            RingBuffer target = r < subjectCount ? ws.A : ws.Clip;
            if (!target.AddRing(raw.Ring(r)))
            {
                continue;
            }

            Span<Point2> ring = target.RingMutable(target.RingCount - 1);
            int len = Canonical.NormalizeRing(ring, knownSimple: false, k0);
            if (len > 0 && AllCollinear(ring[..len]))
            {
                len = 0;
            }

            target.TruncateLast(len);
        }
    }

    // 对任意 i，Orient(v₀, v_k, v_i) = 0，v_k 为第一个不等于 v₀ 的顶点。
    private static bool AllCollinear(ReadOnlySpan<Point2> ring)
    {
        Point2 v0 = ring[0];
        int k = 1;
        while (k < ring.Length && ring[k] == v0)
        {
            k++;
        }

        if (k == ring.Length)
        {
            return true;
        }

        for (int i = k + 1; i < ring.Length; i++)
        {
            if (Predicates.Orient(v0, ring[k], ring[i]) != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static int AddRaw(RingInput input, RingBuffer target)
    {
        int count = 0;
        if (input.Set is { } set)
        {
            for (int i = 0; i < set.Count; i++)
            {
                Polygon p = set[i];
                target.AddRing(p.Outer, 1);
                count++;
                for (int h = 0; h < p.HoleCount; h++)
                {
                    target.AddRing(p.Hole(h), 1);
                    count++;
                }
            }
        }
        else if (input.Rings is { } rings)
        {
            foreach (Point2[] ring in rings)
            {
                // 保留空环与短环的位置不重要：短环在规范化时被丢弃；这里只要求主体在前、裁剪体在后。
                if (target.AddRing(ring, 1))
                {
                    count++;
                }
            }
        }

        return count;
    }

    private static void LoadRaw(RingInput input, RingBuffer target)
    {
        // AssumeCanonical 的输入也丢弃顶点数 &lt; 3 的环。相邻去重幂等，逐环一次 AddRing（下限 3）与"先以下限 1 载入、再以下限 3 复制"结果相同。
        target.Clear();
        if (input.Set is { } set)
        {
            for (int i = 0; i < set.Count; i++)
            {
                Polygon p = set[i];
                target.AddRing(p.Outer);
                for (int h = 0; h < p.HoleCount; h++)
                {
                    target.AddRing(p.Hole(h));
                }
            }
        }
        else if (input.Rings is { } rings)
        {
            foreach (Point2[] ring in rings)
            {
                target.AddRing(ring);
            }
        }
    }

    private static void LoadSet(PolygonSet set, RingBuffer target)
    {
        target.Clear();
        for (int i = 0; i < set.Count; i++)
        {
            Polygon p = set[i];
            target.AddRing(p.Outer);
            for (int h = 0; h < p.HoleCount; h++)
            {
                target.AddRing(p.Hole(h));
            }
        }
    }

    // ---- P2 ----

    // 原点 O = 全部操作数包围盒的 Min − (M, M)；M = 10·|d| + 2（布尔 M = 2）。只依赖整数参数。
    private static Point2 Origin(RingBuffer a, RingBuffer? b, long margin)
    {
        BoundingBox2 box = BoundingBox2.Of(a.V);
        if (b is not null)
        {
            BoundingBox2 other = BoundingBox2.Of(b.V);
            if (!other.IsEmpty)
            {
                box = box.Include(other.Min).Include(other.Max);
            }
        }

        return new Point2(box.Min.X - margin, box.Min.Y - margin);
    }

    private static double ArcFor(RegionRequest req, long absDelta, GeoWorkspace ws)
    {
        double t = ClipperAdapter.ClampArcTolerance(req.ArcTolerance, absDelta, out bool clamped);
        bool round = req.Join == JoinKind.Round || (req.Op == RegionOpKind.OffsetPolylines && req.End == EndKind.Round);
        if (clamped && round)
        {
            ws.Diagnostics.ArcClampCount++; // I-GEO-ARC-CLAMP：按上限截断并记录
        }

        return t;
    }

    // ---- P0 ----

    private static void ValidateParameters(in RegionRequest req)
    {
        RegionOptions o = req.Options;
        bool offset = req.Op is RegionOpKind.Offset or RegionOpKind.OffsetPolylines;
        if (offset)
        {
            if (double.IsNaN(req.MiterLimit) || req.MiterLimit < 1 || req.MiterLimit > 10)
            {
                throw Param(string.Create(CultureInfo.InvariantCulture, $"miter_limit must be in [1, 10]"));
            }

            if (req.ArcTolerance < 1)
            {
                throw Param(string.Create(CultureInfo.InvariantCulture, $"arc_tolerance {req.ArcTolerance} must be >= 1 nm"));
            }
        }

        if (o.SimplifyTolerance < 0 || o.SimplifyTolerance > 1000)
        {
            throw Param(string.Create(CultureInfo.InvariantCulture, $"simplify_tolerance {o.SimplifyTolerance} must be in [0, 1000] nm"));
        }

        if (o.MinArea < 0 || o.EffectiveMinHoleArea < 0)
        {
            throw Param(string.Create(CultureInfo.InvariantCulture, $"min_area {o.MinArea} / min_hole_area {o.EffectiveMinHoleArea} must be >= 0"));
        }

        if (offset && Math.Abs(req.Delta) > MaxDelta)
        {
            throw new GeoException(GeoErrorCode.OffsetRange, string.Create(CultureInfo.InvariantCulture,
                $"{GeoErrorCode.OffsetRange}: |delta| = {Math.Abs(req.Delta)} > 2^30 nm (S-GEO-002 3.2.8)"));
        }

        if (req.Op == RegionOpKind.OffsetPolylines && req.Delta <= 0)
        {
            throw new GeoException(GeoErrorCode.OpenDelta, string.Create(CultureInfo.InvariantCulture,
                $"{GeoErrorCode.OpenDelta}: open polyline offset requires delta > 0, got {req.Delta} (S-GEO-002 3.2.3)"));
        }
    }

    private static GeoException Param(string text) => new(GeoErrorCode.Parameter, GeoErrorCode.Parameter + ": " + text);

    private static void ValidateDomain(RingInput input, string operand)
    {
        if (input.Rings is { } rings)
        {
            for (int r = 0; r < rings.Count; r++)
            {
                Point2[] ring = rings[r] ?? throw new ArgumentException(operand + " ring " + r.ToString(CultureInfo.InvariantCulture) + " is null");
                CheckPoints(ring, operand, "ring", r);
            }
        }
    }

    private static void ValidateLines(PolylineInput lines, string operand)
    {
        for (int i = 0; i < lines.Count; i++)
        {
            CheckPoints(lines.Line(i), operand, "polyline", i);
        }
    }

    private static void CheckPoints(ReadOnlySpan<Point2> pts, string operand, string kind, int index)
    {
        for (int v = 0; v < pts.Length; v++)
        {
            if (!CoordinateDomain.Contains(pts[v]))
            {
                throw new GeoException(GeoErrorCode.Domain, string.Create(CultureInfo.InvariantCulture,
                    $"{GeoErrorCode.Domain}: {operand} {kind} {index} vertex {v} ({pts[v].X}, {pts[v].Y}) outside |x|,|y| < 2^31"));
            }
        }
    }

    // ---- E-GEO-INTERNAL ----

    private static GeoException Internal(string stage, Defect d, in RegionRequest req, RingInput subject, RingInput clip, PolylineInput lines, string? kindOverride = null)
    {
        List<Point2[]> s = Collect(subject, lines);
        List<Point2[]> c = Collect(clip, default);
        int rings = s.Count + c.Count;
        long verts = 0;
        foreach (Point2[] r in s)
        {
            verts += r.Length;
        }

        foreach (Point2[] r in c)
        {
            verts += r.Length;
        }

        string point = d.Point.Den == 0 ? "(?, ?)"
            : d.Point.IsLattice ? string.Create(CultureInfo.InvariantCulture, $"({d.Point.X}, {d.Point.Y})")
            : string.Create(CultureInfo.InvariantCulture, $"({d.Point.X}/{d.Point.Den}, {d.Point.Y}/{d.Point.Den})");
        RegionOptions o = req.Options;
        string message = string.Create(CultureInfo.InvariantCulture,
            $"{GeoErrorCode.Internal}: {stage} {kindOverride ?? d.Code} at {point} ring {d.Ring} edge {d.Edge}; op={req.Op} fill={req.FillSubject}/{req.FillClip} delta={req.Delta} join={req.Join} miter={NumberText(req.MiterLimit)} arc={req.ArcTolerance} min_area={o.MinArea} min_hole_area={o.EffectiveMinHoleArea} simplify={o.SimplifyTolerance}; input={rings} rings/{verts} vertices");
        return new GeoException(GeoErrorCode.Internal, message, GeoRepro.Encode(req, s, c));
    }

    // 消息中的 miter 限制经 NumberFormatter（精确、与区域性无关），保留 6 位小数。
    private static string NumberText(double v)
    {
        Span<byte> buf = stackalloc byte[Numerics.NumberFormatter.MaxLength];
        int n = Numerics.NumberFormatter.FormatDouble(v, 6, buf);
        return System.Text.Encoding.ASCII.GetString(buf[..n]);
    }

    private static List<Point2[]> Collect(RingInput input, PolylineInput lines)
    {
        var list = new List<Point2[]>();
        if (input.Set is { } set)
        {
            for (int i = 0; i < set.Count; i++)
            {
                list.Add(set[i].Outer.ToArray());
                for (int h = 0; h < set[i].HoleCount; h++)
                {
                    list.Add(set[i].Hole(h).ToArray());
                }
            }
        }
        else if (input.Rings is { } rings)
        {
            list.AddRange(rings);
        }

        for (int i = 0; i < lines.Count; i++)
        {
            list.Add(lines.Line(i).ToArray());
        }

        return list;
    }

    private sealed class RingArrayComparer : IComparer<Point2[]>
    {
        public static RingArrayComparer Instance { get; } = new();

        public int Compare(Point2[]? x, Point2[]? y) => Canonical.CompareRings(x, y);
    }
}
