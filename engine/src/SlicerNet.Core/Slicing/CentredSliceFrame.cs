using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Slicing;

/// <summary>
/// 原版的居中 float 顶点切片坐标系。只在 P0 / P1 内：P0 给每个零件的规范化网格挂上本坐标系，
/// P1 平面切片的交点 XY 按原版公式在本坐标系里求，再加整数平移 <see cref="ShiftX"/> / <see cref="ShiftY"/> 回到任务坐标（精确）。
/// 顶点是否在切片平面上、边是否穿过平面仍按本引擎的整数 Z 判（拓扑不变）。
/// 〔照 Lix PrintObject.cpp、Print.hpp、PrintApply.cpp、PrintObjectSlice.cpp、TriangleMeshSlicer.cpp〕
/// 不能建本坐标系的零件（非毫米网格、STL 落床平移的实例、无模型的切片场景）仍按本引擎的整数交点切片。
/// </summary>
internal sealed class CentredSliceFrame
{
    private CentredSliceFrame(float[] x, float[] y, float[] z, int[] ids, long shiftX, long shiftY, long zBaseNm, long sizeX, long sizeY)
    {
        SizeX = sizeX;
        SizeY = sizeY;
        X = x;
        Y = y;
        Z = z;
        Ids = ids;
        ShiftX = shiftX;
        ShiftY = shiftY;
        ZBaseNm = zBaseNm;
    }

    /// <summary>各（规范化后）顶点在居中坐标系的 float 坐标：X、Y 为 nm，Z 为 mm（原版只放大 XY）。</summary>
    public float[] X { get; }

    public float[] Y { get; }

    public float[] Z { get; }

    /// <summary>各顶点在原版网格里的下标（取文件顶点序号；原版边按下标小者为 a）。</summary>
    public int[] Ids { get; }

    /// <summary>居中坐标 → 任务坐标的整数平移（nm）：原版实例平移截断 + 居中偏移 + 本引擎任务平移。</summary>
    public long ShiftX { get; }

    public long ShiftY { get; }

    /// <summary>任务 Z 与原版物体坐标 Z 之差（nm）：切片平面 h 的原版值为 (float)((h − ZBaseNm) / 10⁶)。</summary>
    public long ZBaseNm { get; }

    /// <summary>原版 m_size 的 XY 分量（nm，向零截断）：物体在本实例转角下的原始包围盒尺寸；物体包围盒 = ±m_size / 2。</summary>
    public long SizeX { get; }

    public long SizeY { get; }

    private static long NewScale(double mm) => (long)(mm / 0.000001);

    /// <summary>
    /// 一个实例的居中偏移（nm，原版 m_center_offset）〔照 Lix PrintObject.cpp、Model.cpp raw_bounding_box〕：本物体全部模型零件的 float 顶点（升为 double）经第 1
    /// 个实例的"实例矩阵去掉平移 × 体积矩阵"后的包围盒中心；
    /// 本实例绕 Z 转角与第 1 个实例不同（差超过 EPSILON = 10⁻⁴）时按转角差旋转；向零截断。只支持毫米单位的网格；其余返回 null（该实例不建本坐标系）。
    /// 尺寸（m_size）同样只取第 1 个实例的矩阵、只补 Z 转角：原版缩放不同的实例虽分成不同 PrintObject，构造时仍读 instances.front() 的去平移矩阵，照原版不按本实例缩放。
    /// </summary>
    internal static (long X, long Y, long SizeX, long SizeY)? CenterOffset(ModelObject obj, Instance inst)
    {
        Instance first = obj.Instances[0];
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (Part part in obj.Parts)
        {
            if (part.Kind != PartKind.Printable)
            {
                continue;
            }

            if (part.Mesh.NmPerUnit != 1_000_000)
            {
                return null;
            }

            (double[] m, _, _) = ObjectTrafo(obj, part, first);

            ReadOnlySpan<double> c = part.Mesh.Coordinates;
            foreach (int v in UsedVertices(part))
            {
                double x = (float)c[3 * v], y = (float)c[(3 * v) + 1], z = (float)c[(3 * v) + 2];
                double wx = (m[0] * x) + (m[1] * y) + (m[2] * z) + m[3];
                double wy = (m[4] * x) + (m[5] * y) + (m[6] * z) + m[7];
                minX = Math.Min(minX, wx);
                maxX = Math.Max(maxX, wx);
                minY = Math.Min(minY, wy);
                maxY = Math.Max(maxY, wy);
            }
        }

        if (!double.IsFinite(minX))
        {
            return null;
        }

        double cx = (minX + maxX) / 2, cy = (minY + maxY) / 2;
        double sx = maxX - minX, sy = maxY - minY;
        double zDiff = Math.IEEERemainder(InstanceAngle(obj, inst) - InstanceAngle(obj, first), 2 * Math.PI);
        if (Math.Abs(zDiff) > 1e-4)
        {
            (double sin, double cos) = Math.SinCos(zDiff);
            (cx, cy) = ((cos * cx) - (sin * cy), (sin * cx) + (cos * cy));

            // bbox.transformed(z_rot)：四个 XY 角点旋转后的包围盒。
            double rMinX = double.PositiveInfinity, rMinY = double.PositiveInfinity, rMaxX = double.NegativeInfinity, rMaxY = double.NegativeInfinity;
            foreach ((double px, double py) in new[] { (minX, minY), (maxX, minY), (minX, maxY), (maxX, maxY) })
            {
                double qx = (cos * px) - (sin * py), qy = (sin * px) + (cos * py);
                rMinX = Math.Min(rMinX, qx);
                rMaxX = Math.Max(rMaxX, qx);
                rMinY = Math.Min(rMinY, qy);
                rMaxY = Math.Max(rMaxY, qy);
            }

            (sx, sy) = (rMaxX - rMinX, rMaxY - rMinY);
        }

        return (NewScale(cx), NewScale(cy), (long)(sx * (1.0 / 0.000001)), (long)(sy * (1.0 / 0.000001)));
    }

    /// <summary>
    /// 实例包围盒中心（mm，世界坐标）〔照 Lix Model.cpp instance_bounding_box(instance, false)，GCode.cpp 取其 XY 中心写 EXCLUDE_OBJECT_DEFINE 的 CENTER〕：
    /// 模型零件 float 顶点升 double，经"实例矩阵 × 体积矩阵"后并包围盒。只支持毫米单位的网格；其余返回 null。
    /// </summary>
    internal static (double X, double Y)? InstanceCenterMm(ModelObject obj, Instance inst)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (Part part in obj.Parts)
        {
            if (part.Kind != PartKind.Printable)
            {
                continue;
            }

            if (part.Mesh.NmPerUnit != 1_000_000)
            {
                return null;
            }

            double[] m = Compose(part.PlacementChain(inst), zeroInstanceTranslation: false, zeroZ: false);
            ReadOnlySpan<double> c = part.Mesh.Coordinates;
            foreach (int v in UsedVertices(part))
            {
                double x = (float)c[3 * v], y = (float)c[(3 * v) + 1], z = (float)c[(3 * v) + 2];
                double wx = (m[0] * x) + (m[1] * y) + (m[2] * z) + m[3];
                double wy = (m[4] * x) + (m[5] * y) + (m[6] * z) + m[7];
                minX = Math.Min(minX, wx);
                maxX = Math.Max(maxX, wx);
                minY = Math.Min(minY, wy);
                maxY = Math.Max(maxY, wy);
            }
        }

        return double.IsFinite(minX) ? ((minX + maxX) / 2, (minY + maxY) / 2) : null;
    }

    /// <summary>
    /// 实例绕 Z 的转角（原版 rotation_diff_z 只看实例自身的旋转）：实例矩阵 X 轴像的方位角。
    /// 只取实例矩阵（链首），不含体积矩阵，零件绕 X / Y 的倾斜不影响；差值规范到 [−π, π] 后再与 EPSILON 比较。
    /// </summary>
    private static double InstanceAngle(ModelObject obj, Instance inst)
    {
        AffineRaw a = obj.Parts[0].PlacementChain(inst)[0];
        return Math.Atan2(a.M01, a.M00);
    }

    /// <summary>
    /// 给一个零件的规范化网格建坐标系。<paramref name="origins"/> 为规范化后各顶点的文件顶点序号；<paramref name="taskShift"/> 为本零件放置后
    /// 施加的全部整数平移（盘原点、任务平移）。
    /// </summary>
    internal static CentredSliceFrame Build(ModelObject obj, Part part, Instance inst, (long X, long Y, long SizeX, long SizeY) center, int[] origins, Point3 taskShift)
    {
        (double[] m, double tx, double ty) = ObjectTrafo(obj, part, inst);
        double cx = center.X * 0.000001, cy = center.Y * 0.000001;
        m[3] -= cx;                                  // pretranslate(−c)：只加到平移列
        m[7] -= cy;
        const double S = 1.0 / 0.000001;
        var f = new float[12];
        for (int k = 0; k < 4; k++)
        {
            f[k] = (float)(m[k] * S);                // prescale(s, s, 1)：前两行乘 s，再整体转 float
            f[4 + k] = (float)(m[4 + k] * S);
            f[8 + k] = (float)m[8 + k];
        }

        ReadOnlySpan<double> c = part.Mesh.Coordinates;
        var xs = new float[origins.Length];
        var ys = new float[origins.Length];
        var zs = new float[origins.Length];
        for (int i = 0; i < origins.Length; i++)
        {
            int v = origins[i];
            float x = (float)c[3 * v], y = (float)c[(3 * v) + 1], z = (float)c[(3 * v) + 2];
            xs[i] = Row(f, 0, x, y, z);
            ys[i] = Row(f, 4, x, y, z);
            zs[i] = Row(f, 8, x, y, z);
        }

        long sx = NewScale(tx) + center.X + taskShift.X;
        long sy = NewScale(ty) + center.Y + taskShift.Y;
        return new CentredSliceFrame(xs, ys, zs, (int[])origins.Clone(), sx, sy, taskShift.Z, center.SizeX, center.SizeY);
    }

    /// <summary>实例放置后施加的全部整数平移：盘原点平移与任务平移。</summary>
    internal static Point3 TaskShift(Instance inst, Point3 offset) =>
        inst.PlateShiftNm is Point3 ps ? new Point3(offset.X + ps.X, offset.Y + ps.Y, offset.Z + ps.Z) : offset;

    /// <summary>实例坐标系的整数平移去掉居中偏移（<see cref="ShiftX"/> − 居中偏移）：居中偏移相同的两个实例，两者之差即坐标系的平移差。</summary>
    internal static (long X, long Y) InstanceShift(ModelObject obj, Instance inst, Point3 taskShift)
    {
        (_, double tx, double ty) = ObjectTrafo(obj, obj.Parts[0], inst);
        return (NewScale(tx) + taskShift.X, NewScale(ty) + taskShift.Y);
    }

    /// <summary>
    /// 零件的原版物体矩阵（去掉实例 XY 平移、保留 Z 平移）与实例的 XY 平移（mm）。只有一个体积的物体照原版读入时的改正：
    /// 实例平移取"实例 × 体积"的平移，体积平移清零〔照 Lix bbs_3mf.cpp〕，所以矩阵 = 整链合成去掉 XY 平移。
    /// 多体积物体：实例平移取构建项的平移，体积矩阵取组件链。
    /// </summary>
    private static (double[] M, double Tx, double Ty) ObjectTrafo(ModelObject obj, Part part, Instance inst)
    {
        AffineRaw[] chain = part.PlacementChain(inst);
        if (obj.Parts.Count == 1)
        {
            double[] full = Compose(chain, zeroInstanceTranslation: false, zeroZ: false);
            (double tx, double ty) = (full[3], full[7]);
            full[3] = 0;
            full[7] = 0;
            return (full, tx, ty);
        }

        return (Compose(chain, zeroInstanceTranslation: true, zeroZ: false), chain[0].M30, chain[0].M31);
    }

    /// <summary>Eigen 的 float 矩阵 × 向量：按列累加 (m0·x + m1·y) + m2·z，再加平移（不合并乘加）。</summary>
    private static float Row(float[] f, int r, float x, float y, float z)
    {
        float acc = f[r] * x;
        acc += f[r + 1] * y;
        acc += f[r + 2] * z;
        return acc + f[r + 3];
    }

    /// <summary>
    /// 链的 double 合成（行优先 3×4，列向量约定）：链首为实例矩阵，<paramref name="zeroInstanceTranslation"/> 时去掉其 XY 平移
    /// （照原版 PrintApply.cpp；<paramref name="zeroZ"/> 时连 Z 平移也去掉，即 get_matrix_no_offset）。
    /// </summary>
    private static double[] Compose(AffineRaw[] chain, bool zeroInstanceTranslation, bool zeroZ)
    {
        double[] acc = ToRows(chain[0]);
        if (zeroInstanceTranslation)
        {
            acc[3] = 0;
            acc[7] = 0;
            if (zeroZ)
            {
                acc[11] = 0;
            }
        }

        for (int j = 1; j < chain.Length; j++)
        {
            acc = Mul(acc, ToRows(chain[j]));
        }

        return acc;
    }

    private static double[] ToRows(AffineRaw a) =>
    [
        a.M00, a.M10, a.M20, a.M30,
        a.M01, a.M11, a.M21, a.M31,
        a.M02, a.M12, a.M22, a.M32,
    ];

    private static double[] Mul(double[] a, double[] b)
    {
        var r = new double[12];
        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j < 4; j++)
            {
                double s = (a[(4 * i) + 0] * b[j]) + (a[(4 * i) + 1] * b[4 + j]) + (a[(4 * i) + 2] * b[8 + j]);
                r[(4 * i) + j] = j == 3 ? s + a[(4 * i) + 3] : s;
            }
        }

        return r;
    }

    private static List<int> UsedVertices(Part part)
    {
        ReadOnlySpan<int> tris = part.Mesh.Triangles;
        int[] ordinals = part.Subset.Resolve(tris.Length / 3);
        var seen = new bool[part.Mesh.Coordinates.Length / 3];
        var list = new List<int>();
        foreach (int t in ordinals)
        {
            for (int k = 0; k < 3; k++)
            {
                int v = tris[(3 * t) + k];
                if (!seen[v])
                {
                    seen[v] = true;
                    list.Add(v);
                }
            }
        }

        return list;
    }

    /// <summary>
    /// 平面 <paramref name="h"/>（任务 Z，nm）上的交点（任务坐标）：原版 slice_facet 的一般情形——边按顶点下标排序（小者为 a），
    /// t = (z − b.z) / (a.z − b.z)（float 输入、double 运算），x = floor(b.x + (a.x − b.x)·t + 0.5)。t 不在 (0, 1) 内（float 里不穿过）时返回 null。
    /// </summary>
    internal Point2? Intersect(int p, int q, long h)
    {
        int a = p, b = q;
        if (Ids[a] > Ids[b])
        {
            (a, b) = (b, a);
        }

        float sz = (float)((h - ZBaseNm) / 1e6);
        double t = ((double)sz - Z[b]) / ((double)Z[a] - Z[b]);
        if (!(t > 0 && t < 1))
        {
            // 整数 Z 判为穿过、float 坐标里不穿过（端点或切面在 float 里重合，含 0/0）：原版此时不会走到这里（它按 float 分类），
            // 取原版的端点会把交点挪到边的另一端，所以交由调用方按整数交点求。
            return null;
        }

        long x = (long)Math.Floor(X[b] + ((double)X[a] - X[b]) * t + 0.5);
        long y = (long)Math.Floor(Y[b] + ((double)Y[a] - Y[b]) * t + 0.5);
        return new Point2(x + ShiftX, y + ShiftY);
    }

    /// <summary>平面上的顶点（原版把 float 赋给整数点，向零截断）。</summary>
    internal Point2 Vertex(int v) => new((long)X[v] + ShiftX, (long)Y[v] + ShiftY);
}
