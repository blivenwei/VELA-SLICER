using System;
using SlicerNet.Core.Paint;

namespace SlicerNet.Core.Session;

/// <summary>三维向量（binary64），贴花放置用。</summary>
public readonly record struct DecalVec(double X, double Y, double Z)
{
    /// <summary>点积（Eigen 定长 3 的树形归约 x0·y0 + (x1·y1 + x2·y2)）。</summary>
    public double Dot(DecalVec b) => (X * b.X) + ((Y * b.Y) + (Z * b.Z));

    /// <summary>叉积。</summary>
    public DecalVec Cross(DecalVec b) => new((Y * b.Z) - (Z * b.Y), (Z * b.X) - (X * b.Z), (X * b.Y) - (Y * b.X));

    /// <summary>模长。</summary>
    public double Norm() => Math.Sqrt(Dot(this));

    /// <summary>单位化（Eigen normalized：除以模长；模长为零时原样）。</summary>
    public DecalVec Normalized()
    {
        double n2 = Dot(this);
        if (!(n2 > 0))
        {
            return this;
        }

        double n = Math.Sqrt(n2);
        return new DecalVec(X / n, Y / n, Z / n);
    }

    public static DecalVec operator +(DecalVec a, DecalVec b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

    public static DecalVec operator -(DecalVec a, DecalVec b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

    public static DecalVec operator *(DecalVec a, double s) => new(a.X * s, a.Y * s, a.Z * s);

    public static DecalVec operator -(DecalVec a) => new(-a.X, -a.Y, -a.Z);

    internal bool IsFinite => double.IsFinite(X) && double.IsFinite(Y) && double.IsFinite(Z);

    internal DecalVec PositiveZeros => new(Pz(X), Pz(Y), Pz(Z));

    internal static double Pz(double v) => v == 0 ? 0 : v;
}

/// <summary>
/// 投影放置（D-DCL-002 3.1，字段为 Neotko <c>PaintDecal</c> 的子集〔Neotko Model.hpp 487–499〕）：卡片中心（物体坐标 mm）、由表面指向眼的单位向量、
/// 与之正交的单位向量（图形 +y）、平行 / 透视、眼距（透视 &gt; 0，平行为 0）、图形坐标 → 卡片平面的 2×2（行主序）与卡片平面内的偏移。
/// 存的是规整值（<see cref="Normalize"/>）。
/// </summary>
public sealed record DecalProjection(
    DecalVec Centre,
    DecalVec Dir,
    DecalVec Up,
    bool Perspective,
    double EyeDistance,
    double L00,
    double L01,
    double L10,
    double L11,
    double OffX,
    double OffY)
{
    /// <summary>入口规整：<c>Dir ← Dir/|Dir|</c>；<c>Up ← 正交化(Up − (Up·Dir)Dir) 后归一</c>；全部字段 −0 记 +0。不合时 null，<paramref name="error"/> 为原因。</summary>
    public static DecalProjection? Normalize(DecalProjection raw, out string? error)
    {
        ArgumentNullException.ThrowIfNull(raw);
        if ((error = Check(raw, raw.Dir.Norm(), Orthogonal(raw.Up, raw.Dir.Normalized()).Norm())) is not null)
        {
            return null;
        }

        DecalVec d = raw.Dir.Normalized();
        DecalVec u = Orthogonal(raw.Up, d).Normalized();
        return new DecalProjection(
            raw.Centre.PositiveZeros, d.PositiveZeros, u.PositiveZeros, raw.Perspective, DecalVec.Pz(raw.EyeDistance),
            DecalVec.Pz(raw.L00), DecalVec.Pz(raw.L01), DecalVec.Pz(raw.L10), DecalVec.Pz(raw.L11), DecalVec.Pz(raw.OffX), DecalVec.Pz(raw.OffY));
    }

    /// <summary>读回校验：同入口规整的拒绝条件，不再规整。合格为 null。</summary>
    public static string? Validate(DecalProjection p)
    {
        ArgumentNullException.ThrowIfNull(p);
        return Check(p, p.Dir.Norm(), Orthogonal(p.Up, p.Dir.Normalized()).Norm());
    }

    private static DecalVec Orthogonal(DecalVec up, DecalVec d) => up - (d * up.Dot(d));

    private static string? Check(DecalProjection p, double dirNorm, double upNorm)
    {
        if (!p.Centre.IsFinite || !p.Dir.IsFinite || !p.Up.IsFinite || !double.IsFinite(p.EyeDistance) || !double.IsFinite(p.L00) || !double.IsFinite(p.L01)
            || !double.IsFinite(p.L10) || !double.IsFinite(p.L11) || !double.IsFinite(p.OffX) || !double.IsFinite(p.OffY))
        {
            return "Decal placement values must be finite.";
        }

        if (!(dirNorm >= 1e-9) || !(upNorm >= 1e-9))
        {
            return "Decal placement needs a direction and an up vector that is not parallel to it.";
        }

        if (!(Math.Abs((p.L00 * p.L11) - (p.L01 * p.L10)) >= 1e-12))
        {
            return "Decal placement scale matrix must be invertible.";
        }

        if (p.Perspective ? !(p.EyeDistance > 0) : p.EyeDistance != 0)
        {
            return "Decal placement eyeDistance must be positive for perspective and 0 for parallel projection.";
        }

        return null;
    }

    /// <summary>
    /// 眼（物体坐标）：透视为 c + d·e，平行为沿 d 的远点 c + d·1e5〔Neotko Model.cpp 4405–4410 <c>eye_object</c>〕。
    /// </summary>
    public DecalVec Eye()
    {
        DecalVec d = Dir.Normalized();
        return Centre + (d * (Perspective && EyeDistance > 0 ? EyeDistance : 1e5));
    }

    /// <summary>
    /// 物体坐标 → 图形坐标的射影（〔Neotko Model.cpp 4297–4337 <c>object_to_svg</c>〕，去掉 warp）：卡片标架 r = u × d、u、前向 f = −d；
    /// 平行 U = r·(p − c)、V = u·(p − c)、W = 1；透视 E = c + d·e，U = e·r·(p − E)、V = e·u·(p − E)、W = f·(p − E)；
    /// 图形 = L⁻¹((U, V)/W − off)。同时给出卡片平面的行 (U, V, W)（毫米，4.2 的分离判断用）。
    /// </summary>
    internal DecalFrame ObjectToSvg()
    {
        DecalVec c = Centre;
        DecalVec d = Dir.Normalized();
        DecalVec u = Up.Normalized();
        DecalVec r = u.Cross(d).Normalized();
        DecalVec f = -d;

        double[] rU, rV, rW;
        if (Perspective && EyeDistance > 0)
        {
            DecalVec eye = c + (d * EyeDistance);
            double e = EyeDistance;
            DecalVec re = r * e, ue = u * e;
            rU = [re.X, re.Y, re.Z, -e * r.Dot(eye)];
            rV = [ue.X, ue.Y, ue.Z, -e * u.Dot(eye)];
            rW = [f.X, f.Y, f.Z, -f.Dot(eye)];
        }
        else
        {
            rU = [r.X, r.Y, r.Z, -r.Dot(c)];
            rV = [u.X, u.Y, u.Z, -u.Dot(c)];
            rW = [0, 0, 0, 1];
        }

        // Eigen 2×2 逆：(1/det)·[[d, −b], [−c, a]]。
        double det = (L00 * L11) - (L01 * L10);
        double inv00 = L11 / det, inv01 = -L01 / det, inv10 = -L10 / det, inv11 = L00 / det;
        double iox = (inv00 * OffX) + (inv01 * OffY);
        double ioy = (inv10 * OffX) + (inv11 * OffY);
        var m0 = new double[4];
        var m1 = new double[4];
        for (int k = 0; k < 4; k++)
        {
            m0[k] = ((inv00 * rU[k]) + (inv01 * rV[k])) - (iox * rW[k]);
            m1[k] = ((inv10 * rU[k]) + (inv11 * rV[k])) - (ioy * rW[k]);
        }

        return new DecalFrame(m0, m1, rW, rU, rV, d, Eye(), Perspective && EyeDistance > 0);
    }
}
