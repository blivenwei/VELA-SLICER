using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using SlicerNet.Core.Config;
using SlicerNet.Core.Estimate;
using SlicerNet.Core.GCode;
using SlicerNet.Core.ToolChange.Report;

namespace SlicerNet.Core.ToolChange.Lane;

internal sealed record LaneReportContext(
    IReadOnlyList<LaneHead> Heads,
    IReadOnlyList<double> FilamentDiameterMm,
    double FirstLayerHeightMm,
    double TowerX,
    double TowerY,
    double RadiusMm,
    double NozzleHeightMm,
    double HeightToRodMm,
    double DistToRodMm,
    double HeightToLidMm,
    double ZSpeedMmS,
    double LiftSpacingMm,
    (double MinX, double MinY, double MaxX, double MaxY)? Bed,
    double ClassicWidthMm,
    double ClassicDepthMm,
    LaneEmitted Emitted);

/// <summary>分道塔规划的作业数据〔Core JobReport.cpp、LanePlanner.cpp〕：换刀与塔内冲刷、经典塔用料与时间、物体挤出包围盒都从最终 G-code 读出，再按 L1 规划器（不加 L2a 限制）求同一组换刀的分道计划。</summary>
internal static class LaneReport
{
    /// <summary>配置侧输入〔JobReport.cpp〕：<paramref name="text"/> 为键的配置文本（没有时 null），按原版 <c>get_at</c> 取元素（越界取第 0 个）；读不出的数取 <see
    /// cref="LaneInput"/> 的缺省值。</summary>
    internal static LaneReportContext ContextOf(Func<string, string?> text, ToolchangePlan? plan)
    {
        ArgumentNullException.ThrowIfNull(text);
        string[] Elements(string key) => text(key) is { } t ? Pipeline.Stages.SupportRuleEval.Elements(t) : [];
        static double At(string[] e, int i, double fallback) =>
            e.Length == 0 ? fallback : ConfigNumber.TryParseDouble((i < e.Length ? e[i] : e[0]).Trim(), out double v) ? v : fallback;
        double Scalar(string key, double fallback) => At(Elements(key), 0, fallback);

        string[] types = Elements("filament_type"), maps = Elements("filament_map"), nozzles = Elements("nozzle_diameter"),
            maxLayer = Elements("max_layer_height"), diameters = Elements("filament_diameter");
        var heads = new List<LaneHead>(types.Length);
        var dia = new List<double>(types.Length);
        for (int f = 0; f < types.Length; f++)
        {
            double m = At(maps, f, 0);
            int x = f < maps.Length && m > 0 ? (int)m - 1 : f;
            heads.Add(new LaneHead
            {
                Tool = f,
                NozzleMm = At(nozzles, x, 0.4),
                MaxLayerHeightMm = At(maxLayer, x, 0),
                FilamentType = types[f],
                FilamentDiameterMm = At(diameters, f, 1.75),
            });
        }

        for (int f = 0; f < Math.Max(diameters.Length, 4); f++)
        {
            dia.Add(At(diameters, f, 1.75));
        }

        (double, double, double, double)? bed = null;
        bool any = false;
        double minX = 0, minY = 0, maxX = 0, maxY = 0;
        foreach (string p in text("printable_area") is { } area ? area.Split(',') : [])
        {
            string[] xy = p.Trim().Split('x');
            if (xy.Length == 2 && ConfigNumber.TryParseDouble(xy[0], out double px) && ConfigNumber.TryParseDouble(xy[1], out double py))
            {
                minX = any ? Math.Min(minX, px) : px;
                minY = any ? Math.Min(minY, py) : py;
                maxX = any ? Math.Max(maxX, px) : px;
                maxY = any ? Math.Max(maxY, py) : py;
                any = true;
            }
        }

        if (any)
        {
            bed = (minX, minY, maxX, maxY);
        }

        // 塔：有塔时 Core 的 Print 规划过分道状态（开关关闭为 switch_off）；没有塔、或没有需要塔的换刀（停用原因为空且未生效）时为 none / no_tower。
        LaneEmitted emitted = plan?.LaneOffReason is not { } off ? new LaneEmitted("none", "no_tower")
            : plan.Lane is not null ? new LaneEmitted("lane", string.Empty)
            : off.Length == 0 ? new LaneEmitted("none", "no_tower")
            : new LaneEmitted("classic", off);
        double width = 0, depth = 0;
        if (plan?.Lane is { } lane)
        {
            width = depth = lane.SideMm;
        }
        else if (plan is not null && plan.Towers.Length == 1)
        {
            width = plan.Towers[0].Outer.Width / 1e6;
            depth = plan.Towers[0].Outer.Depth / 1e6;
        }

        return new LaneReportContext(
            heads, dia,
            FirstLayerHeightMm: Scalar("initial_layer_print_height", 0.2),
            TowerX: Scalar("wipe_tower_x", 0),
            TowerY: Scalar("wipe_tower_y", 0),
            RadiusMm: Scalar("extruder_clearance_radius", 72.5),
            NozzleHeightMm: Scalar("nozzle_height", 2.5),
            HeightToRodMm: Math.Min(Scalar("extruder_clearance_height_to_rod", 26), Validation.Collision.ToolheadBox.U1.RodHeightMm),
            DistToRodMm: Math.Max(Scalar("extruder_clearance_dist_to_rod", 41.2), Validation.Collision.ToolheadBox.U1.RodHalfBandMm),
            HeightToLidMm: Scalar("extruder_clearance_height_to_lid", 140),
            ZSpeedMmS: Math.Max(1, Scalar("machine_max_speed_z", 10)),
            LiftSpacingMm: Scalar("wipe_tower_bridging", 10),
            Bed: bed,
            ClassicWidthMm: width,
            ClassicDepthMm: depth,
            Emitted: emitted);
    }

    /// <summary>两份 JSON（各为一行，不带行尾）：<paramref name="scan"/> 旁听了 P9 对定稿文本按 TCO 时间模型（<paramref name="table"/>）的那次计时（<paramref name="time"/>）。</summary>
    internal static (string Input, string Plan) Build(LaneReportContext ctx, JobScan scan, TimeResult time, TcoTimeTable table)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(scan);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(table);
        scan.Finish(time);
        LaneInput input = InputOf(ctx, scan, table);
        LanePlan plan = LanePlanner.PlanLanes(input);
        return (InputJson(input), PlanJson(plan, true, ctx.Emitted));
    }

    private static LaneInput InputOf(LaneReportContext ctx, JobScan scan, TcoTimeTable table)
    {
        double Area(int f)
        {
            double d = ctx.FilamentDiameterMm.Count == 0 ? 1.75 : ctx.FilamentDiameterMm[f >= 0 && f < ctx.FilamentDiameterMm.Count ? f : 0];
            return Math.PI * d * d / 4;
        }

        var input = new LaneInput
        {
            FirstLayerHeightMm = ctx.FirstLayerHeightMm,
            TowerX = ctx.TowerX,
            TowerY = ctx.TowerY,
            RadiusMm = ctx.RadiusMm,
            NozzleHeightMm = ctx.NozzleHeightMm,
            HeightToRodMm = ctx.HeightToRodMm,
            DistToRodMm = ctx.DistToRodMm,
            HeightToLidMm = ctx.HeightToLidMm,
            ZSpeedMmS = ctx.ZSpeedMmS,
            LiftSpacingMm = ctx.LiftSpacingMm,
            ClassicWidthMm = ctx.ClassicWidthMm,
            ClassicDepthMm = ctx.ClassicDepthMm,
            ClassicTimeS = (scan.TowerWallS * table.BiasMotion) + (scan.TowerZS * table.BiasMotion),
            ClassicKnown = ctx.Emitted.Tower != "lane", // 文件中是分道塔时其数字不是经典塔基线
        };
        input.Heads.AddRange(ctx.Heads);
        int index = 0;
        foreach (JobScan.ToolLine t in scan.ToolLines)
        {
            if (t.Tool == t.From)
            {
                continue;
            }

            double ramming = LanePlanner.R3(t.RammingE * Area(Math.Max(t.From, 0)));
            double tower = LanePlanner.R3(((t.TowerPurgeE - t.RammingE) * Area(Math.Max(t.Tool, 0))) + ramming);
            input.Toolchanges.Add(new LaneToolchange
            {
                Index = ++index, Layer = t.Layer, LayerZ = t.LayerZ, From = t.From, To = t.Tool, PurgeMm3 = tower - ramming, TimeS = t.ModelTimeS, RammingMm3 = ramming,
            });
        }

        if (scan.BoxValid)
        {
            input.PartsValid = true;
            input.PartsMinX = scan.MinX;
            input.PartsMinY = scan.MinY;
            input.PartsMaxX = scan.MaxX;
            input.PartsMaxY = scan.MaxY;
        }

        if (ctx.Bed is { } bed)
        {
            input.BedValid = true;
            input.BedMinX = bed.MinX;
            input.BedMinY = bed.MinY;
            input.BedMaxX = bed.MaxX;
            input.BedMaxY = bed.MaxY;
        }

        for (int h = 0; h < scan.TowerE.Length; h++)
        {
            input.ClassicMm3 += scan.TowerE[h] * Area(h);
        }

        return input;
    }

    // ---- tco.lane_input/1、tco.lane_plan/1〔LanePlanner.cpp〕：nlohmann::ordered_json 的 dump(-1)，键按插入次序 ----

    internal static string InputJson(LaneInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var w = new Json();
        w.Open('{');
        w.Key("schema").Str("tco.lane_input/1");
        w.Key("heads").Open('[');
        foreach (LaneHead h in input.Heads)
        {
            w.Open('{').Key("tool").Int(h.Tool).Key("nozzle_mm").Num(h.NozzleMm).Key("max_layer_height_mm").Num(h.MaxLayerHeightMm)
                .Key("filament_type").Str(h.FilamentType).Key("filament_diameter_mm").Num(h.FilamentDiameterMm).Close('}');
        }

        w.Close(']');
        w.Key("toolchanges").Open('[');
        foreach (LaneToolchange ev in input.Toolchanges)
        {
            w.Open('{').Key("i").Int(ev.Index).Key("layer").Int(ev.Layer).Key("z").Num(R3(ev.LayerZ)).Key("from").Int(ev.From).Key("to").Int(ev.To)
                .Key("purge_mm3").Num(R3(ev.PurgeMm3)).Key("ramming_mm3").Num(R3(ev.RammingMm3)).Key("t_s").Num(R3(ev.TimeS)).Close('}');
        }

        w.Close(']');
        w.Key("first_layer_height_mm").Num(input.FirstLayerHeightMm);
        w.Key("tower").Open('{').Key("x").Num(R3(input.TowerX)).Key("y").Num(R3(input.TowerY)).Close('}');
        w.Key("parts_bbox");
        if (input.PartsValid)
        {
            w.Open('{').Key("min_x").Num(R3(input.PartsMinX)).Key("min_y").Num(R3(input.PartsMinY)).Key("max_x").Num(R3(input.PartsMaxX))
                .Key("max_y").Num(R3(input.PartsMaxY)).Close('}');
        }
        else
        {
            w.Null();
        }

        w.Key("clearance").Open('{').Key("radius_mm").Num(input.RadiusMm).Key("nozzle_height_mm").Num(input.NozzleHeightMm)
            .Key("height_to_rod_mm").Num(input.HeightToRodMm).Key("dist_to_rod_mm").Num(input.DistToRodMm).Key("height_to_lid_mm").Num(input.HeightToLidMm).Close('}');
        w.Key("speeds").Open('{').Key("wall_mm_s").Num(input.WallSpeedMmS).Key("z_mm_s").Num(input.ZSpeedMmS).Close('}');
        w.Key("lift_spacing_mm").Num(input.LiftSpacingMm);
        w.Key("classic").Open('{');
        w.Key("mm3").Known(input.ClassicKnown, input.ClassicMm3);
        w.Key("time_s").Known(input.ClassicKnown, input.ClassicTimeS);
        w.Key("width_mm").Known(input.ClassicKnown, input.ClassicWidthMm);
        w.Key("depth_mm").Known(input.ClassicKnown, input.ClassicDepthMm);
        w.Close('}');
        w.Close('}');
        return w.ToString();
    }

    internal static string PlanJson(LanePlan plan, bool withLayers, LaneEmitted? emitted)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var w = new Json();
        w.Open('{');
        w.Key("schema").Str("tco.lane_plan/1");
        w.Key("off_reason").Str(plan.OffReason);
        w.Key("towers").Open('[');
        foreach (LaneTower t in plan.Towers)
        {
            w.Open('{');
            w.Key("group").Str(t.Group);
            w.Key("tools").Open('[');
            foreach (int tool in t.Tools)
            {
                w.Int(tool);
            }

            w.Close(']');
            w.Key("structure_tool").Int(t.StructureTool).Key("feasible").Bool(t.Feasible).Key("x").Num(R3(t.X)).Key("y").Num(R3(t.Y))
                .Key("side_mm").Num(R3(t.SideMm)).Key("layer_height_mm").Num(R3(t.LayerHeightMm)).Key("zone").Str(t.Zone).Key("brim_mm").Num(R3(t.BrimMm))
                .Key("height_mm").Num(R3(t.HeightMm)).Key("aspect").Num(R3(t.Aspect)).Key("layer_count").Int(t.Layers.Count).Key("lift_layers").Int(t.LiftLayers);
            w.Key("dock_purges").Open('[');
            foreach (int d in t.DockPurges)
            {
                w.Int(d);
            }

            w.Close(']');
            w.Key("time_s").Num(R3(t.TimeS)).Key("mm3").Num(R3(t.Mm3));
            w.Key("parts_mm3").Open('{').Key("purge").Num(R3(t.PurgeMm3)).Key("walls").Num(R3(t.WallMm3)).Key("lift").Num(R3(t.LiftMm3)).Key("base").Num(R3(t.BaseMm3)).Close('}');
            w.Key("a_search").Open('[');
            foreach (LaneCandidate c in t.Search)
            {
                w.Open('{').Key("side_mm").Num(R3(c.SideMm)).Key("feasible").Bool(c.Feasible).Key("rejected").Str(c.Rejected).Key("time_s").Num(R3(c.TimeS))
                    .Key("mm3").Num(R3(c.Mm3)).Close('}');
            }

            w.Close(']');
            if (withLayers)
            {
                w.Key("layers").Open('[');
                foreach (LaneLayer l in t.Layers)
                {
                    w.Open('{').Key("z_top").Num(R3(l.ZTop)).Key("lift").Bool(l.Lift).Key("wall_tool").Int(l.WallTool).Key("landings").Open('[');
                    foreach (LaneLanding d in l.Landings)
                    {
                        w.Open('[').Int(d.Toolchange).Num(d.FromMm3).Num(d.ToMm3).Close(']');
                    }

                    w.Close(']').Close('}');
                }

                w.Close(']');
            }

            w.Key("visits").Open('[');
            foreach (LaneVisit v in t.Visits)
            {
                w.Open('{').Key("toolchange").Int(v.Toolchange).Key("layer").Int(v.Layer).Key("z_top").Num(R3(v.ZTop)).Key("from_mm3").Num(v.FromMm3)
                    .Key("to_mm3").Num(v.ToMm3).Key("closes_layer").Bool(v.ClosesLayer).Key("to_dock").Bool(v.ToDock).Key("dock_mm3").Num(R3(v.DockMm3)).Close('}');
            }

            w.Close(']');
            w.Close('}');
        }

        w.Close(']');
        w.Key("total").Open('{').Key("mm3").Num(R3(plan.Mm3)).Key("time_s").Num(R3(plan.TimeS)).Close('}');
        w.Key("purge_mm3").Num(R3(plan.PurgeMm3));
        w.Key("classic").Open('{').Key("mm3").Known(plan.ClassicKnown, plan.ClassicMm3).Key("time_s").Known(plan.ClassicKnown, plan.ClassicTimeS).Close('}');
        w.Key("mm3_ratio");
        if (plan.ClassicKnown && plan.ClassicMm3 > 0)
        {
            w.Num(R3(plan.Mm3 / plan.ClassicMm3));
        }
        else
        {
            w.Null();
        }

        if (emitted is not null)
        {
            w.Key("emitted").Open('{').Key("tower").Str(emitted.Tower).Key("off_reason");
            if (emitted.OffReason.Length == 0)
            {
                w.Null();
            }
            else
            {
                w.Str(emitted.OffReason);
            }

            w.Close('}');
        }

        w.Close('}');
        return w.ToString();
    }

    private static double R3(double v)
    {
        double s = v * 1000;
        return (s < 0 ? -Math.Floor(-s + 0.5) : Math.Floor(s + 0.5)) / 1000;
    }

    /// <summary>nlohmann::json 的紧凑写法（dump(-1)）：逗号与冒号后无空格，非 ASCII 字符原样（UTF-8），控制字符按 \uXXXX。</summary>
    private sealed class Json
    {
        private readonly StringBuilder _sb = new();
        private bool _first = true;

        public Json Open(char c)
        {
            Comma();
            _sb.Append(c);
            _first = true;
            return this;
        }

        public Json Close(char c)
        {
            _sb.Append(c);
            _first = false;
            return this;
        }

        public Json Key(string k)
        {
            Comma();
            Quote(k);
            _sb.Append(':');
            _first = true; // 值紧跟冒号，不加逗号
            return this;
        }

        public Json Str(string v)
        {
            Comma();
            Quote(v);
            return this;
        }

        public Json Int(int v)
        {
            Comma();
            _sb.Append(v.ToString(CultureInfo.InvariantCulture));
            return this;
        }

        public Json Bool(bool v)
        {
            Comma();
            _sb.Append(v ? "true" : "false");
            return this;
        }

        public Json Null()
        {
            Comma();
            _sb.Append("null");
            return this;
        }

        public Json Num(double v)
        {
            Comma();
            _sb.Append(JobJson.NlohmannNumber(v));
            return this;
        }

        public Json Known(bool known, double v) => known ? Num(R3(v)) : Null();

        public override string ToString() => _sb.ToString();

        private void Comma()
        {
            if (!_first)
            {
                _sb.Append(',');
            }

            _first = false;
        }

        private void Quote(string s)
        {
            _sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"':
                        _sb.Append("\\\"");
                        break;
                    case '\\':
                        _sb.Append("\\\\");
                        break;
                    case '\b':
                        _sb.Append("\\b");
                        break;
                    case '\f':
                        _sb.Append("\\f");
                        break;
                    case '\n':
                        _sb.Append("\\n");
                        break;
                    case '\r':
                        _sb.Append("\\r");
                        break;
                    case '\t':
                        _sb.Append("\\t");
                        break;
                    default:
                        if (c < 0x20)
                        {
                            _sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            _sb.Append(c);
                        }

                        break;
                }
            }

            _sb.Append('"');
        }
    }
}
