using System;
using System.Collections.Generic;
using SlicerNet.Core.Serialization;
using SlicerNet.Core.Validation.Data;
using SlicerNet.Core.Validation.Parsing;
using SlicerNet.Core.Validation.Rules;
using SlicerNet.Core.Validation.State;

namespace SlicerNet.Core.Validation.Collision;

/// <summary>
/// 机头碰撞盒：圆锥喷嘴接方柱机身，碰撞盒为方柱，底面在喷嘴尖上方 <see cref="BodyBottomMm"/>，向上无限高。
/// 俯视为喷嘴到左、右、前（−Y）、后（+Y）外壳的距离，已含余量；横杆为喷嘴 Z + <see cref="RodHeightMm"/> 以下、喷嘴 Y ± <see cref="RodHalfBandMm"/> 的整条 X 带。
/// 横杆带的半宽取 <c>extruder_clearance_dist_to_rod</c>（喷嘴到横杆远边的水平距离）：上游 2.5.2 两物体各外扩一半看 Y 是否重叠，
/// 等于“与喷嘴 Y 相距不到 dist_to_rod 即可能在横杆下”。
/// </summary>
public sealed record ToolheadBox(double LeftMm, double RightMm, double FrontMm, double BackMm, double RodHeightMm, double RodHalfBandMm, double BodyBottomMm)
{
    /// <summary>U1 第一版（机身 56 × 103，喷嘴左右各 28、前 66.3、后 36.7，每边加 2 mm）；横杆按上游 2.5.2 的 U1 预设：高 26
    /// （Snapmaker CAD 27.05 留 1 mm）、半带宽 41.2（<c>extruder_clearance_dist_to_rod</c>）；
    /// 盒底：喷嘴尖到机头最低部件实测 2.4 mm，取 2（取小更安全）。</summary>
    public static ToolheadBox U1 { get; } = new(30, 30, 68.3, 38.7, 26, 41.2, 2);

    /// <summary>
    /// 横杆高度按生效的 <c>extruder_clearance_height_to_rod</c> 收紧（取两者小者）：间隙“覆盖层只收紧”，
    /// 打印机配置或标定表把它调低时横杆按调低后的值判，调高不放宽。非有限或不大于 0 的值不用。
    /// </summary>
    public ToolheadBox WithRodHeightAtMost(double heightToRodMm) =>
        double.IsFinite(heightToRodMm) && heightToRodMm > 0 && heightToRodMm < RodHeightMm ? this with { RodHeightMm = heightToRodMm } : this;

    /// <summary>
    /// 横杆带按生效的 <c>extruder_clearance_dist_to_rod</c> 放宽（取两者大者）：与横杆高度同为“覆盖层只收紧”（距离取大），
    /// 配置调大时带随之变宽，调小不收窄。非有限的值不用。
    /// </summary>
    public ToolheadBox WithRodHalfBandAtLeast(double distToRodMm) =>
        double.IsFinite(distToRodMm) && distToRodMm > RodHalfBandMm ? this with { RodHalfBandMm = distToRodMm } : this;
}

/// <summary>
/// 一次碰撞：G-code 行号、运动起止（mm）、喷嘴最低 Z、碰到的格的位置与顶高、碰到的部件、所在段。
/// 碰到的格：机身为碰撞盒覆盖格中最高的一格；横杆为横杆带（整条 X）内最高的一格，同高时取 X 离喷嘴（运动终点）最近的一格。
/// </summary>
public sealed record CollisionEvent(
    long Line, double X0, double Y0, double Z0, double X1, double Y1, double Z1, double NozzleZ, double HitX, double HitY, double HitTop, string Part, string Segment, double PartBottomZ)
{
    /// <summary>侵入量（mm）：格顶高 − 部件底面高度。</summary>
    /// <remarks><see cref="PartBottomZ"/>: absolute Z of the hit part's underside (nozzle Z + the analysed box's body bottom or rod height).</remarks>
    public double Depth => HitTop - PartBottomZ;
}

/// <summary>碰撞报告（<c>tco_collision.json</c>）。只读，不影响切片与校验结论。</summary>
public sealed class CollisionReport
{
    public const string Schema = "tco.collision/1";

    /// <summary>每类运动的事件最多记这么多条，其余只计数。</summary>
    public const int MaxEvents = 500;

    public required ToolheadBox Box { get; init; }

    public List<CollisionEvent> Events { get; } = [];

    public long BodyHits { get; set; }

    public long RodHits { get; set; }

    public long Moves { get; set; }

    /// <summary>按段统计的碰撞运动数。</summary>
    public SortedDictionary<string, long> BySegment { get; } = new(StringComparer.Ordinal);

    public byte[] ToJson()
    {
        // 非有限数（不应出现）写 null，报告照常写出，不因一个坐标抛出。
        static CanonicalJsonValue Mm(double v) => double.IsFinite(v) ? CanonicalJsonValue.Real(v, 3) : CanonicalJsonValue.Null;
        var events = new CanonicalJsonArray();
        foreach (CollisionEvent e in Events)
        {
            events.Add(new CanonicalJsonObject()
                .Add("line", e.Line)
                .Add("from", new CanonicalJsonArray().Add(Mm(e.X0)).Add(Mm(e.Y0)).Add(Mm(e.Z0)))
                .Add("to", new CanonicalJsonArray().Add(Mm(e.X1)).Add(Mm(e.Y1)).Add(Mm(e.Z1)))
                .Add("nozzle_z", Mm(e.NozzleZ))
                .Add("hit", new CanonicalJsonArray().Add(Mm(e.HitX)).Add(Mm(e.HitY)))
                .Add("hit_top", Mm(e.HitTop))
                .Add("depth", Mm(e.Depth))
                .Add("part", e.Part)
                .Add("segment", e.Segment));
        }

        var seg = new CanonicalJsonObject();
        foreach ((string k, long v) in BySegment)
        {
            seg.Add(k, v);
        }

        CanonicalJsonObject root = new CanonicalJsonObject()
            .Add("schema", Schema)
            .Add("box", new CanonicalJsonObject()
                .Add("left_mm", Mm(Box.LeftMm)).Add("right_mm", Mm(Box.RightMm)).Add("front_mm", Mm(Box.FrontMm)).Add("back_mm", Mm(Box.BackMm))
                .Add("rod_height_mm", Mm(Box.RodHeightMm)).Add("rod_half_band_mm", Mm(Box.RodHalfBandMm)).Add("body_bottom_mm", Mm(Box.BodyBottomMm)))
            .Add("moves", Moves)
            .Add("body_hits", BodyHits)
            .Add("rod_hits", RodHits)
            .Add("by_segment", seg)
            .Add("events_truncated", BodyHits + RodHits > Events.Count)
            .Add("events", events);
        return CanonicalJsonWriter.ToBytes(root);
    }
}

/// <summary>
/// 机头碰撞检查：用校验器的状态机重放 G-code，已打材料按挤出运动记入 1 mm 格网的顶高；
/// 每条运动把碰撞盒放到喷嘴位置，盒覆盖的格中顶高 &gt; 喷嘴 Z + 0.01 mm 即碰撞（盒无限高，横杆另查）。只读：不出发现项、不改结论。
/// </summary>
public static class ToolheadCollision
{
    /// <summary>检查一份 G-code（本引擎或别处写出，须带配置块）。输入不可读时抛 <see cref="ValidationInputException"/>。</summary>
    public static CollisionReport Analyze(byte[] gcode, ToolheadBox box) => Analyze(gcode, box, System.Threading.CancellationToken.None);

    /// <summary>同上，重放中每 <see cref="CancelCheckLines"/> 行查一次 <paramref name="cancellationToken"/>，已取消时抛 <see cref="OperationCanceledException"/>（切片内运行时用）。</summary>
    public static CollisionReport Analyze(byte[] gcode, ToolheadBox box, System.Threading.CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(gcode);
        ArgumentNullException.ThrowIfNull(box);
        cancellationToken.ThrowIfCancellationRequested();
        var rule = new Observer(box, cancellationToken);
        _ = U1Validator.Validate(gcode, ValidationMode.SafetyOnly, ValRulesData.LoadEmbedded(), [rule], null, ownOutput: false, System.Threading.CancellationToken.None); // 取消由观察者逐段查（现行）
        return rule.Report;
    }

    /// <summary>重放中查取消的行间隔。</summary>
    internal const int CancelCheckLines = 4096;

    private sealed class Observer(ToolheadBox box, System.Threading.CancellationToken cancellationToken) : ValidationRule
    {
        private int _lines;
        private const long Nm = 1_000_000;
        private const long Cell = Nm;            // 1 mm 格
        private const long Origin = -100 * Nm;   // 格网覆盖 −100 … 400 mm
        private const int Cells = 500;
        private const long Tol = 10_000;         // 0.01 mm

        private readonly long[] _top = CreateGrid();
        private readonly long[] _rowTop = CreateRows();
        private long _max = long.MinValue;
        private string _segment = "start";
        private bool _inCp;

        // 生效的盒：横杆高度按配置块的 extruder_clearance_height_to_rod 收紧，报告写生效值。
        private ToolheadBox eff = box;

        public CollisionReport Report { get; private set; } = new() { Box = box };

        public override void OnBegin(RuleContext context)
        {
            if (context.Config is { } cfg && cfg.TryGetNumbers("extruder_clearance_height_to_rod", out GcodeNumber[] v) && v.Length > 0)
            {
                eff = eff.WithRodHeightAtMost(v[0].Micros / 1e6);
            }

            if (context.Config is { } cfg2 && cfg2.TryGetNumbers("extruder_clearance_dist_to_rod", out GcodeNumber[] d) && d.Length > 0)
            {
                eff = eff.WithRodHalfBandAtLeast(d[0].Micros / 1e6); // 横杆带按生效值放宽
            }

            Report = new CollisionReport { Box = eff };
        }

        public override string Id => "SIM-COLLIDE";

        public override RuleScope Scope => RuleScope.Safety;

        private static long[] CreateGrid()
        {
            long[] g = new long[Cells * Cells];
            Array.Fill(g, long.MinValue);
            return g;
        }

        private static long[] CreateRows()
        {
            long[] r = new long[Cells];
            Array.Fill(r, long.MinValue);
            return r;
        }

        public override void OnLine(RuleContext context, GcodeLine line)
        {
            if (++_lines % CancelCheckLines == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            ReadOnlySpan<byte> c = line.CommentTrimmed;
            if (line.Kind == CommandKind.Standard && line.Letter == 'T')
            {
                _segment = "swap";
                return;
            }

            if (c.StartsWith("CP TOOLCHANGE START"u8))
            {
                _inCp = true;
                _segment = "tower";
            }
            else if (c.StartsWith("CP TOOLCHANGE WIPE"u8) || c.StartsWith("WIPE_TOWER_START"u8))
            {
                _segment = "tower";
            }
            else if (c.StartsWith("CP TOOLCHANGE END"u8))
            {
                _inCp = false;
                _segment = "leave_tower";
            }
            else if (c.StartsWith("TYPE:"u8) && !_inCp)
            {
                _segment = c.StartsWith("TYPE:Prime tower"u8) ? "tower" : "part";
            }
            else if (line.Bytes.StartsWith("EXCLUDE_OBJECT_START"u8) && !_inCp)
            {
                _segment = "part";
            }
        }

        public override void OnMove(RuleContext context, in MoveEvent move)
        {
            if (move.Start.X is not long sx || move.Start.Y is not long sy || move.Start.Z is not long sz
                || move.End.X is not long ex || move.End.Y is not long ey || move.End.Z is not long ez)
            {
                return;
            }

            Report.Moves++;
            long z = Math.Min(sz, ez);
            if (_max > z + Tol)
            {
                Check(move.Line, sx, sy, sz, ex, ey, ez, z);
            }

            if (move.IsExtrusion)
            {
                Record(sx, sy, sz, ex, ey, ez);
            }
        }

        private void Check(long line, long sx, long sy, long sz, long ex, long ey, long ez, long z)
        {
            // 机身：先用整条运动扫过的外包矩形粗查，命中再按取样点细查。
            long l = Mm(eff.LeftMm), r = Mm(eff.RightMm), f = Mm(eff.FrontMm), b = Mm(eff.BackMm), bottom = Mm(eff.BodyBottomMm);
            if (BoxMax(Math.Min(sx, ex) - l, Math.Min(sy, ey) - f, Math.Max(sx, ex) + r, Math.Max(sy, ey) + b, out _, out _) > z + bottom + Tol)
            {
                long n = Math.Max(1, Math.Max(Math.Abs(ex - sx), Math.Abs(ey - sy)) / (Cell / 2));
                for (long k = 0; k <= n; k++)
                {
                    long x = sx + ((ex - sx) * k / n), y = sy + ((ey - sy) * k / n), zz = sz + ((ez - sz) * k / n);
                    long top = BoxMax(x - l, y - f, x + r, y + b, out long hx, out long hy);
                    if (top > zz + bottom + Tol)
                    {
                        Add(new CollisionEvent(line, D(sx), D(sy), D(sz), D(ex), D(ey), D(ez), D(zz), D(hx), D(hy), D(top), "body", _segment, D(zz + bottom)), rod: false);
                        break;
                    }
                }
            }

            // 横杆：喷嘴 Y ± 半带宽内任意 X 的材料，高于喷嘴 Z + 横杆高。
            long rod = Mm(eff.RodHeightMm), band = Mm(eff.RodHalfBandMm);
            long y0 = Math.Min(sy, ey) - band, y1 = Math.Max(sy, ey) + band;
            long best = long.MinValue;
            int bestRow = 0;
            for (int iy = Index(y0); iy <= Index(y1); iy++)
            {
                if (_rowTop[iy] > best)
                {
                    best = _rowTop[iy];
                    bestRow = iy;
                }
            }

            if (best > z + rod + Tol)
            {
                // 横杆整条 X 都在，报最高那一格的 X（同高取离喷嘴最近的，跨带内所有同高行比较），不报 NaN（报告与警告都要有限的坐标）。
                int nozzle = Index(ex), bestCol = -1;
                for (int iy = Index(y0); iy <= Index(y1); iy++)
                {
                    if (_rowTop[iy] != best)
                    {
                        continue;
                    }

                    int row = iy * Cells;
                    for (int ix = 0; ix < Cells; ix++)
                    {
                        if (_top[row + ix] == best && (bestCol < 0 || Math.Abs(ix - nozzle) < Math.Abs(bestCol - nozzle)))
                        {
                            bestCol = ix;
                            bestRow = iy;
                        }
                    }
                }

                if (bestCol < 0)
                {
                    bestCol = nozzle;   // rowTop and top disagree: should not happen; keep the coordinate finite
                }

                Add(new CollisionEvent(line, D(sx), D(sy), D(sz), D(ex), D(ey), D(ez), D(z), D(Origin + (bestCol * Cell) + (Cell / 2)), D(Origin + (bestRow * Cell) + (Cell / 2)), D(best), "rod", _segment, D(z + rod)), rod: true);
            }
        }

        private void Add(CollisionEvent e, bool rod)
        {
            if (rod)
            {
                Report.RodHits++;
            }
            else
            {
                Report.BodyHits++;
            }

            Report.BySegment[e.Segment] = Report.BySegment.GetValueOrDefault(e.Segment) + 1;
            if (Report.Events.Count < CollisionReport.MaxEvents)
            {
                Report.Events.Add(e);
            }
        }

        private void Record(long sx, long sy, long sz, long ex, long ey, long ez)
        {
            long n = Math.Max(1, Math.Max(Math.Abs(ex - sx), Math.Abs(ey - sy)) / (Cell / 2));
            for (long k = 0; k <= n; k++)
            {
                int ix = Index(sx + ((ex - sx) * k / n)), iy = Index(sy + ((ey - sy) * k / n));
                long zz = sz + ((ez - sz) * k / n);
                ref long t = ref _top[(iy * Cells) + ix];
                t = Math.Max(t, zz);
                _rowTop[iy] = Math.Max(_rowTop[iy], zz);
                _max = Math.Max(_max, zz);
            }
        }

        private long BoxMax(long x0, long y0, long x1, long y1, out long hx, out long hy)
        {
            long best = long.MinValue;
            hx = hy = 0;
            int ix0 = Index(x0), ix1 = Index(x1), iy0 = Index(y0), iy1 = Index(y1);
            for (int iy = iy0; iy <= iy1; iy++)
            {
                if (_rowTop[iy] <= best)
                {
                    continue;
                }

                int row = iy * Cells;
                for (int ix = ix0; ix <= ix1; ix++)
                {
                    if (_top[row + ix] > best)
                    {
                        best = _top[row + ix];
                        hx = Origin + (ix * Cell) + (Cell / 2);
                        hy = Origin + (iy * Cell) + (Cell / 2);
                    }
                }
            }

            return best;
        }

        private static int Index(long v) => (int)Math.Clamp(Rules.U1.GridMath.FloorDiv(v - Origin, Cell), 0, Cells - 1);

        private static long Mm(double mm) => (long)Math.Floor((mm * Nm) + 0.5);

        private static double D(long nm) => nm / (double)Nm;
    }
}
