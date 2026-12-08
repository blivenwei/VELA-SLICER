using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using SlicerNet.Core.Config;
using SlicerNet.Core.Estimate;
using SlicerNet.Core.GCode;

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
    private const string WipeTowerStart = "; WIPE_TOWER_START";
    private const string WipeTowerEnd = "; WIPE_TOWER_END";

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
    internal static (string Input, string Plan) Build(LaneReportContext ctx, Scan scan, TimeResult time, TcoTimeTable table)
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

    internal sealed class ToolLine
    {
        public int K;
        public int Tool;
        public int From;
        public int Layer;
        public double LayerZ;
        public double ModelTimeS;
        public double TowerPurgeE;
        public double RammingE;

        public double X, Y, Z;

        /// <summary>到下一个 <c>T</c> 行为止的料架预挤出**净冲刷**长度（mm）：<c>LENGTH</c> 减去宏先回填的该头回抽深度（原版按 LENGTH 全算〔TimeModel.cpp〕）。</summary>
        public double DockPrimeE;

        public double DockRefillE;

        public double PurgeYMin, PurgeYMax = -1;
    }

    internal readonly record struct RowLine(int K, int Layer, int Toolchanges);

    internal readonly record struct HeaterLine(int K, int Head, double Target);

    /// <summary>文件分析〔TimeModel.cpp〕，旁听计时扫描逐行进行（<see cref="Observe"/>）：净挤出（回抽之后的回填不计）按区段归入旧头卸料、本次换刀的塔内冲刷与各头塔用料；塔内只改 Z 的移动计 Z
    /// 时间，其余塔内非冲刷移动计墙时间；开打区之外、塔与裙边之外改变 XY 的挤出计入物体包围盒。</summary>
    internal sealed class Scan
    {
        private readonly List<int> _wallLines = [], _zLines = [];
        private int _tool, _layer;
        private double _layerZ, _ramming, _retracted;
        private bool _inTower, _inPurge, _inUnload, _notObject, _towerType;

        public List<ToolLine> ToolLines { get; } = [];
        public double[] TowerE { get; } = new double[4];
        public double TowerWallS { get; private set; }
        public double TowerZS { get; private set; }
        public bool BoxValid { get; private set; }
        public double MinX { get; private set; }
        public double MinY { get; private set; }
        public double MaxX { get; private set; }
        public double MaxY { get; private set; }

        // ---- 作业报告另取的项 ----

        public double MaxZ { get; private set; }

        public List<double> LayerZ { get; } = [];

        public List<RowLine> Rows { get; } = [];

        public List<RowLine> Moves { get; } = [];

        /// <summary>每条带 <c>S</c> 的 <c>M104</c> / <c>M109</c>，文件次序。</summary>
        public List<HeaterLine> Heaters { get; } = [];

        public int Toolchanges => _layer == 0 ? _toolchanges + _startToolchanges : _toolchanges;

        /// <summary><c>;LAYER_CHANGE</c> 数。</summary>
        public int Layers => _layer;

        public int MeshLines { get; private set; }

        public int MeshPoints { get; private set; }

        public bool MeshLimited { get; private set; }

        public double PurgeS { get; private set; }

        /// <summary>料架预挤出没有 FORCE 时是否执行（S7 表 <c>first_use_runs</c>）；由 <see cref="Build"/> 的调用方按表设置。</summary>
        public bool PreextrudeFirstRuns { get; init; } = true;

        public double PreextrudeFirstLength { get; init; } = 20;

        private readonly List<int> _purgeLines = [];
        private readonly bool[] _preextruded = new bool[4];

        /// <summary>逐头回抽深度（mm），只供料架起挤的回填量：原版 TimeModel 只有一个 E 轴的账（<c>_retracted</c>），塔上冲刷照旧用它。</summary>
        private readonly double[] _retractedBy = new double[4];

        private const double DockPrimeEndRetractMm = 0.5;
        private int _toolchanges, _startToolchanges;

        public void Observe(int k, string line, GcodeScanner scanner, ScanKind kind, bool inStart)
        {
            if (line.StartsWith(';'))
            {
                Comment(line, k);
                return;
            }

            if (HeaterPlanner.IsToolLine(line, out int t))
            {
                (double X, double Y, double Z) at = scanner.Start;
                Rows.Add(new RowLine(k, _layer, _toolchanges));
                ToolLines.Add(new ToolLine { K = k, Tool = t, From = _tool, Layer = _layer, LayerZ = _layerZ, RammingE = _ramming, TowerPurgeE = _ramming, X = at.X, Y = at.Y, Z = at.Z });
                _ramming = 0;
                _inUnload = false; // T 行之后是新头的
                if (t != _tool && t >= 0 && t < 4 && _tool >= 0 && _tool < 4)
                {
                    if (inStart)
                    {
                        _startToolchanges++;
                    }
                    else
                    {
                        _toolchanges++;
                    }
                }

                _tool = t;
                return;
            }

            if (kind is not (ScanKind.Move or ScanKind.Arc))
            {
                Command(k, scanner, inStart);
                return;
            }

            if (!inStart)
            {
                Moves.Add(new RowLine(k, _layer, _toolchanges));
            }

            (double X, double Y, double Z) from = scanner.Start, to = scanner.End;
            bool xyMoved = to.X != from.X || to.Y != from.Y;
            int category = !_inTower ? 0 : !xyMoved && to.Z != from.Z ? 3 : _inPurge ? 1 : 2; // 运动 / 冲刷 / 塔墙 / 塔 Z
            if (category == 2)
            {
                _wallLines.Add(k);
            }
            else if (category == 3)
            {
                _zLines.Add(k);
            }
            else if (category == 1)
            {
                _purgeLines.Add(k);
            }

            // 净挤出：回填只还给此前回抽的量（换刀的 10 mm、擦嘴的 1.5 mm），不计为新挤出。
            double raw = EstimateFormat.ToDouble(scanner.DeltaENano), de = raw;
            if (raw < 0)
            {
                _retracted += -raw;
                de = 0;
            }
            else if (raw > 0 && _retracted > 0)
            {
                double back = Math.Min(raw, _retracted);
                _retracted -= back;
                de = raw - back;
            }

            if (_tool >= 0 && _tool < 4)
            {
                _retractedBy[_tool] = raw < 0 ? _retractedBy[_tool] - raw : Math.Max(0, _retractedBy[_tool] - raw);
            }

            if (de > 0 && category == 1 && _inUnload)
            {
                _ramming += de; // 旧头的卸料归随后的 T 行
            }
            else if (de > 0 && category == 1 && ToolLines.Count > 0)
            {
                ToolLine tl = ToolLines[^1];
                tl.TowerPurgeE += de;
                double y0 = Math.Min(from.Y, to.Y), y1 = Math.Max(from.Y, to.Y);
                if (kind == ScanKind.Arc)
                {
                    foreach ((double X, double Y, double Z) p in scanner.ArcSegments)
                    {
                        y0 = Math.Min(y0, p.Y);
                        y1 = Math.Max(y1, p.Y);
                    }
                }

                tl.PurgeYMin = tl.PurgeYMax < tl.PurgeYMin ? y0 : Math.Min(tl.PurgeYMin, y0);
                tl.PurgeYMax = Math.Max(tl.PurgeYMax, y1);
            }

            if (de > 0 && (_inTower || _towerType) && category != 3 && _tool >= 0 && _tool < 4)
            {
                TowerE[_tool] += de;
            }

            if (de > 0 && !_inTower && !_notObject && !inStart && xyMoved)
            {
                MaxZ = BoxValid ? Math.Max(MaxZ, to.Z) : to.Z; // 照 TimeModel.cpp：盒的 Z 取终点
                if (kind == ScanKind.Arc)
                {
                    foreach ((double X, double Y, double Z) p in scanner.ArcSegments)
                    {
                        Grow(p.X, p.Y);
                    }
                }

                Grow(to.X, to.Y);
            }
        }

        /// <summary>计时之后：<c>T</c> 行的模型时刻取其前一行的报告时刻（同 S1 的 HeaterPlanner.ForText），墙 / Z 时间取轨迹中各行的段耗时之和。</summary>
        public void Finish(TimeResult time)
        {
            ArgumentNullException.ThrowIfNull(time);
            foreach (ToolLine t in ToolLines)
            {
                t.ModelTimeS = t.K > 0 ? time.ElapsedAfter[t.K - 1] : 0;
            }

            var moveS = new Dictionary<int, double>(_wallLines.Count + _zLines.Count);
            foreach (int k in _wallLines)
            {
                moveS[k] = 0;
            }

            foreach (int k in _zLines)
            {
                moveS[k] = 0;
            }

            foreach (int k in _purgeLines)
            {
                moveS[k] = 0;
            }

            foreach (TraceDraftEntry e in time.Trace)
            {
                if (e.Kind == TraceKind.Move && moveS.ContainsKey(e.K))
                {
                    double sum = 0;
                    foreach (double v in e.SegmentSeconds.Span)
                    {
                        sum += v;
                    }

                    moveS[e.K] = sum;
                }
            }

            double wall = 0, z = 0;
            foreach (int k in _wallLines)
            {
                wall += moveS[k];
            }

            foreach (int k in _zLines)
            {
                z += moveS[k];
            }

            double purge = 0;
            foreach (int k in _purgeLines)
            {
                purge += moveS[k];
            }

            TowerWallS = wall;
            TowerZS = z;
            PurgeS = purge;
        }

        private void Command(int k, GcodeScanner scanner, bool inStart)
        {
            string cmd = scanner.Command.ToUpperInvariant();
            IReadOnlyList<string> args = scanner.Arguments;
            if (cmd is "M104" or "M109")
            {
                if (Letter(args, 'S') is not { } st)
                {
                    return;
                }

                int head = Letter(args, 'T') is { } th ? (int)Number(th) : _tool;
                Heaters.Add(new HeaterLine(k, head, Number(st)));
            }
            else if (cmd == "M118")
            {
                if (args.Count >= 1 && args[0] == "TCO")
                {
                    Rows.Add(new RowLine(k, _layer, _toolchanges));
                }
            }
            else if (cmd == "BED_MESH_CALIBRATE" && inStart)
            {
                int x = 0, y = 0;
                if (Named(args, "PROBE_COUNT") is { } pc)
                {
                    static int Count(double d) => d > 0 && d <= 1000 ? (int)d : 0; // 大数不溢出
                    int comma = pc.IndexOf(',', StringComparison.Ordinal);
                    x = Count(Number(comma < 0 ? pc : pc[..comma]));
                    y = comma < 0 ? x : Count(Number(pc[(comma + 1)..]));
                }

                MeshLines++;
                MeshPoints = x > 0 && y > 0 && x <= 1000 && y <= 1000 ? x * y : 0;
                MeshLimited = Named(args, "MESH_MIN") is not null;
            }
            else if (cmd == "SM_PRINT_PREEXTRUDE_FILAMENT")
            {
                int head = Named(args, "INDEX") is { } ix ? (int)Number(ix) : _tool;
                bool force = Named(args, "FORCE") is { } f && Number(f) != 0;
                if (head < 0 || head >= 4 || (!force && (_preextruded[head] || !PreextrudeFirstRuns)))
                {
                    return; // 没有 FORCE 时每头每次打印只预挤一次
                }

                double length = force && Named(args, "LENGTH") is { } len ? Number(len) : PreextrudeFirstLength;
                _preextruded[head] = true;
                // 净冲刷：宏先回填该头此刻的回抽深度，喷出的只有 LENGTH − 回填；宏末尾留 0.5 mm 回抽。
                double refill = Math.Min(length, Math.Max(0, _retractedBy[head]));
                _retractedBy[head] = DockPrimeEndRetractMm;
                if (ToolLines.Count > 0)
                {
                    ToolLines[^1].DockPrimeE += length - refill;
                    ToolLines[^1].DockRefillE += refill;
                }
            }
        }

        private static string? Letter(IReadOnlyList<string> args, char c)
        {
            foreach (string p in args)
            {
                if (p.Length > 0 && char.ToUpperInvariant(p[0]) == c && !p.Contains('=', StringComparison.Ordinal))
                {
                    return p[1..];
                }
            }

            return null;
        }

        private static string? Named(IReadOnlyList<string> args, string key)
        {
            foreach (string p in args)
            {
                int eq = p.IndexOf('=', StringComparison.Ordinal);
                if (eq == key.Length && string.Compare(p, 0, key, 0, eq, StringComparison.OrdinalIgnoreCase) == 0)
                {
                    return p[(eq + 1)..];
                }
            }

            return null;
        }

        private static double Number(string s)
        {
            ReadOnlySpan<char> t = s.AsSpan();
            if (t.Length > 0 && t[0] == '+')
            {
                t = t[1..];
            }

            int e = 0;
            if (e < t.Length && t[e] == '-')
            {
                e++;
            }

            while (e < t.Length && (char.IsAsciiDigit(t[e]) || t[e] is '.' or 'e' or 'E' or '+' or '-'))
            {
                e++;
            }

            for (; e > 0; e--)
            {
                if (double.TryParse(t[..e], NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                {
                    return double.IsFinite(v) ? v : 0;
                }
            }

            return 0;
        }

        private void Comment(string line, int k)
        {
            if (line.StartsWith(";LAYER_CHANGE", StringComparison.Ordinal))
            {
                _layer++;
                Rows.Add(new RowLine(k, _layer, _toolchanges));
            }
            else if (line.StartsWith(WipeTowerStart, StringComparison.Ordinal))
            {
                _inTower = true;
            }
            else if (line.StartsWith(WipeTowerEnd, StringComparison.Ordinal))
            {
                _inTower = _inPurge = _inUnload = false;
                if (_ramming > 0 && ToolLines.Count > 0)
                {
                    ToolLines[^1].TowerPurgeE += _ramming; // 块内没有 T 行的卸料归上一次换刀〔settle_ramming〕
                }

                _ramming = 0;
            }
            else if (line.StartsWith("; CP TOOLCHANGE WIPE", StringComparison.Ordinal) || line.StartsWith("; CP TOOLCHANGE UNLOAD", StringComparison.Ordinal)
                || line.StartsWith("; CP TOOLCHANGE LOAD", StringComparison.Ordinal))
            {
                _inPurge = true;
                _inUnload = line.StartsWith("; CP TOOLCHANGE UNLOAD", StringComparison.Ordinal);
            }
            else if (line.StartsWith("; CP TOOLCHANGE ", StringComparison.Ordinal))
            {
                _inPurge = _inUnload = false;
            }
            else if (line.StartsWith(";TYPE:", StringComparison.Ordinal))
            {
                _notObject = line.StartsWith(";TYPE:Prime tower", StringComparison.Ordinal) || line.StartsWith(";TYPE:Skirt", StringComparison.Ordinal);
                _towerType = line.StartsWith(";TYPE:Prime tower", StringComparison.Ordinal);
            }
            else if (line.StartsWith(";Z:", StringComparison.Ordinal))
            {
                SetLayerZ(ConfigNumber.TryParseDouble(line.AsSpan(3).Trim(), out double v) ? v : 0);
            }
            else if (line.StartsWith("; Z_HEIGHT:", StringComparison.Ordinal))
            {
                SetLayerZ(ConfigNumber.TryParseDouble(line.AsSpan(11).Trim(), out double v) ? v : 0);
            }
        }

        private void SetLayerZ(double z)
        {
            _layerZ = z;
            if (_layer <= 0)
            {
                return;
            }

            while (LayerZ.Count < _layer)
            {
                LayerZ.Add(z);
            }

            LayerZ[_layer - 1] = z;
        }

        private void Grow(double x, double y)
        {
            if (!BoxValid)
            {
                BoxValid = true;
                MinX = MaxX = x;
                MinY = MaxY = y;
                return;
            }

            MinX = Math.Min(MinX, x);
            MinY = Math.Min(MinY, y);
            MaxX = Math.Max(MaxX, x);
            MaxY = Math.Max(MaxY, y);
        }
    }

    private static LaneInput InputOf(LaneReportContext ctx, Scan scan, TcoTimeTable table)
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
        foreach (ToolLine t in scan.ToolLines)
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
            _sb.Append(NlohmannNumber(v));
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

    /// <summary>
    /// nlohmann::json 的浮点写法（grisu2 最短往返位数 + format_buffer，min_exp = −4、max_exp = 15）：小数点位置 n 在 (−4, 15] 内写定点、整数值补 ".0"，
    /// 否则写 <c>d.ddde±XX</c>（指数至少两位）；零写 <c>0.0</c>。
    /// </summary>
    internal static string NlohmannNumber(double v)
    {
        if (!double.IsFinite(v))
        {
            return "null";
        }

        if (v == 0)
        {
            return double.IsNegative(v) ? "-0.0" : "0.0";
        }

        (ulong d, int e10) = Numerics.ShortestDecimal.Shortest(v);
        string digits = d.ToString(CultureInfo.InvariantCulture);
        int k = digits.Length, n = k + e10;
        var sb = new StringBuilder(32);
        if (v < 0)
        {
            sb.Append('-');
        }

        if (k <= n && n <= 15)
        {
            sb.Append(digits).Append('0', n - k).Append(".0");
        }
        else if (n > 0 && n <= 15)
        {
            sb.Append(digits, 0, n).Append('.').Append(digits, n, k - n);
        }
        else if (n > -4 && n <= 0)
        {
            sb.Append("0.").Append('0', -n).Append(digits);
        }
        else
        {
            sb.Append(digits[0]);
            if (k > 1)
            {
                sb.Append('.').Append(digits, 1, k - 1);
            }

            int e = n - 1;
            sb.Append('e').Append(e < 0 ? '-' : '+');
            int a = Math.Abs(e);
            sb.Append(a < 10 ? "0" + a.ToString(CultureInfo.InvariantCulture) : a.ToString(CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }
}
