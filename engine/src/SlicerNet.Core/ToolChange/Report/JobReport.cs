using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Estimate;
using SlicerNet.Core.ToolChange.Lane;

namespace SlicerNet.Core.ToolChange.Report;

/// <summary>U1-TCO 作业报告的六份数据〔Core U1TCO/JobReport.cpp〕：原版 Worker 查询 <c>PRINT_SUMMARY</c> 等六个的回答，本库写成 CLI 输出目录的
/// <c>tco_*.json</c>（任一开关打开时）。换刀、加热指令、层与时间表从最终 G-code 计时扫描得到（与分道塔作业数据同一次扫描），颜色区域与 S5 影子统计取切片数据。</summary>
internal static class JobReport
{
    internal static readonly (string File, string Query)[] Files =
    [
        ("tco_print_summary.json", "PRINT_SUMMARY"), ("tco_toolchange_events.json", "TOOLCHANGE_EVENTS"), ("tco_time_breakdown.json", "TIME_BREAKDOWN"),
        ("tco_heater_plan.json", "HEATER_PLAN"), ("tco_purge_plan.json", "PURGE_PLAN"), ("tco_region_exposure.json", "REGION_EXPOSURE"),
    ];

    /// <summary>S5 隐藏起挤开关：原版只做影子统计（<c>HIDDEN_PRIME_PRINTS = false</c>），打开时 G-code 正文与关闭时相同，只有开关行不同；统计写在 <c>tco_purge_plan.json</c> 的
    /// <c>s5_shadow</c>。</summary>
    internal const string HiddenPrimeKey = "u1tco_hidden_prime";

    private const int Heads = 4;
    private const double HeaterStepS = 0.25;
    private const double SampleStep = 5;
    private const double SampleInterval = 60;
    private const double HideFactor = 1.5;
    private const double Ambient = 25;

    private enum Dest
    {
        None,
        Tower,
        Dock,
    }

    private sealed class Event
    {
        public int Index;
        public LaneReport.ToolLine At = null!;
        public Dest Dest;
        public double VolumeMm3, TowerMm3, DockMm3, RammingMm3, DockRefillMm3;
        public double RequiredMm3, AvailableMm3;
        public bool Hideable;
        public string Reason = string.Empty;
        public double IdleS = -1;
        public string HeaterState = "first";
    }

    private readonly record struct Segment(double T0, double T1, string State, double TargetC);

    /// <summary>六份数据（各为一行、不带行尾），次序同 <see cref="Files"/>，连同时间表的原值行与分道塔作业数据 <paramref name="lane"/>。<paramref name="finalLine"/> 为计时行下标
    /// → 最终文件物理行号（从 1 起），<paramref name="bytes"/> 为最终文件（行号与字节偏移以它为准）。</summary>
    internal static TcoJobData Build(
        JobReportContext ctx, LaneReport.Scan scan, TimeResult time, TcoTimeTable table, long[] finalLine, byte[] bytes, JobPrint? print,
        (string Input, string Plan)? lane = null)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(scan);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(finalLine);
        ArgumentNullException.ThrowIfNull(bytes);
        scan.Finish(time);
        var starts = new List<long>(finalLine.Length + 16) { 0 };
        for (int p = Array.IndexOf(bytes, (byte)'\n'); p >= 0; p = Array.IndexOf(bytes, (byte)'\n', p + 1))
        {
            starts.Add(p + 1);
        }

        long LineOf(int k) => k >= 0 && k < finalLine.Length ? finalLine[k] : 0;
        long OffsetOf(int k) => LineOf(k) is long l && l >= 1 && l <= starts.Count ? starts[(int)l - 1] : 0;
        double TimeBefore(int k) => k > 0 ? time.ElapsedAfter[k - 1] : 0; // 该行排空时的报告时刻（同 S1 的 HeaterPlanner.ForText）

        var events = new List<Event>();
        foreach (LaneReport.ToolLine t in scan.ToolLines)
        {
            if (t.Tool == t.From)
            {
                continue;
            }

            double d = JobReportContext.GetAt(ctx.FilamentDiameterMm, Math.Max(t.Tool, 0), 1.75), area = Math.PI * d * d / 4;
            double df = JobReportContext.GetAt(ctx.FilamentDiameterMm, Math.Max(t.From, 0), 1.75);
            var ev = new Event { Index = events.Count + 1, At = t };
            ev.RammingMm3 = R3(t.RammingE * Math.PI * df * df / 4);
            ev.TowerMm3 = R3(((t.TowerPurgeE - t.RammingE) * area) + ev.RammingMm3);
            ev.DockMm3 = R3(t.DockPrimeE * area);               // 净冲刷
            ev.DockRefillMm3 = R3(t.DockRefillE * area);
            ev.VolumeMm3 = R3(ev.TowerMm3 + ev.DockMm3);
            ev.Dest = t.TowerPurgeE > 0 ? Dest.Tower : t.DockPrimeE > 0 ? Dest.Dock : Dest.None;
            events.Add(ev);
        }

        Shadow(events, ctx, print);

        int heads = Math.Clamp(ctx.NozzleDiameterMm.Count, 1, Heads);
        var heaterEvents = new List<(double T, int Head, double Target)>(scan.Heaters.Count);
        foreach (LaneReport.HeaterLine h in scan.Heaters)
        {
            heaterEvents.Add((TimeBefore(h.K), h.Head, h.Target));
        }

        List<Segment>[] heaters = PlanHeaters(time.Total, heaterEvents, scan.ToolLines, table, ctx.NozzleTemperature, heads);

        var parked = new double[Heads * 4];
        Array.Fill(parked, -1);
        foreach (Event ev in events)
        {
            int to = ev.At.Tool, from = ev.At.From;
            double t = ev.At.ModelTimeS;
            if (to >= 0 && to < parked.Length && parked[to] >= 0)
            {
                double since = parked[to];
                ev.IdleS = R3(t - since);
                ev.HeaterState = "hold";
                if (to < heaters.Length)
                {
                    foreach (Segment seg in heaters[to])
                    {
                        if (seg.T1 > since + 0.5 && seg.T0 < t - 0.5 && seg.State != "hold" && seg.State != "print")
                        {
                            ev.HeaterState = "standby";
                        }
                    }
                }
            }

            if (from >= 0 && from < parked.Length)
            {
                parked[from] = t;
            }
        }

        double bias = table.BiasMotion;
        double purgeS = scan.PurgeS * bias, wallS = scan.TowerWallS * bias, towerZS = scan.TowerZS * bias;
        var timeTable = new List<TcoTimeRow>();
        string[] json =
        [
            Summary(ctx, scan, time, table, events, purgeS, wallS, towerZS),
            ToolchangeEvents(events, LineOf, OffsetOf),
            TimeBreakdown(scan, time, table, purgeS, wallS, towerZS, TimeBefore, OffsetOf, bytes.LongLength, timeTable),
            HeaterPlan(heaters, table),
            PurgePlan(events, ctx),
            RegionExposure(print),
        ];
        var queries = new TcoJobQuery[Files.Length];
        for (int i = 0; i < Files.Length; i++)
        {
            queries[i] = new TcoJobQuery(Files[i].Query, Files[i].File, json[i]);
        }

        return new TcoJobData(queries, timeTable, lane);
    }

    internal static double R3(double v)
    {
        double s = v * 1000;
        return (s < 0 ? -Math.Floor(-s + 0.5) : Math.Floor(s + 0.5)) / 1000;
    }

    private static double R3Finite(double v) => double.IsFinite(v * 1000) ? R3(v) : v;

    private static double R6Finite(double v)
    {
        double s = v * 1e6;
        return double.IsFinite(s) ? (s < 0 ? -Math.Floor(-s + 0.5) : Math.Floor(s + 0.5)) / 1e6 : v;
    }

    /// <summary>〔std::llround〕：中点远离零。</summary>
    private static long LRound(double v) => (long)(v < 0 ? -Math.Floor(-v + 0.5) : Math.Floor(v + 0.5));

    /// <summary>S5 影子统计〔Core HiddenPrime.cpp shadow_hidden_prime〕：只统计、不改 G-code。塔上起挤 = 塔用料减旧头卸料；需求 = 1.5 × 起挤；同层同喷嘴直径的换刀按文件次序共用一层可用填充。</summary>
    private static void Shadow(List<Event> events, JobReportContext ctx, JobPrint? print)
    {
        var pools = new Dictionary<(long Z, long Nozzle), JobPrint.Pool>();
        foreach (Event ev in events)
        {
            double prime = ev.Dest == Dest.Tower ? ev.TowerMm3 - ev.RammingMm3 : 0;
            int to = ev.At.Tool;
            ev.RequiredMm3 = HideFactor * prime;
            if (prime <= 0)
            {
                ev.Reason = "not_tower";
                continue;
            }

            if (ev.At.Layer <= 1)
            {
                ev.Reason = "first_layer";
                continue;
            }

            int si = Math.Max(to, 0);
            if (ctx.FilamentSoluble.Count > 0 && ctx.FilamentSoluble[si < ctx.FilamentSoluble.Count ? si : 0])
            {
                ev.Reason = "soluble";
                continue;
            }

            (long, long) key = (LRound(ev.At.LayerZ * 1000), LRound(JobReportContext.GetAt(ctx.NozzleDiameterMm, si, 0.4) * 1000));
            if (!pools.TryGetValue(key, out JobPrint.Pool pool))
            {
                pool = print?.LayerPool(ev.At.LayerZ, to, ctx.NozzleDiameterMm) ?? default;
            }

            ev.AvailableMm3 = pool.Eligible;
            if (pool.Eligible >= ev.RequiredMm3)
            {
                ev.Hideable = true;
                pool.Eligible -= ev.RequiredMm3;
                pool.All -= ev.RequiredMm3;
            }
            else
            {
                ev.Reason = pool.All >= ev.RequiredMm3 ? "near_top" : "insufficient_infill";
            }

            pools[key] = pool;
        }
    }

    private static double HeatStep(TcoTimeTable cfg, int head, double temp, double target, double dt)
    {
        double rate = cfg.HeatRate[Math.Clamp(head, 0, 3)];
        if (temp >= target)
        {
            return temp;
        }

        if (cfg.TailBand > 0 && target - temp <= cfg.TailBand)
        {
            return temp + ((target - temp) * (1 - Math.Exp(-dt / cfg.TailTau)));
        }

        return Math.Min(cfg.TailBand > 0 ? target - cfg.TailBand : target, temp + (rate * dt));
    }

    private static bool HeatSettled(TcoTimeTable cfg, double temp, double target)
    {
        double gap = target - temp;
        if (Math.Abs(gap) > cfg.SettleDelta)
        {
            return false;
        }

        return cfg.TailBand <= 0 || gap <= 0 || gap / cfg.TailTau <= cfg.SettleSlope;
    }

    private sealed class Head
    {
        public double Temp, Target, LagLeft, RequestedAt = -1;
        public bool Heating;
    }

    private static List<Segment>[] PlanHeaters(
        double total, List<(double T, int Head, double Target)> events, List<LaneReport.ToolLine> tools, TcoTimeTable m, IReadOnlyList<double> printTemp, int heads)
    {
        var h = new Head[heads];
        var out_ = new List<Segment>[heads];
        for (int i = 0; i < heads; i++)
        {
            h[i] = new Head { Temp = Ambient };
            out_[i] = [];
        }

        int nextEvent = 0, nextTool = 0;
        int active = 0; // Klipper 从第一个挤出机开始
        for (double t = 0; t < total + HeaterStepS; t += HeaterStepS)
        {
            double now = Math.Min(t, total);
            for (; nextEvent < events.Count && events[nextEvent].T <= now; ++nextEvent)
            {
                (double et, int eh, double target) = events[nextEvent];
                if (eh < 0 || eh >= heads)
                {
                    continue;
                }

                Head x = h[eh];
                if (target > x.Target + 1e-9 && target > x.Temp + m.InactiveTempDelta)
                {
                    x.RequestedAt = et;
                }

                x.Target = target;
            }

            for (; nextTool < tools.Count && tools[nextTool].ModelTimeS <= now; ++nextTool)
            {
                active = tools[nextTool].Tool;
            }

            int heating = 0;
            foreach (Head x in h)
            {
                if (x.Target <= x.Temp + m.InactiveTempDelta)
                {
                    x.RequestedAt = -1;
                }

                if (x.RequestedAt < 0)
                {
                    x.Heating = false;
                }

                heating += x.Heating ? 1 : 0;
            }

            while (heating < m.MaxConcurrentHeating)
            {
                int first = -1;
                for (int i = 0; i < heads; i++)
                {
                    if (h[i].RequestedAt >= 0 && !h[i].Heating && (first < 0 || h[i].RequestedAt < h[first].RequestedAt))
                    {
                        first = i;
                    }
                }

                if (first < 0)
                {
                    break;
                }

                h[first].Heating = true;
                h[first].LagLeft = m.HeatLag[Math.Min(first, 3)];
                ++heating;
            }

            for (int i = 0; i < heads; i++)
            {
                Head x = h[i];
                int col = Math.Min(i, 3);
                if (x.Target > x.Temp)
                {
                    if (x.Heating || x.RequestedAt < 0)
                    {
                        if (x.LagLeft > 0)
                        {
                            x.LagLeft -= HeaterStepS;
                        }
                        else
                        {
                            x.Temp = HeatStep(m, col, x.Temp, x.Target, HeaterStepS);
                        }
                    }
                }
                else if (x.Temp > x.Target)
                {
                    x.Temp = Math.Max(Math.Max(x.Target, Ambient), x.Temp - (m.CoolRate[col] * HeaterStepS));
                }

                string state = x.Target <= 0 ? "standby"
                    : x.Temp < x.Target && !HeatSettled(m, x.Temp, x.Target) ? "heating"
                    : x.Target < JobReportContext.At(printTemp, i, x.Target) - m.InactiveTempDelta ? "idle" // 也含停放前的降温
                    : i == active ? "print" : "hold";
                List<Segment> seg = out_[i];
                if (seg.Count > 0 && seg[^1].State == state && seg[^1].TargetC == x.Target)
                {
                    seg[^1] = seg[^1] with { T1 = now };
                }
                else
                {
                    if (seg.Count > 0)
                    {
                        seg[^1] = seg[^1] with { T1 = Math.Max(seg[^1].T0, now - HeaterStepS) };
                    }

                    seg.Add(new Segment(Math.Max(0, now - HeaterStepS), now, state, x.Target));
                }
            }

            if (now >= total)
            {
                break;
            }
        }

        foreach (List<Segment> seg in out_)
        {
            for (int i = 0; i < seg.Count; i++)
            {
                seg[i] = seg[i] with { T0 = R3(seg[i].T0), T1 = R3(seg[i].T1) };
            }
        }

        return out_;
    }

    private static string DestName(Dest d) => d == Dest.Tower ? "tower" : d == Dest.Dock ? "dock" : "none";

    private static JobJson BoxJson(LaneReport.Scan scan) => !scan.BoxValid ? JobJson.Null
        : new JobJson.Obj().Add("min_x", R3(scan.MinX)).Add("min_y", R3(scan.MinY)).Add("max_x", R3(scan.MaxX)).Add("max_y", R3(scan.MaxY)).Add("max_z", R3(scan.MaxZ));

    private static string S4Code(S4OffReason? r) => r is null ? "not_requested" : r == S4OffReason.None ? string.Empty : TowerS4.Code(r.Value);

    private static string S4Message(S4OffReason? r) => r switch
    {
        null => "未开启“塔只在换刀层”。",
        S4OffReason.ByObject => "逐件打印时不使用“塔只在换刀层”。",
        S4OffReason.TowerType => "当前擦拭塔类型不支持“塔只在换刀层”。",
        S4OffReason.NearTower => "有零件离塔太近：工具头下塔时会碰到它。把零件或塔移开，使喷嘴在塔上时机头不在零件上方即可启用。",
        S4OffReason.AllLayersNeeded => "零件与塔的落差限制要求每层都打塔，启用后不会省时间。",
        S4OffReason.NotFaster => "按时间模型，每层都打塔更快：换刀多且塔会远低于零件，下塔往返的时间超过省下的塔层。",
        S4OffReason.ClearanceAssertion => "切片后的间隙检查未通过，已改为每层打塔。",
        _ => string.Empty,
    };

    private static string Summary(JobReportContext ctx, LaneReport.Scan scan, TimeResult time, TcoTimeTable table, List<Event> events, double purgeS, double wallS, double towerZS)
    {
        var tools = new SortedSet<int>();
        foreach (LaneReport.ToolLine t in scan.ToolLines)
        {
            tools.Add(t.From);
            tools.Add(t.Tool);
        }

        var changeLayers = new HashSet<int>();
        double lastZ = -1;
        foreach (Event ev in events)
        {
            if (ev.At.Layer > 0)
            {
                changeLayers.Add(ev.At.Layer);
                lastZ = ev.At.LayerZ;
            }
        }

        bool requested = ctx.S4Requested;
        TowerS4Report? s4 = ctx.S4;
        bool s4On = requested && s4 is { Active: true };
        S4OffReason? reason = s4On ? S4OffReason.None : requested && s4 is not null ? s4.OffReason : null;
        var tower = new JobJson.Obj();
        if (ctx.Tower is { } wt)
        {
            bool only = s4On || ctx.NoSparseLayers;
            tower.Add("mode", only ? "change_layers_only" : "every_layer").Add("x", R3(wt.X)).Add("y", R3(wt.Y)).Add("width", R3(wt.WidthMm)).Add("depth", R3(wt.DepthMm))
                .Add("brim_width", R3(wt.BrimMm)).Add("classic_peak_depth_mm", R3(wt.DepthMm));

            var spans = new SortedDictionary<int, double>();
            foreach (Event ev in events)
            {
                if (ev.Dest == Dest.Tower && ev.At.Layer > 0 && ev.At.PurgeYMax >= ev.At.PurgeYMin)
                {
                    spans[ev.At.Layer] = spans.GetValueOrDefault(ev.At.Layer) + (ev.At.PurgeYMax - ev.At.PurgeYMin);
                }
            }

            var needed = new List<double>();
            var byLayer = new JobJson.Arr();
            foreach (KeyValuePair<int, double> kv in spans)
            {
                int i = kv.Key - 1;
                if (i >= scan.LayerZ.Count)
                {
                    continue;
                }

                needed.Add(kv.Value);
                byLayer.Add(new JobJson.Arr().Add(JobJson.Num(R3(scan.LayerZ[i]))).Add(JobJson.Num(R3(kv.Value))));
            }

            JobJson stats = JobJson.Null;
            if (needed.Count > 0)
            {
                double[] sorted = [.. needed];
                StableSort.Sort(sorted);
                double Pct(double q) => sorted[Math.Min(sorted.Length - 1, (int)((q * (sorted.Length - 1)) + 0.5))];
                double sum = 0;
                foreach (double d in needed)
                {
                    sum += d;
                }

                stats = new JobJson.Obj().Add("p50", R3(Pct(0.5))).Add("p90", R3(Pct(0.9))).Add("max", R3(sorted[^1])).Add("mean", R3(sum / needed.Count));
            }

            tower.Add("needed_depth_mm", stats).Add("needed_depth_by_layer", byLayer);
            var profile = new JobJson.Arr();
            foreach ((double z, double depth) in wt.DepthProfile)
            {
                profile.Add(new JobJson.Arr().Add(JobJson.Num(R3(z))).Add(JobJson.Num(R3(depth))));
            }

            tower.Add("depth_profile", profile);
        }
        else
        {
            tower.Add("mode", "none");
        }

        tower.Add("s4_off_reason", S4Code(reason)).Add("s4_off_message", S4Message(reason)).Add("skipped_layers", (long)(s4?.SkippedLayers ?? 0))
            .Add("first_skipped_z", R3(s4?.FirstSkippedZ ?? -1));

        var features = new JobJson.Arr();
        foreach (KeyValuePair<string, string> f in ctx.Features)
        {
            features.Add(new JobJson.Obj().Add("key", f.Key).Add("value", f.Value));
        }

        bool s9 = ctx.AdaptiveMesh;
        string s9Reason = !s9 ? "not_requested" : scan.MeshLines == 0 ? "no_mesh_line" : scan.MeshLines > 1 ? "several_mesh_lines" : !scan.MeshLimited ? "no_area" : string.Empty;
        var mesh = new JobJson.Obj().Add("requested", s9).Add("limited", scan.MeshLimited && scan.MeshLines == 1)
            .Add("probe_points", scan.MeshPoints > 0 ? JobJson.Int(scan.MeshPoints) : JobJson.Null).Add("s9_off_reason", s9Reason);
        var used = new JobJson.Arr();
        foreach (int t in tools)
        {
            used.Add(JobJson.Int(t));
        }

        return new JobJson.Obj()
            .Add("schema", "tco.print_summary/1")
            .Add("calibration", table.Label)
            .Add("total_s", R3(time.Total))
            .Add("toolchanges", (long)scan.Toolchanges)
            .Add("last_toolchange_z", R3(lastZ))
            .Add("layers", (long)scan.Layers)
            .Add("toolchange_layers", (long)changeLayers.Count)
            .Add("tools_used", used)
            .Add("extrusion_bbox", BoxJson(scan))
            .Add("tower", tower)
            .Add("tower_time_without_s6_s", ctx.Tower is not null ? JobJson.Num(R3(wallS + purgeS + towerZS)) : JobJson.Null)
            .Add("bed_mesh", mesh)
            .Add("features", features)
            .Add("materials_applied", JobJson.Raw(ctx.MaterialsReceipt)) // 标定表 materials 块的回执，没有块时为 null〔JobReport.cpp；Materials.cpp〕
            .ToString();
    }

    private static string ToolchangeEvents(List<Event> events, Func<int, long> lineOf, Func<int, long> offsetOf)
    {
        var arr = new JobJson.Arr();
        foreach (Event ev in events)
        {
            LaneReport.ToolLine t = ev.At;
            arr.Add(new JobJson.Obj()
                .Add("i", (long)ev.Index).Add("from", (long)t.From).Add("to", (long)t.Tool).Add("layer", (long)t.Layer).Add("in_start", t.Layer == 0)
                .Add("z", R3(t.LayerZ)).Add("nozzle_z", R3(t.Z)).Add("x", R3(t.X)).Add("y", R3(t.Y)).Add("t_model_s", R3(t.ModelTimeS))
                .Add("idle_s", ev.IdleS).Add("heater_state", ev.HeaterState).Add("line", lineOf(t.K)).Add("byte_offset", offsetOf(t.K))
                .Add("purge", new JobJson.Obj().Add("dest", DestName(ev.Dest)).Add("volume_mm3", ev.VolumeMm3).Add("tower_mm3", ev.TowerMm3)
                    .Add("ramming_mm3", ev.RammingMm3).Add("dock_mm3", ev.DockMm3).Add("dock_refill_mm3", ev.DockRefillMm3)));
        }

        return new JobJson.Obj().Add("schema", "tco.toolchange_events/1").Add("events", arr).ToString();
    }

    private readonly record struct Row(double T, long Offset, int Layer, int Toolchanges);

    /// <summary><c>tco.time_breakdown/1</c>：分项取本库 S7 计时；塔内三项为扫描到的塔段移动耗时乘 <c>bias.motion</c>，<c>motion_s</c> 为其余。时间表：每个层变化、<c>T</c> 行与
    /// <c>M118 TCO</c> 一行，开打之后报告时间每过 60 s 取一行移动起点，末行为总时长与文件长度；按字节偏移排序。排好的行原值（不取 r3）另放进 <paramref name="tableOut"/>。</summary>
    private static string TimeBreakdown(
        LaneReport.Scan scan, TimeResult time, TcoTimeTable table, double purgeS, double wallS, double towerZS, Func<int, double> timeBefore, Func<int, long> offsetOf, long fileBytes,
        List<TcoTimeRow> tableOut)
    {
        double total = time.Total;
        double start = time.StartEnded ? time.StartSequence : 0;
        double motion = total - start - time.Toolchange - time.HeatWait - time.Preextrude - purgeS - wallS - towerZS;
        double bias = table.BiasMotion;
        double plannerMotion = time.PreFirstLayerMotion;
        foreach (TraceDraftEntry e in time.Trace)
        {
            foreach (double v in e.SegmentSeconds.Span)
            {
                plannerMotion += v;
            }
        }

        int restarts = time.RestartCount + time.StartRestartCount;
        double dwell = (bias != 0 ? time.Dwell / bias : time.Dwell) + time.StartDwell;

        var rows = new List<Row>(scan.Rows.Count + 64);
        foreach (LaneReport.RowLine r in scan.Rows)
        {
            rows.Add(new Row(timeBefore(r.K), offsetOf(r.K), r.Layer, r.Toolchanges));
        }

        var durations = new Dictionary<int, double>();
        foreach (TraceDraftEntry e in time.Trace)
        {
            double sum = 0;
            foreach (double v in e.SegmentSeconds.Span)
            {
                sum += v;
            }

            if (sum > 0)
            {
                durations[e.K] = sum;
            }
        }

        double nextSample = 0, nextMark = (Math.Floor(start / SampleInterval) + 1) * SampleInterval;
        foreach (LaneReport.RowLine m in scan.Moves)
        {
            if (!durations.TryGetValue(m.K, out double dur))
            {
                continue;
            }

            double end = time.ElapsedAfter[m.K];
            if (end < nextSample)
            {
                continue;
            }

            nextSample = (Math.Floor(end / SampleStep) + 1) * SampleStep;
            double t = Math.Max(timeBefore(m.K), end - (dur * bias));
            if (t < nextMark)
            {
                continue;
            }

            rows.Add(new Row(t, offsetOf(m.K), m.Layer, m.Toolchanges));
            nextMark = (Math.Floor(t / SampleInterval) + 1) * SampleInterval;
        }

        rows.Add(new Row(total, fileBytes, scan.Layers, scan.Toolchanges));
        StableSort.Sort(rows, Comparer<Row>.Create((a, b) => a.Offset != b.Offset ? a.Offset.CompareTo(b.Offset) : a.T.CompareTo(b.T)));
        var table_ = new JobJson.Arr();
        foreach (Row r in rows)
        {
            table_.Add(new JobJson.Arr().Add(JobJson.Num(R3Finite(r.T))).Add(JobJson.Int(r.Offset)).Add(JobJson.Int(r.Layer)).Add(JobJson.Int(r.Toolchanges)));
            tableOut.Add(new TcoTimeRow(r.T, r.Offset, r.Layer, r.Toolchanges));
        }

        return new JobJson.Obj()
            .Add("schema", "tco.time_breakdown/1")
            .Add("firmware_family", table.Paxx ? "paxx" : "official")
            .Add("total_s", R3Finite(total))
            .Add("motion_s", R3Finite(motion))
            .Add("toolchange_s", R3Finite(time.Toolchange))
            .Add("heat_wait_s", R3Finite(time.HeatWait))
            .Add("purge_s", R3Finite(purgeS))
            .Add("tower_wall_s", R3Finite(wallS))
            .Add("tower_z_s", R3Finite(towerZS))
            .Add("preextrude_s", R3Finite(time.Preextrude))
            .Add("start_sequence_s", R3Finite(start))
            .Add("start_sequence_source", time.StartEnded ? "calibration" : "simulated")
            .Add("toolchanges", (long)scan.Toolchanges)
            .Add("layers", (long)scan.Layers)
            .Add("planner", new JobJson.Obj().Add("motion_s", R6Finite(plannerMotion)).Add("restarts", (long)restarts)
                .Add("restart_s", R6Finite(restarts * table.BufferTimeStart)).Add("dwell_s", R6Finite(dwell)))
            .Add("time_table", table_)
            .ToString();
    }

    private static string HeaterPlan(List<Segment>[] heaters, TcoTimeTable table)
    {
        var heads = new JobJson.Arr();
        for (int i = 0; i < heaters.Length; i++)
        {
            var segments = new JobJson.Arr();
            foreach (Segment s in heaters[i])
            {
                segments.Add(new JobJson.Obj().Add("t0", s.T0).Add("t1", s.T1).Add("state", s.State).Add("target_c", R3(s.TargetC)));
            }

            heads.Add(new JobJson.Obj().Add("head", (long)i).Add("segments", segments));
        }

        return new JobJson.Obj().Add("schema", "tco.heater_plan/1").Add("max_concurrent_heating", (long)table.MaxConcurrentHeating).Add("heads", heads).ToString();
    }

    private static string PurgePlan(List<Event> events, JobReportContext ctx)
    {
        // 去向合计；原版 std::map 按键的字节序遍历求和：dock、infill、none、tower。
        string[] order = ["dock", "infill", "none", "tower"];
        var count = new int[4];
        var volume = new double[4];
        var grams = new double[4];
        var changes = new JobJson.Arr();
        int towerPrimes = 0, hideable = 0;
        double hideableVolume = 0;
        foreach (Event ev in events)
        {
            double g = ev.VolumeMm3 / 1000 * JobReportContext.At(ctx.FilamentDensity, ev.At.Tool, 1.24);
            int d = Array.IndexOf(order, DestName(ev.Dest));
            count[d]++;
            volume[d] += ev.VolumeMm3;
            grams[d] += g;
            changes.Add(new JobJson.Obj()
                .Add("i", (long)ev.Index).Add("from", (long)ev.At.From).Add("to", (long)ev.At.Tool).Add("dest", DestName(ev.Dest)).Add("volume_mm3", ev.VolumeMm3)
                .Add("grams", R3(g)).Add("hideable", ev.Hideable).Add("not_hideable_reason", ev.Reason).Add("required_mm3", R3(ev.RequiredMm3))
                .Add("available_mm3", R3(ev.AvailableMm3)));
            if (ev.Dest == Dest.Tower)
            {
                ++towerPrimes;
                if (ev.Hideable)
                {
                    ++hideable;
                    hideableVolume += ev.VolumeMm3;
                }
            }
        }

        var byDest = new JobJson.Obj();
        double totalVolume = 0, totalGrams = 0;
        for (int d = 0; d < order.Length; d++)
        {
            byDest.Add(order[d], new JobJson.Obj().Add("count", (long)count[d]).Add("volume_mm3", R3(volume[d])).Add("grams", R3(grams[d])));
            totalVolume += volume[d];
            totalGrams += grams[d];
        }

        return new JobJson.Obj()
            .Add("schema", "tco.purge_plan/1")
            .Add("total_volume_mm3", R3(totalVolume))
            .Add("total_grams", R3(totalGrams))
            .Add("by_dest", byDest)
            .Add("s5_shadow", new JobJson.Obj().Add("tower_primes", (long)towerPrimes).Add("hideable", (long)hideable)
                .Add("ratio", towerPrimes > 0 ? R3((double)hideable / towerPrimes) : 0.0).Add("hideable_volume_mm3", R3(hideableVolume)))
            .Add("toolchanges", changes)
            .ToString();
    }

    private static string RegionExposure(JobPrint? print)
    {
        var regions = new JobJson.Arr();
        foreach (ColorRegion r in print?.ColorRegions() ?? [])
        {
            regions.Add(new JobJson.Obj().Add("region_id", (long)r.RegionId).Add("tool", (long)r.Tool).Add("object", r.Object).Add("instances", (long)r.Instances)
                .Add("z_min", r.ZMin).Add("z_max", r.ZMax).Add("volume_mm3", r.VolumeMm3).Add("exposed_side_mm2", r.ExposedSideMm2));
        }

        return new JobJson.Obj().Add("schema", "tco.region_exposure/1").Add("regions", regions).ToString();
    }
}
