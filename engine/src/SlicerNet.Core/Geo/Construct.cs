using System;
using System.Diagnostics;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Geo;

/// <summary>几何构造：结果吸附到 1 nm 格。</summary>
public static class Construct
{
    /// <summary>
    /// 两条内部交叉的线段的交点，逐分量按 <see cref="Rounding.HalfUp"/> 取整。
    /// 前置条件：<see cref="Predicates.ClassifySegments"/> 为 ProperCross（调试断言）。
    /// 位宽：分子 &lt; 2^98，分母 &lt; 2^65。
    /// </summary>
    public static Point2 Intersection(Point2 a0, Point2 a1, Point2 b0, Point2 b1)
    {
        Debug.Assert(Predicates.ClassifySegments(a0, a1, b0, b1) == SegmentRelation.ProperCross, "segments must cross properly");

        long dax = a1.X - a0.X;
        long day = a1.Y - a0.Y;
        long dbx = b1.X - b0.X;
        long dby = b1.Y - b0.Y;
        long wx = b0.X - a0.X;
        long wy = b0.Y - a0.Y;

        // t = (w × db) / (da × db)，交点 = a0 + t · da。
        Int128 den = Math.BigMul(dax, dby) - Math.BigMul(day, dbx);
        Int128 num = Math.BigMul(wx, dby) - Math.BigMul(wy, dbx);

        Int128 x = Rounding.HalfUp(((Int128)a0.X * den) + ((Int128)dax * num), den);
        Int128 y = Rounding.HalfUp(((Int128)a0.Y * den) + ((Int128)day * num), den);
        return new Point2((long)x, (long)y);
    }
}
