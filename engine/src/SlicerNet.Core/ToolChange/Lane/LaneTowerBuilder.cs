using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.ToolChange.Lane;

/// <summary><c>u1tco_lane_tower</c> 打开时 P7t 读的分道塔参数〔Core LaneEvents.cpp、LaneTower.cpp〕。长度 mm、速度 mm/s。</summary>
internal sealed record LaneSettings
{
    public required double RadiusMm { get; init; }           // extruder_clearance_radius

    public required double NozzleHeightMm { get; init; }     // nozzle_height

    public required double HeightToRodMm { get; init; }      // extruder_clearance_height_to_rod

    public required double DistToRodMm { get; init; }        // extruder_clearance_dist_to_rod

    public required double HeightToLidMm { get; init; }      // extruder_clearance_height_to_lid

    public required double ZSpeedMmS { get; init; }          // max(1, machine_max_speed_z[0])

    public required double FirstLayerHeightMm { get; init; } // initial_layer_print_height

    /// <summary>各耗材所在头的 <c>max_layer_height</c>（mm；0 为未设）。</summary>
    public required IReadOnlyList<double> MaxLayerHeightMm { get; init; }

    public IReadOnlyList<double> MaxFlowMm3S { get; init; } = [];

    public IReadOnlyList<int> PhysicalHead { get; init; } = [];

    public required bool SingleExtruderMultiMaterial { get; init; }

    public required bool SingleExtruderPriming { get; init; }

    /// <summary>用到的头的 <c>extruder_layer_height</c> 不止一个（局部 Z，L2a 不规划）。</summary>
    public required bool LocalZ { get; init; }

    /// <summary><c>bed_exclude_area</c> 非空。</summary>
    public required bool HasExcludeArea { get; init; }

    public (double X, double Y)? TowerPosition { get; init; }
}

/// <summary>P7t 规划的一次换刀（分道塔输入）。<paramref name="OffGrid"/>：在离网格纯支撑层（无塔片）上，不进分道规划，原地换刀、不冲刷〔Core LaneEvents.cpp：<c>!lt.has_wipe_tower</c>
/// 的层只推进当前工具〕。</summary>
internal readonly record struct LaneEventInput(int Layer, long ZNm, FilamentId From, FilamentId To, double WipeMm3, double UnloadMm3, bool OffGrid = false);

/// <summary>分道塔（单塔，L2a）的计划〔Core LaneTower.hpp LaneTowerBuild〕。坐标为塔内局部 mm；床坐标 = 局部（取到 3 位小数）+ (<see cref="XMm"/>, <see cref="YMm"/>)。不进规范写出。</summary>
internal sealed class LaneTowerPlan
{
    public required double XMm { get; init; }

    public required double YMm { get; init; }

    public required double SideMm { get; init; }

    public required double BrimMm { get; init; }

    public required double HeightMm { get; init; }

    public required double LayerHeightMm { get; init; }

    public required int LayerCount { get; init; }

    public (double MinX, double MinY, double MaxX, double MaxY) Footprint { get; init; }

    /// <summary>首层底座（输出层 0，第一次换刀之前；该层无换刀时在层首），由 <see cref="BaseTool"/> 打。</summary>
    public required LaneBlock Base { get; init; }

    public required FilamentId BaseTool { get; init; }

    /// <summary>按事件下标（K − 1）。<see cref="LaneBlock.InTower"/> 为假：原地换刀（只去料架或无冲刷）。</summary>
    public required LaneBlock[] Visits { get; init; }

    /// <summary>写出后的塔顶（打印坐标，mm）。最后一次来访可以把塔补到模型之上（领先 ≤ nozzle_height − 1），结束模板的 <c>max_layer_z</c> 据此含塔顶。</summary>
    public double TopMm
    {
        get
        {
            double top = Math.Max(Base.PrintZ, Base.EndZ ?? 0);
            foreach (LaneBlock v in Visits)
            {
                if (v.InTower)
                {
                    top = Math.Max(top, Math.Max(v.PrintZ, v.EndZ ?? 0));
                }
            }

            return top;
        }
    }

    /// <summary>物体包围盒（塔内局部坐标：min x、min y、max x、max y）；没有物体为 null。离塔时选边用〔LaneIntegration.cpp lane_tower_site〕。</summary>
    public required (double MinX, double MinY, double MaxX, double MaxY)? Parts { get; init; }

    public (double Radius, double HeightToRod, double DistToRod) Clearance { get; init; } = (72.5, 26, 41.2);

    /// <summary>头块的 <c>; u1tco_lane_plan = {json}</c> 行（不含行尾）〔LaneTower.cpp lane_plan_header〕。</summary>
    public required string HeaderLine { get; init; }

    /// <summary>塔外缘（含 brim，床坐标 nm）。</summary>
    public RectNm EdgeNm => new(Nm(XMm - BrimMm), Nm(YMm - BrimMm), Nm(XMm + SideMm + BrimMm), Nm(YMm + SideMm + BrimMm));

    /// <summary>局部坐标 → 床坐标 nm：局部按生成器文本取 3 位小数，再加塔位（原版后处理读文本再平移）。</summary>
    public Point2 ToBed((double X, double Y) local) => new(Nm(Round3(local.X) + XMm), Nm(Round3(local.Y) + YMm));

    /// <summary>3 位小数，恰在中点时取偶〔Core LaneTower.cpp num → float_to_string_decimal_point，定点写出按精确值舍入、平局取偶〕。</summary>
    internal static double Round3(double v) => RoundHalfEven(v, 1000);

    /// <summary>按 1 ÷ <paramref name="scale"/> 取整，恰在中点时取偶（原版定点写出 <c>float_to_string_decimal_point</c> 的口径）。</summary>
    internal static double RoundHalfEven(double v, double scale)
    {
        double a = Math.Abs(v) * scale;
        double f = Math.Floor(a);
        double r = a - f;
        double k = r > 0.5 || (r == 0.5 && Math.Floor(f / 2) * 2 != f) ? f + 1 : f;
        return Math.Sign(v) * k / scale;
    }

    private static long Nm(double mm) => (long)(Math.Sign(mm) * Math.Floor((Math.Abs(mm) * 1e6) + 0.5));
}

/// <summary>分道塔规划与生成（<c>u1tco_lane_tower</c>）〔Core LaneEvents.cpp、LaneIntegration.cpp make_lane_tower、LaneTower.cpp build_lane_tower〕。</summary>
internal static class LaneTowerBuilder
{
    private const double ChangeS = 20, LayerS = 10; // 时间占位（LaneEvents.hpp）：生成之前不知道时间
    private const double Eps = 1e-6;

    /// <summary>
    /// 规划并在计划可用时生成分道塔；不可用时返回 null 与原因（<c>single_extruder</c>、<c>local_z</c>、<c>multi_tower</c>、<c>no_tower_purge</c>、<c>no_feasible_area</c>、
    /// <c>generation_failed</c> …），调用方照原版退回经典塔。
    /// </summary>
    public static LaneTowerPlan? TryBuild(
        IReadOnlyList<LaneEventInput> events, OutputLayerPlan output, ObjectTable objects, ToolChangeSettings s, FilamentId initial, out string offReason,
        IReadOnlyList<LayerToolpaths>? layers = null)
    {
        LaneSettings ls = s.Lane ?? throw new InvalidOperationException("lane tower settings missing");
        if (ls.SingleExtruderMultiMaterial)
        {
            offReason = "single_extruder";
            return null;
        }

        if (s.WaitForTempOnWipeTower)
        {
            // 塔旁停靠等温由经典塔生成器给停靠点，原版分道塔没有停靠点、换入不等温；本实现此时用经典塔（比原版严）。
            offReason = "wait_for_temp_on_wipe_tower";
            return null;
        }

        if (ls.LocalZ)
        {
            // 按头层高在塔层之间换刀（局部 Z），L2a 不规划。
            offReason = "local_z";
            return null;
        }

        // 软料永不进分道塔；族名对不上登记表、无法排除是软料的同样退回。Core 没有这条。
        var used = new SortedSet<int> { initial.Value };
        foreach (LaneEventInput e in events)
        {
            used.Add(e.From.Value);
            used.Add(e.To.Value);
        }

        foreach (int f in used)
        {
            if (f >= 0 && f < s.Filaments.Count && LanePlanner.SoftOrUnknown(s.Filaments[f].FilamentType))
            {
                offReason = "soft_material";
                return null;
            }
        }

        // 离网格纯支撑层上的换刀不进分道输入〔Core LaneEvents.cpp〕；规划与生成只按其余换刀，块再按事件下标放回。
        var onTower = new List<LaneEventInput>(events.Count);
        foreach (LaneEventInput e in events)
        {
            if (!e.OffGrid)
            {
                onTower.Add(e);
            }
        }

        if (onTower.Count == 0)
        {
            offReason = "off_grid_layers"; // 全部换刀都在无塔片层上：没有分道输入
            return null;
        }

        LaneInput input = Input(onTower, output, objects, s, ls);
        if (input.PartsValid && layers is not null)
        {
            // 近区按零件实际挤出（模型与支撑）判，不按全部零件的合包围盒（与 Core 的已知差异）。
            input.Footprint = LaneFootprint.Of(layers, objects.Translation);
        }

        LanePlan plan = LanePlanner.PlanLanes(input);
        if (plan.OffReason.Length > 0)
        {
            offReason = plan.OffReason;
            return null;
        }

        if (plan.Towers.Count != 1)
        {
            offReason = "multi_tower";
            return null;
        }

        try
        {
            offReason = string.Empty;
            return Build(plan.Towers[0], input, events, output, s, ls, initial);
        }
        catch (LaneBuildException)
        {
            // 生成不了时照原版退回经典塔〔LaneIntegration.cpp〕。
            offReason = "generation_failed";
            return null;
        }
    }

    private sealed class LaneBuildException(string message) : Exception(message);

    internal static double PartLayerHeight(OutputLayerPlan output)
    {
        var gaps = new List<long>();
        for (int i = 1; i < output.Count; i++)
        {
            long g = output[i].ZNm - output[i - 1].ZNm;
            if (g > 0)
            {
                gaps.Add(g);
            }
        }

        if (gaps.Count == 0)
        {
            return 0;
        }

        long[] sorted = [.. System.Linq.Enumerable.OrderBy(gaps, g => g)];
        return Math.Floor((sorted[sorted.Length / 2] / 1e3) + 0.5) / 1e3;
    }

    private static LaneInput Input(List<LaneEventInput> events, OutputLayerPlan output, ObjectTable objects, ToolChangeSettings s, LaneSettings ls)
    {
        var input = new LaneInput
        {
            FirstLayerHeightMm = ls.FirstLayerHeightMm,
            PartLayerHeightMm = PartLayerHeight(output),
            TowerX = ls.TowerPosition?.X ?? s.WipeTowerXMm ?? 0,
            TowerY = ls.TowerPosition?.Y ?? s.WipeTowerYMm ?? 0,
            RadiusMm = ls.RadiusMm,
            NozzleHeightMm = ls.NozzleHeightMm,
            HeightToRodMm = ls.HeightToRodMm,
            DistToRodMm = ls.DistToRodMm,
            HeightToLidMm = ls.HeightToLidMm,
            ZSpeedMmS = ls.ZSpeedMmS,
            LiftSpacingMm = s.WipeTowerBridgingNm / 1e6,
            SplitAcrossLayers = true, // 来访的冲刷可在之后塔层延续（LaneTower.hpp）
            AllowNear = false,
            AllowLift = false,
            Outline = s.Outline, // 肋形墙与按塔高防倒
            OwnerRules = true,   // 高宽比 2、暂停走廊与继续路线
            // 行距按 wipe_tower_extra_spacing × wipe_tower_extra_flow、旧头卸料线宽按 ramming_line_width_ratio、墙由每层第一次来访打
            Rows = new LaneRowSettings(s.WipeTowerExtraSpacingPercent / 100.0, s.WipeTowerExtraFlowPercent / 100.0, s.RammingLineWidthRatio),
        };
        for (int f = 0; f < s.Filaments.Count; f++)
        {
            input.Heads.Add(new LaneHead
            {
                Tool = f,
                NozzleMm = s.Filaments[f].NozzleDiameterNm / 1e6,
                MaxLayerHeightMm = f < ls.MaxLayerHeightMm.Count ? ls.MaxLayerHeightMm[f] : 0,
                FilamentType = s.Filaments[f].FilamentType,
                FilamentDiameterMm = s.Filaments[f].DiameterNm / 1e6,
                PhysicalHead = f < ls.PhysicalHead.Count ? ls.PhysicalHead[f] : -1,
            });
        }

        BoundingBox2 bed = s.PrintableAreaBed;
        if (!bed.IsEmpty)
        {
            input.BedValid = true;
            input.BedMinX = bed.Min.X / 1e6;
            input.BedMinY = bed.Min.Y / 1e6;
            input.BedMaxX = bed.Max.X / 1e6;
            input.BedMaxY = bed.Max.Y / 1e6;
        }

        bool any = false;
        double minX = 0, minY = 0, maxX = 0, maxY = 0;
        foreach (ObjectInfo obj in objects.Objects)
        {
            foreach (ObjectInstanceInfo inst in obj.Instances)
            {
                if (inst.Bounds.IsEmpty)
                {
                    continue;
                }

                Point2 lo = objects.Translation.ToBed(inst.Bounds.Min), hi = objects.Translation.ToBed(inst.Bounds.Max);
                input.Parts.Add(new LanePart(lo.X / 1e6, lo.Y / 1e6, hi.X / 1e6, hi.Y / 1e6, inst.HeightNm is long hn ? hn / 1e6 : double.PositiveInfinity));
                minX = any ? Math.Min(minX, lo.X / 1e6) : lo.X / 1e6;
                minY = any ? Math.Min(minY, lo.Y / 1e6) : lo.Y / 1e6;
                maxX = any ? Math.Max(maxX, hi.X / 1e6) : hi.X / 1e6;
                maxY = any ? Math.Max(maxY, hi.Y / 1e6) : hi.Y / 1e6;
                any = true;
            }
        }

        input.PartsValid = any;
        input.PartsMinX = minX;
        input.PartsMinY = minY;
        input.PartsMaxX = any ? maxX : -1;
        input.PartsMaxY = maxY;

        int index = 0;
        for (int i = 0; i < events.Count; i++)
        {
            LaneEventInput e = events[i];
            double t = (LayerS * (e.Layer + 1)) + (ChangeS * (i + 1));
            input.Toolchanges.Add(new LaneToolchange
            {
                Index = ++index,
                Layer = e.Layer + 1,
                LayerZ = output[e.Layer].ZNm / 1e6,
                From = e.From.Value,
                To = e.To.Value,
                PurgeMm3 = e.WipeMm3,
                TimeS = t,
                RammingMm3 = e.UnloadMm3,
            });
        }

        return input;
    }

    private static LaneTowerPlan Build(
        LaneTower plan, LaneInput input, IReadOnlyList<LaneEventInput> events, OutputLayerPlan output, ToolChangeSettings s, LaneSettings ls, FilamentId initial)
    {
        if (plan.LiftLayers > 0)
        {
            throw new LaneBuildException("the plan has lift layers"); // L2a 不打稀疏抬升层
        }

        if (Math.Abs(s.TowerRotationDeg) > Eps)
        {
            throw new LaneBuildException("the tower is rotated");
        }

        if (ls.SingleExtruderPriming)
        {
            throw new LaneBuildException("extruder priming is on");
        }

        if (output.Count == 0 || Math.Abs((output[0].ZNm / 1e6) - input.FirstLayerHeightMm) > 1e-4)
        {
            throw new LaneBuildException("the first tower layer is not the first print layer");
        }

        // 占地连同 brim 须在可打印区内、不碰排除区（同原版对经典塔的检查）。排除区只判是否非空（与原版的已知差异）。
        BoundingBox2 bed = s.PrintableAreaBed;
        double lo = -plan.BrimMm, hi = plan.SideMm + plan.BrimMm;
        if (!bed.IsEmpty && (plan.X + lo < (bed.Min.X / 1e6) - Eps || plan.Y + lo < (bed.Min.Y / 1e6) - Eps
            || plan.X + hi > (bed.Max.X / 1e6) + Eps || plan.Y + hi > (bed.Max.Y / 1e6) + Eps))
        {
            throw new LaneBuildException("the tower footprint leaves the printable area");
        }

        if (ls.HasExcludeArea)
        {
            throw new LaneBuildException("the bed has an exclusion area");
        }

        var p = new LaneTowerParams { FirstLayerHeightMm = input.FirstLayerHeightMm, ZSpeedMmS = input.ZSpeedMmS };
        double maxPurge = s.WipeTowerMaxPurgeSpeed > 0 ? s.WipeTowerMaxPurgeSpeed : 1e5;
        foreach (LaneHead h in input.Heads)
        {
            var f = new FilamentId(h.Tool);
            p.Tools.Add(new LaneToolParams
            {
                Tool = h.Tool,
                NozzleMm = h.NozzleMm,
                FilamentAreaMm2 = 0.25 * Math.PI * h.FilamentDiameterMm * h.FilamentDiameterMm,
                PurgeFeedMmMin = Math.Min(maxPurge, SpeedOr(s.SparseInfillSpeedOf(f), 80)) * 60,
                WallFeedMmMin = Math.Min(maxPurge, SpeedOr(s.InnerWallSpeedOf(f), 80)) * 60,
                FirstLayerSpeedMmS = SpeedOr(s.InitialLayerSpeedOf(f), 30),
                Material = h.FilamentType,
                MaxFlowMm3S = h.Tool < ls.MaxFlowMm3S.Count ? ls.MaxFlowMm3S[h.Tool] : 0,
                RetractMm = s.Filaments[h.Tool].RetractLengthNm / 1e6,                  // 起擦：retraction_length、retraction_speed
                RetractFeedMmMin = SpeedOr(s.Filaments[h.Tool].RetractSpeed, 30) * 60,
                IroningAreaMm2 = s.Tower(f).TowerIroningAreaMm2,
                SkipScrub = s.SkipTowerIroning,
                RammingFlowMm3S = s.Tower(f).MultitoolRammingFlowMm3S,               // 卸料线
            });
            if (h.Tool == plan.StructureTool)
            {
                p.TravelSpeedMmS = SpeedOr(s.TravelSpeedOf(f), p.TravelSpeedMmS);
            }
        }

        LaneTowerGenerator gen;
        try
        {
            gen = new LaneTowerGenerator(plan, p);
        }
        catch (ArgumentException ex)
        {
            throw new LaneBuildException(ex.Message);
        }

        var visits = new Dictionary<int, LaneVisit>();
        foreach (LaneVisit v in plan.Visits)
        {
            visits.TryAdd(v.Toolchange, v);
        }

        // 底座由第一次换刀之前装着的头打：首层有换刀时为其换出头，否则为初始工具。
        FilamentId baseTool = events.Count > 0 && events[0].Layer == 0 ? events[0].From : initial;
        LaneBlock baseBlock = gen.FirstLayer(baseTool.Value);
        var blocks = new LaneBlock[events.Count];
        int k = 0; // 分道输入里的换刀序号（离网格层上的换刀不计）
        for (int i = 0; i < events.Count; i++)
        {
            if (events[i].OffGrid)
            {
                blocks[i] = new LaneBlock { PrintZ = output[events[i].Layer].ZNm / 1e6, InTower = false };
                continue;
            }

            k++;
            LaneVisit visit = visits.TryGetValue(k, out LaneVisit? v) ? v : new LaneVisit { Toolchange = k }; // 塔内无段：layer −1
            LaneBlock b = gen.ToolChange(visit, events[i].From.Value, events[i].To.Value);
            blocks[i] = b.InTower ? b : new LaneBlock
            {
                PrintZ = output[events[i].Layer].ZNm / 1e6, // 只去料架：模型层原地换刀
                LayerHeight = b.LayerHeight,
                LineWidth = b.LineWidth,
                Start = b.Start,
                End = b.End,
                InTower = false,
                DockMm = b.DockMm,
            };
        }

        (double, double, double, double)? parts = input.PartsValid
            ? (input.PartsMinX - plan.X, input.PartsMinY - plan.Y, input.PartsMaxX - plan.X, input.PartsMaxY - plan.Y)
            : null;
        return new LaneTowerPlan
        {
            XMm = plan.X,
            YMm = plan.Y,
            SideMm = plan.SideMm,
            BrimMm = plan.BrimMm,
            HeightMm = plan.HeightMm,
            LayerHeightMm = plan.LayerHeightMm,
            LayerCount = plan.Layers.Count,
            Footprint = plan.Rib is null ? (0, 0, plan.SideMm, plan.SideMm) : plan.Footprint,
            Base = baseBlock,
            BaseTool = baseTool,
            Visits = blocks,
            Parts = parts,
            Clearance = (ls.RadiusMm, ls.HeightToRodMm, ls.DistToRodMm),
            HeaderLine = HeaderLine(plan),
        };
    }

    private static double SpeedOr(double v, double fallback) => double.IsFinite(v) && v > 0 && v < 1e5 ? v : fallback;

    private static string HeaderLine(LaneTower t)
    {
        var sb = new StringBuilder("; u1tco_lane_plan = {\"towers\":[{");
        if (t.Rib is not null)
        {
            sb.Append("\"footprint\":[").Append(Num(LanePlanner.R3(t.X + t.Footprint.MinX))).Append(',').Append(Num(LanePlanner.R3(t.Y + t.Footprint.MinY)))
                .Append(',').Append(Num(LanePlanner.R3(t.X + t.Footprint.MaxX))).Append(',').Append(Num(LanePlanner.R3(t.Y + t.Footprint.MaxY))).Append("],");
        }

        sb.Append("\"height_mm\":").Append(Num(LanePlanner.R3(t.HeightMm)));
        sb.Append(",\"layer_count\":").Append(t.Layers.Count.ToString(CultureInfo.InvariantCulture));
        sb.Append(",\"layer_height_mm\":").Append(Num(LanePlanner.R3(t.LayerHeightMm)));
        sb.Append(",\"side_mm\":").Append(Num(LanePlanner.R3(t.SideMm)));
        sb.Append(",\"x\":").Append(Num(LanePlanner.R3(t.X)));
        sb.Append(",\"y\":").Append(Num(LanePlanner.R3(t.Y)));
        sb.Append("}]}");
        return sb.ToString();
    }

    // nlohmann::json 的浮点（值已取到 0.001）：最短往返表示，整数值带 ".0"。
    private static string Num(double v)
    {
        long m = (long)Math.Floor((Math.Abs(v) * 1000) + 0.5);
        string frac = (m % 1000).ToString("D3", CultureInfo.InvariantCulture).TrimEnd('0');
        return (v < 0 && m != 0 ? "-" : string.Empty) + (m / 1000).ToString(CultureInfo.InvariantCulture) + "." + (frac.Length == 0 ? "0" : frac);
    }
}
