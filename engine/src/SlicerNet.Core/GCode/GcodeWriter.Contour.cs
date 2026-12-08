using System;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;

namespace SlicerNet.Core.GCode;

/// <summary>
/// Z 抗锯齿路径的写出〔Lix GCode.cpp〕：带逐点 Z 偏移的路径（<see cref="ExtrusionPath.ContourZNm"/>）空驶落到首点的 Z（斜接缝路径先落到斜坡起点 Z），未到时补纯 Z 移动；
/// 之后每段写段终点的 XYZ，E 乘 (h + Δ) / h（熨烫除外）；斜坡的 Z 与 E 比不用（原版轮廓分支优先），斜接缝流量比在 e_per_mm 中照乘（<see cref="ExtrusionMath.EPerMm"/>）。
/// Z 低于 0.1 mm 时照原版中止。不带偏移的路径落回层顶由原有空驶完成。
/// </summary>
internal sealed partial class GcodeWriter
{
    /// <summary>原版 "very low z" 的下限 0.1 mm。</summary>
    private const long ContourMinZNm = 100_000;

    /// <summary>挤出下限的容差 100 nm。</summary>
    private const long ExtrudeFloorTolNm = 100;

    /// <summary>正在按段写出的路径所在层的层顶（<see cref="ExtrudeTo"/> 求轮廓 Z 用）。</summary>
    private long _contourTopNm;

    /// <summary>本层写过 Z 抗锯齿路径（螺旋后处理的起点断言用，<see cref="SpiralVasePass.ProcessLayer"/>）。</summary>
    private bool _layerContoured;

    /// <summary>一段终点偏移为 <paramref name="dz"/> 的轮廓挤出：段终点 Z 与 E 系数（原版 extrusion_ratio = (h + Δ) / h；熨烫不缩放）。</summary>
    private static (long? Z, double EFactor) ContourStep(long dz, long heightNm, ExtrusionRole role, long topNm, MotionState m)
    {
        long z = topNm + dz;
        if (z < ContourMinZNm)
        {
            throw new InvalidOperationException("GCode: very low z (" + z + " nm, D-ZAA-001 step 3)");
        }

        // 轮廓 Z 可低于首层（熨烫下压 h + 0.1 mm），下限由上面的 0.1 mm 管：写出器挤出下限随之降到它。
        m.ExtrudeFloorNm = Math.Min(m.ExtrudeFloorNm, ContourMinZNm - ExtrudeFloorTolNm);

        double ratio = role == ExtrusionRole.Ironing ? 1.0 : (heightNm + (double)dz) / heightNm;
        return (z, ratio);
    }

    /// <summary>
    /// 轮廓段的长度（mm）：三维长度，Z 差为两端偏移之差〔原版 Line3::length()，E 与小面积流量补偿都按它〕。
    /// 零 XY 的段（接点重复，原版是两条路径之间的定位）为 0，不出料。
    /// </summary>
    private static double ContourLengthMm(Point2 a, Point2 b, long dzA, long dzB)
    {
        if (a.X == b.X && a.Y == b.Y)
        {
            return 0;
        }

        double xy = ExtrusionMath.XyLengthMm(a, b);
        double dz = (dzB - dzA) / 1e6;
        return Math.Sqrt((xy * xy) + (dz * dz));
    }

    /// <summary>轮廓路径首点的 Z 未到时写纯 Z 移动（F 取 <c>travel_speed_z</c>，为 0 时取空驶速度；原版强制 <c>travel_to_z</c>）。返回是否写了。</summary>
    private bool ContourZMove(long z)
    {
        _layerContoured = true;
        if (_m.Z == z)
        {
            return false;
        }

        if (z < ContourMinZNm)
        {
            throw new InvalidOperationException("GCode: very low z (" + z + " nm, D-ZAA-001 step 3)");
        }

        double feed = SpeedPlanner.FeedMmPerMin(_s.TravelSpeedZ > 0 ? _s.TravelSpeedZ : SpeedPlanner.TravelSpeed(false, _s));
        bool written = _m.TryZ(_buf, z, feed, out int n);
        Emit(written, n, _s.GcodeComments ? "set Z for contouring" : null);
        return written;
    }

    /// <summary>路径写出后的已打印最高点：层顶，轮廓路径再加正的最大偏移（顶面可高出层顶 <c>zaa_min_z</c>）。</summary>
    private static long WrittenTop(ExtrusionPath p, long topNm)
    {
        if (p.ContourZNm is not { } dz)
        {
            return topNm;
        }

        long max = 0;
        foreach (long d in dz)
        {
            max = Math.Max(max, d);
        }

        return topNm + max;
    }

    /// <summary>按段写出时各段的逐点偏移（与段点一一对应；闭合路径回到首点用首点的值）；非轮廓路径为 null。</summary>
    private static long[]? PieceDz(ExtrusionPath p, int start, int end)
    {
        if (p.ContourZNm is not { } dz)
        {
            return null;
        }

        var r = new long[end - start + 2];
        for (int i = start; i <= end + 1; i++)
        {
            r[i - start] = dz[i % dz.Length];
        }

        return r;
    }

    /// <summary>变速写出点（<see cref="OnWrittenSegments"/>）的偏移：原路径点取其值，插入的变速点按 XY 位置在所在段两端之间线性插值（原版 ProcessedPoint 为三维点）。</summary>
    private static long[]? WrittenDz(OverhangPiece piece, Point2[] at, bool[] split)
    {
        if (piece.Dz is not { } dz)
        {
            return null;
        }

        Point2[] pts = piece.Points;
        var r = new long[at.Length];
        int j = 0;
        for (int i = 0; i < at.Length; i++)
        {
            if (!split[i] && j < pts.Length)
            {
                r[i] = dz[j];
                j++;
                continue;
            }

            int a = Math.Max(0, j - 1), b = Math.Min(pts.Length - 1, j);
            double len = Length(pts[a], pts[b]);
            double f = len > 0 ? Math.Clamp(Length(pts[a], at[i]) / len, 0, 1) : 0;
            r[i] = dz[a] + (long)Mixed.CText.RoundHalfAway((dz[b] - dz[a]) * f);
        }

        return r;
    }
}
