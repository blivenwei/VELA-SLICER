using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using C2 = Clipper2Lib;

namespace SlicerNet.Core.Geo.Region.Clipper;

/// <summary>
/// 库直调后端：布尔与开放折线裁剪直接调 Clipper2，用法照原版 libslic3r〔Lix `ClipperUtils.cpp` clipper_do、_clipper /
/// clipper_do_polytree、_clipper_pl_open、PolyTreeToExPolygons〕：
/// 主体与裁剪体同一填充规则（缺省 NonZero），不保留共线点（Clipper1 缺省；Clipper2 缺省为保留，此处显式关闭），结果经孔洞树转为多边形集合，
/// 运算后不做清理、检测、修复或规范化。
/// 线程安全：库实例与缓冲都取自调用方独占的 <see cref="GeoWorkspace"/>（每单元一个；未给时为本线程的缓存工作区），不跨线程共享；
/// 输入输出路径缓冲 Clear() 后复用，热循环里只新建结果数组本身。
/// </summary>
internal static class LibraryBackend
{
    private static long s_fallbacks;

    private static long s_suspectHoles;

    /// <summary>库执行失败、单次退回精确管线的累计次数（诊断，不进入输出）。</summary>
    internal static long FallbackCount => Interlocked.Read(ref s_fallbacks);

    /// <summary>PolyClipping 问题 #15 的诊断计数（只计数、报告，不纠正）：孔洞树中的孔节点，其库输出环的卷绕与父外轮廓相同（#15 中被当作孔的多边形是正卷绕、与父同向）。写入 build_info.json 的
    /// <c>geo_suspect_holes</c>（大于 0 时）。</summary>
    internal static long SuspectHoleCount => Interlocked.Read(ref s_suspectHoles);

    /// <summary>并、规范化、交、差、异或（偏置不经此处）。</summary>
    public static PolygonSet Closed(RegionRequest req, RingInput subject, RingInput clip, bool wantTree, out PolygonTree? tree, GeoWorkspace ws)
    {
        RegionOptions o = req.Options;
        o.CancellationToken.ThrowIfCancellationRequested();
        ClipperState st = ws.Clipper;
        bool two = !clip.IsDefault && req.Op != RegionOpKind.Normalize; // 双组并集（Boolean(Union, s, c)）也要加裁剪体
        FillRule fill = req.FillSubject;
        RingInput s = subject;
        RingInput c = clip;
        if (two && req.FillSubject != req.FillClip)
        {
            // 两组填充规则不同（原版没有这种调用）：各自按自己的规则先并，再以 NonZero 运算。预并集是中间结果：不做面积过滤。
            RegionOptions mid = o.Intermediate() with { Workspace = o.Workspace };
            s = RingInput.FromSet(Closed(req with { Op = RegionOpKind.Union, FillClip = req.FillSubject, Options = mid }, subject, default, false, out _, ws));
            c = RingInput.FromSet(Closed(req with { Op = RegionOpKind.Union, FillSubject = req.FillClip, FillClip = req.FillClip, Options = mid }, clip, default, false, out _, ws));
            fill = FillRule.NonZero;
        }

        st.ResetPaths();
        Load(st, s, st.Subject);
        if (two)
        {
            Load(st, c, st.ClipPaths);
        }

        if (st.Subject.Count == 0 && (req.Op is RegionOpKind.Intersection or RegionOpKind.Difference || st.ClipPaths.Count == 0))
        {
            tree = wantTree ? PolygonTree.Empty : null;
            return PolygonSet.Empty; // 空主体：交 / 差为空；并 / 异或在裁剪体非空时交给库
        }

        C2.ClipType type = req.Op switch
        {
            RegionOpKind.Intersection => C2.ClipType.Intersection,
            RegionOpKind.Difference => C2.ClipType.Difference,
            RegionOpKind.Xor => C2.ClipType.Xor,
            _ => C2.ClipType.Union,
        };
        bool ok;
        if (NativeClipper.Enabled)
        {
            ok = NativeClipper.BooleanTree(type, Map(fill), st.Subject, two && st.ClipPaths.Count > 0 ? st.ClipPaths : null, st.Tree, st.Native)
                && !ClipperAdapter.TestForceFailure.Value;
        }
        else
        {
            C2.Clipper64 lib = st.Boolean;
            lib.Clear();
            lib.PreserveCollinear = false;
            lib.ReverseSolution = false;
            lib.AddSubject(st.Subject);
            if (two && st.ClipPaths.Count > 0)
            {
                lib.AddClip(st.ClipPaths);
            }

            st.Tree.Clear();
            ok = lib.Execute(type, Map(fill), st.Tree) && !ClipperAdapter.TestForceFailure.Value;
            lib.Clear();
        }

        if (!ok)
        {
            Interlocked.Increment(ref s_fallbacks);
            return RegionPipeline.Closed(req with { Options = o with { AssumeCanonical = false } }, subject, clip, wantTree, out tree);
        }

        return FromTree(st, o, wantTree, out tree);
    }

    /// <summary>
    /// 闭合区域偏置（δ ≠ 0）〔原版 `ClipperUtils.cpp` offset_ex：外轮廓 +δ、各孔 −δ 后合并〕。这里把全部环按方向（外轮廓逆时针、孔顺时针）
    /// 一次交给 ClipperOffset（EndType.Polygon），库按方向定偏置方向、末尾以 Positive 规则合并，几何上与原版逐环偏置再合并相同、只调一次库
    /// （前提是各环方向与原环一致：抽稀翻转的环倒回原方向，见 <see cref="AddDecimated"/>）。
    /// 连接：Miter（MiterLimit 为 δ 的倍数，同原版）、Square、Round（ArcTolerance 为弦高上限，nm）。不先求并（原版不求）。
    /// </summary>
    public static PolygonSet Offset(RegionRequest req, RingInput subject, bool wantTree, out PolygonTree? tree, GeoWorkspace ws)
    {
        RegionOptions o = req.Options;
        o.CancellationToken.ThrowIfCancellationRequested();
        ClipperState st = ws.Clipper;
        st.ResetPaths();
        double shortest = ShortestEdge(req.Delta);
        if (subject.Set is { } set)
        {
            for (int i = 0; i < set.Count; i++)
            {
                // 抽稀后面积为 0 的环〔照上游 OrcaSlicer 2.5.2 `ClipperUtils.cpp` c2_offset_expolygons 509–525〕：库会把零宽细条在 180° 折返处补方角、
                // 绕成正向小环，内缩反而外胀（D-FIL-005）。外轮廓面积为 0：内缩时整块去掉，外扩时保留但不带孔；孔面积为 0 一律去掉。
                // 外轮廓抽稀后不足 3 点时连同其孔一并跳过（上游同句 continue）。
                Polygon p = set[i];
                if (!AddDecimated(st, p.Outer, closed: true, shortest, keepOrientation: true))
                {
                    continue;
                }

                if (C2.Clipper.Area(st.Subject[^1]) == 0)
                {
                    if (req.Delta < 0)
                    {
                        st.Subject.RemoveAt(st.Subject.Count - 1);
                    }

                    continue;
                }

                for (int h = 0; h < p.HoleCount; h++)
                {
                    if (AddDecimated(st, p.Hole(h), closed: true, shortest, keepOrientation: true) && C2.Clipper.Area(st.Subject[^1]) == 0)
                    {
                        st.Subject.RemoveAt(st.Subject.Count - 1);
                    }
                }
            }
        }
        else if (subject.Rings is { } rings)
        {
            foreach (Point2[] ring in rings)
            {
                AddDecimated(st, ring, closed: true, shortest, keepOrientation: true);
            }
        }

        if (st.Subject.Count == 0)
        {
            tree = wantTree ? PolygonTree.Empty : null;
            return PolygonSet.Empty;
        }

        double arc = ClampArc(req.ArcTolerance, req.Delta);
        if (NativeClipper.Enabled)
        {
            if (!NativeClipper.OffsetTree(Join(req.Join), C2.EndType.Polygon, req.Delta, req.MiterLimit, arc, st.Subject, st.Tree, st.Native))
            {
                // 原生单次调用返回错误码：该次退回精确后端并计数。
                Interlocked.Increment(ref s_fallbacks);
                return RegionPipeline.Closed(req with { Options = o with { AssumeCanonical = false } }, subject, default, wantTree, out tree);
            }
        }
        else
        {
            C2.ClipperOffset off = Prepared(st, req, arc);
            off.AddPaths(st.Subject, Join(req.Join), C2.EndType.Polygon);
            st.Tree.Clear();
            off.Execute(req.Delta, st.Tree);
            off.Clear();
        }

        if (req.Join == JoinKind.Round)
        {
            FlattenTree(st.Tree, FlatTolerance(arc));
        }

        return FromTree(st, o, wantTree, out tree);
    }

    /// <summary>
    /// 开放折线偏置〔原版 offset(Polylines)：raw offset 后求并；端点 Butt / Square / Round，Joined 为首尾相连按闭合处理〕。
    /// 圆弧逼近方向（ArcSide，调用方的安全口径）：库的圆弧顶点在半径 δ 的圆上、弦高 ≤ ArcTolerance。内接取 δ − 1（顶点取整外移 &lt; √2/2 nm），
    /// 外接取 δ + ArcTolerance + 1，使结果分别 ⊆ / ⊇ 真 折线 ⊕ δ。
    /// </summary>
    public static PolygonSet OffsetPolylines(RegionRequest req, PolylineInput lines, bool wantTree, out PolygonTree? tree, GeoWorkspace ws)
    {
        RegionOptions o = req.Options;
        o.CancellationToken.ThrowIfCancellationRequested();
        ClipperState st = ws.Clipper;
        st.ResetPaths();
        int droppedBefore = ws.Diagnostics.DroppedPolylineCount;
        for (int i = 0; i < lines.Count; i++)
        {
            ReadOnlySpan<Point2> line = lines.Line(i);
            if (line.Length < 2 || AllSame(line))
            {
                ws.Diagnostics.DroppedPolylineCount++; // 退化折线丢弃并计数（同精确后端）
                continue;
            }

            // 带圆弧方向（安全口径）的缓冲不抽稀：抽稀会丢短段与端点，破坏内接 / 外接的包含关系。
            double shortest = req.ArcSide == ArcSide.Unspecified ? ShortestEdge(req.Delta) : 0;
            AddDecimated(st, line, closed: req.End == EndKind.Joined, shortest, minPoints: 2);
        }

        if (st.Subject.Count == 0)
        {
            tree = wantTree ? PolygonTree.Empty : null;
            return PolygonSet.Empty;
        }

        bool round = req.Join == JoinKind.Round || req.End == EndKind.Round;
        double arc = ClampArc(req.ArcTolerance, req.Delta);
        long flat = round ? FlatTolerance(arc) : 0;
        double delta = req.ArcSide switch
        {
            ArcSide.Inscribed => req.Delta - 1 - flat,
            ArcSide.Circumscribed => req.Delta + arc + 1 + flat,
            _ => req.Delta,
        };
        if (delta <= 0)
        {
            // 内接让出余量后半径非正：真缓冲内取不出保守的子集，返回空（库会按 |δ| 外扩，反而越界）。
            tree = wantTree ? PolygonTree.Empty : null;
            return PolygonSet.Empty;
        }

        C2.EndType endType = req.End switch
        {
            EndKind.Butt => C2.EndType.Butt,
            EndKind.Square => C2.EndType.Square,
            EndKind.Round => C2.EndType.Round,
            _ => C2.EndType.Joined,
        };
        double openArc = ClampArc(req.ArcTolerance, (long)delta);
        if (NativeClipper.Enabled)
        {
            if (!NativeClipper.OffsetTree(Join(req.Join), endType, delta, req.MiterLimit, openArc, st.Subject, st.Tree, st.Native))
            {
                Interlocked.Increment(ref s_fallbacks); // 同上
                ws.Diagnostics.DroppedPolylineCount = droppedBefore; // 精确后端重新处理原始折线、自行计退化折线，不重复计
                return RegionPipeline.OffsetPolylines(req with { Options = o with { AssumeCanonical = false } }, lines, wantTree, out tree);
            }
        }
        else
        {
            C2.ClipperOffset off = Prepared(st, req, openArc);
            off.AddPaths(st.Subject, Join(req.Join), endType);
            st.Tree.Clear();
            off.Execute(delta, st.Tree);
            off.Clear();
        }
        if (round)
        {
            FlattenTree(st.Tree, flat);
        }

        return FromTree(st, o, wantTree, out tree);
    }

    /// <summary>圆角结果的平坦化容差：ArcTolerance / 4，至少 1 nm。</summary>
    private static long FlatTolerance(double arcTolerance) => Math.Max(1, (long)(arcTolerance / 4));

    /// <summary>
    /// 圆角连接结果的平坦化：库在每个近乎平直的凸顶点上也按圆角出两个点（相距 δ·转角，微米级），中间点到前后连线的距离只有约 δ·转角²/2。
    /// 单遍删去到"上一保留点—下一点"线段距离 ≤ <paramref name="tol"/> 的顶点（精确后端的平坦连接规则在这里的对应做法）。
    /// 边界移动 ≤ tol，在偏置本身的弦高容差之内；开放偏置的内接 / 外接已为此各让出 tol。
    /// </summary>
    private static void FlattenTree(C2.PolyPathBase node, long tol)
    {
        for (int i = 0; i < node.Count; i++)
        {
            var child = (C2.PolyPath64)((C2.PolyPath64)node)[i];
            if (child.Polygon is { } path)
            {
                Flatten(path, tol);
            }

            FlattenTree(child, tol);
        }
    }

    private static void Flatten(C2.Path64 path, long tol)
    {
        int n = path.Count;
        if (n < 4)
        {
            return;
        }

        Span<C2.Point64> pts = CollectionsMarshal.AsSpan(path);
        double tol2 = (double)tol * tol;
        int w = 1; // pts[0] 保留（库的首点）
        int lastKept = 0; // 最后保留点的原下标；(lastKept, i) 之间为已删的点，原位未被覆盖（w ≤ lastKept + 1）
        for (int i = 1; i < n; i++)
        {
            C2.Point64 next = pts[i + 1 < n ? i + 1 : 0];
            C2.Point64 anchor = pts[w - 1];
            bool drop = n - (i - w) > 3;
            for (int j = lastKept + 1; j <= i && drop; j++)
            {
                drop = SegDist2(pts[j], anchor, next) <= tol2; // 已删的整串都须在新替换段的容差内
            }

            if (drop)
            {
                continue; // 删去 pts[i]
            }

            pts[w++] = pts[i];
            lastKept = i;
        }

        if (w < n)
        {
            path.RemoveRange(w, n - w);
        }
    }

    private static double SegDist2(C2.Point64 p, C2.Point64 a, C2.Point64 b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double px = p.X - a.X, py = p.Y - a.Y;
        double len2 = (dx * dx) + (dy * dy);
        double t = len2 == 0 ? 0 : Math.Clamp(((px * dx) + (py * dy)) / len2, 0, 1);
        double cx = px - (t * dx), cy = py - (t * dy);
        return (cx * cx) + (cy * cy);
    }

    /// <summary>原版 ClipperOffsetShortestEdgeFactor：偏置输入的最短边 = |δ|·0.005。</summary>
    private const double ShortestEdgeFactor = 0.005;

    private static double ShortestEdge(long delta) => Math.Abs(delta * ShortestEdgeFactor);

    /// <summary>
    /// 偏置前的短边抽稀〔照原版 PrusaSlicer 补丁 `ClipperOffset::AddPath` 的行为，自写〕：闭合路径先去掉末尾与首点距离 &lt; L 的点；之后逐点保留与上一个保留点距离 ≥ L 的点。
    /// 免得在稠密的近直线顶点上每点各出一对相距 δ·转角的顶点（圆角连接、内缩凹角都如此），在出线上成为微米级短段。
    /// <paramref name="keepOrientation"/>：闭合区域偏置时，抽稀把环的方向翻转的（窄条毛刺去掉一个点后正负面积互换），把抽稀后的环倒回原方向。
    /// 原版逐环偏置，偏置方向按抽稀前的环定、抽稀后的环由 FixOrientations 摆正；这里全部环一次交给库，库按"最低"环的方向决定整组是否反向，
    /// 不倒回时一个翻转了的毛刺环会让整组外轮廓被当成孔、偏置结果整片丢失（穹顶顶壳曾缺失数层）。
    /// 返回是否加入了一条路径（加入的是 <c>st.Subject</c> 的末项）。
    /// </summary>
    private static bool AddDecimated(ClipperState st, ReadOnlySpan<Point2> pts, bool closed, double shortest, int minPoints = 3, bool keepOrientation = false)
    {
        if (pts.Length < minPoints)
        {
            return false;
        }

        double l2 = shortest * shortest;
        int high = pts.Length - 1;
        if (closed)
        {
            while (high > 0 && (l2 > 0 ? Dist2(pts[high], pts[0]) < l2 : pts[high] == pts[0]))
            {
                high--;
            }
        }

        C2.Path64 path = st.NextPath(high + 1);
        Point2 last = pts[0];
        path.Add(new C2.Point64(last.X, last.Y));
        for (int i = 1; i <= high; i++)
        {
            Point2 q = pts[i];
            if (l2 > 0 ? Dist2(q, last) < l2 : q == last)
            {
                continue;
            }

            path.Add(new C2.Point64(q.X, q.Y));
            last = q;
        }

        if (!closed && last != pts[high])
        {
            path.Add(new C2.Point64(pts[high].X, pts[high].Y)); // 开放路径保留末点（不让抽稀吞掉端点）
        }

        if (path.Count >= minPoints)
        {
            // 方向按完整原环判（原版 Orientation(path)，面积 ≥ 0 为逆时针），面积用精确整数；没删点时方向不变，跳过。
            if (keepOrientation && closed && path.Count < pts.Length)
            {
                int before = Predicates.SignedArea2(pts) >= Int128.Zero ? 1 : -1;
                Int128 after = SignedArea2(path);
                if ((before > 0 && after < Int128.Zero) || (before < 0 && after > Int128.Zero))
                {
                    path.Reverse();
                }
            }

            st.Subject.Add(path);
            return true;
        }

        return false;
    }

    private static Int128 SignedArea2(C2.Path64 ring)
    {
        Int128 a = Int128.Zero;
        for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
        {
            a += ((Int128)ring[j].X * ring[i].Y) - ((Int128)ring[i].X * ring[j].Y);
        }

        return a;
    }

    private static double Dist2(Point2 a, Point2 b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y;
        return (dx * dx) + (dy * dy);
    }

    /// <summary>圆弧容差不超过 |δ|/4（原版 Clipper1 同此夹取；Clipper2 在容差 &gt; |δ| 时 acos 越界、圆角退化为斜切）。</summary>
    private static double ClampArc(long arcTolerance, long delta)
    {
        double cap = Math.Abs((double)delta) * 0.25;
        return cap <= 0 ? arcTolerance : Math.Min(arcTolerance, cap);
    }

    private static C2.ClipperOffset Prepared(ClipperState st, in RegionRequest req, double arc)
    {
        C2.ClipperOffset off = st.Offset;
        off.Clear();
        off.MiterLimit = req.MiterLimit;
        off.ArcTolerance = arc;
        off.PreserveCollinear = false;
        off.ReverseSolution = false;
        off.MergeGroups = true;
        return off;
    }

    private static C2.JoinType Join(JoinKind j) => j switch
    {
        JoinKind.Round => C2.JoinType.Round,
        JoinKind.Square => C2.JoinType.Square,
        _ => C2.JoinType.Miter,
    };

    private static bool AllSame(ReadOnlySpan<Point2> line)
    {
        for (int i = 1; i < line.Length; i++)
        {
            if (line[i] != line[0])
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>开放折线裁剪〔Lix：主体按开放路径、裁剪体按闭合路径，同一填充规则；Inside = 交，Outside = 差〕。</summary>
    public static PolylineSet ClipPolylines(RegionRequest req, PolylineInput lines, RingInput clip, GeoWorkspace ws)
    {
        RegionOptions o = req.Options;
        o.CancellationToken.ThrowIfCancellationRequested();
        ClipperState st = ws.Clipper;
        st.ResetPaths();
        for (int i = 0; i < lines.Count; i++)
        {
            ReadOnlySpan<Point2> line = lines.Line(i);
            if (line.Length < 2)
            {
                ws.Diagnostics.DroppedPolylineCount++;
                continue;
            }

            st.Subject.Add(ToPath(st, line));
        }

        Load(st, clip, st.ClipPaths);
        if (st.Subject.Count == 0)
        {
            return PolylineSet.Empty;
        }

        if (st.ClipPaths.Count == 0)
        {
            return req.Keep == ClipKeep.Inside ? PolylineSet.Empty : CopyLines(st, st.Subject);
        }

        C2.ClipType clipType = req.Keep == ClipKeep.Inside ? C2.ClipType.Intersection : C2.ClipType.Difference;
        bool ok;
        if (NativeClipper.Enabled)
        {
            ok = NativeClipper.ClipOpen(clipType, Map(req.FillClip), st.Subject, st.ClipPaths, st.OpenSolution, st.Native) && !ClipperAdapter.TestForceFailure.Value;
        }
        else
        {
            C2.Clipper64 lib = st.Boolean;
            lib.Clear();
            lib.PreserveCollinear = false;
            lib.ReverseSolution = false;
            lib.AddOpenSubject(st.Subject);
            lib.AddClip(st.ClipPaths);
            ok = lib.Execute(clipType, Map(req.FillClip), st.Solution, st.OpenSolution) && !ClipperAdapter.TestForceFailure.Value;
            lib.Clear();
        }
        if (!ok)
        {
            Interlocked.Increment(ref s_fallbacks);
            return RegionPipeline.ClipPolylines(req with { Options = o with { AssumeCanonical = false } }, lines, clip);
        }

        return CopyLines(st, st.OpenSolution);
    }

    private static PolylineSet CopyLines(ClipperState st, C2.Paths64 paths)
    {
        st.Lines.Clear();
        foreach (C2.Path64 p in paths)
        {
            Span<C2.Point64> pts = CollectionsMarshal.AsSpan(p);
            var line = new Point2[pts.Length];
            int w = 0;
            for (int i = 0; i < pts.Length; i++)
            {
                var q = new Point2(pts[i].X, pts[i].Y);
                if (w == 0 || line[w - 1] != q)
                {
                    line[w++] = q; // 去掉零长度段
                }
            }

            if (w >= 2)
            {
                st.Lines.Add(w == line.Length ? line : line[..w]);
            }
        }

        return st.Lines.Count == 0 ? PolylineSet.Empty : new PolylineSet([.. st.Lines]);
    }

    /// <summary>孔洞树 → 多边形集合〔Lix PolyTreeToExPolygons：外轮廓与其子孔为一个多边形，孔内的岛紧随其后，深度优先、保持库的次序〕。MinArea / MinHoleArea
    /// 照旧在结果上过滤（删外轮廓连同其孔；孔单独删）；SimplifyTolerance 在本后端不起作用（原版布尔无简化）。</summary>
    private static PolygonSet FromTree(ClipperState st, RegionOptions o, bool wantTree, out PolygonTree? tree)
    {
        st.Polygons.Clear();
        C2.PolyTree64 root = st.Tree;
        for (int i = 0; i < root.Count; i++)
        {
            AddOuter(st, root[i], o);
        }

        PolygonSet set = st.Polygons.Count == 0 ? PolygonSet.Empty : PolygonSet.CreateTrusted([.. st.Polygons], null);
        tree = wantTree ? TreeOf(root, o) : null;
        return set;
    }

    private static void AddOuter(ClipperState st, C2.PolyPath64 node, RegionOptions o)
    {
        if (Kept(node, o.MinArea, outer: true) is not { } outer)
        {
            return; // 外轮廓被过滤：连同其孔与孔内的岛一并删去（同精确后端"删除节点连带子树"）
        }

        CheckHoles(node);
        int mark = st.Holes.Count;
        int flagMark = st.HoleKept.Count;
        for (int h = 0; h < node.Count; h++)
        {
            Point2[]? hole = Kept(node[h], o.EffectiveMinHoleArea, outer: false);
            st.HoleKept.Add(hole is not null);
            if (hole is not null)
            {
                st.Holes.Add(hole);
            }
        }

        Point2[][] holes = [.. CollectionsMarshal.AsSpan(st.Holes)[mark..]];
        st.Holes.RemoveRange(mark, st.Holes.Count - mark);
        st.Polygons.Add(Polygon.CreateTrusted(outer, holes));

        // 孔内的岛紧随其后；被过滤的孔已并入外轮廓，其中的岛不再单列（否则与外轮廓重叠）。
        for (int h = 0; h < node.Count; h++)
        {
            if (st.HoleKept[flagMark + h])
            {
                C2.PolyPath64 hole = node[h];
                for (int k = 0; k < hole.Count; k++)
                {
                    AddOuter(st, hole[k], o);
                }
            }
        }

        st.HoleKept.RemoveRange(flagMark, st.HoleKept.Count - flagMark);
    }

    /// <summary>#15 检查（只计数）：外轮廓节点的各子孔，库输出环（反向前）的卷绕与外轮廓相同即记一次。只用有向面积（已由 <see cref="Kept"/> 同样算过），不做逐点包含测试，免得在热路径上加 O(n·m)。</summary>
    private static void CheckHoles(C2.PolyPath64 node)
    {
        if (node.Count == 0 || node.Polygon is not { Count: >= 3 } outerPath)
        {
            return;
        }

        int outerSign = SignedArea2(outerPath).CompareTo(Int128.Zero);
        for (int h = 0; h < node.Count; h++)
        {
            if (node[h].Polygon is { Count: >= 3 } holePath && outerSign != 0 && SignedArea2(holePath).CompareTo(Int128.Zero) == outerSign)
            {
                Interlocked.Increment(ref s_suspectHoles);
            }
        }
    }

    /// <summary>节点的环：按角色定方向（外轮廓逆时针、孔顺时针；库对反向输入组的结果保留反向），顶点数 &lt; 3 或 |面积| &lt; 阈值时为 null。</summary>
    private static Point2[]? Kept(C2.PolyPath64 node, long minArea, bool outer)
    {
        Point2[] ring = ToArray(node.Polygon!);
        if (ring.Length < 3)
        {
            return null;
        }

        Int128 a2 = Predicates.SignedArea2(ring);
        if (Int128.Abs(a2) < 2 * (Int128)minArea)
        {
            return null;
        }

        if ((outer && a2 < 0) || (!outer && a2 > 0))
        {
            Array.Reverse(ring);
        }

        return ring;
    }

    private static PolygonTree TreeOf(C2.PolyTree64 root, RegionOptions o)
    {
        var roots = new List<PolygonTreeNode>();
        for (int i = 0; i < root.Count; i++)
        {
            if (NodeOf(root[i], 0, o) is { } n)
            {
                roots.Add(n);
            }
        }

        return roots.Count == 0 ? PolygonTree.Empty : new PolygonTree([.. roots]);
    }

    private static PolygonTreeNode? NodeOf(C2.PolyPath64 node, int depth, RegionOptions o)
    {
        bool outer = (depth & 1) == 0; // #15 检查只在 AddOuter 做一次（FromTree 总是先走 AddOuter），这里不重复计数

        if (Kept(node, outer ? o.MinArea : o.EffectiveMinHoleArea, outer) is not { } ring)
        {
            return null;
        }

        var children = new List<PolygonTreeNode>(node.Count);
        for (int i = 0; i < node.Count; i++)
        {
            if (NodeOf(node[i], depth + 1, o) is { } c)
            {
                children.Add(c);
            }
        }

        return new PolygonTreeNode(ring, depth, [.. children], Predicates.SignedArea2(ring));
    }

    private static Point2[] ToArray(C2.Path64 path)
    {
        Span<C2.Point64> pts = CollectionsMarshal.AsSpan(path);
        var a = new Point2[pts.Length];
        for (int i = 0; i < pts.Length; i++)
        {
            a[i] = new Point2(pts[i].X, pts[i].Y);
        }

        return a;
    }

    private static C2.Path64 ToPath(ClipperState st, ReadOnlySpan<Point2> ring)
    {
        C2.Path64 path = st.NextPath(ring.Length);
        foreach (Point2 p in ring)
        {
            path.Add(new C2.Point64(p.X, p.Y));
        }

        return path;
    }

    private static void Load(ClipperState st, RingInput input, C2.Paths64 target)
    {
        if (input.Set is { } set)
        {
            for (int i = 0; i < set.Count; i++)
            {
                Polygon p = set[i];
                AddRing(st, p.Outer, target);
                for (int h = 0; h < p.HoleCount; h++)
                {
                    AddRing(st, p.Hole(h), target);
                }
            }
        }
        else if (input.Rings is { } rings)
        {
            foreach (Point2[] ring in rings)
            {
                AddRing(st, ring, target);
            }
        }
    }

    private static void AddRing(ClipperState st, ReadOnlySpan<Point2> ring, C2.Paths64 target)
    {
        if (ring.Length >= 3)
        {
            target.Add(ToPath(st, ring));
        }
    }

    private static C2.FillRule Map(FillRule f) => f switch
    {
        FillRule.NonZero => C2.FillRule.NonZero,
        FillRule.EvenOdd => C2.FillRule.EvenOdd,
        FillRule.Positive => C2.FillRule.Positive,
        _ => C2.FillRule.Negative,
    };
}
