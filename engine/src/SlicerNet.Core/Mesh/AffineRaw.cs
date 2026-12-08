using System;

namespace SlicerNet.Core.Mesh;

/// <summary>
/// 3MF ST_Matrix3D 的 12 个 binary64 原值，按文件顺序 m00 m01 m02 m10 m11 m12 m20 m21 m22 m30 m31 m32
/// （行向量约定，第 4 行为平移）。不做任何运算。
/// </summary>
public readonly record struct AffineRaw(
    double M00, double M01, double M02,
    double M10, double M11, double M12,
    double M20, double M21, double M22,
    double M30, double M31, double M32)
{
    public static AffineRaw Identity { get; } = new(1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0);

    /// <summary>由 12 个原值（文件顺序）构造。</summary>
    public static AffineRaw FromSpan(ReadOnlySpan<double> m)
    {
        if (m.Length != 12)
        {
            throw new ArgumentException("ST_Matrix3D needs exactly 12 values", nameof(m));
        }

        return new AffineRaw(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11]);
    }

    /// <summary>换算为列向量约定的 3×4 矩阵 A = Mᵀ 的前三行（a_ij = m_ji；纯重排）。</summary>
    public Affine34 ToColumnForm() => new(
        M00, M10, M20, M30,
        M01, M11, M21, M31,
        M02, M12, M22, M32);
}

/// <summary>列向量约定的 3×4 仿射矩阵：x′ = a00·x + a01·y + a02·z + a03，余同。</summary>
public readonly record struct Affine34(
    double A00, double A01, double A02, double A03,
    double A10, double A11, double A12, double A13,
    double A20, double A21, double A22, double A23)
{
    public static Affine34 Identity { get; } = new(1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0);

    /// <summary>是否恰为单位阵（快速路径判定）。</summary>
    public bool IsIdentity =>
        A00 == 1 && A01 == 0 && A02 == 0 && A03 == 0
        && A10 == 0 && A11 == 1 && A12 == 0 && A13 == 0
        && A20 == 0 && A21 == 0 && A22 == 1 && A23 == 0;

    /// <summary>12 个分量都有限。</summary>
    public bool IsFinite =>
        double.IsFinite(A00) && double.IsFinite(A01) && double.IsFinite(A02) && double.IsFinite(A03)
        && double.IsFinite(A10) && double.IsFinite(A11) && double.IsFinite(A12) && double.IsFinite(A13)
        && double.IsFinite(A20) && double.IsFinite(A21) && double.IsFinite(A22) && double.IsFinite(A23);

    /// <summary>
    /// P·A，按固定括号顺序：线性部分 ((p_i0·a_0k + p_i1·a_1k) + p_i2·a_2k)，
    /// 平移部分 (((p_i0·a_03 + p_i1·a_13) + p_i2·a_23) + p_i3)。不显式使用 FMA。
    /// </summary>
    public Affine34 Then(Affine34 a) => new(
        Lin(A00, A01, A02, a.A00, a.A10, a.A20), Lin(A00, A01, A02, a.A01, a.A11, a.A21), Lin(A00, A01, A02, a.A02, a.A12, a.A22), Tr(A00, A01, A02, A03, a),
        Lin(A10, A11, A12, a.A00, a.A10, a.A20), Lin(A10, A11, A12, a.A01, a.A11, a.A21), Lin(A10, A11, A12, a.A02, a.A12, a.A22), Tr(A10, A11, A12, A13, a),
        Lin(A20, A21, A22, a.A00, a.A10, a.A20), Lin(A20, A21, A22, a.A01, a.A11, a.A21), Lin(A20, A21, A22, a.A02, a.A12, a.A22), Tr(A20, A21, A22, A23, a));

    /// <summary>施加：w_x = ((m00·x + m01·y) + m02·z) + m03，余同。</summary>
    public (double X, double Y, double Z) Apply(double x, double y, double z) => (
        (((A00 * x) + (A01 * y)) + (A02 * z)) + A03,
        (((A10 * x) + (A11 * y)) + (A12 * z)) + A13,
        (((A20 * x) + (A21 * y)) + (A22 * z)) + A23);

    private static double Lin(double p0, double p1, double p2, double a0k, double a1k, double a2k) =>
        ((p0 * a0k) + (p1 * a1k)) + (p2 * a2k);

    private static double Tr(double p0, double p1, double p2, double p3, Affine34 a) =>
        (((p0 * a.A03) + (p1 * a.A13)) + (p2 * a.A23)) + p3;
}
