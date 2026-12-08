using System;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 斜接缝的写出〔Lix GCode.cpp〕：斜坡段与结束段沿本段累计长度插值 Z 比与 E 比，逐段写段终点的 Z；E 再乘 <c>scarf_joint_flow_ratio</c>。不写圆弧。
/// 空驶到斜坡起点照原版：不抬升时 XY 与 Z 合成一条斜线下降，抬升时最后一条 Z 直落起点 Z；首条定位、出口之后的空驶仍先到层顶，再在起点上方竖直下降（<see cref="DescendToSlope"/>）。
/// 自查（不满足即内部错误）：斜坡内 Z 不降；层顶 − 层厚 ≤ Z ≤ 层顶；竖直下降只在已到达起点 XY 之后。
/// </summary>
internal sealed partial class GcodeWriter
{
    /// <summary>正在写的斜坡段（null 为普通路径）与其累计长度。</summary>
    private ScarfSlope? _slope;
    private double _slopeTotalNm;
    private double _slopeAccNm;
    private long _slopeTopNm;
    private long _slopeLastZ;

    /// <summary>斜坡段起点的 Z（层顶 − 层厚 × (1 − 起始 Z 比)）；Z 抗锯齿路径为层顶 + 首点偏移（斜坡优先，同原版 travel_to 的 z）；普通路径为层顶。</summary>
    private static long StartZ(ExtrusionPath p, long layerTopNm) =>
        p.Slope is { } s ? s.ZNm(layerTopNm, s.ZBegin) : p.ContourZNm is { } dz ? layerTopNm + dz[0] : layerTopNm;

    /// <summary>已空驶到起点（XY = 起点、Z = 层顶）之后：斜坡段竖直落到起点 Z。</summary>
    private void DescendToSlope(ExtrusionPath p, OutputLayer layer, TaskTranslation t)
    {
        if (p.Slope is not { } s)
        {
            return;
        }

        long z = StartZ(p, layer.ZNm);
        CheckSlopeZ(z, layer.ZNm, s);
        if (_m.Z == z)
        {
            return;
        }

        Point2 bs = t.ToBed(p.Points[0]);
        if (_m.X is not long mx || _m.Y is not long my || WriteGrid.Round(mx) != WriteGrid.Round(bs.X) || WriteGrid.Round(my) != WriteGrid.Round(bs.Y))
        {
            throw new InvalidOperationException("scarf seam: Z descent before reaching the slope start XY (S-WAL-000 3.8.8 hardware check)");
        }

        Emit(_m.TryZ(_buf, z, null, out int zn), zn, _travelComment);
    }

    /// <summary>开始写一条路径的挤出段：记下斜坡与总长。</summary>
    private void BeginSlope(ExtrusionPath p, long layerTopNm)
    {
        _slope = p.Slope;
        if (_slope is null)
        {
            return;
        }

        ReadOnlySpan<Point2> pts = p.Points;
        double total = 0;
        for (int i = 1; i < pts.Length; i++)
        {
            total += Length(pts[i - 1], pts[i]);
        }

        _slopeTotalNm = total;
        _slopeAccNm = 0;
        _slopeTopNm = layerTopNm;
        _slopeLastZ = _slope.ZNm(layerTopNm, _slope.ZBegin);
    }

    private void EndSlope() => _slope = null;

    /// <summary>一段 a→b：斜坡段时返回段终点的 Z 与 E 比（原版 e_ratio；斜接缝流量比在 e_per_mm 中乘，<see cref="ExtrusionMath.EPerMm"/>），否则 (null, 1)。</summary>
    private (long? Z, double EFactor) SlopeStep(Point2 a, Point2 b)
    {
        if (_slope is not { } s)
        {
            return (null, 1.0);
        }

        _slopeAccNm += Length(a, b);
        double ratio = _slopeTotalNm > 0 ? Math.Min(1.0, _slopeAccNm / _slopeTotalNm) : 1.0;
        (double zr, double er) = s.At(ratio);
        long z = s.ZNm(_slopeTopNm, zr);
        CheckSlopeZ(z, _slopeTopNm, s);
        if (z < _slopeLastZ)
        {
            throw new InvalidOperationException("scarf seam: Z decreases inside a slope (S-WAL-000 3.8.8 hardware check)");
        }

        _slopeLastZ = z;
        return (z, er);
    }

    private static void CheckSlopeZ(long z, long layerTopNm, ScarfSlope s)
    {
        if (z > layerTopNm || z < layerTopNm - s.LayerThicknessNm)
        {
            throw new InvalidOperationException("scarf seam: Z " + z + " nm outside [layer top - thickness, layer top] (S-WAL-000 3.8.8 hardware check)");
        }
    }

    private static double Length(Point2 a, Point2 b)
    {
        double dx = b.X - (double)a.X, dy = b.Y - (double)a.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }
}
