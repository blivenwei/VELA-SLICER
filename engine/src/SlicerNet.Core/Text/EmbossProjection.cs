using System;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Text;

/// <summary>Vec3d。</summary>
internal readonly record struct Vec3d(double X, double Y, double Z);

internal interface IProject3d
{
    /// <summary>project：按投影方向移动点（正交投影沿方向平移，球面投影需用投影中心）。</summary>
    public Vec3d Project(Vec3d point);
}

/// <summary>二维点投到空间（平面、球面、柱面……）。</summary>
internal interface IProjection : IProject3d
{
    /// <summary>create_front_back：二维坐标 → (正面点, 背面点)。</summary>
    public (Vec3d Front, Vec3d Back) CreateFrontBack(Point2 p);

    /// <summary>反投影；<paramref name="depth"/> 非空时其第 0 个元素为原版 <c>double* depth</c> 所指的值（按原版只在部分实现中写入或缩放）。</summary>
    public (double X, double Y)? Unproject(Vec3d p, double[]? depth = null);
}

/// <summary>正面 z = 0，背面 z = depth〔Lix：Emboss.hpp、Emboss.cpp〕。</summary>
internal sealed class ProjectZ(double depth) : IProjection
{
    /// <summary>m_depth。</summary>
    public double Depth { get; set; } = depth;

    public (Vec3d Front, Vec3d Back) CreateFrontBack(Point2 p)
    {
        var front = new Vec3d(p.X, p.Y, 0.0);
        return (front, Project(front));
    }

    public Vec3d Project(Vec3d point) => point with { Z = Depth };

    public (double X, double Y)? Unproject(Vec3d p, double[]? depth = null) => (p.X, p.Y);
}

internal sealed class ProjectScale(IProjection core, double scale) : IProjection
{
    private readonly IProjection _core = core ?? throw new ArgumentNullException(nameof(core));

    public (Vec3d Front, Vec3d Back) CreateFrontBack(Point2 p)
    {
        (Vec3d f, Vec3d b) = _core.CreateFrontBack(p);
        return (Mul(f, scale), Mul(b, scale));
    }

    public Vec3d Project(Vec3d point) => _core.Project(point);

    public (double X, double Y)? Unproject(Vec3d p, double[]? depth = null)
    {
        (double X, double Y)? res = _core.Unproject(new Vec3d(p.X / scale, p.Y / scale, p.Z / scale), depth);
        if (depth is not null)
        {
            depth[0] *= scale;
        }

        return res;
    }

    private static Vec3d Mul(Vec3d v, double s) => new(v.X * s, v.Y * s, v.Z * s);
}

/// <summary>
/// 内层投影结果再经仿射变换 <c>m_tr</c>（列向量约定的 3×4 矩阵，即 Transform3d 的前三行）。
/// 施加按 Eigen 的 Transform × Vector3d：结果从平移开始，再加上线性部分乘积 (((a_i0·x + a_i1·y) + a_i2·z))。
/// </summary>
internal sealed class ProjectTransform : IProjection
{
    private readonly IProjection _core;
    private readonly Affine34 _tr;
    private readonly Affine34 _trInv;
    private readonly double _zScale;

    public ProjectTransform(IProjection core, Affine34 tr)
    {
        _core = core ?? throw new ArgumentNullException(nameof(core));
        _tr = tr;
        _trInv = Inverse(tr);
        _zScale = Math.Sqrt((tr.A02 * tr.A02) + (tr.A12 * tr.A12) + (tr.A22 * tr.A22));
    }

    public (Vec3d Front, Vec3d Back) CreateFrontBack(Point2 p)
    {
        (Vec3d front, Vec3d back) = _core.CreateFrontBack(p);
        return (Apply(_tr, front), Apply(_tr, back));
    }

    public Vec3d Project(Vec3d point) => _core.Project(point);

    public (double X, double Y)? Unproject(Vec3d p, double[]? depth = null)
    {
        (double X, double Y)? res = _core.Unproject(Apply(_trInv, p), depth);
        if (depth is not null)
        {
            depth[0] *= _zScale;
        }

        return res;
    }

    /// <summary>t_i + ((a_i0·x + a_i1·y) + a_i2·z)，求和次序同 Eigen。</summary>
    internal static Vec3d Apply(Affine34 m, Vec3d v) => new(
        m.A03 + (((m.A00 * v.X) + (m.A01 * v.Y)) + (m.A02 * v.Z)),
        m.A13 + (((m.A10 * v.X) + (m.A11 * v.Y)) + (m.A12 * v.Z)),
        m.A23 + (((m.A20 * v.X) + (m.A21 * v.Y)) + (m.A22 * v.Z)));

    /// <summary>线性部分按余子式求逆，平移 = −L⁻¹·t。</summary>
    internal static Affine34 Inverse(Affine34 m)
    {
        double c00 = (m.A11 * m.A22) - (m.A12 * m.A21);
        double c10 = (m.A12 * m.A20) - (m.A10 * m.A22);
        double c20 = (m.A10 * m.A21) - (m.A11 * m.A20);
        double det = (m.A00 * c00) + (m.A01 * c10) + (m.A02 * c20);
        double inv = 1.0 / det;
        double i00 = c00 * inv, i01 = ((m.A02 * m.A21) - (m.A01 * m.A22)) * inv, i02 = ((m.A01 * m.A12) - (m.A02 * m.A11)) * inv;
        double i10 = c10 * inv, i11 = ((m.A00 * m.A22) - (m.A02 * m.A20)) * inv, i12 = ((m.A02 * m.A10) - (m.A00 * m.A12)) * inv;
        double i20 = c20 * inv, i21 = ((m.A01 * m.A20) - (m.A00 * m.A21)) * inv, i22 = ((m.A00 * m.A11) - (m.A01 * m.A10)) * inv;
        double t0 = -((i00 * m.A03) + (i01 * m.A13) + (i02 * m.A23));
        double t1 = -((i10 * m.A03) + (i11 * m.A13) + (i12 * m.A23));
        double t2 = -((i20 * m.A03) + (i21 * m.A13) + (i22 * m.A23));
        return new Affine34(i00, i01, i02, t0, i10, i11, i12, t1, i20, i21, i22, t2);
    }
}

internal sealed class OrthoProject3d(Vec3d direction) : IProject3d
{
    /// <summary>m_direction。</summary>
    public Vec3d Direction { get; } = direction;

    public Vec3d Project(Vec3d point) => new(point.X + Direction.X, point.Y + Direction.Y, point.Z + Direction.Z);
}

/// <summary>
/// 二维点 (x, y, 0) 经仿射矩阵 <c>m_matrix</c> 到正面，背面再加 <c>m_direction</c>；反投影用矩阵逆。
/// 矩阵为 Transform3d 的前三行（列向量约定），施加同 <see cref="ProjectTransform.Apply"/>。
/// </summary>
internal sealed class OrthoProject : IProjection
{
    private readonly Affine34 _matrix;
    private readonly Affine34 _matrixInv;

    public OrthoProject(Affine34 matrix, Vec3d direction)
    {
        _matrix = matrix;
        Direction = direction;
        _matrixInv = ProjectTransform.Inverse(matrix);
    }

    /// <summary>m_direction。</summary>
    public Vec3d Direction { get; }

    public (Vec3d Front, Vec3d Back) CreateFrontBack(Point2 p)
    {
        var front = new Vec3d(p.X, p.Y, 0.0);
        Vec3d frontTr = ProjectTransform.Apply(_matrix, front);
        return (frontTr, Project(frontTr));
    }

    public Vec3d Project(Vec3d point) => new(point.X + Direction.X, point.Y + Direction.Y, point.Z + Direction.Z);

    public (double X, double Y)? Unproject(Vec3d p, double[]? depth = null)
    {
        Vec3d pp = ProjectTransform.Apply(_matrixInv, p);
        if (depth is not null)
        {
            depth[0] = pp.Z;
        }

        return (pp.X, pp.Y);
    }
}
