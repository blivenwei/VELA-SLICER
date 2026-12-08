using System;
using System.Collections.Generic;
using System.Linq;
using SlicerNet.Core.Validation.Collision;

namespace SlicerNet.Core.ToolChange.Lane;

// U1-TCO S14 分道塔规划器〔U1-TCO Core RC1 U1TCO/LanePlanner.hpp、LanePlanner.cpp，代码照译〕。
// 每个塔组一座塔，层高取各头允许的最小值，方形边长按枚举选（最快塔时间 10 % + 5 s 以内取用料最少），塔顶跟随模型；
// 塔顶领先模型层不超过 nozzle_height − 1 mm，超出部分去料架（S6 的 FORCE 起挤）。

internal sealed class LaneHead
{
    public int Tool { get; init; }
    public double NozzleMm { get; init; } = 0.4;
    public double MaxLayerHeightMm { get; init; } // 0：未设
    public string FilamentType { get; init; } = string.Empty;
    public double FilamentDiameterMm { get; init; } = 1.75;
    public int PhysicalHead { get; init; } = -1; // filament_map − 1；暂停路线按物理头
}

internal readonly record struct LanePart(double X0, double Y0, double X1, double Y1, double TopMm);

internal sealed class LaneToolchange
{
    public int Index { get; init; }      // 从 1 起，同 TOOLCHANGE_EVENTS
    public int Layer { get; init; }      // 换刀时的模型层数
    public double LayerZ { get; init; }  // 其 print_z
    public int From { get; init; }
    public int To { get; init; }
    public double PurgeMm3 { get; init; }   // 新头在塔内冲刷的量
    public double TimeS { get; init; }      // T 行的模型时间
    public double RammingMm3 { get; init; } // 旧头换出前的卸料量
}

internal sealed class LaneInput
{
    public List<LaneHead> Heads { get; } = [];
    public List<LaneToolchange> Toolchanges { get; } = []; // 文件次序
    public double FirstLayerHeightMm { get; set; } = 0.2;

    public double PartLayerHeightMm { get; set; }
    public double TowerX { get; set; }
    public double TowerY { get; set; } // 主塔左前角（经典塔的位置）

    // 物体的 XY 包围盒（全部实例之并）：落差封顶的横杆 Y 间隙按它判；没有 Footprint 时近区 / 远区也按它判（照 Core）。
    public bool PartsValid { get; set; }
    public double PartsMinX { get; set; }
    public double PartsMinY { get; set; }
    public double PartsMaxX { get; set; }
    public double PartsMaxY { get; set; }

    public LaneFootprint? Footprint { get; set; }

    // 工具头避让尺寸（标定 geometry.clearance 收紧进打印机配置的值）。RadiusMm 只回显到报告：远区与暂停路线按真实机头外形 Head 判。
    public double RadiusMm { get; set; } = 72.5;

    public ToolheadBox Head { get; set; } = ToolheadBox.U1;
    public double NozzleHeightMm { get; set; } = 2.5;
    public double HeightToRodMm { get; set; } = 26;   // U1 预设值（上游 2.5.2）；正式装配取配置
    public double DistToRodMm { get; set; } = 41.2;
    public double HeightToLidMm { get; set; } = 140;
    public double WallSpeedMmS { get; set; } = 60;
    public double ZSpeedMmS { get; set; } = 10;
    public double LiftSpacingMm { get; set; } = 10; // 抬升层的稀疏间距（wipe_tower_bridging）

    // 同一作业的经典塔，供比较。
    public double ClassicMm3 { get; set; }
    public double ClassicTimeS { get; set; }      // 墙与 Z 移动（tower_wall_s + tower_z_s）
    public double ClassicWidthMm { get; set; }
    public double ClassicDepthMm { get; set; }
    public bool ClassicKnown { get; set; } = true; // false：文件中是分道塔，经典塔各数为 null

    // L2a 限制；缺省为 L1 规划器。
    public bool SplitAcrossLayers { get; set; } = true; // false：溢出当前塔层的冲刷余量去料架
    public bool AllowNear { get; set; } = true;          // false：近区候选拒绝
    public bool AllowLift { get; set; } = true;          // false：需抬升层的候选拒绝

    /// <summary>塔外形：肋形墙时塔带肋、肋长按塔高；其他墙型要求边长不小于 D_min(塔高)。null：照 Core（矩形墙）。</summary>
    public TowerOutlineSettings? Outline { get; set; }

    /// <summary>生成限制：高宽比按墙中心线边长 ≤ 2；暂停走廊、继续路线不满足的候选淘汰（<c>window</c>）。false：照 Core。</summary>
    public bool OwnerRules { get; set; }

    public LaneRowSettings? Rows { get; set; }

    /// <summary>各物体实例（<see cref="OwnerRules"/> 用）。</summary>
    public List<LanePart> Parts { get; } = [];

    // 可打印区（printable_area 的包围盒）。放不下的塔移进区内并留出 brim；区位按最终位置判。
    public bool BedValid { get; set; }
    public double BedMinX { get; set; }
    public double BedMinY { get; set; }
    public double BedMaxX { get; set; }
    public double BedMaxY { get; set; }
}

/// <summary>分道塔行〔Snapmaker Orca 2.4.1 WipeTower2.cpp〕：行距 = 线宽 × extra_spacing × extra_flow，换行一段也出料；旧头卸料线宽 = 线宽 ×
/// ramming_line_width_ratio，占塔深 = 卸料线宽 × extra_spacing，按整行打。<paramref name="UnloadWidthRatio"/> 为 0 时不打卸料线。每层的墙由第一次落到该层的来访打。</summary>
internal sealed record LaneRowSettings(double Spacing, double Flow, double UnloadWidthRatio);

internal readonly record struct LaneRowModel(
    int Count, double Pitch, double X0, double X1, double Y0, double CrossMm2, int UnloadSlots, double UnloadWidth, double UnloadX0, double UnloadX1, double UnloadCrossMm2)
{
    private const double Rounding = 1 - (Math.PI / 4);

    /// <summary>一行（不含换行）的料 mm³：整行取量的单位。</summary>
    public double RowMm3 => (X1 - X0) * CrossMm2;

    /// <summary>换行一段的料 mm³。</summary>
    public double StepMm3 => Pitch * CrossMm2;

    /// <summary>旧头卸料线的料 mm³。</summary>
    public double UnloadMm3 => UnloadSlots > 0 ? (UnloadX1 - UnloadX0) * UnloadCrossMm2 : 0;

    public static LaneRowModel Of(double sideMm, double wallMm, double lineWidthMm, double layerHeightMm, LaneRowSettings rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        double s0 = Math.Max(1e-6, lineWidthMm - (layerHeightMm * Rounding));
        double inner = sideMm - (2 * wallMm);
        double target = Math.Max(1e-6, lineWidthMm * rows.Spacing * rows.Flow);
        int count = Math.Max(1, (int)Math.Floor((inner / target) + 1e-6));
        double pitch = inner / count;
        double uw = lineWidthMm * rows.UnloadWidthRatio;
        int slots = uw > 1e-6 ? Math.Max(1, (int)Math.Ceiling((uw * rows.Spacing / pitch) - 1e-6)) : 0;
        double us0 = Math.Max(1e-6, uw - (layerHeightMm * Rounding));
        return new LaneRowModel(count, pitch, wallMm + (0.5 * s0), sideMm - wallMm - (0.5 * s0), wallMm + (0.5 * pitch), s0 * layerHeightMm * rows.Flow,
            slots, uw, wallMm + (0.5 * us0), sideMm - wallMm - (0.5 * us0), us0 * layerHeightMm);
    }
}

/// <summary>一次冲刷落在一个塔层中的一段：该层容量的 [FromMm3, ToMm3)。</summary>
internal readonly record struct LaneLanding(int Toolchange, double FromMm3, double ToMm3);

internal sealed class LaneLayer
{
    public double ZTop { get; set; }
    public bool Lift { get; set; }          // 稀疏抬升层
    public int WallTool { get; set; } = -1; // 封层并打墙的头
    public List<LaneLanding> Landings { get; } = [];
}

/// <summary>塔的一次来访：卸料或冲刷属于本塔的一次换刀。跨层时 Layer / FromMm3 / ToMm3 记首段，其余在各层的 Landings 中。</summary>
internal sealed class LaneVisit
{
    public int Toolchange { get; set; }
    public int Layer { get; set; } = -1;   // LaneTower.Layers 下标；整次去料架为 −1
    public double ZTop { get; set; }       // 该层层顶；整次去料架时为封顶塔的顶
    public double FromMm3 { get; set; }
    public double ToMm3 { get; set; }
    public bool ClosesLayer { get; set; }  // 本次填满该层并打墙
    public bool ToDock { get; set; }       // 本次（或其余量）在料架起挤
    public double DockMm3 { get; set; }
}

internal sealed class LaneCandidate
{
    public double SideMm { get; set; }
    public bool Feasible { get; set; }
    public string Rejected { get; set; } = string.Empty; // bed、too_small、near_zone、lift、layer_time、aspect、stability
    public double TimeS { get; set; }
    public double Mm3 { get; set; }
}

internal sealed class LaneTower
{
    public string Group { get; set; } = string.Empty;
    public List<int> Tools { get; set; } = [];
    public int StructureTool { get; set; }
    public double X { get; set; }
    public double Y { get; set; }
    public double SideMm { get; set; }
    public double LayerHeightMm { get; set; }
    public double BrimMm { get; set; }
    public string Zone { get; set; } = string.Empty; // near / far
    public double HeightMm { get; set; }
    public double Aspect { get; set; }
    public int LiftLayers { get; set; }
    public List<int> DockPurges { get; } = [];
    public double TimeS { get; set; }
    public double Mm3 { get; set; }
    public double PurgeMm3 { get; set; }
    public double WallMm3 { get; set; }
    public double LiftMm3 { get; set; }
    public double BaseMm3 { get; set; }
    public List<LaneLayer> Layers { get; } = [];
    public List<LaneVisit> Visits { get; } = [];
    public List<LaneCandidate> Search { get; set; } = [];
    public bool Feasible { get; set; }

    public TowerOutlineSettings? Rib { get; set; }

    public LaneRowSettings? Rows { get; set; }

    /// <summary>首层外形（含肋与半线宽）的包围盒，塔内局部坐标；矩形墙为方块 [0, side]²。</summary>
    public (double MinX, double MinY, double MaxX, double MaxY) Footprint { get; set; }

    /// <summary>墙中心线外环（局部 mm，逆时针）：层顶 <paramref name="zTopMm"/> 处的外形；矩形墙为方块。</summary>
    public (double X, double Y)[] WallLoop(double wallWidthMm, double zTopMm) => LaneOutline.Loop(SideMm, wallWidthMm, Rib, HeightMm, zTopMm);
}

internal static class LaneOutline
{
    private static long Nm(double mm) => (long)Math.Floor((mm * 1e6) + 0.5);

    public static (double X, double Y)[] Loop(double sideMm, double wallMm, TowerOutlineSettings? rib, double heightMm, double zTopMm)
    {
        double half = 0.5 * wallMm;
        if (rib is not { WallType: TowerWallType.Rib } r)
        {
            return [(half, half), (sideMm - half, half), (sideMm - half, sideMm - half), (half, sideMm - half)];
        }

        long c = Nm(sideMm - wallMm), h = Math.Max(1, Nm(heightMm));
        SlicerNet.Core.Geo.Point2[] ring = TowerOutline.Build(c, c, r, h, Math.Clamp(Nm(zTopMm), 0, h));
        var loop = new (double X, double Y)[ring.Length];
        for (int i = 0; i < ring.Length; i++)
        {
            loop[i] = (LanePlanner.R3((ring[i].X / 1e6) + half), LanePlanner.R3((ring[i].Y / 1e6) + half));
        }

        return loop;
    }

    public static double Perimeter((double X, double Y)[] loop)
    {
        double sum = 0;
        for (int i = 0; i < loop.Length; i++)
        {
            (double X, double Y) a = loop[i], b = loop[(i + 1) % loop.Length];
            sum += Math.Sqrt(((b.X - a.X) * (b.X - a.X)) + ((b.Y - a.Y) * (b.Y - a.Y)));
        }

        return sum;
    }

    /// <summary>外环加半线宽后的包围盒，并入方块 [0, side]²。</summary>
    public static (double MinX, double MinY, double MaxX, double MaxY) Bounds((double X, double Y)[] loop, double sideMm, double wallMm)
    {
        double minX = 0, minY = 0, maxX = sideMm, maxY = sideMm, half = 0.5 * wallMm;
        foreach ((double x, double y) in loop)
        {
            minX = Math.Min(minX, x - half); minY = Math.Min(minY, y - half);
            maxX = Math.Max(maxX, x + half); maxY = Math.Max(maxY, y + half);
        }

        return (minX, minY, maxX, maxY);
    }
}

internal sealed class LanePlan
{
    public List<LaneTower> Towers { get; } = [];
    public string OffReason { get; set; } = string.Empty; // 每座塔都可行时为空
    public double Mm3 { get; set; }
    public double TimeS { get; set; }
    public double ClassicMm3 { get; set; }
    public double ClassicTimeS { get; set; }
    public bool ClassicKnown { get; set; } = true; // LaneInput.ClassicKnown
    public double PurgeMm3 { get; set; } // 作业的全部塔内冲刷：任何塔都要容纳的量
}

/// <summary>导出的 G-code 中是哪种塔（<c>tco.lane_plan/1</c> 的 <c>emitted</c>）。</summary>
/// <param name="Tower">lane / classic / none。</param>
/// <param name="OffReason">为何不是分道塔；分道塔已写出时为空（null）。</param>
internal sealed record LaneEmitted(string Tower, string OffReason);

internal static class LanePlanner
{
    private const double MinSideMm = 15, MaxSideMm = 60;
    private const double MaxAspect = 4;           // 最终高度 / 边长
    private const double OwnerMaxAspect = 2;
    private const double MinLayerIntervalS = 8;   // 同一塔两冲刷层起点的最小间隔
    private const double OwnerMaterialSlack = 1.05;
    private const double DockPrimeS = 9, DockPrimeMmS = 6;
    private const double Eps = 1e-6;

    /// <summary>材料族的塔组（Materials.cpp material_families 的 tower_group）；无族的头为 <c>tool{n}</c>。</summary>
    private static readonly (string Type, string Group)[] TowerGroups =
    [
        ("PLA", "pla"), ("PETG", "petg"), ("PET", "petg"), ("PCTG", "petg"), ("ABS", "abs"), ("ASA", "abs"), ("TPU", "tpu"),
        ("PEBA", "peba"), ("PC", "pc"), ("PA", "pa"), ("PVA", "pva"), ("BVOH", "bvoh"), ("HIPS", "hips"),
    ];

    private sealed class TowerSetup
    {
        public string Group = string.Empty;
        public List<int> Tools = [];
        public int StructureTool;
        public double LayerHeight = 0.2;
        public double WallWidth = 0.5;
        public List<Visit> Events = [];
        public double PurgeTotal;
    }

    // 每次换刀一次来访：旧头属于本塔时的卸料，新头属于本塔时的冲刷。Tool：结束来访（封其填满之层）的头。
    private sealed record Visit(LaneToolchange Ev, double Volume, int Tool);

    internal static string GroupOf(LaneHead head) => GroupOf(head.FilamentType, head.Tool);

    // 校验侧 X-STRUCT-L 用同一分组（原版 GCodeValidator lane_group）。
    internal static string GroupOf(string? filamentType, int tool)
    {
        foreach ((string type, string group) in TowerGroups)
        {
            if (string.Equals(filamentType, type, StringComparison.Ordinal))
            {
                return group;
            }
        }

        return "tool" + tool.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static LaneHead? HeadOf(LaneInput input, int tool) => input.Heads.Find(h => h.Tool == tool);

    private static double FilamentArea(LaneInput input, int tool)
    {
        LaneHead? h = HeadOf(input, tool);
        double d = h is not null && h.FilamentDiameterMm > 0 ? h.FilamentDiameterMm : 1.75;
        return Math.PI * d * d / 4;
    }

    internal static double R3(double v) => Math.Floor((v * 1000) + 0.5) / 1000;

    // 塔方块 (x, y) 与物体包围盒的距离；只沿 Y 的间隙另给。
    private static void DistanceToParts(LaneInput input, double x, double y, double side, out double dist, out double gapY)
    {
        if (!input.PartsValid)
        {
            dist = gapY = double.PositiveInfinity;
            return;
        }

        double dx = Math.Max(0, Math.Max(input.PartsMinX - (x + side), x - input.PartsMaxX));
        gapY = Math.Max(0, Math.Max(input.PartsMinY - (y + side), y - input.PartsMaxY));
        dist = Math.Sqrt((dx * dx) + (gapY * gapY));
    }

    // 一个候选边长的确定性模拟，把塔计划填入 out。
    private static LaneCandidate Simulate(LaneInput input, TowerSetup t, double side, double x, double y, out LaneTower outTower)
    {
        const double MinBrim = 5;
        if (input.BedValid)
        {
            // 占地与最小 brim 留在床内
            if (input.BedMaxX - input.BedMinX < side + (2 * MinBrim) || input.BedMaxY - input.BedMinY < side + (2 * MinBrim))
            {
                outTower = new LaneTower();
                return new LaneCandidate { SideMm = side, Rejected = "bed" };
            }

            x = Math.Clamp(x, input.BedMinX + MinBrim, input.BedMaxX - side - MinBrim);
            y = Math.Clamp(y, input.BedMinY + MinBrim, input.BedMaxY - side - MinBrim);
        }

        var c = new LaneCandidate { SideMm = side };
        var o = new LaneTower();
        outTower = o;
        double h = t.LayerHeight, w = t.WallWidth;
        double inner = side - (2 * w);
        if (inner <= w)
        {
            c.Rejected = "too_small";
            return c;
        }

        double cap = inner * inner * h;                 // 每塔层的冲刷容量
        // 一行的料量，与生成器同一行模型：每次来访按整行取量，入口在行首、出口在行尾〔Snapmaker Orca 2.4.1 get_wipe_depth：冲刷量折成整行〕。
        double rowMm3 = cap / Math.Max(1, Math.Floor((inner / Math.Max(Eps, w - (h * (1 - (Math.PI / 4))))) + Eps));
        LaneRowModel rm = default;
        int unloadSlots = 0;
        if (input.Rows is { } rs)
        {
            rm = LaneRowModel.Of(side, w, w, h, rs);
            rowMm3 = rm.RowMm3;
            cap = rm.Count * rowMm3;
            unloadSlots = rm.UnloadSlots;
            o.Rows = rs;
        }

        bool wallFirst = input.Rows is not null;
        double extraMm3 = 0;                            // 换行段与卸料线超出行位的料
        double wallMm3 = 4 * (side - w) * w * h;        // 一圈闭合墙
        double wallS = 4 * (side - w) / input.WallSpeedMmS;
        double density = Math.Min(1, w / Math.Max(input.LiftSpacingMm, w));
        double leadLimit = Math.Max(0.2, input.NozzleHeightMm - 1);
        DistanceToParts(input, x, y, side + (2 * 5), out _, out double gapY);
        bool far = Far(input, new Machine.PauseBox(x - MinBrim, y - MinBrim, x + side + MinBrim, y + side + MinBrim));
        double farCap = Math.Max(leadLimit, (gapY < input.DistToRodMm ? input.HeightToRodMm : input.HeightToLidMm) - 1);
        if (!far && !input.AllowNear)
        {
            c.Rejected = "near_zone";
            return c;
        }

        o.Zone = far ? "far" : "near";
        double zDone = input.FirstLayerHeightMm, fill = 0, purgeIn = 0, walls = 0, liftMm3 = 0, time = 0;
        double lastStart = double.NegativeInfinity;
        var pauses = new List<PauseVisit>();
        o.Layers.Add(new LaneLayer { ZTop = zDone, WallTool = t.StructureTool }); // 首层，与模型首层一起实心打
        var current = new LaneLayer();

        void CloseLayer(int tool, bool lift)
        {
            current.ZTop = zDone + h;
            current.WallTool = wallFirst && current.WallTool >= 0 ? current.WallTool : tool;
            current.Lift = lift;
            o.Layers.Add(current);
            current = new LaneLayer();
            zDone += h;
            fill = 0;
            walls += wallMm3;
            time += wallS;
        }

        foreach (Visit visit in t.Events)
        {
            LaneToolchange ev = visit.Ev;
            double zm = ev.LayerZ;

            // 落后的塔在来访前由到来的头抬升：近物体时至多落后模型一层，远离物体时在落差上限内。
            double lagLimit = far ? farCap : leadLimit;
            if (zm - zDone > lagLimit + Eps)
            {
                if (!input.AllowLift)
                {
                    // L2a：生成器尚不能打抬升层
                    c.Rejected = "lift";
                    outTower = new LaneTower();
                    return c;
                }

                double target = far ? zm - farCap : zm - h;
                while (zDone < target - Eps)
                {
                    double sparse = (cap - fill) * density;
                    liftMm3 += sparse;
                    time += sparse / (w * h) / input.WallSpeedMmS;
                    ++o.LiftLayers;
                    CloseLayer(visit.Tool, true);
                }
            }

            time += 2 * Math.Abs(zm - zDone) / input.ZSpeedMmS; // 下到塔顶再回来
            double rows = Math.Ceiling((visit.Volume / rowMm3) - 1e-9);
            double remaining = rows * rowMm3;
            if (unloadSlots > 0)
            {
                // 卸料线占本次的前 unloadSlots 行；本层放不下卸料线加一行冲刷时剩下的行空着，从下一层起。
                if (fill > Eps && cap - fill < ((unloadSlots + 1) * rowMm3) - Eps)
                {
                    CloseLayer(visit.Tool, false);
                }

                remaining += unloadSlots * rowMm3;
                extraMm3 += rm.UnloadMm3 - (unloadSlots * rowMm3) + (Math.Max(0, rows - 1) * rm.StepMm3);
            }

            var record = new LaneVisit { Toolchange = ev.Index, ZTop = zDone };
            while (remaining > Eps)
            {
                // 正在填的层会领先模型过多，或（L2a）本次已落在另一层。
                if (zDone + h - zm > leadLimit + Eps || (!input.SplitAcrossLayers && record.Layer >= 0))
                {
                    o.DockPurges.Add(ev.Index);
                    time += DockPrimeS + (remaining / FilamentArea(input, visit.Tool) / DockPrimeMmS);
                    record.ToDock = true;
                    record.DockMm3 = remaining;
                    break;
                }

                if (fill < Eps)
                {
                    if (ev.TimeS - lastStart < MinLayerIntervalS - Eps)
                    {
                        c.Rejected = "layer_time";
                        return c;
                    }

                    lastStart = ev.TimeS;
                }

                double take = Math.Min(remaining, cap - fill);
                if (wallFirst && current.Landings.Count == 0)
                {
                    current.WallTool = visit.Tool;
                }

                current.Landings.Add(new LaneLanding(ev.Index, R3(fill), R3(fill + take)));
                bool first = record.Layer < 0;
                if (first)
                {
                    record.Layer = o.Layers.Count; // current 封层时的位置
                    record.ZTop = zDone + h;
                    record.FromMm3 = R3(fill);
                    record.ToMm3 = R3(fill + take);
                }

                fill += take;
                remaining -= take;
                purgeIn += take;
                if (cap - fill < Eps)
                {
                    if (first)
                    {
                        record.ClosesLayer = true;
                    }

                    CloseLayer(visit.Tool, false);
                }
            }

            o.Visits.Add(record);
            if (record.Layer >= 0)
            {
                pauses.Add(new PauseVisit(ev, record.ZTop, fill > Eps ? zDone + h : zDone));
            }
        }

        if (fill > Eps)
        {
            // 最后一层未填满：由它的墙封顶
            current.ZTop = zDone + h;
            current.WallTool = wallFirst ? current.WallTool : -1;
            o.Layers.Add(current);
            walls += wallMm3;
            time += wallS;
            zDone += h;
        }

        double height = zDone;
        double brim = Math.Max(5, height / 20);
        if (input.OwnerRules ? height / (side - w) > OwnerMaxAspect + Eps : height / side > MaxAspect + Eps)
        {
            c.Rejected = "aspect";
            return c;
        }

        if (input.BedValid && brim > 5 + Eps
            && (x - brim < input.BedMinX - Eps || y - brim < input.BedMinY - Eps || x + side + brim > input.BedMaxX + Eps || y + side + brim > input.BedMaxY + Eps))
        {
            c.Rejected = "bed"; // 高塔加宽的 brim 放不下
            return c;
        }

        o.Footprint = (0, 0, side, side);
        double ringArea = ((side + (2 * brim)) * (side + (2 * brim))) - (side * side);
        if (input.Outline is { } outline)
        {
            if (outline.WallType != TowerWallType.Rib)
            {
                if (side < TowerOutline.MinDepthMm(height) - Eps)
                {
                    c.Rejected = "stability";
                    return c;
                }
            }
            else
            {
                (double X, double Y)[] first = LaneOutline.Loop(side, w, outline, height, input.FirstLayerHeightMm);
                (double fx0, double fy0, double fx1, double fy1) = LaneOutline.Bounds(first, side, w);
                if (input.BedValid && (x + fx0 - brim < input.BedMinX - Eps || y + fy0 - brim < input.BedMinY - Eps
                    || x + fx1 + brim > input.BedMaxX + Eps || y + fy1 + brim > input.BedMaxY + Eps))
                {
                    c.Rejected = "bed"; // 含肋的占地与 brim 放不下
                    return c;
                }

                if (far && !input.AllowNear && !Far(input, new Machine.PauseBox(x + fx0 - brim, y + fy0 - brim, x + fx1 + brim, y + fy1 + brim)))
                {
                    c.Rejected = "near_zone"; // 肋伸进了近区
                    return c;
                }

                // 各层闭合墙沿该层外形：用料与时间按周长改算（方块周长 4(side − w) 已计入 walls / time）。
                double square = 4 * (side - w);
                for (int i = 1; i < o.Layers.Count; i++)
                {
                    double extra = LaneOutline.Perimeter(LaneOutline.Loop(side, w, outline, height, o.Layers[i].ZTop)) - square;
                    walls += extra * w * h;
                    time += extra / input.WallSpeedMmS;
                }

                o.Rib = outline;
                o.Footprint = (fx0, fy0, fx1, fy1);
                ringArea = (LaneOutline.Perimeter(first) * brim) + (Math.PI * brim * brim);
            }
        }

        if (input.OwnerRules && o.DockPurges.Count > 0)
        {
            // 领先超限的余量不走料架：分道塔里"不进塔、去料架起挤"的写出分支没有跑通过，生成时淘汰这类候选，换别的底面或退回普通塔。
            c.Rejected = "window";
            return c;
        }

        if (input.OwnerRules && PauseRouteBlocks(input, x, y, side, o.Footprint, pauses))
        {
            c.Rejected = "window";
            return c;
        }

        double firstMm3 = side * side * input.FirstLayerHeightMm;
        double ring = ringArea * input.FirstLayerHeightMm;
        o.Mm3 = purgeIn + walls + liftMm3 + firstMm3 + ring + extraMm3;
        o.PurgeMm3 = purgeIn;
        o.WallMm3 = walls;
        o.LiftMm3 = liftMm3;
        o.BaseMm3 = firstMm3 + ring;
        o.TimeS = time;
        o.HeightMm = height;
        o.Aspect = height / side;
        o.BrimMm = brim;
        o.SideMm = side;
        o.X = x;
        o.Y = y;
        o.Feasible = true;
        c.Feasible = true;
        c.TimeS = time;
        c.Mm3 = o.Mm3;
        return c;
    }

    // 一次在塔上挤出的来访：最低挤出高度（首段塔层层顶）与来访后的塔顶。
    private readonly record struct PauseVisit(LaneToolchange Ev, double ZMin, double TopAfter);

    /// <summary>远区：喷嘴在 <paramref name="tower"/>（塔占地含 brim 余量）内任一点时，机身碰撞盒俯视范围内没有零件。有 <see cref="LaneInput.Footprint"/>
    /// 时按零件实际挤出判，否则按全部零件的包围盒（照 Core）。</summary>
    private static bool Far(LaneInput input, Machine.PauseBox tower)
    {
        if (!input.PartsValid)
        {
            return true;
        }

        Machine.PauseBox body = ToolheadSweep.Footprint(input.Head, HeadPart.Body, tower);
        return input.Footprint is { } f
            ? !f.Overlaps(body)
            : !body.Overlaps(new Machine.PauseBox(input.PartsMinX, input.PartsMinY, input.PartsMaxX, input.PartsMaxY));
    }

    /// <summary>
    /// 暂停路线（与校验器 V-A.L7、V-A.L8 同一几何 <see cref="ToolheadSweep"/>）。已打印零件按物体实例包围盒、高度取 min(换刀层顶, 实例顶高)，偏严。机头按喷嘴尖（外扩 4 mm）、机身碰撞盒、横杆三部分扫掠，各按自身底面：
    /// 走廊要求换出头与换入头的暂停横移扫过的零件不高于塔上最低挤出 + 抬升 + 底面 − 1；继续路线 (a)、(b) 分别按塔身网点与塔领先时的零件网点判。物理头不明（不在 0～3）时一律不满足（fail-closed）。
    /// </summary>
    private static bool PauseRouteBlocks(LaneInput input, double x, double y, double side, (double X0, double Y0, double X1, double Y1) foot, List<PauseVisit> visits)
    {
        if (input.Parts.Count == 0)
        {
            return false;
        }

        const double BGrid = 2.5, PartGrid = 5;
        var body = new Machine.PauseBox(x, y, x + side, y + side);
        var tower = new Machine.PauseBox(x + foot.X0, y + foot.Y0, x + foot.X1, y + foot.Y1);
        double m = Machine.U1PauseRoute.MarginMm;
        ToolheadBox headBox = input.Head.WithRodHeightAtMost(input.HeightToRodMm).WithRodHalfBandAtLeast(input.DistToRodMm); // 横杆按生效值收紧
        double growA = BGrid * Math.Sqrt(0.5), growB = Machine.U1PauseRoute.BlockRadiusMm + (PartGrid * Math.Sqrt(0.5));
        foreach (PauseVisit v in visits)
        {
            double layerZ = v.Ev.LayerZ;
            double? Highest(Machine.PauseBox region, double allowed)
            {
                double? best = null;
                foreach (LanePart part in input.Parts)
                {
                    double hp = Printed(part, layerZ);
                    if (hp > 0 && region.Overlaps(Box(part)) && (best is not double b || hp > b))
                    {
                        best = hp;
                    }
                }

                return best;
            }

            foreach (int tool in new[] { v.Ev.From, v.Ev.To })
            {
                if (HeadOf(input, tool) is not LaneHead head || !Machine.U1PauseRoute.TryDiscardX(head.PhysicalHead, out double xd))
                {
                    return true;
                }

                if (ToolheadSweep.PauseCorridor(headBox, tower, xd, v.ZMin, m, HeadPart.All, Highest) is { } hit && hit.Clearance < -Eps)
                {
                    return true;
                }

                foreach (LanePart part in input.Parts)
                {
                    double hp = Printed(part, layerZ);
                    if (hp <= v.ZMin - m + Eps)
                    {
                        continue; // 不高于继续直线上任何部分的最低容许高度
                    }

                    foreach ((double X, double Y) b in GridPoints(body, BGrid))
                    {
                        if (ToolheadSweep.ResumeLine(headBox, b, v.ZMin, xd, Box(part), hp, growA, m, HeadPart.All) is { } r && r.Clearance < -Eps)
                        {
                            return true;
                        }
                    }
                }
            }

            if (v.TopAfter > v.Ev.LayerZ + Eps && HeadOf(input, v.Ev.To) is LaneHead to && Machine.U1PauseRoute.TryDiscardX(to.PhysicalHead, out double xa))
            {
                double zb = v.Ev.LayerZ, liftB = Machine.U1PauseRoute.Lift(zb);
                foreach (LanePart part in input.Parts)
                {
                    if (part.TopMm < zb - Eps)
                    {
                        continue; // 这一层不打这个件
                    }

                    foreach ((double X, double Y) b in GridPoints(Box(part), PartGrid))
                    {
                        if (Machine.U1PauseRoute.EntryT(b, xa, tower, growB) is double t && zb + (liftB * t) < v.TopAfter + Machine.U1PauseRoute.LaneClearMm - Eps)
                        {
                            return true;
                        }
                    }
                }
            }
        }

        return false;
    }

    private static double Printed(LanePart p, double layerZ) => Math.Min(layerZ, p.TopMm);

    private static Machine.PauseBox Box(LanePart p) => new(p.X0, p.Y0, p.X1, p.Y1);

    // 矩形上按步长的网点，含四边。
    private static IEnumerable<(double X, double Y)> GridPoints(Machine.PauseBox b, double step)
    {
        int nx = Math.Max(1, (int)Math.Ceiling((b.X1 - b.X0) / step)), ny = Math.Max(1, (int)Math.Ceiling((b.Y1 - b.Y0) / step));
        for (int i = 0; i <= nx; i++)
        {
            for (int j = 0; j <= ny; j++)
            {
                yield return (b.X0 + ((b.X1 - b.X0) * i / nx), b.Y0 + ((b.Y1 - b.Y0) * j / ny));
            }
        }
    }

    internal static bool SoftOrUnknown(string? filamentType)
    {
        string g = GroupOf(filamentType, 0);
        return g is "tpu" or "peba" || g.StartsWith("tool", StringComparison.Ordinal);
    }

    /// <summary>分道计划〔LanePlanner.cpp plan_lanes〕。</summary>
    public static LanePlan PlanLanes(LaneInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var plan = new LanePlan
        {
            ClassicMm3 = input.ClassicMm3,
            ClassicTimeS = input.ClassicTimeS,
            ClassicKnown = input.ClassicKnown,
        };

        // 塔：每个塔组一座，含新头属于它的换刀与塔内冲刷。std::map 按组名有序。
        var byGroup = new SortedDictionary<string, TowerSetup>(StringComparer.Ordinal);
        foreach (LaneHead h in input.Heads)
        {
            string g = GroupOf(h);
            if (!byGroup.TryGetValue(g, out TowerSetup? t))
            {
                t = new TowerSetup { Group = g };
                byGroup[g] = t;
            }

            t.Tools.Add(h.Tool);
        }

        foreach (LaneToolchange ev in input.Toolchanges)
        {
            plan.PurgeMm3 += ev.PurgeMm3 + ev.RammingMm3;
            LaneHead? to = HeadOf(input, ev.To), from = HeadOf(input, ev.From);
            var visits = new SortedDictionary<string, Visit>(StringComparer.Ordinal); // 按组：每塔每次换刀一次来访
            if (from is not null && ev.RammingMm3 > Eps)
            {
                visits[GroupOf(from)] = new Visit(ev, ev.RammingMm3, ev.From);
            }

            if (to is not null && ev.PurgeMm3 > Eps)
            {
                string g = GroupOf(to);
                Visit v = visits.TryGetValue(g, out Visit? prev) ? prev : new Visit(ev, 0, ev.To);
                visits[g] = v with { Volume = v.Volume + ev.PurgeMm3, Tool = ev.To };
            }

            foreach ((string group, Visit v) in visits)
            {
                TowerSetup t = byGroup[group];
                t.Events.Add(v);
                t.PurgeTotal += v.Volume;
            }
        }

        var towers = new List<TowerSetup>();
        foreach (TowerSetup t in byGroup.Values)
        {
            if (t.Events.Count == 0)
            {
                continue;
            }

            var purgeByTool = new SortedDictionary<int, double>();
            foreach (Visit v in t.Events)
            {
                purgeByTool[v.Tool] = purgeByTool.GetValueOrDefault(v.Tool) + v.Volume;
            }

            // std::max_element：最大值中取第一个（键升序）
            KeyValuePair<int, double> best = purgeByTool.First();
            foreach (KeyValuePair<int, double> kv in purgeByTool)
            {
                if (best.Value < kv.Value)
                {
                    best = kv;
                }
            }

            t.StructureTool = best.Key;
            t.LayerHeight = double.PositiveInfinity;
            foreach (int tool in t.Tools)
            {
                LaneHead h = HeadOf(input, tool)!;
                double allowed = 0.75 * h.NozzleMm;
                if (h.MaxLayerHeightMm > 0)
                {
                    allowed = Math.Min(allowed, h.MaxLayerHeightMm);
                }

                t.LayerHeight = Math.Min(t.LayerHeight, allowed);
            }

            if (input.PartLayerHeightMm > 0)
            {
                t.LayerHeight = Math.Min(t.LayerHeight, input.PartLayerHeightMm);
            }

            t.LayerHeight = Math.Floor((t.LayerHeight * 1000) + 0.5) / 1000;
            t.WallWidth = 1.25 * HeadOf(input, t.StructureTool)!.NozzleMm;
            towers.Add(t);
        }

        if (towers.Count == 0)
        {
            plan.OffReason = "no_tower_purge";
            return plan;
        }

        // 主塔（冲刷最多）在经典塔位，其余在其右侧（布置草案）。std::sort 不稳定；相等时按组名序（与 map 次序同）。
        towers = [.. towers.OrderByDescending(t => t.PurgeTotal)];
        double x = input.TowerX;
        foreach (TowerSetup t in towers)
        {
            // 先时间后材料：最快者 10 % + 5 s 以内的候选中取用料最少的。
            var search = new List<LaneCandidate>();
            var plans = new List<LaneTower>();
            double fastest = double.PositiveInfinity;
            for (double side = MinSideMm; side <= MaxSideMm + Eps; side += t.WallWidth)
            {
                search.Add(Simulate(input, t, side, x, input.TowerY, out LaneTower candidate));
                plans.Add(candidate);
                if (search[^1].Feasible)
                {
                    fastest = Math.Min(fastest, search[^1].TimeS);
                }
            }

            LaneTower bestTower = new();
            for (int i = 0; i < plans.Count; i++)
            {
                if (search[i].Feasible && search[i].TimeS <= (fastest * 1.1) + 5
                    && (!bestTower.Feasible || search[i].Mm3 < bestTower.Mm3 - Eps || (Math.Abs(search[i].Mm3 - bestTower.Mm3) <= Eps && search[i].TimeS < bestTower.TimeS)))
                {
                    bestTower = plans[i];
                }
            }

            if (input.OwnerRules && bestTower.Feasible)
            {
                // 门槛内用料差几个百分点只是整行取整的零头，在用料 ≤ 最少者 × 1.05 的候选里取边长最小的（塔更高、落差更小、占地更小）。
                double least = bestTower.Mm3;
                for (int i = 0; i < plans.Count; i++)
                {
                    if (search[i].Feasible && search[i].TimeS <= (fastest * 1.1) + 5 && search[i].Mm3 <= (least * OwnerMaterialSlack) + Eps)
                    {
                        bestTower = plans[i]; // 边长从小到大，第一个即最小
                        break;
                    }
                }
            }

            bestTower.Group = t.Group;
            bestTower.Tools = t.Tools;
            bestTower.StructureTool = t.StructureTool;
            bestTower.LayerHeightMm = t.LayerHeight;
            bestTower.Search = search;
            if (!bestTower.Feasible)
            {
                bestTower.X = x;
                bestTower.Y = input.TowerY;
                plan.OffReason = input.OwnerRules && search.Exists(c => c.Rejected == "window") ? "window" : "no_feasible_area";
            }

            plan.Mm3 += bestTower.Mm3;
            plan.TimeS += bestTower.TimeS;
            x += (bestTower.Feasible ? bestTower.SideMm + (2 * bestTower.BrimMm) : MinSideMm) + 10;
            plan.Towers.Add(bestTower);
        }

        return plan;
    }
}
