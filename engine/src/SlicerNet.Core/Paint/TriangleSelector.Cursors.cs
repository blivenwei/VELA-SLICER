using System;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Paint;

/// <summary>光标层次与线段–球 / 圆柱 / 胶囊相交测试〔照 Lix TriangleSelector.hpp / .cpp〕。</summary>
internal sealed partial class TriangleSelector
{
    /// <summary>裁剪面：normal·p − offset &gt; 0 的点被裁掉；offset = float.MaxValue 表示未启用。</summary>
    internal readonly record struct ClippingPlane(Vec3f Normal, float Offset)
    {
        /// <summary>未启用的裁剪面（法向 +Z，offset = FLT_MAX）。</summary>
        public static ClippingPlane Inactive => new(new Vec3f(0f, 0f, 1f), float.MaxValue);

        /// <summary>由 [nx, ny, nz, offset] 构造。</summary>
        public static ClippingPlane FromArray(ReadOnlySpan<float> clp) => new(new Vec3f(clp[0], clp[1], clp[2]), clp[3]);

        /// <summary>是否启用。</summary>
        public bool IsActive => Offset != float.MaxValue;

        /// <summary>网格坐标点是否被裁掉。</summary>
        public bool IsMeshPointClipped(Vec3f point) => Normal.Dot(point) - Offset > 0f;
    }

    /// <summary>
    /// 光标基类。均匀缩放时一切判定在网格坐标进行（半径换算到网格坐标）；
    /// 非均匀缩放时源点、中心变换到世界坐标，三角形顶点判定前亦变换。
    /// </summary>
    internal abstract class Cursor
    {
        /// <summary>网格 → 世界变换（float）。</summary>
        internal Transform3f Trafo { get; }

        /// <summary>相机位置（非均匀缩放时为世界坐标）。</summary>
        internal Vec3f Source { get; }

        /// <summary>变换是否均匀缩放。</summary>
        internal bool UniformScaling { get; }

        /// <summary>法向变换（线性部分逆转置，float）；只在非均匀缩放时设置。</summary>
        internal Mat3f TrafoNormal { get; }

        /// <summary>半径（均匀缩放时为网格坐标）。</summary>
        internal float Radius { get; }

        /// <summary>半径平方。</summary>
        internal float RadiusSqr { get; }

        /// <summary>视线方向（由派生类设置）。</summary>
        internal Vec3f Dir { get; private protected set; }

        /// <summary>裁剪面（只涂未被裁掉的面）。</summary>
        internal ClippingPlane ClippingPlane { get; }

        private protected Cursor(Vec3f source, float radiusWorld, Affine34 trafo, ClippingPlane clippingPlane)
        {
            Trafo = new Transform3f(trafo);
            Source = source;
            ClippingPlane = clippingPlane;
            (double sf0, double sf1, double sf2) = PaintLinAlg.ScalingFactor(trafo);
            if (IsUniformScaling(trafo))
            {
                Radius = (float)(radiusWorld / sf0);
                double r = radiusWorld / sf0;
                RadiusSqr = (float)(r * r);
                UniformScaling = true;
            }
            else
            {
                // 非均匀缩放：判定都在世界坐标做，先把源点变换过去。
                Source = Trafo.Apply(Source);
                UniformScaling = false;
                Radius = radiusWorld;
                RadiusSqr = radiusWorld * radiusWorld;
                TrafoNormal = Trafo.Linear.Inverse().Transpose();
            }
        }

        // is_approx：|a − b| &lt; EPSILON（1e-4）。
        private static bool IsApprox(double a, double b) => Math.Abs(a - b) < 1e-4;

        /// <summary>变换是否按均匀缩放处理（三个缩放因子两两 is_approx），光标据此选比较坐标系。</summary>
        internal static bool IsUniformScaling(Affine34 trafo)
        {
            (double sf0, double sf1, double sf2) = PaintLinAlg.ScalingFactor(trafo);
            return IsApprox(sf0, sf1) && IsApprox(sf1, sf2);
        }

        /// <summary>网格坐标点是否在光标内（且未被裁剪）。</summary>
        internal abstract bool IsMeshPointInside(Vec3f point);

        /// <summary>光标中心沿视线的直线是否穿过三角形（顶点为网格坐标）。</summary>
        internal abstract bool IsPointerInTriangle(Vec3f p1, Vec3f p2, Vec3f p3);

        /// <summary>三角形是否有边与光标相交。</summary>
        internal abstract bool IsEdgeInsideCursor(in Triangle tr, Vertex[] vertices);

        /// <summary>面是否可能可见（仍可能被遮挡）。</summary>
        internal abstract bool IsFacetVisible(int facetIdx, Vec3f[] faceNormals);

        /// <summary>
        /// "三个顶点都在光标内 ⇒ 整个三角形在内"是否成立：凸光标成立（缺省）；凹的、带孔的光标为 false，
        /// 选择时三顶点都在内而光标边界伸进三角形（<see cref="IsPointerInTriangle(in Triangle, Vertex[])"/> 为真）则改走细分。
        /// </summary>
        internal virtual bool AllVerticesInsideImpliesWholeTriangleInside => true;

        /// <summary>可选的遮挡判定（网格坐标点 → 是否真被看见）；未设时一切可见。</summary>
        internal Func<Vec3f, bool>? VisibilityTest { get; set; }

        /// <summary>点被看见（未设遮挡判定时恒真）。</summary>
        internal bool IsPointSeen(Vec3f point) => VisibilityTest is null || VisibilityTest(point);

        /// <summary>设了遮挡判定。</summary>
        internal bool HasVisibilityTest => VisibilityTest is not null;

        internal virtual bool IsPointerInTriangle(in Triangle tr, Vertex[] vertices) =>
            IsPointerInTriangle(vertices[tr.V0].V, vertices[tr.V1].V, vertices[tr.V2].V);

        internal virtual int VerticesInside(in Triangle tr, Vertex[] vertices)
        {
            int inside = 0;
            for (int i = 0; i < 3; ++i)
            {
                if (IsMeshPointInside(vertices[tr.Vert(i)].V))
                {
                    ++inside;
                }
            }

            return inside;
        }

        /// <summary>面法向与视线成钝角（背向相机者不可见）。</summary>
        internal static bool IsFacetVisible(Cursor cursor, int facetIdx, Vec3f[] faceNormals)
        {
            ArgumentNullException.ThrowIfNull(cursor);
            ArgumentNullException.ThrowIfNull(faceNormals);
            Vec3f n = faceNormals[facetIdx];
            if (!cursor.UniformScaling)
            {
                n = cursor.TrafoNormal.Mul(n);
            }

            return n.Dot(cursor.Dir) < 0f;
        }

        /// <summary>三角形三顶点（非均匀缩放时变换到世界坐标）。</summary>
        private protected void TrianglePoints(in Triangle tr, Vertex[] vertices, out Vec3f a, out Vec3f b, out Vec3f c)
        {
            a = vertices[tr.V0].V;
            b = vertices[tr.V1].V;
            c = vertices[tr.V2].V;
            if (!UniformScaling)
            {
                a = Trafo.Apply(a);
                b = Trafo.Apply(b);
                c = Trafo.Apply(c);
            }
        }

        private protected bool IsMeshPointNotClipped(Vec3f point) => !ClippingPlane.IsActive || !ClippingPlane.IsMeshPointClipped(point);
    }

    /// <summary>单中心光标（圆 / 球 / 高度区间）。</summary>
    internal abstract class SinglePointCursor : Cursor
    {
        /// <summary>光标中心（非均匀缩放时为世界坐标）。</summary>
        internal Vec3f Center { get; }

        private protected SinglePointCursor(Vec3f center, Vec3f source, float radiusWorld, Affine34 trafo, ClippingPlane clippingPlane)
            : base(source, radiusWorld, trafo, clippingPlane)
        {
            // 非均匀缩放时中心也变换到世界坐标。
            Center = UniformScaling ? center : Trafo.Apply(center);
            Dir = (Center - Source).Normalized();
        }

        /// <summary>按类型建圆或球光标（类型须为 Circle / Sphere，其余按圆处理）。</summary>
        internal static Cursor CursorFactory(Vec3f center, Vec3f cameraPos, float cursorRadius, CursorType cursorType, Affine34 trafoMatrix, ClippingPlane clippingPlane) =>
            cursorType == CursorType.Sphere
                ? new Sphere(center, cameraPos, cursorRadius, trafoMatrix, clippingPlane)
                : new Circle(center, cameraPos, cursorRadius, trafoMatrix, clippingPlane);

        internal static Cursor CursorFactory(float zWorld, Vec3f cameraPos, float height, Affine34 trafoMatrix, ClippingPlane clippingPlane) =>
            new HeightRange(zWorld, cameraPos, height, trafoMatrix, clippingPlane);

        /// <inheritdoc/>
        internal override bool IsPointerInTriangle(Vec3f p1, Vec3f p2, Vec3f p3) =>
            IsCirclePointerInsideTriangle(p1, p2, p3, Center, Dir, UniformScaling, Trafo);
    }

    /// <summary>双中心光标（拖动时的胶囊）。</summary>
    internal abstract class DoublePointCursor : Cursor
    {
        /// <summary>第一中心。</summary>
        internal Vec3f FirstCenter { get; }

        /// <summary>第二中心。</summary>
        internal Vec3f SecondCenter { get; }

        private protected DoublePointCursor(Vec3f firstCenter, Vec3f secondCenter, Vec3f source, float radiusWorld, Affine34 trafo, ClippingPlane clippingPlane)
            : base(source, radiusWorld, trafo, clippingPlane)
        {
            FirstCenter = UniformScaling ? firstCenter : Trafo.Apply(firstCenter);
            SecondCenter = UniformScaling ? secondCenter : Trafo.Apply(secondCenter);
            Dir = (FirstCenter - Source).Normalized();
        }

        /// <summary>按类型建三维或二维胶囊光标（类型须为 Circle / Sphere，其余按二维处理）。</summary>
        internal static Cursor CursorFactory(Vec3f firstCenter, Vec3f secondCenter, Vec3f cameraPos, float cursorRadius, CursorType cursorType, Affine34 trafoMatrix, ClippingPlane clippingPlane) =>
            cursorType == CursorType.Sphere
                ? new Capsule3D(firstCenter, secondCenter, cameraPos, cursorRadius, trafoMatrix, clippingPlane)
                : new Capsule2D(firstCenter, secondCenter, cameraPos, cursorRadius, trafoMatrix, clippingPlane);

        /// <inheritdoc/>
        internal override bool IsPointerInTriangle(Vec3f p1, Vec3f p2, Vec3f p3) =>
            IsCirclePointerInsideTriangle(p1, p2, p3, FirstCenter, Dir, UniformScaling, Trafo)
            || IsCirclePointerInsideTriangle(p1, p2, p3, SecondCenter, Dir, UniformScaling, Trafo);
    }

    /// <summary>球光标。</summary>
    internal sealed class Sphere : SinglePointCursor
    {
        /// <summary>中心、相机位置、世界半径、网格 → 世界变换、裁剪面。</summary>
        internal Sphere(Vec3f center, Vec3f source, float radiusWorld, Affine34 trafo, ClippingPlane clippingPlane)
            : base(center, source, radiusWorld, trafo, clippingPlane)
        {
        }

        /// <inheritdoc/>
        internal override bool IsMeshPointInside(Vec3f point)
        {
            Vec3f transformed = UniformScaling ? point : Trafo.Apply(point);
            if ((Center - transformed).SquaredNorm() < RadiusSqr)
            {
                return IsMeshPointNotClipped(point);
            }

            return false;
        }

        /// <inheritdoc/>
        internal override bool IsEdgeInsideCursor(in Triangle tr, Vertex[] vertices)
        {
            TrianglePoints(in tr, vertices, out Vec3f a, out Vec3f b, out Vec3f c);
            return TestLineInsideSphere(a, b, Center, Radius)
                || TestLineInsideSphere(b, c, Center, Radius)
                || TestLineInsideSphere(c, a, Center, Radius);
        }

        /// <inheritdoc/>
        internal override bool IsFacetVisible(int facetIdx, Vec3f[] faceNormals) => true;
    }

    /// <summary>圆光标（沿视线投影）。</summary>
    internal sealed class Circle : SinglePointCursor
    {
        /// <summary>中心、相机位置、世界半径、网格 → 世界变换、裁剪面。</summary>
        internal Circle(Vec3f center, Vec3f source, float radiusWorld, Affine34 trafo, ClippingPlane clippingPlane)
            : base(center, source, radiusWorld, trafo, clippingPlane)
        {
        }

        /// <inheritdoc/>
        internal override bool IsMeshPointInside(Vec3f point)
        {
            Vec3f transformed = UniformScaling ? point : Trafo.Apply(point);
            Vec3f diff = Center - transformed;
            if ((diff - (diff.Dot(Dir) * Dir)).SquaredNorm() < RadiusSqr)
            {
                return IsMeshPointNotClipped(point);
            }

            return false;
        }

        /// <inheritdoc/>
        internal override bool IsEdgeInsideCursor(in Triangle tr, Vertex[] vertices)
        {
            TrianglePoints(in tr, vertices, out Vec3f p0, out Vec3f p1, out Vec3f p2);
            Vec3f p = Center;
            for (int side = 0; side < 3; ++side)
            {
                Vec3f a = side == 0 ? p0 : (side == 1 ? p1 : p2);
                Vec3f b = side == 0 ? p1 : (side == 1 ? p2 : p0);
                Vec3f s = (b - a).Normalized();
                float t = (p - a).Dot(s);
                Vec3f vector = a + (t * s) - p;

                // vector 为中心到垂足的三维向量，取其在垂直视线平面上的投影长。
                float vd = vector.Dot(Dir);
                float distSqr = vector.SquaredNorm() - (vd * vd);
                if (distSqr < RadiusSqr && t >= 0f && t <= (b - a).Norm())
                {
                    return true;
                }
            }

            return false;
        }

        /// <inheritdoc/>
        internal override bool IsFacetVisible(int facetIdx, Vec3f[] faceNormals) => IsFacetVisible(this, facetIdx, faceNormals);
    }

    /// <summary>高度区间光标（BBS）：世界 Z 落在 [z, z + height] 内。</summary>
    internal sealed class HeightRange : SinglePointCursor
    {
        private readonly float _zWorld;
        private readonly float _height;

        /// <summary>起始世界 Z、相机位置、高度、网格 → 世界变换、裁剪面（半径固定 1）。</summary>
        internal HeightRange(float zWorld, Vec3f source, float height, Affine34 trafo, ClippingPlane clippingPlane)
            : base(Vec3f.Zero, source, 1f, trafo, clippingPlane)
        {
            _zWorld = zWorld;
            _height = height;
        }

        /// <inheritdoc/>
        internal override bool IsPointerInTriangle(Vec3f p1, Vec3f p2, Vec3f p3) => false;

        /// <inheritdoc/>
        internal override bool IsMeshPointInside(Vec3f point)
        {
            // 取边长下限的 40% 作容差（原版 const float tolerance = 0.02）。
            const float tolerance = 0.02f;
            Vec3f transformed = Trafo.Apply(point);
            float topZ = _zWorld + _height + tolerance;
            float botZ = _zWorld - tolerance;
            return transformed.Z > botZ && transformed.Z < topZ;
        }

        /// <inheritdoc/>
        internal override bool IsEdgeInsideCursor(in Triangle tr, Vertex[] vertices)
        {
            // float + EPSILON（double）再截回 float。
            float topZ = (float)((_zWorld + _height) + Epsilon);
            float botZ = (float)(_zWorld - Epsilon);
            Vec3f a = Trafo.Apply(vertices[tr.V0].V), b = Trafo.Apply(vertices[tr.V1].V), c = Trafo.Apply(vertices[tr.V2].V);
            return !((a.Z < botZ && b.Z < botZ && c.Z < botZ) || (a.Z > topZ && b.Z > topZ && c.Z > topZ));
        }

        /// <inheritdoc/>
        internal override bool IsFacetVisible(int facetIdx, Vec3f[] faceNormals) => true;
    }

    /// <summary>三维胶囊光标（两球 + 圆柱）。</summary>
    internal sealed class Capsule3D : DoublePointCursor
    {
        /// <summary>两中心、相机位置、世界半径、网格 → 世界变换、裁剪面。</summary>
        internal Capsule3D(Vec3f firstCenter, Vec3f secondCenter, Vec3f source, float radiusWorld, Affine34 trafo, ClippingPlane clippingPlane)
            : base(firstCenter, secondCenter, source, radiusWorld, trafo, clippingPlane)
        {
        }

        /// <inheritdoc/>
        internal override bool IsMeshPointInside(Vec3f point)
        {
            Vec3f transformed = UniformScaling ? point : Trafo.Apply(point);
            Vec3f firstCenterDiff = FirstCenter - transformed;
            Vec3f secondCenterDiff = SecondCenter - transformed;
            if (firstCenterDiff.SquaredNorm() < RadiusSqr || secondCenterDiff.SquaredNorm() < RadiusSqr)
            {
                return IsMeshPointNotClipped(point);
            }

            // 先看是否在两中心定的两平面之间，再看是否在其间的圆柱内。
            Vec3f centersDiff = SecondCenter - FirstCenter;
            if (firstCenterDiff.Dot(centersDiff) <= 0f && secondCenterDiff.Dot(centersDiff) >= 0f
                && (firstCenterDiff.Cross(centersDiff).Norm() / centersDiff.Norm()) <= Radius)
            {
                return IsMeshPointNotClipped(point);
            }

            return false;
        }

        /// <inheritdoc/>
        internal override bool IsEdgeInsideCursor(in Triangle tr, Vertex[] vertices)
        {
            TrianglePoints(in tr, vertices, out Vec3f a, out Vec3f b, out Vec3f c);
            return TestLineInsideCapsule(a, b, FirstCenter, SecondCenter, Radius)
                || TestLineInsideCapsule(b, c, FirstCenter, SecondCenter, Radius)
                || TestLineInsideCapsule(c, a, FirstCenter, SecondCenter, Radius);
        }

        /// <inheritdoc/>
        internal override bool IsFacetVisible(int facetIdx, Vec3f[] faceNormals) => true;
    }

    /// <summary>二维胶囊光标（沿视线投影的两圆 + 矩形）。</summary>
    internal sealed class Capsule2D : DoublePointCursor
    {
        /// <summary>两中心、相机位置、世界半径、网格 → 世界变换、裁剪面。</summary>
        internal Capsule2D(Vec3f firstCenter, Vec3f secondCenter, Vec3f source, float radiusWorld, Affine34 trafo, ClippingPlane clippingPlane)
            : base(firstCenter, secondCenter, source, radiusWorld, trafo, clippingPlane)
        {
        }

        /// <inheritdoc/>
        internal override bool IsMeshPointInside(Vec3f point)
        {
            Vec3f transformed = UniformScaling ? point : Trafo.Apply(point);
            Vec3f firstCenterDiff = FirstCenter - transformed;
            Vec3f firstCenterDiffProjected = firstCenterDiff - (firstCenterDiff.Dot(Dir) * Dir);
            if (firstCenterDiffProjected.SquaredNorm() < RadiusSqr)
            {
                return IsMeshPointNotClipped(point);
            }

            Vec3f secondCenterDiff = SecondCenter - transformed;
            Vec3f secondCenterDiffProjected = secondCenterDiff - (secondCenterDiff.Dot(Dir) * Dir);
            if (secondCenterDiffProjected.SquaredNorm() < RadiusSqr)
            {
                return IsMeshPointNotClipped(point);
            }

            Vec3f centersDiff = SecondCenter - FirstCenter;
            Vec3f centersDiffProjected = centersDiff - (centersDiff.Dot(Dir) * Dir);

            // 先看点是否在两中心之间。
            if (firstCenterDiffProjected.Dot(centersDiffProjected) <= 0f && secondCenterDiffProjected.Dot(centersDiffProjected) >= 0f)
            {
                // 矩形 |AD| 边方向；A、D 为过第一中心的矩形端点。
                Vec3f rectangleDaDir = centersDiff.Cross(Dir);
                Vec3f firstCenterRectangleADiff = rectangleDaDir.Normalized() * Radius;
                Vec3f rectangleA = FirstCenter - firstCenterRectangleADiff;
                Vec3f rectangleD = FirstCenter + firstCenterRectangleADiff;
                if ((rectangleA - transformed).Dot(rectangleDaDir) <= 0f && (rectangleD - transformed).Dot(rectangleDaDir) >= 0f)
                {
                    return IsMeshPointNotClipped(point);
                }
            }

            return false;
        }

        /// <inheritdoc/>
        internal override bool IsEdgeInsideCursor(in Triangle tr, Vertex[] vertices)
        {
            TrianglePoints(in tr, vertices, out Vec3f p0, out Vec3f p1, out Vec3f p2);
            Vec3f centersDiff = SecondCenter - FirstCenter;
            Vec3f rectangleDaDir = centersDiff.Cross(Dir);
            Vec3f firstCenterRectangleADiff = rectangleDaDir.Normalized() * Radius;
            Vec3f rectangleA = FirstCenter - firstCenterRectangleADiff;
            Vec3f rectangleD = FirstCenter + firstCenterRectangleADiff;

            for (int side = 0; side < 3; ++side)
            {
                Vec3f edgeA = side == 0 ? p0 : (side == 1 ? p1 : p2);
                Vec3f edgeB = side == 0 ? p1 : (side == 1 ? p2 : p0);
                Vec3f edgeDir = edgeB - edgeA;
                Vec3f edgeDirN = edgeDir.Normalized();

                float t1 = (FirstCenter - edgeA).Dot(edgeDirN);
                float t2 = (SecondCenter - edgeA).Dot(edgeDirN);
                Vec3f vector1 = edgeA + (t1 * edgeDirN) - FirstCenter;
                Vec3f vector2 = edgeA + (t2 * edgeDirN) - SecondCenter;

                // 中心到垂足的向量在垂直视线平面上的投影长。
                float v1d = vector1.Dot(Dir);
                float dist1 = vector1.SquaredNorm() - (v1d * v1d);
                if (dist1 < RadiusSqr && t1 >= 0f && t1 <= edgeDir.Norm())
                {
                    return true;
                }

                float v2d = vector2.Dot(Dir);
                float dist2 = vector2.SquaredNorm() - (v2d * v2d);
                if (dist2 < RadiusSqr && t2 >= 0f && t2 <= edgeDir.Norm())
                {
                    return true;
                }

                // 边是否穿过两中心之间的矩形。
                if (EdgeInsideRectangle(edgeA, edgeB, rectangleA, rectangleD - rectangleA, centersDiff)
                    || EdgeInsideRectangle(edgeA, edgeB, rectangleD, rectangleA - rectangleD, centersDiff))
                {
                    return true;
                }
            }

            return false;
        }

        /// <inheritdoc/>
        internal override bool IsFacetVisible(int facetIdx, Vec3f[] faceNormals) => IsFacetVisible(this, facetIdx, faceNormals);

        // 边与平面的交点是否落在两中心之间。
        private bool EdgeInsideRectangle(Vec3f edgeA, Vec3f edgeB, Vec3f planeOrigin, Vec3f planeNormal, Vec3f centersDiff)
        {
            if (LinePlaneIntersection(edgeA, edgeB, planeOrigin, planeNormal, out Vec3f intersection))
            {
                float id = intersection.Dot(centersDiff);
                if (FirstCenter.Dot(centersDiff) <= id && id <= SecondCenter.Dot(centersDiff))
                {
                    return true;
                }
            }

            return false;
        }
    }

    // ---- 几何测试 ----

    // 线段是否整段或部分在球内（Ericson, Real-Time Collision Detection 177–179）。
    private static bool TestLineInsideSphere(Vec3f lineA, Vec3f lineB, Vec3f sphereP, float sphereRadius)
    {
        float sphereRadiusSqr = sphereRadius * sphereRadius;
        Vec3f lineDir = lineB - lineA;
        Vec3f originsDiff = lineA - sphereP;

        float mDotM = originsDiff.Dot(originsDiff);

        // 端点在球内。
        if (mDotM <= sphereRadiusSqr || (lineB - sphereP).SquaredNorm() <= sphereRadiusSqr)
        {
            return true;
        }

        // 无限长直线是否穿过球。
        float nDotN = lineDir.Dot(lineDir);
        float mDotN = originsDiff.Dot(lineDir);
        float eqA = nDotN;
        float eqB = mDotN;
        float eqC = mDotM - sphereRadiusSqr;
        float discr = (eqB * eqB) - (eqA * eqC);
        if (discr < 0f)
        {
            return false;
        }

        // 有限线段是否穿过球。
        float discrSqrt = MathF.Sqrt(discr);
        float t1 = (-eqB - discrSqrt) / eqA;
        if (0f <= t1 && t1 <= 1f)
        {
            return true;
        }

        float t2 = (-eqB + discrSqrt) / eqA;
        return 0f <= t2 && t2 <= 1f && discrSqrt > 0f;
    }

    // 线段是否整段或部分在有限圆柱内（Ericson 194–198）。
    private static bool TestLineInsideCylinder(Vec3f lineA, Vec3f lineB, Vec3f cylinderP, Vec3f cylinderQ, float cylinderRadius)
    {
        Vec3f cylinderDir = cylinderQ - cylinderP;

        bool IsPointInsideFiniteCylinder(Vec3f pt)
        {
            Vec3f firstCenterDiff = cylinderP - pt;
            Vec3f secondCenterDiff = cylinderQ - pt;
            return firstCenterDiff.Dot(cylinderDir) <= 0 && secondCenterDiff.Dot(cylinderDir) >= 0
                && (firstCenterDiff.Cross(cylinderDir).Norm() / cylinderDir.Norm()) <= cylinderRadius;
        }

        if (IsPointInsideFiniteCylinder(lineA) || IsPointInsideFiniteCylinder(lineB))
        {
            return true;
        }

        Vec3f originsDiff = lineA - cylinderP;
        Vec3f lineDir = lineB - lineA;

        float mDotD = originsDiff.Dot(cylinderDir);
        float nDotD = lineDir.Dot(cylinderDir);
        float dDotD = cylinderDir.Dot(cylinderDir);

        float nDotN = lineDir.Dot(lineDir);
        float mDotN = originsDiff.Dot(lineDir);
        float mDotM = originsDiff.Dot(originsDiff);

        float eqA = (dDotD * nDotN) - (nDotD * nDotD);
        float eqB = (dDotD * mDotN) - (nDotD * mDotD);
        float eqC = (dDotD * (mDotM - (cylinderRadius * cylinderRadius))) - (mDotD * mDotD);

        float discr = (eqB * eqB) - (eqA * eqC);
        if (discr < 0.0f)
        {
            return false;
        }

        float discrSqrt = MathF.Sqrt(discr);
        float t1 = (-eqB - discrSqrt) / eqA;
        if (0f <= t1 && t1 <= 1f)
        {
            float endcapT1 = mDotD + (t1 * nDotD);
            if (0f <= endcapT1 && endcapT1 <= dDotD)
            {
                return true;
            }
        }

        float t2 = (-eqB + discrSqrt) / eqA;
        if (0f <= t2 && t2 <= 1f)
        {
            float endcapT2 = mDotD + (t2 * nDotD);
            if (0f <= endcapT2 && endcapT2 <= dDotD)
            {
                return true;
            }
        }

        return false;
    }

    // 线段与胶囊（两球 + 中间圆柱）。
    private static bool TestLineInsideCapsule(Vec3f lineA, Vec3f lineB, Vec3f capsuleP, Vec3f capsuleQ, float capsuleRadius)
    {
        if (TestLineInsideSphere(lineA, lineB, capsuleP, capsuleRadius) || TestLineInsideSphere(lineA, lineB, capsuleQ, capsuleRadius))
        {
            return true;
        }

        return TestLineInsideCylinder(lineA, lineB, capsuleP, capsuleQ, capsuleRadius);
    }

    // 过中心沿视线的直线 (q1, q2) 是否穿过三角形（顶点为网格坐标，非均匀缩放时先变换）。
    private static bool IsCirclePointerInsideTriangle(Vec3f p1In, Vec3f p2In, Vec3f p3In, Vec3f center, Vec3f dir, bool uniformScaling, Transform3f trafo)
    {
        Vec3f q1 = center + dir;
        Vec3f q2 = center - dir;

        static bool SignedVolumeSign(Vec3f a, Vec3f b, Vec3f c, Vec3f d) => (b - a).Cross(c - a).Dot(d - a) > 0.0;

        Vec3f p1 = uniformScaling ? p1In : trafo.Apply(p1In);
        Vec3f p2 = uniformScaling ? p2In : trafo.Apply(p2In);
        Vec3f p3 = uniformScaling ? p3In : trafo.Apply(p3In);

        if (SignedVolumeSign(q1, p1, p2, p3) == SignedVolumeSign(q2, p1, p2, p3))
        {
            return false;
        }

        bool pos = SignedVolumeSign(q1, q2, p1, p2);
        return SignedVolumeSign(q1, q2, p2, p3) == pos && SignedVolumeSign(q1, q2, p3, p1) == pos;
    }

    // 线段与平面交点（参数 t ∈ [0, 1]）。
    private static bool LinePlaneIntersection(Vec3f lineA, Vec3f lineB, Vec3f planeOrigin, Vec3f planeNormal, out Vec3f outIntersection)
    {
        outIntersection = new Vec3f(-1f, -1f, -1f);
        Vec3f lineDir = lineB - lineA;
        float tDenominator = planeNormal.Dot(lineDir);
        if (tDenominator == 0f)
        {
            return false;
        }

        float planeD = planeNormal.Dot(planeOrigin);
        float t = (planeD - planeNormal.Dot(lineA)) / tDenominator;
        if (t >= 0f && t <= 1f)
        {
            outIntersection = lineA + (t * lineDir);
            return true;
        }

        return false;
    }
}
