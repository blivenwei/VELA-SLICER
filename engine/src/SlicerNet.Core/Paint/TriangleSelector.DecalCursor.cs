using System;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Paint;

/// <summary>贴花光标。</summary>
internal sealed partial class TriangleSelector
{
    /// <summary>三角形被看见的程度。</summary>
    internal enum TriangleSeen
    {
        All,
        Some,
        None,
    }

    /// <summary>
    /// 贴花的多边形集投影光标：网格点经零件变换到物体坐标、再按贴花的射影 M 投到图形坐标，与掩码（多个带孔环）比较；几何判定在前、遮挡射线在后。
    /// 凹且带孔：三顶点都在内不能证明整片在内。可见性：可细分的三角形要证明"全见 / 整片被挡"，否则算部分见（强制细分）；叶照四点采样。
    /// 背面剔除用基类（卡片轴向）。
    /// </summary>
    internal sealed class DecalCursor : SinglePointCursor
    {
        private readonly DecalFrame _frame;
        private readonly PolygonMask2D _mask;
        private readonly Affine34 _trafo;
        private readonly float _edgeLimitSqr;
        private readonly DecalOcclusion? _occlusion;
        private readonly DecalOcclusion.Scratch? _scratch;
        private readonly int _part;

        // 单项缓存：同一三角形接连问边相交与指针在内。
        private Vec3f _k1, _k2, _k3;
        private int _kSource = int.MinValue;
        private TriangleSeen _kSeen;

        /// <summary>
        /// 网格坐标的眼与卡片中心、贴花射影、掩码、网格 → 物体变换（零件变换）、当前边长下限（同 <see cref="SetEdgeLimit"/> 的值）、
        /// 遮挡网格与该零件在其中的序号（null 时可细分的三角形也按四点采样）。
        /// </summary>
        internal DecalCursor(Vec3f eyeMesh, Vec3f centreMesh, DecalFrame frame, PolygonMask2D mask, Affine34 trafo, float edgeLimit, DecalOcclusion? occlusion, int part)
            : base(centreMesh, eyeMesh, 1f, trafo, ClippingPlane.Inactive)
        {
            ArgumentNullException.ThrowIfNull(frame);
            ArgumentNullException.ThrowIfNull(mask);
            _frame = frame;
            _mask = mask;
            _trafo = trafo;
            _edgeLimitSqr = edgeLimit * edgeLimit;
            _occlusion = occlusion;
            _scratch = occlusion?.NewScratch();
            _part = part;
        }

        /// <inheritdoc/>
        internal override bool AllVerticesInsideImpliesWholeTriangleInside => false;

        // 网格点 → 图形坐标（单精度）：world = trafo·p（单精度）再按 binary64 投影；h.w ≤ 0 不可投影〔Neotko TriangleSelector.cpp 2561–2577〕。
        private bool ProjectToScreen(Vec3f meshPoint, out float x, out float y)
        {
            Vec3f w = Trafo.Apply(meshPoint);
            if (!_frame.Graphic(w.X, w.Y, w.Z, out double gx, out double gy))
            {
                x = y = 0f;
                return false;
            }

            x = (float)gx;
            y = (float)gy;
            return true;
        }

        /// <inheritdoc/>
        internal override bool IsMeshPointInside(Vec3f point)
        {
            if (!ProjectToScreen(point, out float x, out float y) || !_mask.Inside(x, y))
            {
                return false;
            }

            return IsMeshPointNotClipped(point) && IsPointSeen(point);
        }

        /// <inheritdoc/>
        internal override bool IsEdgeInsideCursor(in Triangle tr, Vertex[] vertices)
        {
            Span<float> px = stackalloc float[3];
            Span<float> py = stackalloc float[3];
            Span<bool> valid = stackalloc bool[3];
            float minX = float.MaxValue, minY = float.MaxValue, maxX = -float.MaxValue, maxY = -float.MaxValue;
            for (int i = 0; i < 3; ++i)
            {
                valid[i] = ProjectToScreen(vertices[tr.Vert(i)].V, out px[i], out py[i]);
                if (valid[i])
                {
                    minX = MathF.Min(minX, px[i]);
                    maxX = MathF.Max(maxX, px[i]);
                    minY = MathF.Min(minY, py[i]);
                    maxY = MathF.Max(maxY, py[i]);
                }
            }

            if (!_mask.BboxOverlaps(minX, minY, maxX, maxY))
            {
                return false;
            }

            // 有边进入掩码：一端在内，或穿过某条环边。
            bool touches = false;
            for (int side = 0; side < 3 && !touches; ++side)
            {
                int a = side;
                int b = side < 2 ? side + 1 : 0;
                if (!valid[a] || !valid[b])
                {
                    continue;
                }

                touches = _mask.Inside(px[a], py[a]) || _mask.Inside(px[b], py[b]) || _mask.SegmentCrossesBoundary(px[a], py[a], px[b], py[b]);
            }

            if (!touches)
            {
                return false;
            }

            return Seen(vertices[tr.V0].V, vertices[tr.V1].V, vertices[tr.V2].V, tr.SourceTriangle) != TriangleSeen.None;
        }

        /// <inheritdoc/>
        internal override bool IsPointerInTriangle(in Triangle tr, Vertex[] vertices) =>
            PointerInTriangle(vertices[tr.V0].V, vertices[tr.V1].V, vertices[tr.V2].V, tr.SourceTriangle);

        /// <inheritdoc/>
        internal override bool IsPointerInTriangle(Vec3f p1, Vec3f p2, Vec3f p3) => PointerInTriangle(p1, p2, p3, -1);

        // 与几何判定同答，射线只在几何已说是时才投〔Neotko TriangleSelector.cpp 2879–2904〕。
        private bool PointerInTriangle(Vec3f p1, Vec3f p2, Vec3f p3, int source)
        {
            if (!ProjectToScreen(p1, out float x1, out float y1) || !ProjectToScreen(p2, out float x2, out float y2) || !ProjectToScreen(p3, out float x3, out float y3))
            {
                return false;
            }

            float minX = MathF.Min(x1, MathF.Min(x2, x3)), maxX = MathF.Max(x1, MathF.Max(x2, x3));
            float minY = MathF.Min(y1, MathF.Min(y2, y3)), maxY = MathF.Max(y1, MathF.Max(y2, y3));
            if (!_mask.BboxOverlaps(minX, minY, maxX, maxY))
            {
                return false;
            }

            // 掩码边界伸进三角形：有环顶点在内，或有环边穿过它的某条边。
            bool boundaryInside = _mask.AnyVertexInTriangle(x1, y1, x2, y2, x3, y3)
                || _mask.SegmentCrossesBoundary(x1, y1, x2, y2)
                || _mask.SegmentCrossesBoundary(x2, y2, x3, y3)
                || _mask.SegmentCrossesBoundary(x3, y3, x1, y1);
            if (boundaryInside)
            {
                return Seen(p1, p2, p3, source) != TriangleSeen.None;
            }

            // 部分被挡、触及掩码的三角形：沿遮挡边细分。
            bool vertexInside = _mask.Inside(x1, y1) || _mask.Inside(x2, y2) || _mask.Inside(x3, y3);
            return vertexInside && Seen(p1, p2, p3, source) == TriangleSeen.Some;
        }

        /// <inheritdoc/>
        internal override bool IsFacetVisible(int facetIdx, Vec3f[] faceNormals) => IsFacetVisible(this, facetIdx, faceNormals);

        /// <summary>
        /// 三角形被看见的程度（4.2）：没有遮挡判定时全见；可细分（按选择器的同一比较坐标系仍有边长 &gt; 当前下限）且有遮挡网格时，证明全见 → All、证明整片被挡 → None、
        /// 否则 Some；叶照 Neotko 四点采样（三顶点与重心）。
        /// </summary>
        internal TriangleSeen Seen(Vec3f p1, Vec3f p2, Vec3f p3, int source)
        {
            if (!HasVisibilityTest)
            {
                return TriangleSeen.All;
            }

            if (source == _kSource && p1 == _k1 && p2 == _k2 && p3 == _k3)
            {
                return _kSeen;
            }

            TriangleSeen seen;
            if (_occlusion is not null && Subdividable(p1, p2, p3))
            {
                Span<double> t = stackalloc double[9];
                Obj(p1, t[..3]);
                Obj(p2, t.Slice(3, 3));
                Obj(p3, t.Slice(6, 3));
                seen = _occlusion.ProveAllSeen(_part, source, t, _scratch!) ? TriangleSeen.All
                    : _occlusion.ProveHidden(t, _scratch!) ? TriangleSeen.None
                    : TriangleSeen.Some;
            }
            else
            {
                int count = 0;
                count += IsPointSeen(p1) ? 1 : 0;
                count += IsPointSeen(p2) ? 1 : 0;
                count += IsPointSeen(p3) ? 1 : 0;
                count += IsPointSeen((p1 + p2 + p3) / 3f) ? 1 : 0;
                seen = count == 4 ? TriangleSeen.All : count == 0 ? TriangleSeen.None : TriangleSeen.Some;
            }

            (_k1, _k2, _k3, _kSource, _kSeen) = (p1, p2, p3, source, seen);
            return seen;
        }

        // 网格点 → 物体坐标（binary64，零件变换作用于单精度顶点，同遮挡网格）。
        private void Obj(Vec3f p, Span<double> o) => (o[0], o[1], o[2]) = _trafo.Apply(p.X, p.Y, p.Z);

        // 同 SplitTriangle 的判定：均匀缩放时在网格坐标、否则在目标坐标比较边长平方与下限平方。
        private bool Subdividable(Vec3f p0, Vec3f p1, Vec3f p2)
        {
            if (!UniformScaling)
            {
                p0 = Trafo.Apply(p0);
                p1 = Trafo.Apply(p1);
                p2 = Trafo.Apply(p2);
            }

            double limitSquared = _edgeLimitSqr;
            double s0 = (p2 - p1).SquaredNorm(), s1 = (p0 - p2).SquaredNorm(), s2 = (p1 - p0).SquaredNorm();
            return s0 > limitSquared || s1 > limitSquared || s2 > limitSquared;
        }
    }
}
