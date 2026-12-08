using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Validation.Collision;
using SlicerNet.Core.Validation.FileStructure;
using SlicerNet.Core.Validation.Parsing;
using SlicerNet.Core.Validation.State;

namespace SlicerNet.Core.Validation.Rules.U1;

/// <summary>
/// 分道塔 L 系，照原版 GCodeValidator.cpp（U1TCO Core）。文件头带 <c>; u1tco_lane_plan = {json}</c> 时生效，没有计划行不查：
/// <list type="bullet">
/// <item>V-A3：空驶与零件线在分道塔底面上方、低于半径内塔顶 + 0.4 mm 时必须整条在底面内；起点未知而落到塔上低处也拦截。</item>
/// <item>V-A4：每次换刀时各塔塔顶不高于模型层 + nozzle_height − 1，且落后于已打印零件不超过 S4 的落差上限。</item>
/// <item>X-STRUCT-L：同一底面上的挤出属同一塔组，且不是软料或族名对不上登记表的耗材；文件末塔各层 Z 的升高不超过计划层高 + 0.02 mm，塔高不超过 2 × 墙中心线边长（Core 为 4 × 边长）。</item>
/// <item>V-A.L5、V-A.L7、V-A.L8（Core 没有，几何见 <see cref="Machine.U1PauseRoute"/>）：塔从首层以上的塔挤出复算，零件另记一张只含零件挤出的格网。
/// L5 热块带：塔领先时，塔外 15 mm 环带内的移动不低于塔顶 + 0.4。L7 暂停走廊：走廊内零件不高于该塔到访最低塔挤出高度 + 抬升 − 1。
/// L8 继续路线：(a) 塔上暂停点沿继续直线经过零件时不低于零件 + 1；(b) 塔领先时零件上的暂停点沿继续直线经过塔外 15 mm 范围时不低于塔顶 + 0.4。</item>
/// <item>X-LANE-PLAN：计划行读不出拦截；文件末实际打印的塔与计划逐座比对（底面 ±1 mm、末高一层内、层高 ±0.02 mm）。</item>
/// <item>V-A.S4（<c>u1tco_tower_change_layers_only</c>，照原版 check_descent）：喷嘴低于已打印最高点 1 mm 以上时，只许在同一座经典塔的塔区内移动；每次下到新低点时按落差上限四档判。
/// 开关行列出 S4（不论其值）或配置块中其值为 1 时启用。</item>
/// </list>
/// 占用格网同原版 OccupancyGrid：原点 = 可打印区包围盒最小角 − <c>reach_origin_mm</c>，格边 <c>reach_cell_mm</c>，格存最大 Z（单精度），XY 长度 &gt; 0 的已知挤出每 ½ 格边取样记入；
/// 判定在记入之前。计算用双精度毫米，与原版一致。
/// </summary>
public sealed class LaneTowerRule : ValidationRule
{
    private const double Eps = 1e-3;
    private const int MaxSamples = 20000;
    private const double MergeGap = 1.0;            // TOWER_MERGE_GAP
    private const double FootprintTolerance = 1.0;  // LANE_FOOTPRINT_TOLERANCE
    private const double StepTolerance = 0.02;      // LANE_STEP_TOLERANCE
    private const double EntryClearance = 0.4;      // LANE_ENTRY_CLEARANCE
    private const double MaxAspect = 2.0;           // 墙中心线边长（Core LANE_MAX_ASPECT 为 4、按边长）
    private const double MaxOuterNozzle = 4.0;      // MAX_OUTER_NOZZLE_DIAMETER
    private const double CapSlack = 0.2;            // 原版顺序与塔检查的舍入余量
    private const double DescentTolerance = 1.0;    // descent_tolerance：按头层高交错至多一粗层
    private const string S4Key = "u1tco_tower_change_layers_only";

    private readonly List<PlanTower> plan = [];
    private readonly List<Box> footprints = [];
    private readonly SortedDictionary<long, List<Box>> towerLayers = [];
    private string?[] groups = [];
    private bool[] groupReported = [];
    private long planLine;
    private double? layerZ;
    private double nozzleRadius;
    private double spiralReach;
    private Clearance clearance;
    private string[] filamentTypes = [];
    private Grid grid = null!;
    private bool s4;
    private readonly List<Box> towerBoxes = [];     // 原版 m_tower_boxes：塔段内的挤出，每座塔一个底面
    private double descentTop = double.MaxValue;
    private Grid partGrid = null!;                 // 只记零件挤出（V-A.L7、V-A.L8 (a)）
    private double laneWidth;                      // 塔段 ;WIDTH: 的最大值
    private double wallWidth;                      // 同上，卸料线（; CP TOOLCHANGE UNLOAD 段）除外：X-STRUCT-L 的墙中心线边长用
    private bool inUnload;                         // 在卸料线段内（; CP TOOLCHANGE UNLOAD 起，到下一个 CP 标记、塔段结束或换刀止）
    private readonly List<Body> bodies = [];       // 首层以上的塔挤出
    private Visit? visit;                          // 当前 CP 块
    private int checkEvent;
    private int l5Reported = -1;
    private int l8Layer = -1;
    private bool softReported;

    private sealed class Body
    {
        public Box Line;
        public double Top;
    }

    private sealed class Visit
    {
        public double ZMin = double.MaxValue;
        public Box? Ext;
        public readonly SortedSet<int> Heads = [];
        public bool HeadUnknown;
        public long Line;
    }

    public override string Id => "V-A3";

    public override RuleScope Scope => RuleScope.Safety;

    public override void OnBegin(RuleContext context)
    {
        var r = context.Rules;
        var area = context.Limits.PrintableArea;
        grid = new Grid(area.MinX / 1e6, area.MinY / 1e6, area.MaxX / 1e6, area.MaxY / 1e6, r.Machine("reach_cell_mm").Micros / 1e6, r.Machine("reach_origin_mm").Micros / 1e6);
        nozzleRadius = r.Machine("reach_radius_mm").Micros / 1e6;
        planLine = context.Structure.LanePlanLine ?? 0;
        clearance = new Clearance(
            Math.Min(Number(context.Config, "extruder_clearance_height_to_rod", 26), ToolheadBox.U1.RodHeightMm), // 只收紧
            Math.Max(Number(context.Config, "extruder_clearance_dist_to_rod", 41.2), ToolheadBox.U1.RodHalfBandMm),
            Number(context.Config, "extruder_clearance_height_to_lid", 140),
            Number(context.Config, "nozzle_height", r.Machine("nozzle_height_default").Micros / 1e6));
        Head = ToolheadBox.U1.WithRodHeightAtMost(clearance.HeightToRod).WithRodHalfBandAtLeast(clearance.DistToRod);
        spiralReach = 0;
        if (context.Config is { } cfg && cfg.TryGetNumbers("z_hop", out GcodeNumber[] hops))
        {
            cfg.TryGetNumbers("travel_slope", out GcodeNumber[] slopes);
            for (int i = 0; i < hops.Length; i++)
            {
                double lift = Math.Min(hops[i].Micros / 1e6, 5.0);
                double slope = slopes is not null && i < slopes.Length ? slopes[i].Micros / 1e6 * Math.PI / 180.0 : 0;
                if (lift > Eps && slope > Eps)
                {
                    spiralReach = Math.Max(spiralReach, 2.0 * lift / (2.0 * Math.PI * Math.Atan(slope)));
                }
            }
        }

        filamentTypes = context.Config is { } c2 && c2.TryGet("filament_type", out string types) ? types.Split(';') : [];
        s4 = MeshRule.Listed(context.Structure.SwitchLine?.Value, S4Key) || (context.Config is { } c3 && c3.TryGet(S4Key, out string sv) && sv.Trim() == "1");
        towerBoxes.Clear();
        descentTop = double.MaxValue;
        partGrid = new Grid(area.MinX / 1e6, area.MinY / 1e6, area.MaxX / 1e6, area.MaxY / 1e6, r.Machine("reach_cell_mm").Micros / 1e6, r.Machine("reach_origin_mm").Micros / 1e6);
        laneWidth = 0;
        wallWidth = 0;
        inUnload = false;
        bodies.Clear();
        visit = null;
        checkEvent = 0;
        l5Reported = -1;
        l8Layer = -1;
        softReported = false;
    }

    public override void OnLine(RuleContext context, GcodeLine line)
    {
        if (planLine != 0 && line.LineNumber == planLine)
        {
            ReadPlan(context, line);
            return;
        }

        MarkerKind kind = Markers.Classify(line, out ReadOnlySpan<byte> payload);
        if (kind == MarkerKind.Z && GcodeNumber.TryParse(payload, out GcodeNumber z))
        {
            layerZ = z.Micros / 1e6;
        }

        if (footprints.Count == 0)
        {
            return;
        }

        if (kind == MarkerKind.CpUnload)
        {
            inUnload = true;
        }
        else if (kind is MarkerKind.CpStart or MarkerKind.CpEnd or MarkerKind.CpWipe or MarkerKind.TowerEnd || IsCpWall(line))
        {
            inUnload = false;
        }

        if (kind == MarkerKind.CpStart)
        {
            visit = new Visit { Line = line.LineNumber };
        }
        else if (kind == MarkerKind.CpEnd && visit is { } v)
        {
            CheckPause(context, v);
            visit = null;
        }
        else if (context.State.InTower && line.CommentTrimmed.StartsWith("WIDTH:"u8) && GcodeNumber.TryParse(line.CommentTrimmed[6..], out GcodeNumber w))
        {
            laneWidth = Math.Max(laneWidth, w.Micros / 1e6);
            if (!inUnload)
            {
                wallWidth = Math.Max(wallWidth, w.Micros / 1e6);
            }
        }
    }

    // ; CP TOOLCHANGE WALL（分道塔封层墙，line_families tower.cp_wall）：结束卸料线段。
    private static bool IsCpWall(GcodeLine line) =>
        line.HasComment && line.Kind == CommandKind.None && System.Text.Ascii.EqualsIgnoreCase(line.CommentTrimmed, "CP TOOLCHANGE WALL"u8);

    public override void OnMove(RuleContext context, in MoveEvent move)
    {
        bool fromKnown = move.Start.X is not null && move.Start.Y is not null;
        if (s4 && move.Start.Z is not null && move.End.Z is not null)
        {
            CheckDescent(context, move, fromKnown);
        }

        if (move.End.X is not long ex || move.End.Y is not long ey)
        {
            return; // 原版 xy_known 为假：不查、不记
        }

        var m = new Seg(move, fromKnown, ex, ey);
        bool zKnown = move.End.Z is not null;
        bool towerRole = Sections.IsTowerExtrusion(context.State) && !IsSkirt(context.State);
        if (footprints.Count > 0 && zKnown && !(move.EDelta > 0 && towerRole))
        {
            CheckEntry(context, move.Line, m, fromKnown, visit is not null && context.State.InTower && move.EDelta == 0);
        }

        bool pathKnown = fromKnown && zKnown && move.Start.Z is not null;
        if (footprints.Count > 0 && pathKnown && bodies.Count > 0 && layerZ is double lz5 && !(towerRole && move.EDelta > 0))
        {
            CheckBlockBand(context, move.Line, m, lz5, visit is not null && context.State.InTower && move.EDelta == 0);
        }

        if (move.EDelta <= 0 || !pathKnown)
        {
            return;
        }

        if (footprints.Count > 0)
        {
            if (towerRole && context.State.InTower)
            {
                double first = context.State.FirstLayerZ is long fz ? fz / 1e6 : 0;
                if (Math.Min(m.ZFrom, m.ZTo) > first + Eps)
                {
                    AddBody(Box.Of(m.From, m.To), Math.Max(m.ZFrom, m.ZTo));
                }

                if (visit is { } v)
                {
                    v.ZMin = Math.Min(v.ZMin, Math.Min(m.ZFrom, m.ZTo));
                    Box b = Box.Of(m.From, m.To);
                    v.Ext = v.Ext is Box e ? new Box(Math.Min(e.X0, b.X0), Math.Min(e.Y0, b.Y0), Math.Max(e.X1, b.X1), Math.Max(e.Y1, b.Y1)) : b;
                    if (HeadOf(context) is int head)
                    {
                        v.Heads.Add(head);
                    }
                    else
                    {
                        v.HeadUnknown = true;
                    }
                }
            }
            else if (!towerRole && !context.State.InTower && m.XyLength > Eps)
            {
                if (layerZ is double lz8)
                {
                    CheckResumeLead(context, move.Line, m, lz8);
                }

                int ps = Steps(m.XyLength, 0.5 * partGrid.Res);
                for (int s = 0; s <= ps; s++)
                {
                    double t = (double)s / ps;
                    partGrid.Mark(m.PointAt(t), m.ZAt(t));
                }
            }
        }

        if (context.State.InTower)
        {
            Merge(towerBoxes, Box.Of(m.From, m.To));   // 原版 process_extrusion：m_in_tower 且路径已知时记入塔底面
        }

        double length = m.XyLength;
        if (footprints.Count > 0 && length > Eps)
        {
            CheckFamily(context, move.Line, m);
        }

        if (towerRole && length > Eps && m.ZTo >= 0 && m.ZTo < 10000)
        {
            long key = (long)Math.Floor((m.ZTo * 1000) + 0.5);
            if (!towerLayers.TryGetValue(key, out List<Box>? boxes))
            {
                boxes = [];
                towerLayers[key] = boxes;
            }

            Merge(boxes, Box.Of(m.From, m.To));
        }

        if (length > Eps)
        {
            int steps = Steps(length, 0.5 * grid.Res);
            for (int s = 0; s <= steps; s++)
            {
                double t = (double)s / steps;
                grid.Mark(m.PointAt(t), m.ZAt(t));
            }
        }
    }

    public override void OnToolChange(RuleContext context, in ToolChangeEvent change)
    {
        checkEvent++;
        inUnload = false;
        for (int i = 0; i < footprints.Count; i++)
        {
            Box f = footprints[i];
            double top = LaneTop(f);
            if (top <= 0)
            {
                continue; // 尚未开始
            }

            double lead = clearance.NozzleHeight - 1;
            if (layerZ is double lz && top > lz + lead + Eps)
            {
                context.Report("V-A4", Severity.Block, change.Line, "V-A4.lead",
                    ("tower", Int(i + 1)), ("top", Mm(top)), ("layer", Mm(lz)), ("lead", Mm(lead)));
            }

            if (DropCapExcess(f, Zone(f), top) is { } e)
            {
                context.Report("V-A4", Severity.Block, change.Line, "V-A4.drop",
                    ("tower", Int(i + 1)), ("top", Mm(top)), ("what", e.What), ("height", Mm(e.Height)), ("drop", Mm(e.Height - top)), ("allowed", Mm(e.Allowed)));
            }
        }
    }

    public override void OnEnd(RuleContext context)
    {
        CheckPlan(context);
        CheckStructure(context);
    }

    private void ReadPlan(RuleContext context, GcodeLine line)
    {
        var c = line.CommentTrimmed;
        int eq = c.IndexOf((byte)'=');
        try
        {
            using JsonDocument doc = JsonDocument.Parse(Encoding.UTF8.GetString(c[(eq + 1)..]));
            foreach (JsonElement t in doc.RootElement.GetProperty("towers").EnumerateArray())
            {
                var p = new PlanTower(
                    t.GetProperty("x").GetDouble(), t.GetProperty("y").GetDouble(), t.GetProperty("side_mm").GetDouble(),
                    t.GetProperty("layer_height_mm").GetDouble(), t.GetProperty("height_mm").GetDouble(), t.GetProperty("layer_count").GetInt32());
                if (!double.IsFinite(p.X + p.Y + p.Side + p.LayerHeight + p.Height) || p.Side <= 0 || p.LayerHeight <= 0 || p.Height <= 0)
                {
                    throw new FormatException("lane plan value");
                }

                if (t.TryGetProperty("footprint", out JsonElement fp))
                {
                    if (fp.ValueKind != JsonValueKind.Array || fp.GetArrayLength() != 4)
                    {
                        throw new FormatException("lane plan footprint");
                    }

                    var box = new Box(fp[0].GetDouble(), fp[1].GetDouble(), fp[2].GetDouble(), fp[3].GetDouble());
                    if (!double.IsFinite(box.X0 + box.Y0 + box.X1 + box.Y1) || box.X0 > p.X + Eps || box.Y0 > p.Y + Eps
                        || box.X1 < p.X + p.Side - Eps || box.Y1 < p.Y + p.Side - Eps)
                    {
                        throw new FormatException("lane plan footprint");
                    }

                    p = p with { Foot = box };
                }

                plan.Add(p);
            }

            if (plan.Count == 0)
            {
                throw new FormatException("lane plan without towers");
            }
        }
        catch (Exception ex) when (ex is JsonException or FormatException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            plan.Clear();
            context.Report("X-LANE-PLAN", Severity.Block, line.LineNumber, "X-LANE-PLAN.unreadable");
            return;
        }

        foreach (PlanTower p in plan)
        {
            footprints.Add(p.Foot ?? new Box(p.X, p.Y, p.X + p.Side, p.Y + p.Side));
        }

        groups = new string[plan.Count];
        groupReported = new bool[plan.Count];
    }

    // 底面上低于塔顶 + 0.4 mm 的已打印料（塔首层与裙边以下不算：首层空驶都会经过该高度）。
    private bool LowAt((double X, double Y) p, double z) => LowAt(p, z, EntryClearance);

    // 余量 clearance：一般取 EntryClearance（0.4）；从塔底面内起步、只升不降的离塔移动取 0
    // （0.4 是给塔面翘边留的余量，原版普通塔出口从刚打完的一行的高度横向离开）。
    private bool LowAt((double X, double Y) p, double z, double clearance)
    {
        double b = 0;
        foreach (long k in towerLayers.Keys)
        {
            b = (k / 1000.0) + Eps;
            break;
        }

        return grid.HighestAbove(p, nozzleRadius, Math.Max(z - clearance + Eps, b)) is not null;
    }

    // 从这座塔的底面内起步、Z 只升不降的移动（上升离塔）。
    private static bool RisingExit(in Seg m, Box f) => f.Contains(m.From) && m.ZTo >= m.ZFrom - Eps;

    private void CheckEntry(RuleContext context, long line, in Seg m, bool fromKnown, bool towerTravel = false)
    {
        if (!fromKnown)
        {
            foreach (Box f in footprints)
            {
                if (f.Contains(m.To) && LowAt(m.To, m.ZTo))
                {
                    context.Report("V-A3", Severity.Block, line, "V-A3.unknown_from",
                        ("x", Mm(m.To.X)), ("y", Mm(m.To.Y)), ("z", Mm(m.ZTo)), ("clearance", Mm(EntryClearance)));
                    return;
                }
            }

            return;
        }

        double length = m.XyLength;
        if (length <= Eps)
        {
            return; // 垂直
        }

        Box reach = m.IsArc ? new Box(m.Cx - m.Radius, m.Cy - m.Radius, m.Cx + m.Radius, m.Cy + m.Radius) : Box.Of(m.From, m.To);
        int steps = Steps(length, 0.5 * grid.Res);
        foreach (Box f in footprints)
        {
            if (!reach.Touches(f, 0))
            {
                continue;
            }

            bool allInside = true;
            (double X, double Y)? low = null;
            double lowZ = 0;
            double clearance = RisingExit(m, f) ? 0 : EntryClearance;
            Box scrub = f.Grown(ScrubReachMm);
            bool scrubOk = towerTravel; // 起擦空移：整条在底面外扩 ScrubReachMm 内、处处不低于塔顶
            for (int s = 0; s <= steps; s++)
            {
                double t = (double)s / steps;
                var p = m.PointAt(t);
                scrubOk = scrubOk && scrub.Contains(p) && !LowAt(p, m.ZAt(t), 0);
                if (!f.Contains(p))
                {
                    allInside = false;
                }
                else if (low is null && LowAt(p, m.ZAt(t), clearance))
                {
                    low = p;
                    lowZ = m.ZAt(t);
                }
            }

            if (low is { } lp && !allInside && !scrubOk)
            {
                context.Report("V-A3", Severity.Block, line, "V-A3.sideways",
                    ("z", Mm(lowZ)), ("x", Mm(lp.X)), ("y", Mm(lp.Y)), ("clearance", Mm(EntryClearance)));
                return;
            }
        }
    }

    private void CheckFamily(RuleContext context, long line, in Seg m)
    {
        var mid = m.PointAt(0.5);
        for (int i = 0; i < footprints.Count; i++)
        {
            if (!footprints[i].Contains(mid))
            {
                continue;
            }

            if (context.State.Tool is not { Physical: false } sel || sel.Number < 0 || sel.Number >= filamentTypes.Length || filamentTypes[sel.Number].Trim().Length == 0)
            {
                return; // 原版：没有该头的 filament_type 不查
            }

            string type = filamentTypes[sel.Number].Trim();
            string group = ToolChange.Lane.LanePlanner.GroupOf(type, sel.Number);
            if (!softReported && ToolChange.Lane.LanePlanner.SoftOrUnknown(type))
            {
                softReported = true;
                context.Report("X-STRUCT-L", Severity.Block, line, "X-STRUCT-L.soft", ("tower", Int(i + 1)), ("tool", Int(sel.Number)), ("type", type));
            }

            if (groups[i] is not string first)
            {
                groups[i] = group;
            }
            else if (!string.Equals(group, first, StringComparison.Ordinal) && !groupReported[i])
            {
                groupReported[i] = true;
                context.Report("X-STRUCT-L", Severity.Block, line, "X-STRUCT-L.family",
                    ("tower", Int(i + 1)), ("tool", Int(sel.Number)), ("type", type), ("group", group), ("tower_group", first));
            }

            return;
        }
    }

    private void CheckPlan(RuleContext context)
    {
        if (plan.Count == 0)
        {
            return;
        }

        if (towerLayers.Count == 0)
        {
            context.Report("X-LANE-PLAN", Severity.Block, planLine, "X-LANE-PLAN.no_tower");
            return;
        }

        var bodies = new List<Box>();
        bool first = true;
        foreach (List<Box> layer in towerLayers.Values)
        {
            if (!first)
            {
                foreach (Box b in layer)
                {
                    Merge(bodies, b);
                }
            }

            first = false;
        }

        if (bodies.Count == 0)
        {
            foreach (List<Box> layer in towerLayers.Values)
            {
                foreach (Box b in layer)
                {
                    Merge(bodies, b); // 一层的塔
                }

                break;
            }
        }

        if (bodies.Count != plan.Count)
        {
            context.Report("X-LANE-PLAN", Severity.Block, planLine, "X-LANE-PLAN.count", ("planned", Int(plan.Count)), ("printed", Int(bodies.Count)));
            return;
        }

        var used = new bool[bodies.Count];
        for (int i = 0; i < plan.Count; i++)
        {
            PlanTower p = plan[i];
            int best = bodies.Count;
            for (int b = 0; b < bodies.Count; b++)
            {
                if (!used[b] && (best == bodies.Count || Dist(bodies[b], p) < Dist(bodies[best], p)))
                {
                    best = b;
                }
            }

            used[best] = true;
            Box body = bodies[best];
            double w = body.X1 - body.X0, h = body.Y1 - body.Y0;
            // 肋形墙：肋长随高度变短，上层的塔体落在首层外形包围盒之内、且盖住方块；矩形墙照原版逐边比对。
            bool off = p.Foot is { } foot
                ? body.X0 < foot.X0 - FootprintTolerance || body.Y0 < foot.Y0 - FootprintTolerance || body.X1 > foot.X1 + FootprintTolerance || body.Y1 > foot.Y1 + FootprintTolerance
                  || body.X0 > p.X + FootprintTolerance || body.Y0 > p.Y + FootprintTolerance || body.X1 < p.X + p.Side - FootprintTolerance || body.Y1 < p.Y + p.Side - FootprintTolerance
                : Math.Abs(body.X0 - p.X) > FootprintTolerance || Math.Abs(body.Y0 - p.Y) > FootprintTolerance
                  || Math.Abs(w - p.Side) > FootprintTolerance || Math.Abs(h - p.Side) > FootprintTolerance;
            if (off)
            {
                context.Report("X-LANE-PLAN", Severity.Block, planLine, "X-LANE-PLAN.footprint",
                    ("tower", Int(i + 1)), ("x", Mm(body.X0)), ("y", Mm(body.Y0)), ("w", Mm(w)), ("h", Mm(h)),
                    ("px", Mm(p.X)), ("py", Mm(p.Y)), ("side", Mm(p.Side)));
                continue;
            }

            List<double> zs = LayerZs(body);
            if (Math.Abs(zs[^1] - p.Height) > p.LayerHeight + StepTolerance)
            {
                context.Report("X-LANE-PLAN", Severity.Block, planLine, "X-LANE-PLAN.height",
                    ("tower", Int(i + 1)), ("height", Mm(zs[^1])), ("planned", Mm(p.Height)));
            }

            for (int k = 1; k < zs.Count; k++)
            {
                if (Math.Abs(zs[k] - zs[k - 1] - p.LayerHeight) > StepTolerance)
                {
                    context.Report("X-LANE-PLAN", Severity.Block, planLine, "X-LANE-PLAN.step",
                        ("tower", Int(i + 1)), ("z0", Mm(zs[k - 1])), ("z1", Mm(zs[k])), ("step", Mm(zs[k] - zs[k - 1])), ("layer_height", Mm(p.LayerHeight)));
                    break;
                }
            }
        }
    }

    private void CheckStructure(RuleContext context)
    {
        for (int i = 0; i < plan.Count; i++)
        {
            PlanTower p = plan[i];
            List<double> zs = LayerZs(footprints[i]);
            if (zs.Count == 0)
            {
                continue; // X-LANE-PLAN 报缺塔
            }

            for (int k = 1; k < zs.Count; k++)
            {
                if (zs[k] - zs[k - 1] > p.LayerHeight + StepTolerance)
                {
                    context.Report("X-STRUCT-L", Severity.Block, planLine, "X-STRUCT-L.step",
                        ("tower", Int(i + 1)), ("z0", Mm(zs[k - 1])), ("z1", Mm(zs[k])), ("rise", Mm(zs[k] - zs[k - 1])), ("layer_height", Mm(p.LayerHeight)));
                    break;
                }
            }

            // 墙中心线边长 = 边长 − 墙线宽，与规划器 height / (side − w) 同一口径；卸料线（线宽 × ramming_line_width_ratio）不是墙，不计
            // （计入时校验器比规划器多扣半个线宽，拦下规划器放行的塔）。
            double centre = p.Side - (wallWidth > 0 ? wallWidth : laneWidth);
            if (zs[^1] > (MaxAspect * centre) + Eps)
            {
                context.Report("X-STRUCT-L", Severity.Block, planLine, "X-STRUCT-L.aspect",
                    ("tower", Int(i + 1)), ("height", Mm(zs[^1])), ("side", Mm(centre)), ("aspect", Mm(MaxAspect)));
            }
        }
    }

    // 本底面上有塔线的每个层 Z（含首层）。
    private List<double> LayerZs(Box body)
    {
        var zs = new List<double>();
        foreach (KeyValuePair<long, List<Box>> kv in towerLayers)
        {
            foreach (Box b in kv.Value)
            {
                if (b.Touches(body, MergeGap))
                {
                    zs.Add(kv.Key / 1000.0);
                    break;
                }
            }
        }

        return zs;
    }

    private double LaneTop(Box f)
    {
        double grow = 0.5 * grid.Res;
        Box box = f.Grown(grow);
        return grid.HighestIn(box, 0, c => box.Contains(c)) ?? 0;
    }

    private Box Zone(Box tower) => tower.Grown(spiralReach + 0.5);

    // V-A.S4（原版 check_descent）：低于已打印最高点时只许在一座塔的塔区内移动；每个新低点按落差上限判一次。
    private void CheckDescent(RuleContext context, in MoveEvent move, bool fromKnown)
    {
        double printed = grid.Max;
        double zFrom = move.Start.Z!.Value / 1e6, zTo = move.End.Z!.Value / 1e6;
        double lowest = Math.Min(zFrom, zTo);
        if (lowest >= printed - DescentTolerance)
        {
            descentTop = double.MaxValue;
            return;
        }

        if (towerBoxes.Count == 0)
        {
            context.Report("V-A.S4.1", Severity.Block, move.Line, "V-A.S4.1.notower", ("z", Mm(lowest)), ("printed", Mm(printed)));
            return;
        }

        if (move.End.X is not long ex || move.End.Y is not long ey || !fromKnown)
        {
            context.Report("V-A.S4.1", Severity.Block, move.Line, "V-A.S4.1.unknown", ("z", Mm(lowest)), ("printed", Mm(printed)));
            return;
        }

        (double X, double Y) from = (move.Start.X!.Value / 1e6, move.Start.Y!.Value / 1e6), to = (ex / 1e6, ey / 1e6);
        Box? tower = null;
        Box zone = default;
        bool fromInAny = false, toInAny = false;
        foreach (Box t in towerBoxes)
        {
            Box z = Zone(t);
            bool fi = z.Contains(from), ti = z.Contains(to);
            fromInAny |= fi;
            toInAny |= ti;
            if (fi && ti && tower is null)
            {
                tower = t;
                zone = z;
            }
        }

        if (tower is not Box tw)
        {
            context.Report("V-A.S4.1", Severity.Block, move.Line, fromInAny && toInAny ? "V-A.S4.1.between" : "V-A.S4.1.outside",
                ("z", Mm(lowest)), ("x", Mm(to.X)), ("y", Mm(to.Y)), ("printed", Mm(printed)));
            return;
        }

        if (lowest >= descentTop - Eps)
        {
            return;
        }

        descentTop = lowest;
        if (DropCapExcess(tw, zone, lowest) is { } e)
        {
            context.Report("V-A.S4.2", Severity.Block, move.Line, "V-A.S4.2",
                ("z", Mm(lowest)), ("what", e.What), ("height", Mm(e.Height)), ("drop", Mm(e.Height - lowest)), ("allowed", Mm(e.Allowed)));
        }
    }

    private (double Height, double Allowed, string What)? DropCapExcess(Box tower, Box zone, double b)
    {
        Clearance c = clearance;
        if (grid.HighestNear(tower, MaxOuterNozzle - CapSlack, b + Eps) is double h0)
        {
            return (h0, 0, "a part touching the tower");
        }

        // 第二档：喷嘴在塔区（缩原版舍入余量 0.2）内任一点时，机身碰撞盒俯视覆盖的零件不高于 b + 盒底。
        if (HighestUnder(grid, ToolheadSweep.Footprint(Head, HeadPart.Body, P(tower.Grown(-CapSlack))), b + Head.BodyBottomMm + Eps) is double h1)
        {
            return (h1, Head.BodyBottomMm, "a part under the toolhead body over the tower");
        }

        if (grid.HighestInYBand(zone.Y0 - c.DistToRod, zone.Y1 + c.DistToRod, b + c.HeightToRod + Eps) is double h2)
        {
            return (h2, c.HeightToRod, "a part under the X rod band of the tower");
        }

        if (grid.Max > b + c.HeightToLid + Eps)
        {
            return (grid.Max, c.HeightToLid, "a part");
        }

        return null;
    }

    private static int? HeadOf(RuleContext context) => context.State.Tool is ToolSelection t ? context.Interpreter.PhysicalOf(t) : null;

    private void AddBody(Box b, double top)
    {
        foreach (Body body in bodies)
        {
            if (body.Line.Touches(b, MergeGap))
            {
                body.Line = new Box(Math.Min(body.Line.X0, b.X0), Math.Min(body.Line.Y0, b.Y0), Math.Max(body.Line.X1, b.X1), Math.Max(body.Line.Y1, b.Y1));
                body.Top = Math.Max(body.Top, top);
                return;
            }
        }

        bodies.Add(new Body { Line = b, Top = top });
    }

    // 塔的安全实体包络：首层以上塔挤出的中心线包围盒外扩半线宽，并上与之相接的计划塔底面（方块或含肋底面；尚未打到的行区与肋也属塔内；底面由 X-LANE-PLAN 对实际挤出复核）。
    private Box Envelope(Body b)
    {
        Box e = b.Line.Grown(0.5 * laneWidth);
        foreach (PlanTower p in plan)
        {
            Box sq = p.Foot ?? new Box(p.X, p.Y, p.X + p.Side, p.Y + p.Side); // 肋形墙取含肋底面
            if (sq.Touches(e, MergeGap))
            {
                e = new Box(Math.Min(e.X0, sq.X0), Math.Min(e.Y0, sq.Y0), Math.Max(e.X1, sq.X1), Math.Max(e.Y1, sq.Y1));
            }
        }

        return e;
    }

    private static Machine.PauseBox P(Box b) => new(b.X0, b.Y0, b.X1, b.Y1);

    /// <summary>机头碰撞盒：暂停走廊、继续路线 (a)、落差上限第二档按它扫掠。</summary>
    private ToolheadBox Head { get; set; } = ToolheadBox.U1;

    // 格与区域有任何重叠（格心在区域外扩半格内）且高于 threshold 的最高格；横杆的整条 X 带按行最高值。
    private static double? HighestUnder(Grid g, Machine.PauseBox region, double threshold)
    {
        double half = 0.5 * g.Res;
        if (region.X0 <= -1e5 && region.X1 >= 1e5)
        {
            return g.HighestInYBand(region.Y0 - half, region.Y1 + half, threshold);
        }

        Box r = new Box(region.X0, region.Y0, region.X1, region.Y1).Grown(half);
        return g.HighestIn(r, threshold, r.Contains);
    }

    // V-A.L5 热块带：领先的塔外 block_radius 环带内（取样外扩 sample/2），取样点及相邻点的最低 Z 低于塔顶 + 0.4 即拦截；每个检查事件一次。
    // 起擦空移（照原版 toolchange_Wipe 的退回与方形螺旋）：塔到访段内、不挤出、喷嘴不低于该塔塔顶时，塔包络外 ScrubReachMm 以内的取样点不拦截。
    private const double ScrubReachMm = 1.5;

    private void CheckBlockBand(RuleContext context, long line, in Seg m, double lz, bool towerTravel)
    {
        if (l5Reported == checkEvent || m.XyLength <= Eps)
        {
            return;
        }

        const double Sample = 0.25;
        for (int i = 0; i < bodies.Count; i++)
        {
            Body body = bodies[i];
            if (body.Top <= lz + Eps)
            {
                continue;
            }

            Box env = Envelope(body), band = env.Grown(Machine.U1PauseRoute.BlockRadiusMm + (0.5 * Sample)), scrub = env.Grown(ScrubReachMm);
            if (!band.Touches(Box.Of(m.From, m.To), m.IsArc ? m.Radius * 2 : 0))
            {
                continue;
            }

            int n = Steps(m.XyLength, Sample);
            bool rising = env.Contains(m.From) && m.ZTo >= m.ZFrom - Eps;
            double limit = body.Top + (rising ? 0 : Machine.U1PauseRoute.LaneClearMm) - Eps;
            for (int s = 0; s <= n; s++)
            {
                double t = (double)s / n;
                (double X, double Y) p = m.PointAt(t);
                if (!band.Contains(p) || env.Contains(p))
                {
                    continue;
                }

                double z = Math.Min(m.ZAt(t), Math.Min(m.ZAt(Math.Max(0, (s - 1.0) / n)), m.ZAt(Math.Min(1, (s + 1.0) / n))));
                if (towerTravel && scrub.Contains(p) && z >= body.Top - Eps)
                {
                    continue;
                }

                if (z < limit)
                {
                    l5Reported = checkEvent;
                    context.Report("V-A.L5", Severity.Block, line, "V-A.L5",
                        ("tower", Int(i + 1)), ("top", Mm(body.Top)), ("layer", Mm(lz)), ("z", Mm(z)), ("x", Mm(p.X)), ("y", Mm(p.Y)),
                        ("band", Mm(Machine.U1PauseRoute.BlockRadiusMm)), ("clear", Mm(Machine.U1PauseRoute.LaneClearMm)));
                    return;
                }
            }
        }
    }

    // CP 块结束：V-A.L7 暂停走廊与 V-A.L8 (a) 塔上暂停的继续直线（零件状态在块内不变）。
    private void CheckPause(RuleContext context, Visit v)
    {
        if (v.Ext is not Box ext)
        {
            return; // 没有塔服务：不适用
        }

        if (v.HeadUnknown || v.Heads.Count == 0)
        {
            context.Report("V-A.L7", Severity.Block, v.Line, "V-A.L7.head", ("head", "?"));
            return;
        }

        Box env = ext.Grown(0.5 * laneWidth);
        foreach (Body body in bodies)
        {
            if (body.Line.Touches(ext, MergeGap))
            {
                env = Envelope(body);
                break;
            }
        }

        double z = v.ZMin, lift = Machine.U1PauseRoute.Lift(z), margin = Machine.U1PauseRoute.MarginMm;
        ToolheadBox hb = Head;
        double? PartHighest(Machine.PauseBox region, double allowed) => HighestUnder(partGrid, region, Math.Max(0, allowed + Eps)); // 只报超出容许高度的格；没打印的格（0）不算
        foreach (int head in v.Heads)
        {
            if (!Machine.U1PauseRoute.TryDiscardX(head, out double xd))
            {
                context.Report("V-A.L7", Severity.Block, v.Line, "V-A.L7.head", ("head", Int(head)));
                return;
            }

            if (ToolheadSweep.PauseCorridor(hb, P(env), xd, z, margin, HeadPart.All, PartHighest) is { } hit && hit.Clearance < -Eps)
            {
                context.Report("V-A.L7", Severity.Block, v.Line, "V-A.L7",
                    ("z", Mm(z)), ("head", Int(head)), ("lift", Mm(lift)), ("height", Mm(hit.Height)), ("allowed", Mm(hit.Allowed)));
                return;
            }

            // (a)：暂停点取到访挤出范围上 2 mm 网点；区域按网点到真点的最大距离外扩（对应点在两条直线上的距离不超过它），偏严。
            // 格按整格（外扩半格）；喷嘴尖与机身按格判，横杆只看 Y，按行最高值判。
            const double BStep = 2;
            double half = 0.5 * partGrid.Res, delta = BStep * Math.Sqrt(0.5), grow = delta + half;
            double extent = Math.Max(Math.Max(hb.LeftMm, hb.RightMm), Math.Max(Math.Max(hb.FrontMm, hb.BackMm), ToolheadSweep.TipReachMm));
            double ry0 = Math.Min(ext.Y0, Machine.U1PauseRoute.YStandby), ry1 = Math.Max(ext.Y1, Machine.U1PauseRoute.YStandby);
            Box reach = new Box(Math.Min(ext.X0, xd), ry0, Math.Max(ext.X1, xd), ry1).Grown(extent + grow);
            List<(double X, double Y, double H)> cells = partGrid.CellsIn(reach, Math.Max(0, z - margin + Eps));
            List<(double Y, double H)> rows = partGrid.RowsIn(ry0 - hb.RodHalfBandMm - grow, ry1 + hb.RodHalfBandMm + grow, Math.Max(0, z + hb.RodHeightMm - margin + Eps));
            if (cells.Count == 0 && rows.Count == 0)
            {
                continue;
            }

            int nx = Math.Max(1, (int)Math.Ceiling((ext.X1 - ext.X0) / BStep)), ny = Math.Max(1, (int)Math.Ceiling((ext.Y1 - ext.Y0) / BStep));
            for (int i = 0; i <= nx; i++)
            {
                for (int j = 0; j <= ny; j++)
                {
                    (double X, double Y) b = (ext.X0 + ((ext.X1 - ext.X0) * i / nx), ext.Y0 + ((ext.Y1 - ext.Y0) * j / ny));
                    SweepHit? worst = null;
                    foreach ((double cx, double cy, double h) in cells)
                    {
                        var cell = new Machine.PauseBox(cx - half, cy - half, cx + half, cy + half);
                        if (ToolheadSweep.ResumeLine(hb, b, z, xd, cell, h, delta, margin, HeadPart.Tip | HeadPart.Body) is { } r && r.Clearance < -Eps)
                        {
                            worst = r;
                            break;
                        }
                    }

                    if (worst is null)
                    {
                        foreach ((double cy, double h) in rows)
                        {
                            var row = new Machine.PauseBox(0, cy - half, 0, cy + half); // 横杆只看 Y
                            if (ToolheadSweep.ResumeLine(hb, b, z, xd, row, h, delta, margin, HeadPart.Rod) is { } r && r.Clearance < -Eps)
                            {
                                worst = r;
                                break;
                            }
                        }
                    }

                    if (worst is { } w)
                    {
                        context.Report("V-A.L8", Severity.Block, v.Line, "V-A.L8.a",
                            ("z", Mm(z)), ("head", Int(head)), ("height", Mm(w.Height)), ("line", Mm(w.Allowed + margin)));
                        return;
                    }
                }
            }
        }
    }

    // V-A.L8 (b)：领先状态下零件挤出上的暂停点（2 mm 取样），继续直线经过塔外扩 block_radius 的范围（含塔内）时不低于塔顶 + 0.4；每层一次。
    private void CheckResumeLead(RuleContext context, long line, in Seg m, double lz)
    {
        if (l8Layer == context.State.Layer)
        {
            return;
        }

        Body? lead = null;
        int index = 0;
        for (int i = 0; i < bodies.Count; i++)
        {
            if (bodies[i].Top > lz + Eps)
            {
                lead = bodies[i];
                index = i;
                break;
            }
        }

        if (lead is null)
        {
            return;
        }

        if (HeadOf(context) is not int head || !Machine.U1PauseRoute.TryDiscardX(head, out double xd))
        {
            l8Layer = context.State.Layer;
            context.Report("V-A.L7", Severity.Block, line, "V-A.L7.head", ("head", HeadOf(context) is int hh ? Int(hh) : "?"));
            return;
        }

        const double BStep = 2;
        Machine.PauseBox env = P(Envelope(lead));
        double grow = Machine.U1PauseRoute.BlockRadiusMm + (0.5 * BStep), limit = lead.Top + Machine.U1PauseRoute.LaneClearMm - Eps;
        int n = Steps(m.XyLength, BStep);
        for (int s = 0; s <= n; s++)
        {
            double tt = (double)s / n;
            (double X, double Y) b = m.PointAt(tt);
            double zb = Math.Min(m.ZFrom, m.ZTo);
            if (Machine.U1PauseRoute.EntryT(b, xd, env, grow) is double t && zb + (Machine.U1PauseRoute.Lift(zb) * t) < limit)
            {
                l8Layer = context.State.Layer;
                context.Report("V-A.L8", Severity.Block, line, "V-A.L8.b",
                    ("tower", Int(index + 1)), ("x", Mm(b.X)), ("y", Mm(b.Y)), ("z", Mm(zb)), ("head", Int(head)), ("top", Mm(lead.Top)), ("line", Mm(zb + (Machine.U1PauseRoute.Lift(zb) * t))));
                return;
            }
        }
    }

    private static double Dist(Box b, PlanTower p) => Math.Sqrt(((b.X0 - p.X) * (b.X0 - p.X)) + ((b.Y0 - p.Y) * (b.Y0 - p.Y)));

    // 加入底面列表：与重叠或相距 ≤ TOWER_MERGE_GAP 的底面反复合并（原版 merge_footprint）。
    private static void Merge(List<Box> boxes, Box box)
    {
        for (bool joined = true; joined;)
        {
            joined = false;
            for (int i = 0; i < boxes.Count; i++)
            {
                if (boxes[i].Touches(box, MergeGap))
                {
                    box = new Box(Math.Min(box.X0, boxes[i].X0), Math.Min(box.Y0, boxes[i].Y0), Math.Max(box.X1, boxes[i].X1), Math.Max(box.Y1, boxes[i].Y1));
                    boxes.RemoveAt(i);
                    joined = true;
                    break;
                }
            }
        }

        boxes.Add(box);
    }

    private static int Steps(double length, double step) =>
        !double.IsFinite(length) || length <= 0 || step <= 0 ? 1 : (int)Math.Clamp(Math.Ceiling(length / step), 1, MaxSamples);

    private static bool IsSkirt(MachineState s) => s.Type is string t && t.StartsWith("Skirt", StringComparison.OrdinalIgnoreCase);

    private static double Number(ConfigValues? config, string key, double fallback) =>
        config is not null && config.TryGetNumbers(key, out GcodeNumber[] v) && v.Length > 0 ? v[0].Micros / 1e6 : fallback;

    private static string Mm(double mm) => RuleText.Mm((long)Math.Floor((mm * 1e6) + 0.5));

    private static string Int(int v) => RuleText.Int(v);

    private readonly record struct Clearance(double HeightToRod, double DistToRod, double HeightToLid, double NozzleHeight);

    private readonly record struct PlanTower(double X, double Y, double Side, double LayerHeight, double Height, int LayerCount, Box? Foot = null);

    private readonly record struct Box(double X0, double Y0, double X1, double Y1)
    {
        public static Box Of((double X, double Y) a, (double X, double Y) b) => new(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));

        public bool Contains((double X, double Y) p) => p.X >= X0 && p.X <= X1 && p.Y >= Y0 && p.Y <= Y1;

        public bool Touches(Box b, double gap) => X0 <= b.X1 + gap && b.X0 <= X1 + gap && Y0 <= b.Y1 + gap && b.Y0 <= Y1 + gap;

        public Box Grown(double d) => new(X0 - d, Y0 - d, X1 + d, Y1 + d);
    }

    // XY 平面的直线或 G2/G3 圆弧，Z 沿参数线性插值（原版 Move）。
    private readonly struct Seg
    {
        public readonly (double X, double Y) From;
        public readonly (double X, double Y) To;
        public readonly double ZFrom;
        public readonly double ZTo;
        public readonly bool IsArc;
        public readonly double Cx;
        public readonly double Cy;
        public readonly double Radius;
        private readonly double startAngle;
        private readonly double sweep;

        public Seg(in MoveEvent move, bool fromKnown, long ex, long ey)
        {
            To = (ex / 1e6, ey / 1e6);
            From = fromKnown ? (move.Start.X!.Value / 1e6, move.Start.Y!.Value / 1e6) : To;
            ZTo = (move.End.Z ?? 0) / 1e6;
            ZFrom = move.Start.Z is long sz ? sz / 1e6 : ZTo;
            IsArc = false;
            Cx = Cy = Radius = startAngle = sweep = 0;
            if (fromKnown && move.Arc is { Status: ArcStatus.Determinable } arc && (Math.Abs(arc.I / 1e6) >= Eps || Math.Abs(arc.J / 1e6) >= Eps))
            {
                IsArc = true;
                Cx = From.X + (arc.I / 1e6);
                Cy = From.Y + (arc.J / 1e6);
                Radius = Math.Sqrt(((From.X - Cx) * (From.X - Cx)) + ((From.Y - Cy) * (From.Y - Cy)));
                startAngle = Math.Atan2(From.Y - Cy, From.X - Cx);
                double s = Math.Atan2(To.Y - Cy, To.X - Cx) - startAngle;
                if (arc.Clockwise && s >= -Eps)
                {
                    s -= 2 * Math.PI;
                }
                else if (!arc.Clockwise && s <= Eps)
                {
                    s += 2 * Math.PI;
                }

                sweep = s;
            }
        }

        public double XyLength => IsArc ? Math.Abs(sweep) * Radius : Math.Sqrt(((To.X - From.X) * (To.X - From.X)) + ((To.Y - From.Y) * (To.Y - From.Y)));

        public (double X, double Y) PointAt(double t)
        {
            if (!IsArc)
            {
                return (From.X + ((To.X - From.X) * t), From.Y + ((To.Y - From.Y) * t));
            }

            double a = startAngle + (sweep * t);
            return (Cx + (Radius * Math.Cos(a)), Cy + (Radius * Math.Sin(a)));
        }

        public double ZAt(double t) => ZFrom + ((ZTo - ZFrom) * t);
    }

    // 原版 OccupancyGrid：格存最大 Z（单精度），格心 = 原点 + (i + ½) 格边，网格外不记、不查。
    private sealed class Grid
    {
        private const double HalfDiagonal = 0.7072;
        private readonly double ox;
        private readonly double oy;
        private readonly int nx;
        private readonly int ny;
        private readonly float[] cells;

        public Grid(double minX, double minY, double maxX, double maxY, double res, double margin)
        {
            Res = Math.Max(res, 0.1);
            ox = minX - margin;
            oy = minY - margin;
            nx = Math.Max(1, (int)Math.Ceiling((maxX - minX + (2 * margin)) / Res));
            ny = Math.Max(1, (int)Math.Ceiling((maxY - minY + (2 * margin)) / Res));
            cells = new float[nx * ny];
            rowMax = new float[ny];
        }

        // 每行的最高格（横杆整条 X 带用；与逐格扫同值）。
        private readonly float[] rowMax;

        public double Res { get; }

        public double Max { get; private set; }

        public void Mark((double X, double Y) p, double z)
        {
            int ix = Index(p.X, ox, nx), iy = Index(p.Y, oy, ny);
            if (ix < 0 || iy < 0 || ix >= nx || iy >= ny)
            {
                return;
            }

            ref float c = ref cells[(iy * nx) + ix];
            c = Math.Max(c, (float)z);
            rowMax[iy] = Math.Max(rowMax[iy], c);
            Max = Math.Max(Max, z);
        }

        public double? HighestAbove((double X, double Y) p, double radius, double threshold)
        {
            double r = radius + (Res * HalfDiagonal);
            return HighestIn(new Box(p.X - r, p.Y - r, p.X + r, p.Y + r), threshold, c => ((c.X - p.X) * (c.X - p.X)) + ((c.Y - p.Y) * (c.Y - p.Y)) <= r * r);
        }

        public double? HighestNear(Box rect, double distance, double threshold)
        {
            double d = distance + (Res * HalfDiagonal);
            return HighestIn(rect.Grown(d), threshold, c =>
            {
                double dx = Math.Max(Math.Max(rect.X0 - c.X, 0), c.X - rect.X1);
                double dy = Math.Max(Math.Max(rect.Y0 - c.Y, 0), c.Y - rect.Y1);
                return (dx * dx) + (dy * dy) < d * d;
            });
        }

        /// <summary>矩形内高于 <paramref name="threshold"/> 的格（格心与高度）。</summary>
        public List<(double X, double Y, double H)> CellsIn(Box box, double threshold)
        {
            var list = new List<(double X, double Y, double H)>();
            if (Max <= threshold)
            {
                return list;
            }

            int ix0 = Math.Max(0, Index(box.X0, ox, nx)), iy0 = Math.Max(0, Index(box.Y0, oy, ny));
            int ix1 = Math.Min(nx - 1, Index(box.X1, ox, nx)), iy1 = Math.Min(ny - 1, Index(box.Y1, oy, ny));
            for (int iy = iy0; iy <= iy1; iy++)
            {
                for (int ix = ix0; ix <= ix1; ix++)
                {
                    double h = cells[(iy * nx) + ix];
                    if (h > threshold)
                    {
                        list.Add((ox + ((ix + 0.5) * Res), oy + ((iy + 0.5) * Res), h));
                    }
                }
            }

            return list;
        }

        /// <summary>格心 Y 在 [y0, y1] 内（整条 X）高于 threshold 的最高格。</summary>
        public double? HighestInYBand(double y0, double y1, double threshold)
        {
            double? found = null;
            foreach ((double _, double h) in RowsIn(y0, y1, threshold))
            {
                found = found is double f && f >= h ? f : h;
            }

            return found;
        }

        public List<(double Y, double H)> RowsIn(double y0, double y1, double threshold)
        {
            var list = new List<(double Y, double H)>();
            if (Max <= threshold)
            {
                return list;
            }

            int iy0 = Math.Max(0, Index(y0, oy, ny) - 1), iy1 = Math.Min(ny - 1, Index(y1, oy, ny) + 1);
            for (int iy = iy0; iy <= iy1; iy++)
            {
                double cy = oy + ((iy + 0.5) * Res), h = rowMax[iy];
                if (cy >= y0 && cy <= y1 && h > threshold)
                {
                    list.Add((cy, h));
                }
            }

            return list;
        }

        public double? HighestIn(Box box, double threshold, Func<(double X, double Y), bool> inside)
        {
            if (Max <= threshold)
            {
                return null;
            }

            int ix0 = Math.Max(0, Index(box.X0, ox, nx)), iy0 = Math.Max(0, Index(box.Y0, oy, ny));
            int ix1 = Math.Min(nx - 1, Index(box.X1, ox, nx)), iy1 = Math.Min(ny - 1, Index(box.Y1, oy, ny));
            double? found = null;
            for (int iy = iy0; iy <= iy1; iy++)
            {
                for (int ix = ix0; ix <= ix1; ix++)
                {
                    double h = cells[(iy * nx) + ix];
                    if (h <= threshold || (found is double f && h <= f))
                    {
                        continue;
                    }

                    if (inside((ox + ((ix + 0.5) * Res), oy + ((iy + 0.5) * Res))))
                    {
                        found = h;
                    }
                }
            }

            return found;
        }

        private int Index(double v, double origin, int n)
        {
            double i = Math.Floor((v - origin) / Res);
            if (!(i >= 0))
            {
                return -1;
            }

            return i >= n ? n : (int)i;
        }
    }
}
