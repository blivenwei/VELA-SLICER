using System;

namespace SlicerNet.Core.Session;

internal static partial class DecalSolid
{
    /// <summary>
    /// 自检自交项的豁免。零件是沿 d 的柱体：每个覆盖三角形 t 拉出一个三棱柱，相邻三角形之间的侧壁成对抵消，零件的环绕数等于包含该点的三棱柱个数。
    /// t 在沿 d 的投影里正向、且三个顶点处顶不低于底时它的三棱柱内为 1、外为 0，于是全零件环绕数 ≥ 0，按非零规则切片得到的就是这些三棱柱的并，与网格是否自交无关。
    /// 因此单精度网格里相交的一对面，来自不同的覆盖三角形、且两者 binary64 下投影都正向（或退化，面积在 <see cref="CoverLayers.Degenerate"/> 以下）时不算自交；
    /// 同一覆盖三角形的面互相相交、来自投影翻转的覆盖三角形，照旧算。
    /// </summary>
    internal sealed class CoverLayers
    {
        /// <summary>
        /// 退化门槛（mm²，物体坐标）：覆盖三角形的两倍面积 |n| 不超过它即视为退化。按面积而不按形状：翻转的细三角形即使很扁，环绕数变负的截面也只有它的投影面积，
        /// 门槛对应的 5e-13 mm² 远在切片精度以下。
        /// </summary>
        internal const double Degenerate = 1e-12;

        private readonly double[] xyz;
        private readonly int[] tri;
        private readonly int[] owner;
        private readonly int[] origin;
        private readonly DecalVec d;
        private readonly DecalVec e1;
        private readonly DecalVec e2;

        /// <param name="xyz">binary64 实体顶点（<see cref="PartMesh.Solid"/>：覆盖顶点 i 的顶点为 i、底点为 i + n，n 为顶点数的一半）。</param>
        /// <param name="tri">binary64 实体三角形；前若干个即覆盖三角形（顶皮，原绕向）。</param>
        /// <param name="owner">binary64 实体每个面所属的覆盖三角形（<see cref="PartMesh.Solid"/>）。</param>
        /// <param name="origin">单精度网格每个面来自的 binary64 实体面（<see cref="Collapse(double[], int[], out int[], out int[], System.Threading.CancellationToken)"/>）。</param>
        /// <param name="dir">柱体方向 d。</param>
        public CoverLayers(double[] xyz, int[] tri, int[] owner, int[] origin, DecalVec dir)
        {
            this.xyz = xyz;
            this.tri = tri;
            this.owner = owner;
            this.origin = origin;
            d = dir * (1 / dir.Norm());
            double ax = Math.Abs(d.X), ay = Math.Abs(d.Y), az = Math.Abs(d.Z);
            DecalVec axis = ax <= ay && ax <= az ? new DecalVec(1, 0, 0) : ay <= az ? new DecalVec(0, 1, 0) : new DecalVec(0, 0, 1);
            DecalVec u = d.Cross(axis);
            e1 = u * (1 / u.Norm());
            e2 = d.Cross(e1); // e1 × e2 = d：沿 d 看正向（n·d > 0）的面投影面积为正
        }

        /// <summary>
        /// 单精度网格的面 f、g 的相交不算自交：两者来自不同的覆盖三角形、且两个三角形都不会让环绕数变负（<see cref="Harmless"/>）；或来自同一个三维退化的覆盖三角形（<see cref="Flat"/>）。
        /// </summary>
        public bool Excused(int f, int g)
        {
            int a = owner[origin[f]], b = owner[origin[g]];
            return a == b ? Flat(a) : Harmless(a) && Harmless(b);
        }

        /// <summary>
        /// 覆盖三角形 t 的三棱柱不会让环绕数变负：沿 d 投影正向且三个顶点处顶不低于底，或退化（两倍面积 |n| ≤ <see cref="Degenerate"/>：
        /// 环绕数至多在不超过其面积的截面上受影响）。
        /// </summary>
        private bool Harmless(int t) => (Positive(t) && Upright(t)) || Flat(t);

        /// <summary>覆盖三角形 t 的三个顶点处，顶点减底点沿 d 的分量 ≥ 0。</summary>
        private bool Upright(int t)
        {
            int n = xyz.Length / 6;
            for (int j = 0; j < 3; j++)
            {
                int v = tri[(3 * t) + j];
                if (!((P(v) - P(v + n)).Dot(d) >= 0))
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>覆盖三角形 t 退化（见 <see cref="Degenerate"/>）：它的三棱柱截面不超过门槛，自身的面互相相交也无害。</summary>
        private bool Flat(int t)
        {
            DecalVec a = P(tri[3 * t]), b = P(tri[(3 * t) + 1]), c = P(tri[(3 * t) + 2]);
            return (b - a).Cross(c - a).Norm() <= Degenerate;
        }

        private DecalVec P(int v) => new(xyz[3 * v], xyz[(3 * v) + 1], xyz[(3 * v) + 2]);

        private bool Positive(int t)
        {
            (double ax, double ay) = At(tri[3 * t]);
            (double bx, double by) = At(tri[(3 * t) + 1]);
            (double cx, double cy) = At(tri[(3 * t) + 2]);
            return (((bx - ax) * (cy - ay)) - ((by - ay) * (cx - ax))) > 0;
        }

        private (double U, double V) At(int v)
        {
            var p = new DecalVec(xyz[3 * v], xyz[(3 * v) + 1], xyz[(3 * v) + 2]);
            return (p.Dot(e1), p.Dot(e2));
        }
    }
}
