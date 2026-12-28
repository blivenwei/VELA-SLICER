using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Config;
using SlicerNet.Core.Estimate;
using SlicerNet.Core.GCode;

namespace SlicerNet.Core.ToolChange.Report;

/// <summary>作业报告的 G-code 扫描〔TimeModel.cpp〕，旁听计时扫描逐行进行（<see cref="Observe"/>）：净挤出（回抽之后的回填不计）按区段归入旧头卸料、本次换刀的塔内冲刷与各头塔用料；塔内只改 Z 的移动计 Z
/// 时间，其余塔内非冲刷移动计墙时间；开打区之外、塔与裙边之外改变 XY 的挤出计入物体包围盒。分道塔开关打开时 <see cref="Lane.LaneReport"/> 也取同一次扫描。</summary>
internal sealed class JobScan
{
    private const string WipeTowerStart = "; WIPE_TOWER_START";
    private const string WipeTowerEnd = "; WIPE_TOWER_END";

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

    /// <summary>料架预挤出没有 FORCE 时是否执行（S7 表 <c>first_use_runs</c>）；由建立扫描的一方（<see cref="EstimateStage"/>）按表设置。</summary>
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
