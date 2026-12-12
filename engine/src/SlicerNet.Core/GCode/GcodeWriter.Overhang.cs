using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Arcs;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.GCode;

/// <summary>写出器的悬垂部分，照原版行为〔Lix GCode.cpp〕。墙路径按 Overhang wall 标记切成几段（原版在生墙时就切成不同角色的路径），每段单独估计；逐段写速度：变化超过 60 mm/min 才写，回到原速 60 mm/min 内写回原速。</summary>
internal sealed partial class GcodeWriter
{
    private readonly Dictionary<PolygonSet, Walls.EdgeTree> _lowerGrids = new(ReferenceEqualityComparer.Instance);

    private int _lowerGridsLayer = -1;

    /// <summary>
    /// 下层轮廓与内档的距离树缓存，只在同一层内复用（同先行线程）：换层即清空，不把整份打印各层的树都留到写完（大模型每层的树很大）。清空只少了缓存，结果不变。
    /// </summary>
    private Dictionary<PolygonSet, Walls.EdgeTree> LowerGrids(OutputLayer layer)
    {
        if (layer.Index != _lowerGridsLayer)
        {
            _lowerGrids.Clear();
            _lowerGridsLayer = layer.Index;
        }

        return _lowerGrids;
    }

    /// <summary>一段：角色、线宽、点（开折线）、逐点处理结果与是否变速（变速才按段写，否则按原点整段写）。</summary>
    private sealed record OverhangPiece(ExtrusionRole Role, long WidthNm, long HeightNm, bool FirstLayer, Point2[] Points, List<OverhangQuality.Processed>? Processed, bool[]? FanOn)
    {
        /// <summary>Z 抗锯齿的逐点偏移（与 <see cref="Points"/> 一一对应）；非轮廓路径为 null。</summary>
        public long[]? Dz { get; init; }
    }

    /// <summary>
    /// 需要按段写出时给出各段；否则 null（照原写法）。条件同原版：非首层；外墙、内墙、桥接、内部桥接；开了悬垂降速或悬垂风扇；有下一层轮廓。
    /// 只有一段、速度不变、风扇不切换时也返回 null，输出与原写法相同。
    /// </summary>
    private List<OverhangPiece>? OverhangPieces(ExtrusionPath p, OutputLayer layer, FilamentSettings fil) =>
        _modelPieces.TryGetValue(p, out (WriterSettings S, FilamentSettings Fil, List<OverhangPiece>? Pieces) m) && ReferenceEquals(m.S, _s) && ReferenceEquals(m.Fil, fil)
            ? m.Pieces
            : _prefetch is { } pf && pf.TryTake(p, layer.Index, _s, fil, p.Slope, out List<OverhangPiece>? taken)
                ? taken
                : ComputeOverhangPieces(p, layer, fil, _s, p.Slope, LowerGrids(layer));

    /// <summary>层时间模型为本层求过的分段（先行没有的路径），写出时沿用，不重复估计；每层构造冷却计划前清空。</summary>
    private readonly Dictionary<ExtrusionPath, (WriterSettings S, FilamentSettings Fil, List<OverhangPiece>? Pieces)> _modelPieces = new(ReferenceEqualityComparer.Instance);

    /// <summary>路径按圆弧段写出时的圆弧表〔Lix GCode.cpp：enable_arc_fitting 开、非 spiral_mode、非斜坡（scarf）路径才用 fitting_result〕；否则 null。</summary>
    internal static PathArcs? ArcsOf(ExtrusionPath p, WriterSettings s) => s.ArcsOn && p.Slope is null ? p.Arcs : null;

    /// <summary>弧长不短于 <see cref="ArcMinLengthMm"/>：短于它的圆弧照原版整段跳过（不写、不计 E 与时间）。层时间模型据此计圆弧或跳过；写出器另按写出位置判 2 µm（<see
    /// cref="TryExtrudeArc"/>），不写时按链上各点的直线计，时间差可忽略。</summary>
    internal static bool ArcWritable(in ArcSegment arc) => arc.Length / 1e6 >= ArcMinLengthMm;

    /// <summary>层时间模型用的逐段（长度 mm，降速前速度 mm/s）：与 <see cref="WriteOverhangPiece"/> 同一组分段与写出点；速度变化照原版规则（与上一次写的速度差 &gt; 60 mm/min 才换，与基准差 ≤
    /// 60 mm/min 时回到基准），按降速前的值判。不按段写出的路径返回 null。</summary>
    private List<(double LengthMm, double SpeedMmS, long ENm, int FLines, double LeadFeedMmS, ExtrusionRole Role, bool Joins)>? OverhangModelTerms(ExtrusionPath p, WriterSettings s, FilamentSettings fil, OutputLayer layer)
    {
        List<OverhangPiece>? pieces;
        if (_prefetch is { } pf && pf.TryTake(p, layer.Index, s, fil, p.Slope, out List<OverhangPiece>? taken))
        {
            pieces = taken;
        }
        else
        {
            pieces = ComputeOverhangPieces(p, layer, fil, s, p.Slope, LowerGrids(layer));
            _modelPieces[p] = (s, fil, pieces);
        }

        if (pieces is null)
        {
            return null;
        }

        int speedLayer = SpeedPlanner.SpeedLayer(p, GLayer(layer), s.RaftLayers);
        var terms = new List<(double LengthMm, double SpeedMmS, long ENm, int FLines, double LeadFeedMmS, ExtrusionRole Role, bool Joins)>();
        foreach (OverhangPiece piece in pieces)
        {
            double baseFeed = SpeedPlanner.FeedMmPerMin(SpeedPlanner.ExtrusionSpeed(piece.Role, speedLayer, piece.WidthNm, piece.HeightNm, fil, s, p.Slope, SpeedPlanner.SmallPerimeterSpeed(p, piece.Role, s), piece.FirstLayer));
            double k = Flow(s, piece.Role, piece.FirstLayer, fil);
            bool joins = Config.OverhangCoolingThreshold.Joins(piece.Role, fil.CoolingOrThrow().OverhangCoolingThresholdPercent, Config.OverhangCoolingThreshold.MinOverlap(piece.Processed));
            if (piece.Processed is not { } proc)
            {
                PathArcs? arcs = ArcsOf(p, s);
                for (int i = 1; i < piece.Points.Length; i++)
                {
                    // 不变速的段：原版每段（每条路径）开头一行速度行。圆弧链按弧长计一段（与 WriteOverhangPiece 同一判据）。
                    if (arcs is not null && arcs.TryMatch(piece.Points, false, i - 1, out ArcSegment arc, out int end))
                    {
                        if (!ArcWritable(arc))
                        {
                            i = end; // 原版跳过的退化圆弧
                            continue;
                        }

                        terms.Add((arc.Length / 1e6, baseFeed / 60.0, ExtrusionMath.FilamentLengthNmOfMm(arc.Length / 1e6, piece.WidthNm, piece.HeightNm, fil, k), i == 1 ? 1 : 0, 0, piece.Role, joins));
                        i = end;
                        continue;
                    }

                    terms.Add((ExtrusionMath.XyLengthMm(piece.Points[i - 1], piece.Points[i]), baseFeed / 60.0,
                        ExtrusionMath.FilamentLengthNm(piece.Points[i - 1], piece.Points[i], piece.WidthNm, piece.HeightNm, fil, k), i == 1 ? 1 : 0, 0, piece.Role, joins));
                }

                continue;
            }

            (Point2[] at, double[] speed, bool[] _, bool[] _) = OnWrittenSegments(proc, piece.FanOn!, piece.Points);
            double last = SpeedPlanner.FeedMmPerMin(speed[0]);
            for (int i = 1; i < at.Length; i++)
            {
                // 速度行照原版生成时的写法计数：开头一行（取首段速度，单独记）；每段差 > 60 mm/min 换速一行，否则与基准差 ≤ 60 mm/min 时写回基准一行（相同也写）。
                double lead = i == 1 ? SpeedPlanner.FeedMmPerMin(speed[0]) / 60.0 : 0;
                int fLines = 0;
                double next = SpeedPlanner.FeedMmPerMin(speed[i - 1]);
                if (Math.Abs(last - next) > 60)
                {
                    last = next;
                    fLines++;
                }
                else if (Math.Abs(baseFeed - next) <= 60)
                {
                    last = baseFeed;
                    fLines++;
                }

                terms.Add((ExtrusionMath.XyLengthMm(at[i - 1], at[i]), last / 60.0, ExtrusionMath.FilamentLengthNm(at[i - 1], at[i], piece.WidthNm, piece.HeightNm, fil, k), fLines, lead, piece.Role, joins));
            }
        }

        return terms;
    }

    /// <summary>同 <see cref="OverhangPieces"/>，同一路径只求一次：空驶加速度要在空驶之前知道目标的首段角色，挤出时沿用同一结果。斜坡取路径自己的（与 BeginSlope 设定的相同）。</summary>
    private List<OverhangPiece>? PiecesOf(ExtrusionPath p, OutputLayer layer, FilamentSettings fil)
    {
        if (_piecesFor is { } c && ReferenceEquals(c.Path, p))
        {
            return c.Pieces;
        }

        List<OverhangPiece>? pieces = OverhangPieces(p, layer, fil);
        _piecesFor = (p, pieces);
        return pieces;
    }

    private (ExtrusionPath Path, List<OverhangPiece>? Pieces)? _piecesFor;

    /// <summary>空驶加速度已写出（或已判定不写）的目标路径：同一次空驶只定一次。</summary>
    private ExtrusionPath? _travelAccelFor;

    /// <summary>未留段的无塔换刀已先回位时，下一片段开头判短空驶所用的起点（换刀前位置，内部坐标）；用一次即清。</summary>
    private Point2? _travelAccelFrom;

    /// <summary>到 <paramref name="p"/> 起点那次空驶的加速度〔Lix GCode.cpp〕：首层取首层空驶加速度；其他层 XY 长度 &lt; 回抽最小空驶距离且目标首段为外墙时取外墙加速度、为悬垂外墙时取桥接加速度（未设为
    /// 0，不写）；否则取空驶加速度。同一路径只定一次；位置未知按长空驶。</summary>
    private void WriteTravelAccel(ExtrusionPath p, OutputLayer layer)
    {
        if (ReferenceEquals(_travelAccelFor, p))
        {
            return;
        }

        _travelAccelFor = p;
        Point2? fromOverride = _travelAccelFrom;
        _travelAccelFrom = null;
        int a = SpeedPlanner.Acceleration(null, layer.Index == 0, _s);
        string what = layer.Index == 0 ? "initial_layer_travel" : "travel";
        bool shortToOuter = false; // 拐角速度：到外墙或悬垂外墙的短空驶取 outer_wall_jerk〔Lix GCode.cpp〕
        Point2? at = fromOverride ?? (_m.X is long x && _m.Y is long y ? _job.Objects.Translation.ToInternal(new Point2(x, y)) : null);
        if (layer.Index != 0 && at is Point2 from)
        {
            FilamentSettings fil = _s.Filament(_tool);
            if (TravelPlanner.TravelLengthNm(from, p.Points[0]) < fil.RetractMinTravelNm)
            {
                List<OverhangPiece>? pieces = PiecesOf(p, layer, fil);
                ExtrusionRole target = pieces is { Count: > 0 } ? pieces[0].Role : p.Role;
                shortToOuter = target is ExtrusionRole.OuterWall or ExtrusionRole.OverhangWall;
                (a, what) = target switch
                {
                    ExtrusionRole.OuterWall => (_s.ShortTravelOuterAccel, "short travel to OuterWall"),
                    ExtrusionRole.OverhangWall => (_s.ShortTravelOverhangAccel, "short travel to OverhangWall"),
                    _ => (a, what),
                };
            }
        }

        WriteAccelValue(a, what, jerk: _s.Jerk.TravelTo(layer.Index == 0, shortToOuter));
    }

    /// <summary>同 <see cref="OverhangPieces"/> 的纯函数形式：结果只取决于路径、层、耗材、写出设置与斜坡；<paramref name="grids"/> 只是缓存。</summary>
    private static List<OverhangPiece>? ComputeOverhangPieces(ExtrusionPath p, OutputLayer layer, FilamentSettings fil, WriterSettings s, ScarfSlope? slope, Dictionary<PolygonSet, Walls.EdgeTree> grids)
    {
        FilamentCooling? cooling = fil.Cooling;
        bool fanEnabled = cooling is { EnableOverhangBridgeFan: true };
        bool processable = !p.FirstLayer && layer.Index >= 1 && p.LowerOutline is not null && s.OverhangSpeeds is not null && (s.EnableOverhangSpeed || fanEnabled)
            && p.Role is ExtrusionRole.OuterWall or ExtrusionRole.InnerWall or ExtrusionRole.Bridge or ExtrusionRole.InternalBridge;
        if (!processable)
        {
            // 悬垂降速与悬垂风扇都关时原版仍按 Overhang wall 段出线（桥流量、bridge_speed），只是不按悬垂程度变速。
            return p.Role is ExtrusionRole.OuterWall or ExtrusionRole.InnerWall ? PlainOverhangPieces(p, fil, s) : null;
        }

        PolygonSet lower = p.LowerOutline!;
        SpeedTable table = s.OverhangSpeeds!;
        Walls.CurledLineSet? curled = table.SlowdownForCurled ? p.CurledBelow : null; // 卷边降速只在 slowdown_for_curled_perimeters = 1 时〔Lix GCode.cpp〕

        if (!grids.TryGetValue(lower, out Walls.EdgeTree? grid))
        {
            grid = new Walls.EdgeTree(lower);
            grids[lower] = grid;
        }

        if (s.EnableOverhangSpeed && p.Role is ExtrusionRole.OuterWall or ExtrusionRole.InnerWall)
        {
            return ComputeBambuPieces(p, layer, fil, s, slope, grids, grid, table.Bambu); // 外墙、内墙按 Bambu 悬垂程度定速
        }

        // 其余（桥接、内部桥接路径；悬垂降速关而悬垂风扇开时的墙）照 Orca / Lix 逐点估计。按 Overhang wall 标记切段；闭合路径首点补在末尾（原版环路首末点重合）。
        ReadOnlySpan<Point2> pts = p.Points;
        int segs = pts.Length - 1 + (p.Closed ? 1 : 0);
        var pieces = new List<OverhangPiece>();
        int start = 0;
        while (start < segs)
        {
            bool overhang = p.OverhangSegments is { } f && f[start];
            int end = start;
            while (end + 1 < segs && (p.OverhangSegments is { } g ? g[end + 1] : false) == overhang)
            {
                end++;
            }

            var piecePts = new Point2[end - start + 2];
            for (int i = start; i <= end + 1; i++)
            {
                piecePts[i - start] = pts[i % pts.Length];
            }

            ExtrusionRole role = overhang ? ExtrusionRole.OverhangWall : p.Role;
            (long width, long height) = overhang ? OverhangFlow(p, fil, s) : (p.WidthNm, p.HeightNm);
            pieces.Add(Estimate(role, width, height, p.FirstLayer, piecePts, grid, table, fil, cooling, layer, s, slope, SpeedPlanner.SmallPerimeterSpeed(p, role, s), curled) with { Dz = PieceDz(p, start, end) });
            start = end + 1;
        }

        return pieces.Count == 1 && pieces[0].Processed is null && p.OverhangSegments is null ? null : pieces;
    }

    /// <summary>不按悬垂程度变速时的切段：Overhang wall 段按桥流量、角色速度写出；没有 Overhang wall 段时返回 null。</summary>
    private static List<OverhangPiece>? PlainOverhangPieces(ExtrusionPath p, FilamentSettings fil, WriterSettings s)
    {
        if (p.OverhangSegments is not { } flags)
        {
            return null;
        }

        bool any = false;
        for (int i = 0; i < flags.Count && !any; i++)
        {
            any = flags[i];
        }

        if (!any)
        {
            return null;
        }

        ReadOnlySpan<Point2> pts = p.Points;
        int segs = pts.Length - 1 + (p.Closed ? 1 : 0);
        var pieces = new List<OverhangPiece>();
        int start = 0;
        while (start < segs)
        {
            bool overhang = flags[start];
            int end = start;
            while (end + 1 < segs && flags[end + 1] == overhang)
            {
                end++;
            }

            var piecePts = new Point2[end - start + 2];
            for (int i = start; i <= end + 1; i++)
            {
                piecePts[i - start] = pts[i % pts.Length];
            }

            (long width, long height) = overhang ? OverhangFlow(p, fil, s) : (p.WidthNm, p.HeightNm);
            pieces.Add(new OverhangPiece(overhang ? ExtrusionRole.OverhangWall : p.Role, width, height, p.FirstLayer, piecePts, null, null) { Dz = PieceDz(p, start, end) });
            start = end + 1;
        }

        return pieces;
    }

    /// <summary>
    /// Overhang wall 段的线宽与截面高〔Lix LayerRegion.cpp bridging_flow(frPerimeter, thick_bridges)〕：厚桥时 w = h =
    /// d_b·√r（<c>bridge_line_width</c>，0 时喷嘴直径；圆截面；r = <c>bridge_flow</c>）；
    /// 否则 w = <c>bridge_line_width</c>（0 时内墙线宽）、h 为路径层厚，截面按 r 换算（保持线距，<see cref="Paths.BridgeFlow.FlatNm"/>）。
    /// 变线宽墙非厚桥保留本段线宽，不乘 r〔Lix VariableWidth.cpp with_width〕。只用于墙（外墙、内墙）的悬空段；桥接路径本身不在此改写。
    /// </summary>
    private static (long Width, long Height) OverhangFlow(ExtrusionPath p, FilamentSettings fil, WriterSettings s)
    {
        (long w0, long h0) = BridgeOverhangFlow(p, fil, s);
        if (p.LocalZOriginal is null)
        {
            return (w0, h0);
        }

        // Local-Z 子层片段：原版 Overhang wall 段先带自己的桥接流量，裁成子层时再 apply_local_z_flow_height_override：截面高 = 流量高 h，mm3_per_mm 乘 h / 段高。
        // 本实现按截面积公式反求线宽使面积相同（与原版的已知差异）。槽位式混色子层片段原版 mm3_per_mm 乘 子层高 / 槽层高〔Lix GCode.cpp〕，比例随路径带上（SubLayerFlowRatio）。
        long h = p.HeightNm;
        double area = p.SubLayerFlowRatio is double ratio ? ExtrusionMath.CrossSectionMm2(w0, h0) * ratio : ExtrusionMath.CrossSectionMm2(w0, h0) * h / h0;
        double hm = h / 1e6;
        long w = Math.Max(1, (long)Mixed.CText.RoundHalfAway(((area / hm) + (ExtrusionMath.Gamma * hm)) * 1e6));
        return (w, h);
    }

    // 段的桥接流量；Local-Z 子层片段按裁剪前的线宽与截面高求（原版段流量在裁剪之前已定）。
    private static (long Width, long Height) BridgeOverhangFlow(ExtrusionPath p, FilamentSettings fil, WriterSettings s)
    {
        long pw = p.LocalZOriginal?.WidthNm ?? p.WidthNm;
        long ph = p.LocalZOriginal?.HeightNm ?? p.HeightNm;
        if (p.Role is not (ExtrusionRole.OuterWall or ExtrusionRole.InnerWall))
        {
            return (fil.BridgeLineWidthNm > 0 ? fil.BridgeLineWidthNm : pw, ph);
        }

        if (s.ThickBridges)
        {
            long d = Paths.BridgeFlow.ThickDiameterNm(fil.BridgeLineWidthNm > 0 ? fil.BridgeLineWidthNm : fil.NozzleDiameterNm, s.BridgeFlowRatio);
            return (d, d);
        }

        if (p.VariableWidth)
        {
            return (pw, ph); // 变线宽墙非厚桥：保留本段线宽〔Lix ExtrusionLine.cpp extrusion_paths_append、VariableWidth.cpp with_width〕
        }

        long w = fil.BridgeLineWidthNm > 0 ? fil.BridgeLineWidthNm : fil.InnerWallWidthNm > 0 ? fil.InnerWallWidthNm : pw;
        (long fw, long fh, _) = Paths.BridgeFlow.FlatNm(w, ph, s.BridgeFlowRatio);
        return (fw, fh);
    }

    private static OverhangPiece Estimate(ExtrusionRole role, long width, long height, bool first, Point2[] points, Walls.EdgeTree grid, SpeedTable table, FilamentSettings fil,
        FilamentCooling? cooling, OutputLayer layer, WriterSettings s, ScarfSlope? slope, double? smallPerimeter, Walls.CurledLineSet? curled)
    {
        int speedLayer = layer.Index; // 悬垂估速在预取线程中按输出层号
        double original = SpeedPlanner.ExtrusionSpeed(role, speedLayer, width, height, fil, s, slope, smallPerimeter, first); // 小周长墙环的显式速度作原速度，参考速度仍取墙速度〔Lix GCode.cpp〕
        double ak = ExtrusionMath.CrossSectionMm2(width, height) * Flow(s, role, first, fil) * (slope?.FlowRatio ?? 1.0);
        double refSpeed = s.RoleSpeed.TryGetValue(role == ExtrusionRole.OuterWall ? ExtrusionRole.OuterWall : ExtrusionRole.InnerWall, out double rs) ? rs : original;
        if (refSpeed == 0 && fil.MaxVolumetricSpeed > 0 && ak > 0)
        {
            refSpeed = fil.MaxVolumetricSpeed / ak;
        }

        if (fil.MaxVolumetricSpeed > 0 && ak > 0)
        {
            refSpeed = Math.Min(refSpeed, fil.MaxVolumetricSpeed / ak);
        }

        if (slope is { } sl)
        {
            refSpeed = sl.Speed(refSpeed); // 斜接缝段的悬垂参考速度〔Lix GCode.cpp〕
        }

        bool fanEnabled = cooling is { EnableOverhangBridgeFan: true };
        double fanThreshold = fanEnabled && role is not (ExtrusionRole.Bridge or ExtrusionRole.OverhangWall)
            ? OverhangQuality.FanOverlapThreshold(cooling!.OverhangFanThresholdPercent)
            : -1;
        List<OverhangQuality.Processed> proc = OverhangQuality.Estimate(points, grid, width / 1e6, refSpeed, original, table, fanThreshold, curled, height / 1e6);
        bool variable = false;
        foreach (OverhangQuality.Processed q in proc)
        {
            variable |= Math.Abs(q.Speed - original) > 1;
        }

        if (fanEnabled)
        {
            if (!s.EnableOverhangSpeed)
            {
                for (int i = 0; i < proc.Count; i++)
                {
                    proc[i] = proc[i] with { Speed = original };
                }
            }

            variable = proc.Count > 1;
        }

        if (!variable)
        {
            return new OverhangPiece(role, width, height, first, points, null, null);
        }

        var fan = new bool[proc.Count];
        bool pre = fanEnabled && FanCheck(role, proc[0].Overlap, cooling!);
        for (int i = 1; i < proc.Count; i++)
        {
            bool cur = fanEnabled && FanCheck(role, proc[i].Overlap, cooling!);
            fan[i] = role == ExtrusionRole.InternalBridge || (pre && cur);
            pre = cur;
        }

        return new OverhangPiece(role, width, height, first, points, proc, fan);
    }

    /// <summary>原版 <c>check_overhang_fan</c>：桥接与 Overhang wall 恒开；阈值 0% 时只外墙开；否则重叠率 ≤ 阈值时开。</summary>
    private static bool FanCheck(ExtrusionRole role, double overlap, FilamentCooling c)
    {
        if (role is ExtrusionRole.Bridge or ExtrusionRole.OverhangWall)
        {
            return true;
        }

        if (c.OverhangFanThresholdPercent == 0)
        {
            return role == ExtrusionRole.OuterWall;
        }

        double t = OverhangQuality.FanOverlapThreshold(c.OverhangFanThresholdPercent);
        return t >= 0 && overlap <= t;
    }

    /// <summary>流量系数。<c>bridge_flow</c> 不在此乘：原版只在截面上施加（<see cref="OverhangFlow"/>、P6 桥接线宽）。</summary>
    private double Flow(ExtrusionRole role, bool first, FilamentSettings fil) => Flow(_s, role, first, fil);

    private static double Flow(WriterSettings s, ExtrusionRole role, bool first, FilamentSettings fil) => ExtrusionMath.FlowFactor(role, first, fil, s);

    private void WriteOverhangPiece(OverhangPiece piece, OutputLayer layer, CoolingFeed? cap, FilamentSettings fil, int speedLayer, TaskTranslation t, double? smallPerimeter, PathArcs? arcs = null)
    {
        _contourTopNm = layer.ZNm;
        if (piece.Dz is { } dz0)
        {
            ContourZMove(layer.ZNm + dz0[0]); // 每段为原版一条路径：首点 Z 未到时补纯 Z 移动
        }

        WriteAccel(piece.Role, piece.FirstLayer); // 每段在 ;TYPE: 之前
        _extrudeComment = Description(piece.Role);
        RoleChangeTemplates(piece.Role, layer);
        WriteRoleTags(piece.Role, piece.WidthNm, piece.HeightNm);
        BeginExtrusionBlock(piece.Role); // 每段一块（原版每段各走一次 _extrude）
        double k = Flow(piece.Role, piece.FirstLayer, fil);
        double mm3 = EffectiveMm3(piece.WidthNm, piece.HeightNm, k);
        double ePerMm = ExtrusionMath.EPerMm(piece.WidthNm, piece.HeightNm, piece.Role, piece.FirstLayer, fil, _s, _slope?.FlowRatio ?? 1.0);
        bool paEvaluated = AdaptivePaTag(piece.Role, mm3, piece.FirstLayer, fil);
        double baseRawFeed = SpeedPlanner.FeedMmPerMin(SpeedPlanner.ExtrusionSpeed(piece.Role, speedLayer, piece.WidthNm, piece.HeightNm, fil, _s, _slope, smallPerimeter, piece.FirstLayer));
        bool joins = Config.OverhangCoolingThreshold.Joins(piece.Role, fil.CoolingOrThrow().OverhangCoolingThresholdPercent, Config.OverhangCoolingThreshold.MinOverlap(piece.Processed));
        MarkBlockCooling(joins);
        if (!joins || SpeedPlanner.OuterWallExempt(fil.CoolingOrThrow(), piece.Role))
        {
            cap = null; // dont_slow_down_outer_wall：本段（原版一条路径）不封顶；不参与冷却降速的段（D-CFG-015 2.2）同样不封顶
        }

        double baseFeed = Capped(baseRawFeed, cap);
        if (piece.Processed is not { } proc)
        {
            if (!paEvaluated)
            {
                AdaptivePaRamp(_paFeed, baseRawFeed, mm3, piece.Role, piece.FirstLayer, fil);
            }

            _paFeed = baseRawFeed;
            Emit(TryCooledFeed(baseFeed, cap, out int fn), fn);
            for (int i = 1; i < piece.Points.Length; i++)
            {
                // 不变速的段按圆弧链写 G2 / G3（variable_speed 时不用圆弧〔Lix GCode.cpp〕）；斜坡段不传圆弧表。
                if (arcs is not null && arcs.TryMatch(piece.Points, false, i - 1, out ArcSegment arc, out int end) && TryExtrudeArc(arc, ePerMm, t))
                {
                    i = end;
                    continue;
                }

                ExtrudeTo(piece.Points[i - 1], piece.Points[i], piece, ePerMm, t, dzA: piece.Dz?[i - 1], dz: piece.Dz?[i]);
            }

            EndExtrusionBlock();
            return;
        }

        // 换速按降速前的值判，写出时再封顶：原版生成时按原速度判 60 mm/min 规则，降速在其后的冷却缓冲里改写各速度行。
        double baseRaw = SpeedPlanner.FeedMmPerMin(SpeedPlanner.ExtrusionSpeed(piece.Role, speedLayer, piece.WidthNm, piece.HeightNm, fil, _s, _slope, smallPerimeter, piece.FirstLayer));
        (Point2[] at, double[] speed, bool[] fan, bool[] split) = OnWrittenSegments(proc, piece.FanOn!, piece.Points);
        long[]? atDz = WrittenDz(piece, at, split);
        double last = SpeedPlanner.FeedMmPerMin(speed[0]);
        Emit(TryCooledFeed(Capped(last, cap), cap, out int f0), f0);
        for (int i = 1; i < at.Length; i++)
        {
            SetOverhangFan(fan[i], piece.Role, layer, fil);
            double next = SpeedPlanner.FeedMmPerMin(speed[i - 1]);
            AdaptivePaRamp(last, next, mm3, piece.Role, piece.FirstLayer, fil, variable: true); // 逐点变速时不看是否已求值
            if (Math.Abs(last - next) > 60)
            {
                Emit(TryCooledFeed(Capped(next, cap), cap, out int fa), fa);
                last = next;
            }
            else if (Math.Abs(baseRaw - next) <= 60 && last != baseRaw)
            {
                Emit(TryCooledFeed(Capped(baseRaw, cap), cap, out int fb), fb);
                last = baseRaw;
            }

            ExtrudeTo(at[i - 1], at[i], piece, ePerMm, t, split[i], atDz?[i - 1], atDz?[i], writtenLength: true);
        }

        _paFeed = last;
        EndExtrusionBlock();
    }

    /// <summary>
    /// 写出点照原版：估计插入的变速点（越界交点、内部探测点、端部切分点，<see cref="OverhangQuality.Estimate"/>）按自己的坐标写，与原路径点一样按写出精度取三位小数〔Lix GCode.cpp
    /// point_to_gcode_quantized〕，不吸附到量化段的 1 µm 格点。
    /// 返回写出点、各点起始那一段的速度、各点结束那一段的风扇（第 0 项不用）与各点是否为插入的变速点（W-1 对这些点放宽到写出取整误差，<see cref="GcStreamLine.EndsAtOverhangSplit"/>）。
    /// </summary>
    private static (Point2[] P, double[] Speed, bool[] Fan, bool[] Split) OnWrittenSegments(List<OverhangQuality.Processed> proc, bool[] fanOn, Point2[] pts)
    {
        var outP = new Point2[proc.Count];
        var outS = new double[proc.Count];
        var split = new bool[proc.Count];
        int j = 0;
        for (int i = 0; i < proc.Count; i++)
        {
            outP[i] = proc[i].P;
            outS[i] = proc[i].Speed;
            if (j < pts.Length && proc[i].P == pts[j])
            {
                j++;
            }
            else
            {
                split[i] = true;
            }
        }

        return (outP, outS, (bool[])fanOn.Clone(), split);
    }

    private static double Capped(double feed, CoolingFeed? cap) => cap is CoolingFeed c && c.Slows(feed) ? c.Apply(feed) : feed;

    /// <summary>
    /// 一段挤出（零 XY 位移的段只累计 E）。<paramref name="dzA"/>、<paramref name="dz"/> 为段起点、终点的 Z 抗锯齿偏移（E 按三维长度）；只变 Z 的零长段由下一段开头的纯 Z 移动写出。
    /// <paramref name="writtenLength"/>：原版变速分支：长度取写出坐标之间的长度（<see cref="WrittenLengthMm"/>），不足 <see cref="ArcMinLengthMm"/> 的段整段跳过（不写、E 不计）。
    /// E 照原版：dE = <paramref name="ePerMm"/> × L × 轮廓 / 斜坡系数（double），逐行独立取整写出（<see cref="PlainExtrusionUnits"/>）。
    /// </summary>
    private void ExtrudeTo(Point2 a, Point2 b, OverhangPiece piece, double ePerMm, TaskTranslation t, bool splitPoint = false, long? dzA = null, long? dz = null, bool writtenLength = false)
    {
        (long? z, double ef) = dz is long d ? ContourStep(d, piece.HeightNm, piece.Role, _contourTopNm, _m) : SlopeStep(a, b);
        Point2 bb = t.ToBed(b);
        double lengthMm;
        if (writtenLength)
        {
            lengthMm = WrittenLengthMm(bb, dzA, dz);
            if (!(lengthMm >= ArcMinLengthMm))
            {
                return; // 原版 line_length < EPSILON 时 continue：不写、不计 E
            }
        }
        else
        {
            lengthMm = dz is long db && dzA is long da ? ContourLengthMm(a, b, da, db) : ExtrusionMath.XyLengthMm(a, b); // 轮廓段按三维长度
        }

        double dE = ePerMm * lengthMm * ef; // 墙、桥不做小面积补偿〔Lix GCode.cpp〕
        if (!KeepZeroXySegmentsFault.Value && !_m.WouldWriteXy(bb.X, bb.Y))
        {
            // 只变 Z 的段（XY 写出不变）：量并入下一条逐行取整的挤出行（同普通写法的零长段顺延）。
            long eNm = ExtrusionMath.MmToNm(dE);
            _acc.Add(_tool.Value, eNm);
            _zeroCarryNm = _zeroCarryTool == _tool.Value ? _zeroCarryNm + eNm : eNm;
            _zeroCarryTool = _tool.Value;
            return;
        }

        long units = PlainExtrusionUnits(dE);
        bool written = _m.TryExtrude(_buf, bb.X, bb.Y, z, units, dE != 0, out int mn);
        Emit(written, mn, _extrudeComment); // E0 照原版
        if (written && splitPoint)
        {
            GcStreamLine last = Stream.Lines[^1];
            last.EndsAtOverhangSplit = true; // 终点为插入的悬垂变速点（W-1 按写出取整误差放宽）
        }

        TimelapseInline(bb); // 最远点行内拍照〔Lix GCode.cpp〕
    }

    /// <summary>
    /// 从当前写出位置到 <paramref name="bed"/> 的写出长度（mm）〔Lix GCode.cpp：<c>point_to_gcode_quantized</c> 即 <c>std::round(v × 1000) ×
    /// 0.001</c>〕：两端 XY 取写出坐标（减头偏移后的 1 µm 格）；
    /// 轮廓段的 Z 分量取两端 Z 抗锯齿偏移各自按 1 µm 四舍五入（远离零）后的差，否则为 0。位置未知时按 0 长（不会出现：变速分支之前已定位）。
    /// </summary>
    private double WrittenLengthMm(Point2 bed, long? dzA, long? dzB)
    {
        if (_m.X is not long px || _m.Y is not long py)
        {
            return 0;
        }

        double dx = Mm(WriteGrid.Round(bed.X - _m.HeadOffsetXNm)) - Mm(WriteGrid.Round(px - _m.HeadOffsetXNm));
        double dy = Mm(WriteGrid.Round(bed.Y - _m.HeadOffsetYNm)) - Mm(WriteGrid.Round(py - _m.HeadOffsetYNm));
        double dzq = dzA is long za && dzB is long zb ? Mm(RoundAwayUm(zb)) - Mm(RoundAwayUm(za)) : 0;
        return Math.Sqrt((dx * dx) + (dy * dy) + (dzq * dzq));

        static double Mm(long gridNm) => (gridNm / WriteGrid.StepNm) * 0.001;
        static long RoundAwayUm(long nm) => (nm >= 0 ? (nm + 500) / 1000 : -((-nm + 500) / 1000)) * WriteGrid.StepNm;
    }

    /// <summary>圆弧挤出的最短弧长（mm）：原版 <c>EPSILON</c>〔Lix libslic3r.h〕，弧长更短的圆弧不写。</summary>
    private const double ArcMinLengthMm = 1e-4;

    /// <summary>
    /// 一段圆弧挤出〔Lix GCode.cpp：dE = e_per_mm × 弧长；I J = point_to_gcode(圆心) − point_to_gcode(起点)；GCodeWriter.cpp extrude_arc_to_xy〕：dE =
    /// <paramref name="ePerMm"/> × 弧长 × 小面积补偿（double），同直线段逐行独立取整写出；位置停在圆弧终点，计时按弧长。
    /// 弧长短于 <see cref="ArcMinLengthMm"/> 时照原版整段跳过：不写、E 不计、位置不动，返回真（终点离起点不到 0.1 µm，下一段从当前写出位置接上，不留空移缺口）。
    /// 终点写出后离当前写出位置不到 <see cref="WriteGrid.MinExtrusionStepNm"/> 时不写圆弧、返回假，由调用方按直线逐点写链上各点（原版此时写出终点等于起点的 G2 / G3，固件中是整圆，不能写；整段跳过则长弧会丢量留缺口）。
    /// </summary>
    /// <param name="saf">小面积流量补偿系数，乘在 e_per_mm × 弧长之后（原版 <c>modify_flow</c>）；改动了 E 时注释加后缀。</param>
    private bool TryExtrudeArc(in ArcSegment arc, double ePerMm, TaskTranslation t, double saf = 1.0)
    {
        double lengthMm = arc.Length / 1e6;
        if (!(lengthMm >= ArcMinLengthMm))
        {
            return true;
        }

        Point2 eb = t.ToBed(arc.EndPoint);
        if (!_m.WouldWriteExtrusionXy(eb.X, eb.Y))
        {
            return false;
        }

        double dE = ePerMm * lengthMm * saf;
        long units = PlainExtrusionUnits(dE);
        long iNm = arc.Center.X - arc.StartPoint.X;
        long jNm = arc.Center.Y - arc.StartPoint.Y;
        string? comment = saf != 1.0 ? SmallAreaFlowComment(ePerMm * lengthMm, lengthMm) : _extrudeComment;
        Emit(_m.TryArc(_buf, eb.X, eb.Y, iNm, jNm, units, arc.Direction == ArcDirection.Ccw, out int an), an, arc.Length, comment);
        TimelapseInline(eb); // 最远点行内拍照：圆弧终点〔Lix GCode.cpp〕
        return true;
    }

    /// <summary>悬垂风扇：要开时写 <c>overhang_fan_speed</c>（内部桥接且 <c>internal_bridge_fan_speed</c> ≥ 0 时写它）；关时写回本层常规值。前
    /// <c>close_fan_the_first_x_layers</c> 层不切换；常规值已不低于悬垂风扇时不写（专用值除外）；相同值不重复写（<see cref="WriteFan"/>）。</summary>
    private void SetOverhangFan(bool on, ExtrusionRole role, OutputLayer layer, FilamentSettings fil)
    {
        if (fil.Cooling is not { } c || GLayer(layer) < c.CloseFanFirstLayers)
        {
            return;
        }

        (int part, int aux) = FanTargets(_tool, GLayer(layer));
        if (!on)
        {
            WriteFan(part, aux, force: false);
            return;
        }

        bool special = role == ExtrusionRole.InternalBridge && c.InternalBridgeFanPercent >= 0;
        if (!special && !c.EnableOverhangBridgeFan)
        {
            return;
        }

        // 悬垂目标值随风扇爬升；内部桥专用值不爬升〔Lix CoolingBuffer〕。
        int target = SpeedPlanner.PartFanCount(special ? c.InternalBridgeFanPercent : SpeedPlanner.Ramp(c, GLayer(layer), c.OverhangFanPercent));
        if (special || target > part)
        {
            WriteFan(target, aux, force: false);
        }
    }

    /// <summary>路径结束：风扇写回本层常规值（该段打完立即写回）。</summary>
    private void EndOverhangFan(OutputLayer layer)
    {
        if (_s.Filament(_tool).Cooling is { } c && GLayer(layer) >= c.CloseFanFirstLayers)
        {
            (int part, int aux) = FanTargets(_tool, GLayer(layer));
            WriteFan(part, aux, force: false);
        }
    }
}
