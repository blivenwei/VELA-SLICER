using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline.PathConflict;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.GCode;

/// <summary>
/// W-1 写出流守恒检查：P8 写完之后、交 P9 之前，逐层确认写出器没有新增或挪动挤出。
/// <list type="bullet">
/// <item>对象：<see cref="StreamSection.Layers"/> 区段、<see cref="LineOrigin.Engine"/> 来源、带 XY 位移且 E 增量 &gt; 0 的运动行。E 增量按写出文本的模式（<c>M82</c>
/// / <c>M83</c>、<c>G92 E</c>）求，行文法与对象片段出口断言共用（<see cref="GcodeTextParser"/>）。</item>
/// <item>判据：精确相等，容差 0。段的两个端点都落在该层<b>同一条</b>量化段上（<see cref="LayerPathIndex"/> 的段为 <see cref="WriteGrid.Written"/> 的写出折线，含物体、塔与裙边），也允许落在段内（精确共线且在两端之间）。
/// 只比较 XY（Z 不查）。写出器按输入路径的相邻两点逐段写出、不合并共线段；量化后 XY 不变的段不写、E 顺延，索引按同一规则去掉这些段。</item>
/// <item>坐标：写出器对路径点做任务平移，排文本时再减该行所在头的 <c>extruder_offset</c>；本检查把写出的 mm 换成 nm、加回该行耗材（<see cref="GcStreamLine.Tool"/>）所在头的偏移，再换回任务坐标。
/// 偏移不是 1 µm 格栅的整倍数时，加回后与量化段各轴最多差 1 µm，改为两端点各离同一条段不超过 √2 µm、投影在两端之间。</item>
/// <item>悬垂变速点：写出器按自身坐标写插入的悬垂变速点，终点为变速点的行带 <see cref="GcStreamLine.EndsAtOverhangSplit"/>。这类端点只要求离该量化段各轴不超过 <see cref="SplitToleranceNm"/>；
/// 另一端仍按原判据，两端须在同一条段上，且写出方向不与该段相反（不回走）。</item>
/// <item>坐标系失效：流中任何位置出现过受支持文法内的裸 <c>G92</c> 或设 E 以外任一轴的 <c>G92</c> 之后，引擎挤出一律失败；之后的 <c>G90</c> 定位不恢复。只带 E 的 <c>G92</c> 不受影响。
/// 粘连或带行号的写法（<c>G92X0</c>、<c>N1 G92 X0</c>）不在本文法内，由校验器 StructureRule（X-STRUCTURE.7）与 BoundsRule（X-BOUNDS.4）拦截：两边分工，本检查不声称拦"任何 G92"。</item>
/// <item>引擎圆弧（<c>enable_arc_fitting</c>）：带 E 的 G2 / G3 须对应该层某条输入路径的一段圆弧（<see cref="LayerPathIndex.ArcsEndingAt"/>，两个走向都登记）：终点精确相等、方向相同；
/// 起点离量化起点各轴不超过 <see cref="WriteGrid.MinExtrusionStepNm"/>；圆心离原圆心各轴不超过 1 µm 加起点的偏离。头偏移不是格栅整倍数时各项另加 1 µm。
/// 不带 I J（R 形式）、被风扇重排拆分、或落在螺旋花瓶启用层的引擎圆弧一律失败。不带 E 的圆弧（螺旋抬升 <c>G3 Z I J P1</c>）同空驶不查。</item>
/// <item>起点未知（模板、换刀之后尚未定位）的引擎挤出、无法解析的引擎运动行：一律失败（fail-closed）。</item>
/// <item>豁免：<see cref="LineOrigin.Template"/> 来源的行与 <c>Layers</c> 之外的区段。写出器以后新增直接挤出（熨烫、额外挤出等）必须先在此登记豁免并说明，否则即失败。</item>
/// <item>豁免（螺旋花瓶）：后处理照原版删去过短段与空驶、并改写 Z，相邻挤出不再是同一输入段的两端。启用层只查终点落在该层某条量化输入段上（容差 1.5 µm）；
/// 开平滑时终点也离开输入路径，启用层整层豁免（参数 <c>spiralLayers</c>、<c>spiralSmooth</c>）。螺旋模式下不启用螺旋的层，螺旋区域的墙环从写出器当前位置切开、再裁接缝间隙，该层同样只查终点（参数
/// <c>spiralEntryLayers</c>）。</item>
/// <item>不查：E 值与体积流量、线宽、同一输入段上的重复挤出、写出器漏写某条路径（不构成碰撞风险）、挤出顺序。</item>
/// </list>
/// 失败抛 <see cref="Pipeline.PipelineFailureException"/>（内部错误，原因码 <see cref="Code"/>，退出码 70）。
/// </summary>
internal static class WriterConservationCheck
{
    /// <summary>失败的原因码（内部错误，退出码 70）。</summary>
    internal const string Code = "E-GC-W1";

    /// <summary>检查 <paramref name="stream"/>。<paramref name="indexOf"/> 给出输出层 i 的路径索引（同一层只会按出现次序请求，调用方可只缓存当前层）。<paramref
    /// name="translation"/> 为任务平移。</summary>
    public static void Verify(GcStream stream, int layerCount, Func<int, LayerPathIndex> indexOf, TaskTranslation translation,
        IReadOnlyList<bool>? spiralLayers = null, bool spiralSmooth = false, Func<FilamentId, Point2>? headOffset = null, IReadOnlyList<bool>? spiralEntryLayers = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(indexOf);
        var st = new GcodeTextParser.State();
        int currentLayer = -1;
        int hint = 0; // 上一次匹配到的输入段（游标）
        char[] buffer = new char[256];
        LayerPathIndex? index = null;
        // 拆分的行（风扇重排、压力均衡）：第一段（宿主文本）与中间段只记起点与各拆分点，末段（SplitAfter）按"起点 → 末段终点"当作原行判，
        // 各拆分点须落在该段 1 µm 格栅取整范围内。
        decimal? splitFromX = null, splitFromY = null;
        var splitAt = new List<(decimal X, decimal Y)>();
        bool prevEndSplit = false; // 当前位置（上一条带 XY 运动行的终点）是悬垂变速点
        for (int i = 0; i < stream.Lines.Count; i++)
        {
            GcStreamLine l = stream.Lines[i];
            CheckLine(l, l.Text, i, ref st, ref buffer, l.SplitAfter >= 0 ? SplitRole.Head : SplitRole.None, l.SplitAfter < 0 && l.EndsAtOverhangSplit);
            for (int k = 0; k < l.After.Count; k++)
            {
                // 附属行（预热等）属同一来源与区段；末段之前的拆分段为中间段。
                SplitRole role = k == l.SplitAfter ? SplitRole.Tail : k < l.SplitAfter && GcStreamLine.IsPieceText(l.After[k]) ? SplitRole.Middle : SplitRole.None;
                CheckLine(l, l.After[k], i, ref st, ref buffer, role, k == l.SplitAfter && l.EndsAtOverhangSplit);
            }
        }

        void CheckLine(GcStreamLine owner, ReadOnlySpan<byte> bytes, int lineNo, ref GcodeTextParser.State state, ref char[] buf, SplitRole split, bool endSplit)
        {
            // 行按 ASCII 解码进复用缓冲区（不为每行建字符串）；失败消息才建字符串。
            if (buf.Length < bytes.Length)
            {
                buf = new char[Math.Max(bytes.Length, buf.Length * 2)];
            }

            int len = Encoding.ASCII.GetChars(bytes, buf);
            GcodeTextParser.Line parsed = GcodeTextParser.Parse(buf.AsSpan(0, len), ref state);
            bool startSplit = prevEndSplit;
            if (parsed.Kind == GcodeTextParser.LineKind.Motion && parsed.HasXy && split is not (SplitRole.Head or SplitRole.Middle))
            {
                prevEndSplit = endSplit; // 拆分行的第一段与中间段不改：末段按"第一段起点 → 末段终点"判
            }

            if (owner.Section != StreamSection.Layers || owner.Origin != LineOrigin.Engine)
            {
                return; // 豁免：模板来源与 Layers 之外的区段
            }

            if (parsed.Kind == GcodeTextParser.LineKind.Unknown && IsMotionCommand(Encoding.ASCII.GetString(bytes)))
            {
                Fail(lineNo, Encoding.ASCII.GetString(bytes), "the engine motion line cannot be parsed (" + parsed.Why + ")");
            }

            if (parsed.Kind != GcodeTextParser.LineKind.Motion || !parsed.HasXy || parsed.E is not decimal e || e <= 0)
            {
                return;
            }

            if (state.CoordinateSystemInvalid)
            {
                Fail(lineNo, Encoding.ASCII.GetString(bytes), "a G92 setting an axis other than E appeared earlier in the stream; the coordinate system is no longer known (R-0125 M-2)");
            }

            if (parsed.FromX is not decimal fx || parsed.FromY is not decimal fy || parsed.ToX is not decimal tx || parsed.ToY is not decimal ty)
            {
                Fail(lineNo, Encoding.ASCII.GetString(bytes), "the start of the extrusion is unknown (no absolute XY position before it)");
                return;
            }

            if (owner.OutputLayer < 0 || owner.OutputLayer >= layerCount)
            {
                Fail(lineNo, Encoding.ASCII.GetString(bytes), "the line is not attributed to an output layer");
            }

            if (owner.OutputLayer != currentLayer)
            {
                currentLayer = owner.OutputLayer;
                index = indexOf(currentLayer);
                hint = 0;
            }

            if (parsed.IsArc && split != SplitRole.None)
            {
                Fail(lineNo, Encoding.ASCII.GetString(bytes), "an engine arc must not be split (D-MC-001 MC-6 and D-GC-012 split only G1)");
            }

            if (split == SplitRole.Head)
            {
                (splitFromX, splitFromY) = (fx, fy);
                splitAt.Clear();
                splitAt.Add((tx, ty));
                return;
            }

            if (split == SplitRole.Middle)
            {
                if (splitFromX is null)
                {
                    Fail(lineNo, Encoding.ASCII.GetString(bytes), "a middle piece of a split extrusion has no recorded head (D-GC-012)");
                }

                splitAt.Add((tx, ty));
                return;
            }

            if (split == SplitRole.Tail)
            {
                if (splitFromX is not decimal sx || splitFromY is not decimal sy || splitAt.Count == 0)
                {
                    Fail(lineNo, Encoding.ASCII.GetString(bytes), "the tail of a split extrusion has no recorded head (D-MC-001 MC-6)");
                    return;
                }

                (fx, fy) = (sx, sy);
                foreach ((decimal mx, decimal my) in splitAt)
                {
                    if (!NearSegment(new Point2(Nm(mx), Nm(my)), new Point2(Nm(sx), Nm(sy)), new Point2(Nm(tx), Nm(ty))))
                    {
                        Fail(lineNo, Encoding.ASCII.GetString(bytes), "the split point of a split extrusion is off its segment by more than the 1 um output grid (D-MC-001 MC-6, D-GC-012)");
                    }
                }

                (splitFromX, splitFromY) = (null, null);
                splitAt.Clear();
            }

            Point2 off = headOffset?.Invoke(owner.Tool) ?? default;
            Point2 a = translation.ToInternal(new Point2(Nm(fx) + off.X, Nm(fy) + off.Y));
            Point2 b = translation.ToInternal(new Point2(Nm(tx) + off.X, Nm(ty) + off.Y));
            bool aligned = off.X % WriteGrid.StepNm == 0 && off.Y % WriteGrid.StepNm == 0;
            if (parsed.IsArc)
            {
                if (spiralLayers is not null && currentLayer < spiralLayers.Count && spiralLayers[currentLayer])
                {
                    Fail(lineNo, Encoding.ASCII.GetString(bytes), "an engine arc on a spiral vase layer (arcs are not written in spiral mode, D-GC-011)");
                }

                if (parsed.I is not decimal ai || parsed.J is not decimal aj)
                {
                    Fail(lineNo, Encoding.ASCII.GetString(bytes), "an engine arc without I and J (D-GC-011)");
                    return;
                }

                Point2 c = translation.ToInternal(new Point2(Nm(fx + ai) + off.X, Nm(fy + aj) + off.Y));
                if (!OnInputArc(index!, a, b, c, parsed.Ccw, aligned))
                {
                    Fail(lineNo, Encoding.ASCII.GetString(bytes), "the arc is not an arc of an input path of output layer " + currentLayer.ToString(CultureInfo.InvariantCulture)
                        + " (no input arc with the same end, start, center and direction within the 1 um output grid, D-GC-011)");
                }

                return;
            }

            if (spiralLayers is not null && currentLayer < spiralLayers.Count && spiralLayers[currentLayer])
            {
                if (!spiralSmooth && !OnAnyInputSegment(index!, b))
                {
                    Fail(lineNo, Encoding.ASCII.GetString(bytes), "the spiral vase extrusion does not end on an input path of output layer " + currentLayer.ToString(CultureInfo.InvariantCulture) + " (D-SPV-001)");
                }

                return;
            }

            if (spiralEntryLayers is not null && currentLayer < spiralEntryLayers.Count && spiralEntryLayers[currentLayer])
            {
                if (!OnAnyInputSegment(index!, b))
                {
                    Fail(lineNo, Encoding.ASCII.GetString(bytes), "the extrusion does not end on an input path of output layer " + currentLayer.ToString(CultureInfo.InvariantCulture) + " (spiral mode entry, D-SPV-001)");
                }

                return;
            }

            if (startSplit || endSplit)
            {
                if (!NearSameInputSegmentAtSplit(index!, a, b, startSplit, endSplit, aligned))
                {
                    Fail(lineNo, Encoding.ASCII.GetString(bytes), "the extrusion is not on an input path of output layer " + currentLayer.ToString(CultureInfo.InvariantCulture)
                        + " (no quantized input segment contains both ends within the overhang split-point rounding tolerance)");
                }
            }
            else if (aligned ? !OnSameInputSegment(index!, a, b, ref hint) : !NearSameInputSegment(index!, a, b))
            {
                Fail(lineNo, Encoding.ASCII.GetString(bytes), "the extrusion is not on an input path of output layer " + currentLayer.ToString(CultureInfo.InvariantCulture)
                    + " (no quantized input segment contains both ends exactly)");
            }
        }
    }

    private enum SplitRole : byte
    {
        None,
        Head,
        Middle,
        Tail,
    }

    /// <summary>写出的圆弧 a → b（圆心 c，方向 <paramref name="ccw"/>；任务坐标）是否为某条输入圆弧：终点精确等于量化终点（头偏移不对齐时各轴相差不超过 1 µm）、方向相同、起点各轴离量化起点不超过 2
    /// µm、圆心各轴离原圆心不超过 1 µm 加起点偏离（不对齐时各加 1 µm）。</summary>
    private static bool OnInputArc(LayerPathIndex index, Point2 a, Point2 b, Point2 c, bool ccw, bool aligned)
    {
        long slack = aligned ? 0 : WriteGrid.StepNm;
        IEnumerable<IndexedArc> candidates = aligned ? index.ArcsEndingAt(b) : index.ArcsEndingNear(b, slack);
        foreach (IndexedArc arc in candidates)
        {
            long startOff = Math.Max(Math.Abs(a.X - arc.Start.X), Math.Abs(a.Y - arc.Start.Y));
            long centerOff = Math.Max(Math.Abs(c.X - arc.Center.X), Math.Abs(c.Y - arc.Center.Y));
            if (arc.Ccw == ccw && startOff <= WriteGrid.MinExtrusionStepNm + slack && centerOff <= WriteGrid.StepNm + startOff + slack)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>拆分点 p 到线段 (u, v) 的距离不超过输出格栅取整误差（各轴 0.5 µm，合 √0.5 µm ≈ 708 nm）。</summary>
    private static bool NearSegment(Point2 p, Point2 u, Point2 v, double toleranceNm = 708.0)
    {
        double dx = v.X - (double)u.X, dy = v.Y - (double)u.Y;
        double len2 = (dx * dx) + (dy * dy);
        if (len2 == 0)
        {
            return p == u;
        }

        double cross = ((p.X - (double)u.X) * dy) - ((p.Y - (double)u.Y) * dx);
        return cross * cross <= toleranceNm * toleranceNm * len2;
    }

    /// <summary>两端点都精确落在同一条量化输入段上。</summary>
    internal static bool OnSameInputSegment(LayerPathIndex index, Point2 a, Point2 b)
    {
        int hint = 0;
        return OnSameInputSegment(index, a, b, ref hint);
    }

    /// <summary>同上。写出器按输入路径逐段写出，所以先查游标 <paramref name="hint"/>（上一次匹配的段）附近的几段，再查起点在 a 附近的段，最后按格表查全部近旁段；判据不变，游标只决定查的先后（开销主要在格表查询）。</summary>
    internal static bool OnSameInputSegment(LayerPathIndex index, Point2 a, Point2 b, ref int hint)
    {
        IReadOnlyList<IndexedSegment> segs = index.Segments;
        for (int s = Math.Max(0, hint - 1), end = Math.Min(segs.Count - 1, hint + 3); s <= end; s++)
        {
            if (Matches(segs[s], a, b))
            {
                hint = s;
                return true;
            }
        }

        foreach (int s in index.StartingNear(a, 0))
        {
            if (Matches(segs[s], a, b))
            {
                hint = s;
                return true;
            }
        }

        foreach (int s in index.Near(a, 0))
        {
            if (Matches(segs[s], a, b))
            {
                hint = s;
                return true;
            }
        }

        return false;
    }

    private const double OffsetToleranceNm = 1415;

    private static bool NearSameInputSegment(LayerPathIndex index, Point2 a, Point2 b)
    {
        IReadOnlyList<IndexedSegment> segs = index.Segments;
        foreach (int s in index.Near(a, 1500))
        {
            IndexedSegment seg = segs[s];
            if (NearSegment(a, seg.A, seg.B, OffsetToleranceNm) && NearSegment(b, seg.A, seg.B, OffsetToleranceNm) && WithinSpan(a, seg.A, seg.B) && WithinSpan(b, seg.A, seg.B))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 悬垂变速点的各轴容差（nm）：变速点按自身坐标取整到写出精度（各轴 ≤ 0.5 µm，离未取整输入段上一点），量化段端点各自取整（各轴 ≤ 0.5 µm，段上各点同界），
    /// 加 1 nm（变速点先截断到 nm）。
    /// </summary>
    private const double SplitToleranceNm = 1001;

    /// <summary>端点含悬垂变速点时：存在一条量化输入段，变速点端离它各轴不超过 <see cref="SplitToleranceNm"/>，其余端按原判据，且 (b − a)·(B − A) ≥ 0（不回走）。</summary>
    private static bool NearSameInputSegmentAtSplit(LayerPathIndex index, Point2 a, Point2 b, bool aSplit, bool bSplit, bool aligned)
    {
        double tol = SplitToleranceNm + (aligned ? 0 : WriteGrid.StepNm);
        IReadOnlyList<IndexedSegment> segs = index.Segments;
        foreach (int s in index.Near(aSplit ? b : a, 2500))
        {
            IndexedSegment seg = segs[s];
            if (EndOk(a, aSplit, seg) && EndOk(b, bSplit, seg)
                && ((((Int128)b.X - a.X) * ((Int128)seg.B.X - seg.A.X)) + (((Int128)b.Y - a.Y) * ((Int128)seg.B.Y - seg.A.Y))) >= 0)
            {
                return true;
            }
        }

        return false;

        bool EndOk(Point2 p, bool isSplit, IndexedSegment seg) =>
            isSplit ? WithinAxisTolerance(p, seg.A, seg.B, tol)
            : aligned ? OnSegment(p, seg.A, seg.B)
            : NearSegment(p, seg.A, seg.B, OffsetToleranceNm) && WithinSpan(p, seg.A, seg.B);
    }

    private static bool WithinAxisTolerance(Point2 p, Point2 u, Point2 v, double tol)
    {
        double lo = 0, hi = 1;
        return Axis(p.X - (double)u.X, v.X - (double)u.X, ref lo, ref hi) && Axis(p.Y - (double)u.Y, v.Y - (double)u.Y, ref lo, ref hi);

        bool Axis(double rel, double d, ref double tLo, ref double tHi)
        {
            if (d == 0)
            {
                return Math.Abs(rel) <= tol;
            }

            double t0 = (rel - tol) / d, t1 = (rel + tol) / d;
            tLo = Math.Max(tLo, Math.Min(t0, t1));
            tHi = Math.Min(tHi, Math.Max(t0, t1));
            return tLo <= tHi;
        }
    }

    /// <summary>螺旋层终点的容差（nm）：输入段端点与写出器求的垂足各按 1 µm 格栅取整，两者合计不超过 √2 µm。</summary>
    private const double SpiralToleranceNm = 1500;

    private static bool OnAnyInputSegment(LayerPathIndex index, Point2 b)
    {
        IReadOnlyList<IndexedSegment> segs = index.Segments;
        foreach (int s in index.Near(b, 1500))
        {
            if (NearSegment(b, segs[s].A, segs[s].B, SpiralToleranceNm) && WithinSpan(b, segs[s].A, segs[s].B))
            {
                return true;
            }
        }

        return false;
    }

    private static bool WithinSpan(Point2 p, Point2 u, Point2 v)
    {
        double dx = v.X - (double)u.X, dy = v.Y - (double)u.Y;
        double len = Math.Sqrt((dx * dx) + (dy * dy));
        double t = ((p.X - (double)u.X) * dx) + ((p.Y - (double)u.Y) * dy);
        return t >= -SpiralToleranceNm * len && t <= (len * len) + (SpiralToleranceNm * len);
    }

    private static bool Matches(IndexedSegment seg, Point2 a, Point2 b) =>
        (a == seg.A && b == seg.B) || (OnSegment(a, seg.A, seg.B) && OnSegment(b, seg.A, seg.B));

    /// <summary>点 p 精确落在闭线段 (u, v) 上（叉积为 0 且投影在两端之间；精确整数运算）。</summary>
    internal static bool OnSegment(Point2 p, Point2 u, Point2 v)
    {
        Int128 dx = (Int128)v.X - u.X, dy = (Int128)v.Y - u.Y;
        Int128 px = (Int128)p.X - u.X, py = (Int128)p.Y - u.Y;
        if ((px * dy) - (py * dx) != 0)
        {
            return false;
        }

        Int128 dot = (px * dx) + (py * dy);
        return dot >= 0 && dot <= (dx * dx) + (dy * dy) && (dx != 0 || dy != 0 || (px == 0 && py == 0));
    }

    private static bool IsMotionCommand(string text)
    {
        int semi = text.IndexOf(';', StringComparison.Ordinal);
        string s = (semi >= 0 ? text[..semi] : text).TrimStart();
        if (s.Length < 2 || char.ToUpperInvariant(s[0]) != 'G')
        {
            return false;
        }

        int end = 1;
        while (end < s.Length && char.IsAsciiDigit(s[end]))
        {
            end++;
        }

        return end > 1 && int.TryParse(s.AsSpan(1, end - 1), NumberStyles.None, CultureInfo.InvariantCulture, out int g) && g <= 3;
    }

    /// <summary>写出的 mm（至多三位小数）→ 整数 nm，精确。</summary>
    internal static long Nm(decimal mm)
    {
        decimal nm = mm * 1_000_000m;
        long v = (long)nm;
        return v == nm ? v : throw new InvalidOperationException("written coordinate " + mm.ToString(CultureInfo.InvariantCulture) + " mm is not an integer number of nm");
    }

    private static void Fail(int lineNo, string text, string what) =>
        throw new Pipeline.PipelineFailureException(
            GeoErrorCategory.Internal,
            Messages.MessageTable.Text(Code, ("line", lineNo.ToString(CultureInfo.InvariantCulture)), ("text", text), ("detail", what)));
}
