using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.ToolChange.Lane;

// U1-TCO S14 分道塔生成器〔U1-TCO Core RC1 U1TCO/LaneTower.hpp、LaneTower.cpp，代码照译〕。
// 把一座规划好的塔变成写出器逐项消费的操作序列（塔内局部坐标，mm）；原版写出文本再由 GCode 平移，这里直接给出操作，写出器按同一规则写塔 G1。
// 填层：塔层内方按沿 X 的行铺满，方向交替，自前（低 Y）向后；每行占规划容量的等份，相继来访首尾相接。封层的来访随后打闭合墙。
// 冲刷大于本层余量时填满、打墙、在墙终点上升一塔层，再到上一层的填充前沿继续，同一结果内可跨多层。
// 料架起挤：去料架的来访在换刀之后、头还在料架时写 S6 的 FORCE 起挤，再去塔。

/// <summary>分道塔操作种类。</summary>
internal enum LaneOpKind : byte
{
    /// <summary>"G1 F{F}"（生成器的 feedrate 行；写出器按塔 G1 规则补位置）。</summary>
    Feed,

    /// <summary>空移到 (X, Y)；F &gt; 0 时带 F。</summary>
    Travel,

    /// <summary>挤出到 (X, Y)，E mm；F &gt; 0 时带 F。</summary>
    Extrude,

    /// <summary>上升到下一塔层：Z = 层顶（打印坐标，不含 z_offset），F mm/min。</summary>
    Rise,

    /// <summary>注释 / 标记行，<see cref="LaneOp.Family"/> 为写出器行族。</summary>
    Marker,

    /// <summary>";WIDTH:"，线宽 <see cref="LaneOp.W"/> mm。</summary>
    Width,

    /// <summary>只带 E 的 G1：E &lt; 0 回抽、E &gt; 0 回填，F mm/min（起擦）。</summary>
    Retract,
}

internal readonly record struct LaneOp(LaneOpKind Kind, double X = 0, double Y = 0, double E = 0, double F = 0, double Z = 0, string? Family = null, double W = 0);

/// <summary>一次塔来访（或首层底座）的操作序列。</summary>
internal sealed class LaneBlock
{
    /// <summary>进塔 Z（打印坐标，mm）：首段层顶；底座为首层高。</summary>
    public double PrintZ { get; init; }

    public double LayerHeight { get; init; }

    /// <summary>头块 ";WIDTH:" 的线宽。</summary>
    public double LineWidth { get; init; }

    /// <summary>入口（填充前沿或首行起点），塔内局部坐标。</summary>
    public (double X, double Y) Start { get; init; }

    /// <summary>终点（塔内局部坐标）。</summary>
    public (double X, double Y) End { get; init; }

    /// <summary>上升过的最后层顶（打印坐标）；无上升为 null。</summary>
    public double? EndZ { get; init; }

    /// <summary>有塔上挤出（否则为只去料架：原地换刀，接料架起挤）。</summary>
    public bool InTower { get; init; }

    /// <summary>料架起挤长度 mm（两位小数取整后）；0 为没有。</summary>
    public double DockMm { get; init; }

    /// <summary>冲刷量（塔内，mm³）。</summary>
    public double PurgeMm3 { get; init; }

    /// <summary>回填（落 Z、恢复回抽）之后的操作；底座为全部操作。</summary>
    public List<LaneOp> Ops { get; } = [];

    /// <summary>擦嘴路径：终点起沿最后一段挤出退回至多 2 mm（局部坐标）。</summary>
    public List<(double X, double Y)> WipePath { get; } = [];

    public LaneBlock? Unload { get; set; }

    /// <summary>挤出总量（E 之和，mm）。</summary>
    public double ETotal { get; set; }
}

internal sealed class LaneToolParams
{
    public int Tool { get; init; }
    public double NozzleMm { get; init; } = 0.4;
    public double LineWidthMm { get; init; }           // 0：1.25 × 喷嘴
    public double FilamentAreaMm2 { get; init; } = 2.40528;
    public double PurgeFeedMmMin { get; init; } = 1200;
    public double WallFeedMmMin { get; init; }        // 0：同冲刷
    public double FirstLayerSpeedMmS { get; init; } = 20;
    public string Material { get; init; } = string.Empty;

    public double MaxFlowMm3S { get; init; }

    public double RetractMm { get; init; }

    public double RetractFeedMmMin { get; init; } = 1800;

    public double IroningAreaMm2 { get; init; } = 4;

    public bool SkipScrub { get; init; }

    public double RammingFlowMm3S { get; init; }

    public double LineWidth => LineWidthMm > 0 ? LineWidthMm : 1.25 * NozzleMm;
}

internal sealed class LaneTowerParams
{
    public List<LaneToolParams> Tools { get; } = [];
    public double FirstLayerHeightMm { get; set; } = 0.2;
    public double TravelSpeedMmS { get; set; } = 150;
    public double ZSpeedMmS { get; set; } = 10;
}

internal sealed class LaneTowerGenerator
{
    private const double Eps = 1e-6;

    // Orca 的流量模型：宽 w、高 h 的线按 w − h(1 − π/4) 的间距铺。
    private const double Rounding = 1 - (Math.PI / 4);

    private readonly LaneTower _tower;
    private readonly LaneTowerParams _params;
    private readonly double _wallWidth;

    /// <summary>塔的某个头（或结构头）没有参数、或塔放不下墙时抛 <see cref="ArgumentException"/>。</summary>
    public LaneTowerGenerator(LaneTower tower, LaneTowerParams parameters)
    {
        _tower = tower;
        _params = parameters;
        if (tower.LayerHeightMm <= 0)
        {
            throw new ArgumentException("LaneTowerGenerator: the tower has no layer height");
        }

        _wallWidth = ToolParams(tower.StructureTool).LineWidth;
        if (tower.SideMm - (2 * _wallWidth) <= _wallWidth)
        {
            throw new ArgumentException("LaneTowerGenerator: the tower is too small for its walls");
        }
    }

    private readonly struct Rows
    {
        public double X0 { get; init; }
        public double X1 { get; init; }
        public double Y0 { get; init; }
        public double Pitch { get; init; }
        public int Count { get; init; }
        public double RowMm3 { get; init; }

        /// <summary>换行一段的料 mm³；0 时换行空走（照 Core）。</summary>
        public double StepMm3 { get; init; }

        public LaneRowModel Model { get; init; }

        /// <summary>第 0 行走 +X（Core 恒为真）。</summary>
        public bool Forward0 { get; init; }

        /// <summary>第 0 行在后（高 Y），填充自后向前（Core 恒为假）。</summary>
        public bool FromBack { get; init; }

        /// <summary>第 <paramref name="k"/> 行（可为小数，取行间）的 Y。</summary>
        public double YOf(double k) => Y0 + ((FromBack ? Count - 1 - k : k) * Pitch);

        /// <summary>第 <paramref name="k"/> 行走 +X。</summary>
        public bool PlusX(int k) => (k % 2 == 0) == Forward0;
    }

    /// <summary>塔层 <paramref name="layer"/> 的行向〔Snapmaker Orca 2.4.1 WipeTower2.cpp〕：起点在 4
    /// 个角之间按层轮换，换头的落点、起擦、卸料线不在同一点一层层堆起（实机塔上凸起）。Core 行模型不轮换。</summary>
    private Rows Orient(Rows r, int layer) =>
        _tower.Rows is null ? r : r with { Forward0 = ((layer + 3) % 4) >= 2, FromBack = layer % 2 == 1 };

    private sealed record Landing(double ZTop, double FromMm3, double ToMm3, bool Closes, int Layer = 0);

    /// <summary>原版 WipeTowerWriter2 子集（行文本改为操作），含位置、F 与擦嘴路径。</summary>
    private sealed class Writer
    {
        private readonly double _flowCap;   // mm³/s，0：不封顶
        private readonly double _area;      // 线材截面 mm²
        private double _feed;
        private double _wanted;             // 调用方要的 F（封顶前）
        private readonly List<(double X, double Y)> _trail = []; // 最近一段连续挤出的折线（空移即断）

        public Writer((double X, double Y) start, LaneToolParams tool)
        {
            Pos = start;
            _flowCap = tool.MaxFlowMm3S;
            _area = tool.FilamentAreaMm2;
        }

        public List<LaneOp> Ops { get; } = [];

        public (double X, double Y) Pos { get; set; }

        public double ETotal { get; private set; }

        public void Mark(string family) => Ops.Add(new LaneOp(LaneOpKind.Marker, Family: family));

        public void Width(double w) => Ops.Add(new LaneOp(LaneOpKind.Width, W: w));

        public void Feedrate(double f)
        {
            _wanted = f;
            if (Math.Abs(f - _feed) > Eps)
            {
                Ops.Add(new LaneOp(LaneOpKind.Feed, Pos.X, Pos.Y, F: f));
                _feed = f;
            }
        }

        /// <summary>写出器已写的 F（块头的 G1 F{travel}）：只记模态，不出操作。</summary>
        public void SetFeed(double f)
        {
            _feed = f;
            _wanted = f;
        }

        public void Rise(double z, double f)
        {
            Ops.Add(new LaneOp(LaneOpKind.Rise, Pos.X, Pos.Y, Z: z, F: f));
            _feed = f;
            _wanted = f;
        }

        public void Travel((double X, double Y) p, double f = 0) => Move(p, 0, f);

        /// <summary>只带 E 的 G1（回抽为负、回填为正），F 成为模态。</summary>
        public void Retract(double e, double f)
        {
            Ops.Add(new LaneOp(LaneOpKind.Retract, Pos.X, Pos.Y, E: e, F: f));
            _feed = f;
        }

        public void Extrude((double X, double Y) p, double e, double f = 0) => Move(p, e, f);

        // 闭合环，从离头最近的角起。
        public void Loop((double X, double Y)[] corners, double ePerMm, double f, double travelF)
        {
            int first = 0;
            for (int i = 1; i < corners.Length; i++)
            {
                if (Sq(corners[i], Pos) < Sq(corners[first], Pos))
                {
                    first = i;
                }
            }

            Travel(corners[first], travelF);
            for (int n = 1; n <= corners.Length; n++)
            {
                (double X, double Y) to = corners[(first + n) % corners.Length];
                Extrude(to, Len(to, Pos) * ePerMm, f);
            }
        }

        // 擦嘴：沿最后一段连续挤出的折线倒退至多 2 mm，落在刚打的料上（可跨多段：肋墙由很短的段组成）。
        public List<(double X, double Y)> WipePath()
        {
            var path = new List<(double X, double Y)> { Pos };
            if (_trail.Count < 2 || Len(_trail[^1], Pos) > Eps)
            {
                return path;
            }

            double left = 2;
            for (int i = _trail.Count - 1; i > 0 && left > Eps; i--)
            {
                (double X, double Y) a = _trail[i], b = _trail[i - 1];
                double len = Len(a, b);
                if (len <= Eps)
                {
                    continue;
                }

                double k = Math.Min(left, len) / len;
                path.Add((a.X + ((b.X - a.X) * k), a.Y + ((b.Y - a.Y) * k)));
                left -= Math.Min(left, len);
            }

            return path;
        }

        private void Move((double X, double Y) p, double e, double f)
        {
            if (f > 0)
            {
                _wanted = f;
            }

            // 塔内流量封顶：挤出段的 F 不超过 上限 × 60 × 长度 ÷ (E × 线材截面)，取整到 1 mm/min 向下；不挤出的移动恢复调用方的 F。
            double len = Len(p, Pos);
            if (_flowCap > 0 && _wanted > 0)
            {
                double want = _wanted;
                if (e > Eps && len > Eps)
                {
                    want = Math.Min(want, Math.Floor(_flowCap * 60 * len / (e * _area)));
                }

                f = want;
            }

            bool dx = Math.Abs(p.X - Pos.X) > Eps, dy = Math.Abs(p.Y - Pos.Y) > Eps;
            bool df = f > 0 && Math.Abs(f - _feed) > Eps;
            if (!dx && !dy && Math.Abs(e) < Eps && !df)
            {
                return;
            }

            if (e > 0 && Len(p, Pos) > Eps)
            {
                if (_trail.Count == 0 || Len(_trail[^1], Pos) > Eps)
                {
                    _trail.Clear();
                    _trail.Add(Pos);
                }

                _trail.Add(p);
            }
            else if (dx || dy)
            {
                _trail.Clear();
            }

            Ops.Add(new LaneOp(e != 0 && Math.Abs(e) >= Eps ? LaneOpKind.Extrude : LaneOpKind.Travel, p.X, p.Y, Math.Abs(e) >= Eps ? e : 0, df ? f : 0));
            if (Math.Abs(e) >= Eps)
            {
                ETotal += e;
            }

            if (df)
            {
                _feed = f;
            }

            Pos = p;
        }

        private static double Sq((double X, double Y) a, (double X, double Y) b) => ((a.X - b.X) * (a.X - b.X)) + ((a.Y - b.Y) * (a.Y - b.Y));

        private static double Len((double X, double Y) a, (double X, double Y) b) => Math.Sqrt(Sq(a, b));
    }

    private static (double X, double Y)[] Square(double lo, double hi) => [(lo, lo), (hi, lo), (hi, hi), (lo, hi)];

    private static (double X, double Y)[] Outward((double X, double Y)[] loop, double deltaMm)
    {
        var ring = new Point2[loop.Length];
        for (int i = 0; i < loop.Length; i++)
        {
            ring[i] = new Point2((long)Math.Floor((loop[i].X * 1e6) + 0.5), (long)Math.Floor((loop[i].Y * 1e6) + 0.5));
        }

        PolygonSet set = RegionOps.Offset(RingInput.FromRings([ring]), (long)Math.Floor((deltaMm * 1e6) + 0.5), new OffsetOptions { Join = JoinKind.Round });
        if (set.Count != 1)
        {
            throw new ArgumentException("LaneTowerGenerator: the brim ring is not a single polygon");
        }

        ReadOnlySpan<Point2> outer = set[0].Outer;
        var result = new (double X, double Y)[outer.Length];
        for (int i = 0; i < outer.Length; i++)
        {
            result[i] = (LanePlanner.R3(outer[i].X / 1e6), LanePlanner.R3(outer[i].Y / 1e6));
        }

        return result;
    }

    private LaneToolParams ToolParams(int tool) =>
        _params.Tools.Find(tp => tp.Tool == tool) ?? throw new ArgumentException("LaneTowerGenerator: no parameters for tool " + tool.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public double SideMm => _tower.SideMm;

    public double WallWidthMm => _wallWidth;

    /// <summary>规划器所填的层容量：(side − 2 wall)² × 层高。</summary>
    public double LayerCapacityMm3
    {
        get
        {
            double inner = _tower.SideMm - (2 * _wallWidth);
            return inner * inner * _tower.LayerHeightMm;
        }
    }

    private Rows RowsOf(LaneToolParams tp)
    {
        if (_tower.Rows is { } rs)
        {
            LaneRowModel m = LaneRowModel.Of(_tower.SideMm, _wallWidth, _wallWidth, _tower.LayerHeightMm, rs);
            return new Rows { Count = m.Count, Pitch = m.Pitch, X0 = m.X0, X1 = m.X1, Y0 = m.Y0, RowMm3 = m.RowMm3, StepMm3 = m.StepMm3, Model = m, Forward0 = true };
        }

        // 内方按该头流量间距放下的整数行，拉伸到恰好铺满；每行占规划容量的等份，规划器判满时层恰好满。
        double inner = _tower.SideMm - (2 * _wallWidth);
        double spacing = Math.Max(Eps, tp.LineWidth - (_tower.LayerHeightMm * Rounding));
        int count = Math.Max(1, (int)Math.Floor((inner / spacing) + Eps));
        double pitch = inner / count;
        return new Rows
        {
            Count = count,
            Pitch = pitch,
            X0 = _wallWidth + (0.5 * pitch),
            X1 = _tower.SideMm - _wallWidth - (0.5 * pitch),
            Y0 = _wallWidth + (0.5 * pitch),
            RowMm3 = LayerCapacityMm3 / count,
            Forward0 = true,
        };
    }

    private static (double X, double Y) RowPoint(Rows r, int k, double f)
    {
        f = Math.Clamp(f, 0, 1);
        double x = r.PlusX(k) ? r.X0 + (f * (r.X1 - r.X0)) : r.X1 - (f * (r.X1 - r.X0));
        return (x, r.YOf(k));
    }

    private static (double X, double Y) RowPoint(double x0, double x1, double y0, double pitch, int k, double f)
    {
        f = Math.Clamp(f, 0, 1);
        double x = k % 2 == 0 ? x0 + (f * (x1 - x0)) : x1 - (f * (x1 - x0)); // 偶数行 +X，奇数行 −X
        return (x, y0 + (k * pitch));
    }

    /// <summary>规划器按整行记账，但料量经累加带浮点误差：离整行边界不到 1 % 行的量吸附到边界。否则来访末尾多出约 0.003 mm 的碎线，离塔擦嘴只擦 0.003 mm。</summary>
    private static double SnapToRow(Rows r, double mm3)
    {
        double rows = mm3 / r.RowMm3;
        double whole = Math.Floor(rows + 0.5);
        return Math.Abs(rows - whole) < RowSnap ? whole * r.RowMm3 : mm3;
    }

    private const double RowSnap = 0.01;

    private static (double X, double Y) OnRows(Rows r, double mm3, bool atEnd)
    {
        double t = Math.Max(0, mm3) / r.RowMm3;
        int k = atEnd ? (int)Math.Ceiling(t - Eps) - 1 : (int)Math.Floor(t + Eps);
        k = Math.Clamp(k, 0, r.Count - 1);
        return RowPoint(r, k, t - k);
    }

    /// <summary>方块的实心首层及其 brim，由 <paramref name="tool"/> 在首层高打〔LaneTower.cpp first_layer〕。</summary>
    public LaneBlock FirstLayer(int tool)
    {
        LaneToolParams tp = ToolParams(tool);
        double h = _params.FirstLayerHeightMm;
        double lw = tp.LineWidth;
        double side = _tower.SideMm;
        double s = Math.Max(Eps, lw - (h * Rounding));
        double eMm = s * h / tp.FilamentAreaMm2;
        double feed = tp.FirstLayerSpeedMmS * 60;
        double travel = _params.TravelSpeedMmS * 60;

        // 一圈周边内的实心行，再向外的 brim 圈。行距不超过一个间距：粘床的这一层没有缝。
        double inner = side - (2 * s);
        int count = Math.Max(1, (int)Math.Ceiling((inner / s) - Eps));
        double pitch = inner / count;
        double x0 = s + (0.5 * pitch), x1 = side - s - (0.5 * pitch), y0 = s + (0.5 * pitch);

        (double X, double Y) start = RowPoint(x0, x1, y0, pitch, 0, 0);
        var w = new Writer(start, tp);
        w.Mark("tower.start");
        w.Feedrate(feed);
        for (int k = 0; k < count; k++)
        {
            if (k > 0)
            {
                w.Travel(RowPoint(x0, x1, y0, pitch, k, 0));
            }

            (double X, double Y) end = RowPoint(x0, x1, y0, pitch, k, 1);
            w.Extrude(end, Dist(end, w.Pos) * eMm, feed);
        }

        (double X, double Y)[] perimeter = _tower.Rib is null ? Square(0.5 * s, side - (0.5 * s)) : LaneOutline.Loop(side, s, _tower.Rib, _tower.HeightMm, h);
        w.Loop(perimeter, eMm, feed, travel);
        int brimLoops = _tower.BrimMm > 0 ? (int)Math.Floor((_tower.BrimMm / s) + 0.5) : 0;
        if (brimLoops > 0)
        {
            w.Mark("tower.brim_start");
            for (int i = 1; i <= brimLoops; i++)
            {
                double inset = (0.5 * s) - (i * s); // 负：方块之外
                w.Loop(_tower.Rib is null ? Square(inset, side - inset) : Outward(perimeter, i * s), eMm, feed, travel);
            }

            w.Mark("tower.brim_end");
        }

        w.Mark("tower.end");
        w.Feedrate(travel);
        var block = new LaneBlock
        {
            PrintZ = h,
            LayerHeight = h,
            LineWidth = lw,
            Start = start,
            End = w.Pos,
            InTower = true,
            ETotal = w.ETotal,
        };
        block.Ops.AddRange(w.Ops);
        block.WipePath.AddRange(w.WipePath());
        return block;
    }

    /// <summary>来访去料架的起挤长度 mm（照写出取两位小数）；没有为 0。</summary>
    public double DockPrimeMm(LaneVisit visit, int tool)
    {
        if (!visit.ToDock || visit.DockMm3 <= Eps)
        {
            return 0;
        }

        return Math.Floor((visit.DockMm3 / ToolParams(tool).FilamentAreaMm2 * 100) + 0.5) / 100;
    }

    private List<Landing> Landings(LaneVisit visit)
    {
        var lands = new List<Landing>();
        if (visit.Layer < 0)
        {
            return lands;
        }

        // 规划器在来访中记首段；跨层时其余在之后各层的 landings 中，每层一段，连续。
        for (int i = visit.Layer; i < _tower.Layers.Count; i++)
        {
            LaneLayer layer = _tower.Layers[i];
            bool found = false;
            for (int j = 0; j < layer.Landings.Count; j++)
            {
                LaneLanding l = layer.Landings[j];
                if (l.Toolchange != visit.Toolchange)
                {
                    continue;
                }

                bool closes = _tower.Rows is not null ? j == 0 : j + 1 == layer.Landings.Count && (layer.WallTool >= 0 || i + 1 == _tower.Layers.Count);
                lands.Add(new Landing(layer.ZTop, l.FromMm3, l.ToMm3, closes, i));
                found = true;
            }

            if (!found && lands.Count > 0)
            {
                break;
            }
        }

        if (lands.Count == 0)
        {
            lands.Add(new Landing(visit.ZTop, visit.FromMm3, visit.ToMm3, visit.ClosesLayer, Math.Max(0, visit.Layer))); // 塔无层表：来访自身的一段
        }
        else if (_tower.Rows is null)
        {
            lands[0] = lands[0] with { Closes = lands[0].Closes || visit.ClosesLayer };
        }

        for (int n = 0; _tower.Rows is null && n + 1 < lands.Count; n++)
        {
            lands[n] = lands[n] with { Closes = true }; // 本层满了冲刷才延续到下一层
        }

        return lands;
    }

    /// <summary>
    /// 一次来访的换刀〔LaneTower.cpp tool_change〕：逐层打新头的冲刷行，封层的打墙，再上升一层。返回块的 <see cref="LaneBlock.Ops"/> 是回填之后的部分；
    /// 头块、换刀与料架起挤由写出器按块头写。只去料架的来访 <see cref="LaneBlock.InTower"/> 为假、没有操作。
    /// </summary>
    public LaneBlock ToolChange(LaneVisit visit, int newTool) => ToolChange(visit, -1, newTool);

    public LaneBlock ToolChange(LaneVisit visit, int oldTool, int newTool)
    {
        LaneToolParams tp = ToolParams(newTool);
        double h = _tower.LayerHeightMm;
        double lw = tp.LineWidth;
        double travel = _params.TravelSpeedMmS * 60;
        Rows r = RowsOf(tp);
        double cap = r.RowMm3 * r.Count;

        // 各层的段，夹在本层之内：不越过最后一行。
        List<Landing> lands = Landings(visit);
        bool inTower = false;
        double purged = 0;
        for (int i = 0; i < lands.Count; i++)
        {
            double from = Math.Clamp(SnapToRow(r, lands[i].FromMm3), 0, cap);
            double to = Math.Clamp(SnapToRow(r, lands[i].ToMm3), from, cap);
            lands[i] = lands[i] with { FromMm3 = from, ToMm3 = to };
            purged += to - from;
            inTower = inTower || to - from > Eps || lands[i].Closes;
        }

        int unloadSlots = inTower && oldTool >= 0 ? r.Model.UnloadSlots : 0;
        double unloadMm3 = unloadSlots * r.RowMm3;
        if (unloadSlots > 0 && lands[0].ToMm3 - lands[0].FromMm3 < unloadMm3 - Eps)
        {
            throw new ArgumentException("LaneTowerGenerator: the first landing has no room for the unload line");
        }

        // 入口在填充前沿；只去料架的来访没有前沿，取首行起点（不会去）。
        Rows r0 = Orient(r, lands[0].Layer);
        (double X, double Y) start = OnRows(r0, inTower ? lands[0].FromMm3 + unloadMm3 : 0, false);
        double dockMm = DockPrimeMm(visit, newTool);
        if (!inTower)
        {
            return new LaneBlock { PrintZ = visit.ZTop, LayerHeight = h, LineWidth = lw, Start = start, End = start, InTower = false, DockMm = dockMm };
        }

        // 写出器在回填之前已写：头块、[change_filament_gcode]、料架起挤、G1 F{travel}、首条定位。
        var w = new Writer(start, tp);
        double feed = tp.PurgeFeedMmMin;
        double wallFeed = tp.WallFeedMmMin > 0 ? tp.WallFeedMmMin : tp.PurgeFeedMmMin;
        double zFeed = Math.Max(1, _params.ZSpeedMmS) * 60;
        double wallEmm = Math.Max(Eps, lw - (h * Rounding)) * h / tp.FilamentAreaMm2;
        double half = 0.5 * _wallWidth;
        double? endZ = null;
        w.SetFeed(travel); // 写出器的 G1 F{travel}

        // 冲刷速度照原版擦拭〔Snapmaker Orca 2.4.1 WipeTower2.cpp〕：目标 T 首层取首层速度、其余取冲刷速度；
        // 第 0 行 0.33 T，之后逐行提速。
        bool firstLayer = Math.Abs(lands[0].ZTop - _params.FirstLayerHeightMm) < 1e-6;
        double target = firstLayer ? tp.FirstLayerSpeedMmS * 60 : feed;
        double speed = 0.33 * target;
        bool scrubbed = false;
        for (int n = 0; n < lands.Count; n++)
        {
            double a = lands[n].FromMm3 + (n == 0 ? unloadMm3 : 0), b = lands[n].ToMm3;
            Rows rn = Orient(r, lands[n].Layer);
            if (n > 0)
            {
                // 下层已满并封墙：在墙终点竖直上升一塔层（高于已打的一切），再在该高度移到新层的填充前沿。
                w.Rise(lands[n].ZTop, zFeed);
                endZ = lands[n].ZTop;
                w.Travel(OnRows(rn, a, false), travel);
            }

            if (b - a > Eps)
            {
                w.Mark("tower.cp_wipe");
                w.Width(lw);
                double v = a;
                int k = Math.Clamp((int)Math.Floor((a / r.RowMm3) + Eps), 0, r.Count - 1);
                if (!scrubbed)
                {
                    if (!tp.SkipScrub)
                    {
                        v += Scrub(w, rn, tp, k, b - a, speed);
                    }

                    scrubbed = true;
                }

                while (b - v > Eps)
                {
                    double seg = Math.Min(b, (k + 1) * r.RowMm3);
                    if (seg - v > Eps)
                    {
                        (double X, double Y) to = RowPoint(rn, k, (seg - (k * r.RowMm3)) / r.RowMm3);
                        w.Extrude(to, (seg - v) / tp.FilamentAreaMm2, speed);
                    }

                    v = Math.Max(v, seg);
                    if (b - v > Eps && k + 1 < r.Count)
                    {
                        ++k; // 下一行：沿 Y 一步，不回抽、不抬升
                        speed = NextWipeSpeed(speed, target);
                        if (r.StepMm3 > 0)
                        {
                            w.Extrude((w.Pos.X, rn.YOf(k)), r.StepMm3 / tp.FilamentAreaMm2); // 原版换行出料〔WipeTower2.cpp〕
                        }
                        else
                        {
                            w.Travel((w.Pos.X, rn.YOf(k)));
                        }
                    }
                    else if (b - v > Eps)
                    {
                        break; // 越过最后一行（夹取之后不会发生）
                    }
                }
            }

            if (lands[n].Closes)
            {
                w.Mark("tower.cp_wall");
                w.Width(lw);
                w.Loop(_tower.Rib is null ? Square(half, _tower.SideMm - half) : _tower.WallLoop(_wallWidth, lands[n].ZTop), wallEmm, wallFeed, travel);
            }
        }

        var block = new LaneBlock
        {
            PrintZ = lands[0].ZTop,
            LayerHeight = h,
            LineWidth = lw,
            Start = start,
            End = w.Pos,
            EndZ = endZ,
            InTower = true,
            DockMm = dockMm,
            PurgeMm3 = purged,
            ETotal = w.ETotal,
        };
        block.Ops.AddRange(w.Ops);
        block.WipePath.AddRange(w.WipePath());
        if (unloadSlots > 0)
        {
            block.Unload = UnloadLine(r0, ToolParams(oldTool), lands[0].FromMm3, lands[0].ZTop, h);
        }

        return block;
    }

    /// <summary>旧头卸料线〔Snapmaker Orca 2.4.1 toolchange_unload_new〕：占几行位，线在其中间，宽 = 线宽 × ramming_line_width_ratio，整行长；方向同所占第一行；速度按 ramming 流量。</summary>
    private static LaneBlock UnloadLine(Rows r, LaneToolParams old, double fromMm3, double zTop, double h)
    {
        LaneRowModel m = r.Model;
        int k = Math.Clamp((int)Math.Floor((fromMm3 / r.RowMm3) + 0.5), 0, r.Count - 1);
        double y = r.YOf(k + (0.5 * (m.UnloadSlots - 1)));
        bool plusX = r.PlusX(k);
        (double X, double Y) start = (plusX ? m.UnloadX0 : m.UnloadX1, y), end = (plusX ? m.UnloadX1 : m.UnloadX0, y);
        double flow = old.RammingFlowMm3S > 0 ? old.RammingFlowMm3S : 0;
        double feed = flow > 0 ? Math.Floor(flow / m.UnloadCrossMm2 * 60) : old.PurgeFeedMmMin;
        var w = new Writer(start, old);
        w.Mark("tower.cp_unload");
        w.Width(m.UnloadWidth);
        w.Extrude(end, m.UnloadMm3 / old.FilamentAreaMm2, feed);
        w.Width(old.LineWidth);                                          // 原版 change_analyzer_line_width(m_perimeter_width)
        var block = new LaneBlock
        {
            PrintZ = zTop,
            LayerHeight = h,
            LineWidth = m.UnloadWidth,
            Start = start,
            End = w.Pos,
            InTower = true,
            ETotal = w.ETotal,
        };
        block.Ops.AddRange(w.Ops);
        block.WipePath.AddRange(w.WipePath());
        return block;
    }

    internal static double NextWipeSpeed(double speed, double target) =>
        speed < 0.34 * target ? 0.375 * target
        : speed < 0.377 * target ? 0.458 * target
        : speed < 0.46 * target ? 0.875 * target
        : Math.Min(target, speed + 50);

    /// <summary>换上头后的起擦〔Snapmaker Orca 2.4.1
    /// toolchange_Wipe、spiral_flat_ironing〕：沿入口行慢挤，回抽，退回再前进回到起点，以起点为中心的方形螺旋，回到慢挤终点，回填。返回慢挤计入冲刷的体积 mm³。</summary>
    private static double Scrub(Writer w, Rows r, LaneToolParams tp, int k, double purgeMm3, double speed)
    {
        const double IronLengthMm = 3, BackFeed = 600, ReturnFeed = 240, SpiralFeed = 600;
        double mm3PerMm = r.RowMm3 / (r.X1 - r.X0);
        double dir = r.PlusX(k) ? 1 : -1;
        (double X, double Y) c = w.Pos;
        double rowEnd = dir > 0 ? r.X1 : r.X0;
        double len = Math.Max(0, Math.Min(IronLengthMm, Math.Min(Math.Abs(rowEnd - c.X), purgeMm3 / mm3PerMm)));
        (double X, double Y) p3 = (c.X + (dir * len), c.Y);
        w.Extrude(p3, len * mm3PerMm / tp.FilamentAreaMm2, speed);
        if (tp.RetractMm > 0)
        {
            w.Retract(-tp.RetractMm, tp.RetractFeedMmMin);
        }

        w.Travel((p3.X - (dir * 1.5 * len), c.Y), BackFeed);
        w.Travel((w.Pos.X + (dir * 0.5 * len), c.Y), ReturnFeed);

        // 方形螺旋：第 i 圈半宽 i·w，依次到 +X、+Y、−X、−Y（原版不随行向镜像）。
        double step = tp.LineWidth;
        if (step > 0 && tp.IroningAreaMm2 > 0)
        {
            int loops = (int)Math.Ceiling(Math.Sqrt(tp.IroningAreaMm2) / step / 2);
            (double X, double Y) s = w.Pos;
            for (int i = 1; i <= loops; i++)
            {
                double d = i * step;
                w.Travel((s.X + d, w.Pos.Y), SpiralFeed);
                w.Travel((w.Pos.X, s.Y + d), SpiralFeed);
                w.Travel((s.X - d, w.Pos.Y), SpiralFeed);
                w.Travel((w.Pos.X, s.Y - d), SpiralFeed);
            }
        }

        w.Travel(p3, speed);
        if (tp.RetractMm > 0)
        {
            w.Retract(tp.RetractMm, tp.RetractFeedMmMin);
        }

        return len * mm3PerMm;
    }

    private static double Dist((double X, double Y) a, (double X, double Y) b) => Math.Sqrt(((a.X - b.X) * (a.X - b.X)) + ((a.Y - b.Y) * (a.Y - b.Y)));
}
