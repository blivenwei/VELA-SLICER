using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Support;

public sealed record ObstacleLayer(long BottomNm, long TopNm, IReadOnlyList<PolygonSet> Areas);

/// <summary>同盘一个可打印实例作为障碍：各区域组各层的区域（补偿前、XY 补偿、最终补偿三者之并，偏保守），及其物体 brim 估计区（第 0 层轮廓 ⊕ b_o；只在 Z ≤ 首层层顶处计入）。</summary>
public sealed record ObstacleInstance(ObjectIndex ObjectIndex, InstanceIndex Instance, IReadOnlyList<ObstacleLayer> Layers, PolygonSet BrimZone, long BrimTopNm);

public readonly record struct SupportCopy(InstanceIndex Instance, long ShiftXNm, long ShiftYNm);

/// <summary>
/// 有机树碰撞的外部障碍（本引擎新增，原版树枝只避让本物体〔Lix TreeModelVolumes.cpp〕）。
/// 支撑按物体生成一次、各实例平移复用：副本 k 处的障碍为"除实例 k 外的全部可打印实例 ⊕ xy（含其 brim 估计区）"与静态障碍
/// （床外、停靠区、P2 塔上界占地 ⊕ 2 mm），平移 −t_k 回到参照实例坐标系后对全部副本求并。所以在参照实例处生成的支撑，平移到任一副本都不碰其余实例。
/// 平移判定的容差 <see cref="ShiftToleranceNm"/> 加到全部外部障碍的外扩量上（只多拦）。
/// </summary>
public sealed class ObstacleField
{
    /// <summary>实例平移判定的容差（各顶点坐标差与平移量之差，nm）。</summary>
    public const long ShiftToleranceNm = 2;

    /// <summary>静态障碍框的半边长 1000 mm（以床包围盒中心为心；坐标域 |x| &lt; 2^31 nm，平移与外扩后仍在域内）。</summary>
    private const long FrameHalfNm = 1_000_000_000;

    private readonly IReadOnlyList<LayerSpec> _grid;
    private readonly int _zb;
    private readonly int _zt;
    private readonly long _xy;
    private readonly ObjectIndex _object;
    private readonly IReadOnlyList<ObstacleInstance> _instances;
    private readonly IReadOnlyList<SupportCopy> _copies;
    private readonly PolygonSet _staticBase;
    private readonly object _staticGate = new();
    private PolygonSet? _static;

    /// <param name="grid">本物体参照实例的层网格（物体层号 → 打印坐标 Z 区间）。</param>
    /// <param name="bottomGapLayers">z_b：层 L 的障碍取 Z 区间 [L − z_b 层底, L + z_t 层顶] 内的全部障碍层（偏保守）。</param>
    /// <param name="topGapLayers">z_t。</param>
    /// <param name="xyNm">他物体的 XY 距（xy，不用 xy_min）。</param>
    /// <param name="obj">本物体。</param>
    /// <param name="instances">同盘全部可打印实例（含本物体各实例）。</param>
    /// <param name="copies">本物体各副本（含参照实例）。</param>
    /// <param name="staticBase">静态障碍（任务坐标，未平移）：床外、停靠区、塔上界占地 ⊕ 2 mm。</param>
    public ObstacleField(
        IReadOnlyList<LayerSpec> grid, int bottomGapLayers, int topGapLayers, long xyNm, ObjectIndex obj,
        IReadOnlyList<ObstacleInstance> instances, IReadOnlyList<SupportCopy> copies, PolygonSet staticBase)
    {
        ArgumentNullException.ThrowIfNull(grid);
        ArgumentNullException.ThrowIfNull(instances);
        ArgumentNullException.ThrowIfNull(copies);
        ArgumentNullException.ThrowIfNull(staticBase);
        if (copies.Count == 0)
        {
            throw new ArgumentException("at least the reference copy is required (D-SUP-001 4d)", nameof(copies));
        }

        _grid = grid;
        _zb = Math.Max(0, bottomGapLayers);
        _zt = Math.Max(0, topGapLayers);
        _xy = Math.Max(0, xyNm);
        _object = obj;
        _instances = instances;
        _copies = copies;
        _staticBase = staticBase;
    }

    /// <summary>层数（与本物体层网格相同）。</summary>
    public int LayerCount => _grid.Count;

    /// <summary>原版物体坐标原点（任务坐标；<see cref="SupportObjectFrame"/>）：非零时 <see cref="At"/> 的结果在物体坐标里（再减去它）。缺省为零，即参照实例的任务坐标。</summary>
    public Point2 Frame { get; init; }

    /// <summary>
    /// 是否计入他实例的 brim 估计区 b̂_o。有筏的物体为 false：筏接触区照 Z 落在估计区里，计入会把邻件的筏削掉而物体悬空；
    /// 实际 brim 由 BrimStage 让开支撑首层（不出 brim 区已含支撑首层），PB 再按实际 brim 圈复查，不计估计区不会压到真实 brim。
    /// </summary>
    public bool BrimZones { get; init; } = true;

    /// <summary>同一障碍、结果改在原点为 <paramref name="frame"/> 的物体坐标里。</summary>
    internal ObstacleField InFrame(Point2 frame) => new(_grid, _zb, _zt, _xy, _object, _instances, _copies, _staticBase) { Frame = frame, BrimZones = BrimZones };

    internal ObstacleField WithoutBrimZones() => new(_grid, _zb, _zt, _xy, _object, _instances, _copies, _staticBase) { Frame = Frame, BrimZones = false };

    /// <summary>层 L 的外部障碍（参照实例坐标系；碰撞再 ⊕ 树枝半径）：Z 区间 [L − z_b 层底, L + z_t 层顶] 内各副本 k 的"其余实例"层区域与 brim 估计区，平移 −t_k 后求并、⊕ (xy + 容差)，再并上静态障碍。</summary>
    internal PolygonSet At(int layer, SupportGeo g)
    {
        long lo = _grid[Math.Max(0, layer - _zb)].BottomNm;
        long hi = _grid[Math.Min(_grid.Count - 1, layer + _zt)].TopNm;
        var rings = new List<Point2[]>();
        foreach (SupportCopy c in _copies)
        {
            foreach (ObstacleInstance m in _instances)
            {
                if (m.ObjectIndex == _object && m.Instance == c.Instance)
                {
                    continue; // 副本 k 自身的物体由本物体碰撞处理
                }

                foreach (ObstacleLayer l in m.Layers)
                {
                    if (l.BottomNm < hi && l.TopNm > lo)
                    {
                        foreach (PolygonSet a in l.Areas)
                        {
                            AddShifted(rings, a, -c.ShiftXNm - Frame.X, -c.ShiftYNm - Frame.Y);
                        }
                    }
                }

                if (BrimZones && m.BrimZone.Count > 0 && m.BrimTopNm > lo)
                {
                    AddShifted(rings, m.BrimZone, -c.ShiftXNm - Frame.X, -c.ShiftYNm - Frame.Y);
                }
            }
        }

        PolygonSet bodies = g.Offset(g.UnionRings(rings), _xy + ShiftToleranceNm, JoinKind.Miter, 3.0);
        return g.Union([bodies, Static(g)]);
    }

    private PolygonSet Static(SupportGeo g)
    {
        lock (_staticGate)
        {
            if (_static is null)
            {
                // 只算一次，由先到的那一层的条目触发：自设条目作用域（层未知），运算不占调用方条目的序号，退回不记在随调度而变的层上。
                using Geo.Region.Clipper.Clipper1Channel.LayerScope scope = Geo.Region.Clipper.Clipper1Channel.Entry((this, "static"), -1);
                var rings = new List<Point2[]>();
                foreach (SupportCopy c in _copies)
                {
                    AddShifted(rings, _staticBase, -c.ShiftXNm - Frame.X, -c.ShiftYNm - Frame.Y);
                }

                _static = g.Offset(g.UnionRings(rings), ShiftToleranceNm, JoinKind.Miter, 3.0);
            }

            if (g.Channel is { HasPending: true } channel)
            {
                channel.Touch((this, "static"));
            }

            return _static;
        }
    }

    /// <summary>
    /// 静态障碍（任务坐标）：可打印区之外（以床包围盒中心、半边长 1000 mm 的框减去可打印区多边形）、停靠区 Y &gt; <c>toolchange.dock_zone_y_min_mm</c>
    /// （半平面，按框截断）、P2 塔上界占地 ⊕ 塔间隙 2 mm（无塔为 null）。
    /// </summary>
    /// <param name="bedPolygonBed">可打印区多边形（热床坐标 nm）。</param>
    /// <param name="dockZoneYMinBedNm">停靠区界线（热床坐标 nm）。</param>
    /// <param name="towerEdge">P2 塔上界外缘（任务坐标，含塔 brim 外延；<see cref="Pipeline.Stages.TowerPreCheck.EdgeUpperBoundOrNull"/>）。</param>
    /// <param name="towerClearanceNm">塔与物体的间隙（E-TC-001 同一常数）。</param>
    /// <param name="translation">任务平移。</param>
    public static PolygonSet StaticObstacles(ReadOnlySpan<Point2> bedPolygonBed, long dockZoneYMinBedNm, ToolChange.RectNm? towerEdge, long towerClearanceNm, TaskTranslation translation)
    {
        if (bedPolygonBed.Length < 3)
        {
            throw new ArgumentException("printable area polygon needs at least 3 points (S-SUP-002 6.1)", nameof(bedPolygonBed));
        }

        var bed = new Point2[bedPolygonBed.Length];
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        for (int i = 0; i < bed.Length; i++)
        {
            bed[i] = translation.ToInternal(bedPolygonBed[i]);
            minX = Math.Min(minX, bed[i].X);
            minY = Math.Min(minY, bed[i].Y);
            maxX = Math.Max(maxX, bed[i].X);
            maxY = Math.Max(maxY, bed[i].Y);
        }

        // 可打印区按顺时针作孔：框（逆时针）+ 床（顺时针）按非零环绕求并，床内环绕数为 0。
        if (Predicates.Orientation(bed) > 0)
        {
            Array.Reverse(bed);
        }

        long cx = minX + ((maxX - minX) / 2), cy = minY + ((maxY - minY) / 2);
        long fx0 = cx - FrameHalfNm, fx1 = cx + FrameHalfNm, fy0 = cy - FrameHalfNm, fy1 = cy + FrameHalfNm;
        var rings = new List<Point2[]> { Rect(fx0, fy0, fx1, fy1), bed };
        PolygonSet outside = RegionOps.Union(RingInput.FromRings(rings), FillRule.NonZero, default);

        var parts = new List<Point2[]>();
        AddRings(parts, outside);
        long dockY = translation.ToInternal(new Point2(0, dockZoneYMinBedNm)).Y;
        if (dockY < fy1)
        {
            parts.Add(Rect(fx0, Math.Max(fy0, dockY), fx1, fy1));
        }

        if (towerEdge is ToolChange.RectNm t)
        {
            ToolChange.RectNm e = t.Expand(Math.Max(0, towerClearanceNm));
            parts.Add(Rect(e.MinX, e.MinY, e.MaxX, e.MaxY));
        }

        return RegionOps.Union(RingInput.FromRings(parts), FillRule.NonZero, default);
    }

    private static Point2[] Rect(long x0, long y0, long x1, long y1) => [new(x0, y0), new(x1, y0), new(x1, y1), new(x0, y1)];

    private static void AddShifted(List<Point2[]> rings, PolygonSet s, long dx, long dy)
    {
        for (int i = 0; i < s.Count; i++)
        {
            foreach (Point2[] ring in s[i].Rings())
            {
                var moved = new Point2[ring.Length];
                for (int p = 0; p < ring.Length; p++)
                {
                    moved[p] = new Point2(ring[p].X + dx, ring[p].Y + dy);
                }

                rings.Add(moved);
            }
        }
    }

    private static void AddRings(List<Point2[]> rings, PolygonSet s)
    {
        for (int i = 0; i < s.Count; i++)
        {
            rings.AddRange(s[i].Rings());
        }
    }
}
