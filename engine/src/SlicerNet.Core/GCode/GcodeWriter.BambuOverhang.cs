using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;

namespace SlicerNet.Core.GCode;

/// <summary>
/// Bambu 版悬垂降速（D-OVH-001 0.2，现行做法，启用悬垂降速时）：外墙、内墙按 Bambu Studio 2.9.2.62 经典墙的"悬垂程度"分段定速
/// 〔Bambu `PerimeterGenerator.cpp` 368–426：墙环与下层两档偏置求交 / 求差，内档之内程度 0，两档之间按 <see cref="BambuOverhang.MiddleDegrees"/>，
/// 外档之外为 Overhang wall（非直线程度 5 取 <c>overhang_totally_speed</c>，直线取桥速）；`GCode.cpp` 6514–6540、7605–7640 按程度取速，
/// 6700–6714 环上做速度过渡〕。分段（哪些段是 Overhang wall）、线宽、流量、风扇照现行（Orca）口径不变，只换速度。
/// </summary>
internal sealed partial class GcodeWriter
{
    private static List<OverhangPiece>? ComputeBambuPieces(ExtrusionPath p, OutputLayer layer, FilamentSettings fil, WriterSettings s, ScarfSlope? slope,
        Dictionary<PolygonSet, Walls.EdgeTree> grids, Walls.EdgeTree lowerGrid, BambuOverhangSettings bb)
    {
        SpeedTable table = s.OverhangSpeeds!;
        FilamentCooling? cooling = fil.Cooling;
        bool fanEnabled = cooling is { EnableOverhangBridgeFan: true };
        PolygonSet lower = p.LowerOutline!;

        ReadOnlySpan<Point2> pts = p.Points;
        int segs = pts.Length - 1 + (p.Closed ? 1 : 0);
        var runs = new List<(ExtrusionRole Role, long Width, long Height, Point2[] Points, int Start, int End)>();
        int start = 0;
        while (start < segs)
        {
            bool overhang = p.OverhangSegments is { } f && f[start];
            int end = start;
            while (end + 1 < segs && (p.OverhangSegments is { } g ? g[end + 1] : false) == overhang)
            {
                end++;
            }

            var piecePts = new Point2[end - start + 2];
            for (int i = start; i <= end + 1; i++)
            {
                piecePts[i - start] = pts[i % pts.Length];
            }

            (long width, long height) = overhang ? OverhangFlow(p, fil, s) : (p.WidthNm, p.HeightNm);
            runs.Add((overhang ? ExtrusionRole.OverhangWall : p.Role, width, height, piecePts, start, end));
            start = end + 1;
        }

        // 各段的原速度（含小周长、体积流量封顶、斜坡）与体积流量上限。
        var original = new double[runs.Count];
        var capOf = new double[runs.Count];
        var sp = new List<BambuOverhang.SPath>();
        for (int r = 0; r < runs.Count; r++)
        {
            (ExtrusionRole role, long width, long height, Point2[] rp, _, _) = runs[r];
            original[r] = SpeedPlanner.ExtrusionSpeed(role, layer.Index, width, height, fil, s, slope, SpeedPlanner.SmallPerimeterSpeed(p, role, s), p.FirstLayer);
            double ak = ExtrusionMath.CrossSectionMm2(width, height) * Flow(s, role, p.FirstLayer, fil) * (slope?.FlowRatio ?? 1.0);
            capOf[r] = fil.MaxVolumetricSpeed > 0 && ak > 0 ? fil.MaxVolumetricSpeed / ak : double.PositiveInfinity;
            double Cap(double v) => Math.Min(v == 0 ? capOf[r] : v, capOf[r]); // get_path_speed：0 取体积流量速度，再封顶〔GCode.cpp 6544–6555〕

            if (role == ExtrusionRole.OverhangWall)
            {
                // detect_bridge_wall：非直线程度 5 → overhang_totally_speed，直线 → bridge_speed〔PerimeterGenerator.cpp 245–270；GCode.cpp 6535–6540〕。
                double v = BambuOverhang.BridgeWallDegree(rp) == BambuOverhang.MaxDegree ? bb.TotallySpeed : table.BridgeSpeed;
                sp.Add(new BambuOverhang.SPath([.. rp], true, r, Cap(v)));
                continue;
            }

            // 原版 speed = outer_wall_speed / inner_wall_speed，按程度换速后再封顶（Bambu 先换速后封顶，Orca 估计先封顶参考速度）。
            double normal = s.RoleSpeed.TryGetValue(role == ExtrusionRole.OuterWall ? ExtrusionRole.OuterWall : ExtrusionRole.InnerWall, out double rs) ? rs : original[r];
            foreach ((List<Point2> sub, double degree) in Decompose(rp, lower, grids, lowerGrid, BandWidthNm(p, role, width, fil), fil.NozzleDiameterNm))
            {
                double v = BambuOverhang.CorrSpeed(normal, degree, table, bb.TotallySpeed);
                sp.Add(new BambuOverhang.SPath(sub, false, r, Cap(v == 0 ? normal : v)));
            }
        }

        if (p.Closed)
        {
            sp = BambuOverhang.SmoothSpeedDiscontinuity(sp, bb.SmoothCoefficient); // 只在环上（extrude_loop）〔GCode.cpp 6706–6712〕
        }

        var pieces = new List<OverhangPiece>(runs.Count);
        int k = 0;
        for (int r = 0; r < runs.Count; r++)
        {
            (ExtrusionRole role, long width, long height, Point2[] rp, int s0, int e0) = runs[r];
            var proc = new List<OverhangQuality.Processed>();
            bool variable = false;
            for (; k < sp.Count && sp[k].Owner == r; k++)
            {
                BambuOverhang.SPath path = sp[k];
                // 墙：min(小周长等原速度, 过渡速度)〔GCode.cpp 7700–7707〕；Overhang wall 不走小周长（is_bridge），取本身速度。
                double v = role == ExtrusionRole.OverhangWall ? path.Smooth : Math.Min(original[r], path.Smooth);
                variable |= Math.Abs(v - original[r]) > 1;
                for (int i = 0; i + 1 < path.Points.Count; i++)
                {
                    Point2 a = path.Points[i];
                    if (proc.Count > 0 && proc[^1].P == a)
                    {
                        proc.RemoveAt(proc.Count - 1); // 接点：取后一段的速度
                    }

                    Point2 b = path.Points[i + 1];
                    double mx = (a.X + (double)b.X) / 2, my = (a.Y + (double)b.Y) / 2;
                    double overlap = 1 - (((lowerGrid.SignedDistance(mx, my) / 1e6) + (width / 2e6)) / (width / 1e6)); // 风扇照现行口径（Lix 重叠率）
                    proc.Add(new OverhangQuality.Processed(a, v, overlap));
                    proc.Add(new OverhangQuality.Processed(b, v, overlap));
                }
            }

            OverhangPiece piece;
            if (proc.Count < 2 || (!variable && !fanEnabled))
            {
                piece = new OverhangPiece(role, width, height, p.FirstLayer, rp, null, null);
            }
            else
            {
                var fan = new bool[proc.Count];
                bool pre = fanEnabled && FanCheck(role, proc[0].Overlap, cooling!);
                for (int i = 1; i < proc.Count; i++)
                {
                    bool cur = fanEnabled && FanCheck(role, proc[i].Overlap, cooling!); // 同 Estimate
                    fan[i] = role == ExtrusionRole.InternalBridge || (pre && cur);
                    pre = cur;
                }

                piece = new OverhangPiece(role, width, height, p.FirstLayer, rp, proc, fan);
            }

            pieces.Add(piece with { Dz = PieceDz(p, s0, e0) });
        }

        return pieces.Count == 1 && pieces[0].Processed is null && p.OverhangSegments is null ? null : pieces;
    }

    /// <summary>
    /// 两档偏置所按的线宽（D-OVH-001 0.4）：变线宽墙（Arachne 等按结点线宽切成的定宽段，<see cref="ExtrusionPath.VariableWidth"/>）取该角色的名义线宽
    /// （外墙 <c>outer_wall_line_width</c>、内墙 <c>inner_wall_line_width</c>），同 Bambu 按区域流量线宽取下层偏置序列
    /// 〔`PerimeterGenerator.cpp` 321–342、906–915；Arachne 墙 `detect_overhang_degree(flow, …)` 708〕；定宽墙仍取本段线宽（与名义相同，输出不变）。
    /// 按逐段线宽求偏置时，一层有几千种线宽就要对整层下层轮廓偏置几千次，大模型因此 G-code 写出极慢、内存耗尽（MakerWorld Azure Tides，11-29）。
    /// </summary>
    internal static long BandWidthNm(ExtrusionPath p, ExtrusionRole role, long widthNm, FilamentSettings fil)
    {
        if (!p.VariableWidth)
        {
            return widthNm;
        }

        long nominal = role == ExtrusionRole.OuterWall ? fil.OuterWallWidthNm : fil.InnerWallWidthNm;
        return nominal > 0 ? nominal : widthNm;
    }

    /// <summary>
    /// 一段非悬空墙（已在外档之内）按内档切开：内档之内程度 0，两档之间按 Bambu 分段求程度〔PerimeterGenerator.cpp 383–409〕。次序沿原折线。
    /// </summary>
    private static List<(List<Point2> Points, double Degree)> Decompose(Point2[] rp, PolygonSet lower, Dictionary<PolygonSet, Walls.EdgeTree> grids, Walls.EdgeTree lowerGrid,
        long widthNm, long nozzleNm)
    {
        (double frontOffset, double upper) = BambuOverhang.Bounds(widthNm, nozzleNm);
        PolygonSet frontSet = BambuOverhang.Front(lower, (long)frontOffset);
        if (!grids.TryGetValue(frontSet, out Walls.EdgeTree? front))
        {
            front = new Walls.EdgeTree(frontSet);
            grids[frontSet] = front;
        }

        // 在内档边界处插点（只加点），逐小段按中点分类。
        var pts = new List<Point2>(rp.Length + 8);
        for (int i = 0; i + 1 < rp.Length; i++)
        {
            Point2 a = rp[i], b = rp[i + 1];
            pts.Add(a);
            List<double> ts = front.Crossings(a, b);
            StableSort.Sort(ts);
            foreach (double t in ts)
            {
                var q = new Point2((long)(a.X + (t * (b.X - a.X))), (long)(a.Y + (t * (b.Y - a.Y))));
                if (q != pts[^1] && q != b)
                {
                    pts.Add(q);
                }
            }
        }

        pts.Add(rp[^1]);
        var result = new List<(List<Point2> Points, double Degree)>();
        int s = 0;
        while (s + 1 < pts.Count)
        {
            bool inside = Inside(pts[s], pts[s + 1]);
            int e = s + 1;
            while (e + 1 < pts.Count && Inside(pts[e], pts[e + 1]) == inside)
            {
                e++;
            }

            List<Point2> run = pts.GetRange(s, e - s + 1);
            if (inside)
            {
                result.Add((run, 0));
            }
            else
            {
                result.AddRange(BambuOverhang.MiddleDegrees(run, q => Math.Abs(front.SignedDistance(q.X, q.Y)), 0, upper));
            }

            s = e;
        }

        return result;

        bool Inside(Point2 a, Point2 b) => front.Contains((a.X + (double)b.X) / 2, (a.Y + (double)b.Y) / 2);
    }
}
