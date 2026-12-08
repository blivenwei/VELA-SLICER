using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Triangulation;
using SlicerNet.Core.Mesh.Boolean;

namespace SlicerNet.Core.Text;

/// <summary>SurfaceCut：从模型表面切下的一块（indexed_triangle_set 加轮廓）〔Lix CutSurface.hpp〕。顶点为 float xyz 平铺，三角形为下标三元组平铺；<see cref="Contours"/>
/// 为各条闭合开边轮廓（顶点下标，环状）。</summary>
internal sealed class SurfaceCut
{
    public SurfaceCut(float[] vertices, int[] triangles, List<int[]> contours)
    {
        Vertices = vertices;
        Triangles = triangles;
        Contours = contours;
    }

    public static SurfaceCut Empty => new([], [], []);

    public float[] Vertices { get; }

    public int[] Triangles { get; }

    public List<int[]> Contours { get; }

    public bool IsEmpty => Triangles.Length == 0 || Vertices.Length == 0;
}

/// <summary>表面切割：把二维形状（文字轮廓）沿投影切到模型表面上，再拉成封闭网格。逐函数翻译自 Lix〔CutSurface.cpp〕。</summary>
/// <remarks>
/// <para><b>CGAL → mcut 的对应</b>（原版 corefine 与 clip 换成 mcut 1.2.0，其余 CGAL 用法自行实现）</para>
/// <para>
/// 1. <c>cut_from_model</c> 的 corefine：原版把模型与形状侧壁网格求交细分，访问器记下每个新点来自形状的哪条边或哪个面（<c>IntersectingElement</c>），
/// <c>edge_is_constrained_map</c> 标出交线边。这里改用 mcut 的源网格接缝（<c>MC_DISPATCH_FILTER_SEAM_SRCMESH</c>，垫片 <c>snm_seam_corefine</c>）还原：
/// <list type="bullet">
/// <item>分量：mcut 1.2.0 拒收多连通分量的切割网格，形状侧壁按连通分量（每条轮廓一根管）依次求交，上一步结果作下一步的源网格。</item>
/// <item>顶点：接缝的 VERTEX_MAP 给出源网格顶点号（原顶点保持原序号），其余为交点或 mcut 分割多边形时新加的点。新点一律按约束重算坐标
/// （所在源面平面、所在源边、形状侧壁平面，Cramer 求解），既撤销扰动，也把轴向平面上的舍入误差清零。</item>
/// <item>交线段：多边形边恰被同一源三角形的两个多边形共用、两端都是交点、中点落在形状侧壁上（距离 ≤ 容差）。源面号按几何重定（mcut 对被分割面的子多边形 FACE_MAP 偶有错指）。</item>
/// <item>三角化：不用 mcut 的 FACE_TRIANGULATION。同一源三角形内隔着非交线边相邻的多边形合并成区域，去掉 mcut 的分割产物，
/// 按带孔多边形重新剖分（<see cref="PolygonTriangulation"/>，不加新点），点集与三角形数同 CGAL 的约束三角化，连线不同。全部分量做完后再按原模型面合并一次，
/// 去掉前几步三角化边被后几步侧壁切出的点。扰动撤销后恰落在源边上的点按 CGAL 细分该边两侧的面。</item>
/// <item>交点来源（vert_shape_map）：mcut 不给，按几何判定：交点到形状某条边（edge_1 竖边、edge_2 对角边）的距离 ≤ 容差即为该边，否则为所在的形状面（取距离最近者）。
/// 落在前后口沿边（原版 edge_shape_map 里无值）即原版 is_valid = false，该模型不切。</item>
/// <item>无接缝：不相交时原版无交线、无内侧面，结果为空；形状口沿切进模型时 mcut 只给部分切割、不给接缝，原版同样因口沿相交 is_valid = false 而返回空。两者一致。</item>
/// <item>一般位置：先不扰动；不满足时垫片把切割网格整体平移定序小向量（幅度同 mcut：1e-4 × 包围盒对角线）再试，判定交点来源时用同一平移后的侧壁。</item>
/// </list>
/// </para>
/// <para>
/// 2. <c>clip_cut</c> 的 <c>PMP::clip(tm, clipper)</c>：保留 tm 在 clipper 体内的部分（clipper 为翻转过的模型，体内即原模型外）。
/// 这里用 mcut 不封口碎片（垫片 <c>snm_clip_fragments</c>），取 BELOW 的碎片，按顶点映射与坐标合并顶点；新点无映射（同原版新点取属性缺省值）。
/// 无任何碎片 = 无交 → 恢复原 patch，返回 false。有 UNDEFINED 碎片（部分切割）时原版结果取决于 CGAL 对开放 clipper 的内外判定，这里按无交处理（交由射线奇偶判定）。
/// </para>
/// <para>
/// 3. 其余：Surface_mesh 见 <see cref="CutMesh"/>；CGAL::orientation 见 <see cref="CutGeom.Orientation"/>（精确）；AABB_tree 射线计数见 <see
/// cref="CutGeom.RayHitsTriangle"/>
/// （闭集精确，逐面判定）；AABBTreeLines 最近线段逐条比较（距离相同取序号小者，原版取遍历先到者）；does_self_intersect 用 <see cref="SelfIntersection"/>。
/// <c>create_face_types</c> / <c>IntersectionSources</c> 原版未被调用，不移植。调试输出（DEBUG_OUTPUT_DIR）不移植。
/// </para>
/// <para><b>与原版的已知差别</b>：三角形连线不同（点集、面数在一般位置下相同）；Surface_mesh 新面编号（原面原地 + 新面追加）这里改为按原模型面号稳定排序，
/// 顶点、面的次序因此不同，影响依赖次序的步骤（AOI 先后、create_reduce_map"先到先得"、is_patch_inside_of_model 取第 0 个顶点发射线）；
/// 形状角点恰在模型边上且该点在区域边界上自接触时，前几步的分割点保留（形状相同，多几个点）；
/// 交点来源用容差判定，模型边恰在形状边附近（≤ 容差）穿过时可能把面判成边（原版精确）；原版 tbb 并行与无序遍历处都改为顺序遍历（结果相同）。</para>
/// </remarks>
internal static partial class SurfaceCutter
{
    /// <summary>
    /// cut_surface：把形状切到模型表面。
    /// </summary>
    /// <param name="shapes">要切的多个形状。</param>
    /// <param name="models">要切的多个网格（同一坐标系）。</param>
    /// <param name="projection">二维形状到三维的投影。</param>
    /// <param name="projectionRatio">正面到背面之间理想切割位置的比例（0 靠正面，1 靠背面）。</param>
    public static SurfaceCut CutSurface(List<ExPolygon> shapes, List<EmbossMesh> models, IProjection projection, float projectionRatio)
    {
        ArgumentNullException.ThrowIfNull(shapes);
        ArgumentNullException.ThrowIfNull(models);
        ArgumentNullException.ThrowIfNull(projection);
        if (models.Count == 0 || shapes.Count == 0)
        {
            return SurfaceCut.Empty;
        }

        // for filter out triangles out of bounding box
        (Point2 bbMin, Point2 bbMax) = GetExtents(shapes);

        // for filttrate opposite triangles and a little more
        const float maxAngle = 89.9f;
        var cgalModels = new List<ModelData>(models.Count); // source for patch
        var cgalNegModels = new List<CutMesh>(models.Count); // model used for differenciate patches
        foreach (EmbossMesh its in models)
        {
            var skipIndicies = new bool[its.Triangles.Length / 3];
            SetSkipForOutOfAoi(skipIndicies, its, projection, bbMin, bbMax);

            // create model for differenciate cutted patches
            cgalNegModels.Add(ToCgal(its, skipIndicies, flip: true));

            // cut out more than only opposit triangles
            SetSkipByAngle(skipIndicies, its, projection, maxAngle);
            cgalModels.Add(ModelData.Plain(ToCgal(its, skipIndicies, flip: false)));
        }

        ShapeMesh cgalShape = ToCgal(shapes, projection);

        // create tool for convert index to shape Point adress and vice versa
        var s2i = new ExPolygonsIndices(shapes);
        var modelCuts = new List<List<CutAoi>>(cgalModels.Count);

        // cut shape from each cgal model
        for (int m = 0; m < cgalModels.Count; m++)
        {
            modelCuts.Add(CutFromModel(cgalModels, m, shapes, cgalShape, s2i));
        }

        List<SurfacePatch> patches = DiffModels(modelCuts, cgalModels, cgalNegModels, projection);
        if (patches.Count == 0)
        {
            return SurfaceCut.Empty;
        }

        // fix - convert shape_point_id to expolygon index
        foreach (SurfacePatch patch in patches)
        {
            patch.ShapeId = (int)s2i.Cvt((uint)patch.ShapeId).ExpolygonsIndex;
        }

        // calc distance to projection for all outline points of cutAOI(shape)
        uint shapesPoints = s2i.Count;
        List<ProjectionDistance>[] distances = CalcDistances(patches, cgalModels, cgalShape, shapesPoints, projectionRatio);

        var start = new Point2((bbMin.X + bbMax.X) / 2, (bbMin.Y + bbMax.Y) / 2); // only align center

        // Use only outline points; for each point select best projection
        ProjectionDistance[] bestProjection = ChooseBestDistance(distances, shapes, start, s2i, patches);
        bool[] usePatch = SelectPatches(bestProjection, patches, shapes, bbMin, bbMax, s2i, modelCuts, cgalModels, projection);
        return MergePatches(patches, usePatch);
    }

    public static EmbossMesh Cut2Model(SurfaceCut cut, IProject3d projection)
    {
        ArgumentNullException.ThrowIfNull(cut);
        ArgumentNullException.ThrowIfNull(projection);
        int cutVertices = cut.Vertices.Length / 3;
        int countIndices = cut.Triangles.Length * 2;
        foreach (int[] c in cut.Contours)
        {
            countIndices += c.Length * 2 * 3;
        }

        var vertices = new float[cut.Vertices.Length * 2];
        var indices = new int[countIndices];

        // front
        Array.Copy(cut.Vertices, vertices, cut.Vertices.Length);
        Array.Copy(cut.Triangles, indices, cut.Triangles.Length);
        int wi = cut.Triangles.Length;

        // back
        for (int v = 0; v < cutVertices; v++)
        {
            var vd = new Vec3d(cut.Vertices[v * 3], cut.Vertices[(v * 3) + 1], cut.Vertices[(v * 3) + 2]);
            Vec3d vd2 = projection.Project(vd);
            int o = (cutVertices + v) * 3;
            vertices[o] = (float)vd2.X;
            vertices[o + 1] = (float)vd2.Y;
            vertices[o + 2] = (float)vd2.Z;
        }

        int backOffset = cutVertices;
        for (int t = 0; t < cut.Triangles.Length; t += 3)
        {
            // Y and Z is swapped CCW triangles for back side
            indices[wi++] = cut.Triangles[t] + backOffset;
            indices[wi++] = cut.Triangles[t + 2] + backOffset;
            indices[wi++] = cut.Triangles[t + 1] + backOffset;
        }

        // zig zag indices
        foreach (int[] contour in cut.Contours)
        {
            int prevFrontIndex = contour[^1];
            int prevBackIndex = backOffset + prevFrontIndex;
            foreach (int frontIndex in contour)
            {
                int backIndex = backOffset + frontIndex;
                indices[wi++] = frontIndex;
                indices[wi++] = prevFrontIndex;
                indices[wi++] = backIndex;
                indices[wi++] = prevFrontIndex;
                indices[wi++] = prevBackIndex;
                indices[wi++] = backIndex;
                prevFrontIndex = frontIndex;
                prevBackIndex = backIndex;
            }
        }

        return new EmbossMesh(vertices, indices);
    }

    public static EmbossMesh ItsCutAoI(EmbossMesh its, Point2 bbMin, Point2 bbMax, IProjection projection)
    {
        ArgumentNullException.ThrowIfNull(its);
        ArgumentNullException.ThrowIfNull(projection);
        var skip = new bool[its.Triangles.Length / 3];
        SetSkipForOutOfAoi(skip, its, projection, bbMin, bbMax);
        for (int i = 0; i < skip.Length; i++)
        {
            skip[i] = !skip[i];
        }

        return ItsMask(its, skip);
    }

    public static EmbossMesh ItsMask(EmbossMesh its, bool[] mask)
    {
        ArgumentNullException.ThrowIfNull(its);
        ArgumentNullException.ThrowIfNull(mask);
        int faces = its.Triangles.Length / 3;
        if (faces != mask.Length)
        {
            return new EmbossMesh([], []);
        }

        int nv = its.Vertices.Length / 3;
        var cvt = new int[nv];
        Array.Fill(cvt, -1);
        int verticesCount = 0, facesCount = 0;
        for (int f = 0; f < faces; f++)
        {
            if (!mask[f])
            {
                continue;
            }

            ++facesCount;
            for (int k = 0; k < 3; k++)
            {
                int vi = its.Triangles[(f * 3) + k];
                if (cvt[vi] == -1)
                {
                    cvt[vi] = verticesCount++;
                }
            }
        }

        if (facesCount == 0)
        {
            return new EmbossMesh([], []);
        }

        var vertices = new float[verticesCount * 3];
        for (int i = 0; i < nv; i++)
        {
            int index = cvt[i];
            if (index == -1)
            {
                continue;
            }

            vertices[index * 3] = its.Vertices[i * 3];
            vertices[(index * 3) + 1] = its.Vertices[(i * 3) + 1];
            vertices[(index * 3) + 2] = its.Vertices[(i * 3) + 2];
        }

        var indices = new int[facesCount * 3];
        int w = 0;
        for (int f = 0; f < faces; f++)
        {
            if (mask[f])
            {
                indices[w++] = cvt[its.Triangles[f * 3]];
                indices[w++] = cvt[its.Triangles[(f * 3) + 1]];
                indices[w++] = cvt[its.Triangles[(f * 3) + 2]];
            }
        }

        return new EmbossMesh(vertices, indices);
    }

    internal static (Point2 Min, Point2 Max) GetExtents(List<ExPolygon> shapes)
    {
        bool defined = false;
        long minX = 0, minY = 0, maxX = 0, maxY = 0;
        foreach (ExPolygon e in shapes)
        {
            foreach (Point2 p in e.Contour)
            {
                if (!defined)
                {
                    minX = maxX = p.X;
                    minY = maxY = p.Y;
                    defined = true;
                    continue;
                }

                minX = Math.Min(minX, p.X);
                minY = Math.Min(minY, p.Y);
                maxX = Math.Max(maxX, p.X);
                maxY = Math.Max(maxY, p.Y);
            }
        }

        return (new Point2(minX, minY), new Point2(maxX, maxY));
    }

    // ---- set_skip_for_out_of_aoi ----

    private static bool IsOutOf(Vec3d v, Vec3d p, Vec3d n)
    {
        double signedDistance = ((v.X - p.X) * n.X) + ((v.Y - p.Y) * n.Y) + ((v.Z - p.Z) * n.Z);
        return signedDistance > 1e-5;
    }

    private static Vec3d Normalized(Vec3d v)
    {
        double n2 = (v.X * v.X) + (v.Y * v.Y) + (v.Z * v.Z);
        if (n2 > 0)
        {
            double n = Math.Sqrt(n2);
            return new Vec3d(v.X / n, v.Y / n, v.Z / n);
        }

        return v;
    }

    private static void SetSkipForOutOfAoi(bool[] skipIndicies, EmbossMesh its, IProjection projection, Point2 bbMin, Point2 bbMax)
    {
        //   1`*----* 2`
        //    /  2 /|
        // 1 *----* |
        //   |    | * 3`
        //   |    |/
        // 0 *----* 3
        var bb = new (Vec3d Front, Vec3d Back)[4];
        Point2[] corners = [bbMin, new Point2(bbMin.X, bbMax.Y), bbMax, new Point2(bbMax.X, bbMin.Y)];
        for (int i = 0; i < 4; i++)
        {
            bb[i] = projection.CreateFrontBack(corners[i]);
        }

        // define planes to test: 0 .. under, 1 .. left, 2 .. above, 3 .. right
        int prevI = 3;
        var pnP = new Vec3d[4];
        var pnN = new Vec3d[4];
        for (int i = 0; i < 4; i++)
        {
            Vec3d p1 = bb[i].Front;
            Vec3d p2 = bb[i].Back;
            Vec3d p3 = bb[prevI].Front;
            prevI = i;
            Vec3d v1 = Normalized(CutGeom.Sub(p2, p1));
            Vec3d v2 = Normalized(CutGeom.Sub(p3, p1));
            Vec3d normal = Normalized(CutGeom.Cross(v2, v1));
            pnP[i] = p1;
            pnN[i] = normal;
        }

        // check that projection is not left handed (Fix for reflected projection)
        if (IsOutOf(pnP[2], pnP[0], pnN[0]))
        {
            for (int i = 0; i < 4; i++)
            {
                pnN[i] = new Vec3d(pnN[i].X * -1, pnN[i].Y * -1, pnN[i].Z * -1);
            }
        }

        // inspect all vertices when it is out of bounding box（原版 tbb 并行，逐点独立，顺序结果相同）
        int nv = its.Vertices.Length / 3;
        var isOnSides = new bool[nv * 4];
        for (int i = 0; i < nv; i++)
        {
            var v = new Vec3d(its.Vertices[i * 3], its.Vertices[(i * 3) + 1], its.Vertices[(i * 3) + 2]);

            // under + above
            foreach (int side in (ReadOnlySpan<int>)[0, 2])
            {
                if (IsOutOf(v, pnP[side], pnN[side]))
                {
                    isOnSides[(i * 4) + side] = true;
                    break; // when it is under it can't be above
                }
            }

            // left + right
            foreach (int side in (ReadOnlySpan<int>)[1, 3])
            {
                if (IsOutOf(v, pnP[side], pnN[side]))
                {
                    isOnSides[(i * 4) + side] = true;
                    break;
                }
            }
        }

        // inspect all triangles, when it is out of bounding box
        for (int f = 0; f < skipIndicies.Length; f++)
        {
            if (IsAllOnOneSide(its.Triangles, f, isOnSides))
            {
                skipIndicies[f] = true;
            }
        }
    }

    private static bool IsAllOnOneSide(int[] triangles, int f, bool[] isOnSides)
    {
        for (int side = 0; side < 4; side++)
        {
            bool result = true;
            for (int k = 0; k < 3; k++)
            {
                if (!isOnSides[(triangles[(f * 3) + k] * 4) + side])
                {
                    result = false;
                    break;
                }
            }

            if (result)
            {
                return true;
            }
        }

        return false;
    }

    private static void SetSkipByAngle(bool[] skipIndicies, EmbossMesh its, IProject3d projection, double maxAngle)
    {
        float threshold = (float)Math.Cos(maxAngle / 180.0 * Math.PI);
        float[] vs = its.Vertices;
        for (int f = 0; f < skipIndicies.Length; f++)
        {
            if (skipIndicies[f])
            {
                continue;
            }

            int i0 = its.Triangles[f * 3] * 3, i1 = its.Triangles[(f * 3) + 1] * 3, i2 = its.Triangles[(f * 3) + 2] * 3;

            // its_face_normal: (v1 - v0).cross(v2 - v0).normalized()
            float ax = vs[i1] - vs[i0], ay = vs[i1 + 1] - vs[i0 + 1], az = vs[i1 + 2] - vs[i0 + 2];
            float bx = vs[i2] - vs[i0], by = vs[i2 + 1] - vs[i0 + 1], bz = vs[i2 + 2] - vs[i0 + 2];
            float nx = (ay * bz) - (az * by), ny = (az * bx) - (ax * bz), nz = (ax * by) - (ay * bx);
            (nx, ny, nz) = NormalizedF(nx, ny, nz);
            Vec3d projectedd = projection.Project(new Vec3d(vs[i0], vs[i0 + 1], vs[i0 + 2]));
            float px = (float)projectedd.X - vs[i0], py = (float)projectedd.Y - vs[i0 + 1], pz = (float)projectedd.Z - vs[i0 + 2];
            (px, py, pz) = NormalizedF(px, py, pz);
            float cosAlpha = (px * nx) + (py * ny) + (pz * nz);
            if (cosAlpha > threshold)
            {
                continue;
            }

            skipIndicies[f] = true;
        }
    }

    private static (float, float, float) NormalizedF(float x, float y, float z)
    {
        float n2 = (x * x) + (y * y) + (z * z);
        if (n2 > 0)
        {
            float n = MathF.Sqrt(n2);
            return (x / n, y / n, z / n);
        }

        return (x, y, z);
    }

    private static CutMesh ToCgal(EmbossMesh its, bool[] skipIndicies, bool flip)
    {
        int nv = its.Vertices.Length / 3;
        var useVertices = new bool[nv];
        for (int f = 0; f < skipIndicies.Length; f++)
        {
            if (skipIndicies[f])
            {
                continue;
            }

            for (int k = 0; k < 3; k++)
            {
                useVertices[its.Triangles[(f * 3) + k]] = true;
            }
        }

        var result = new CutMesh();
        var toFiltrated = new int[nv];
        for (int i = 0; i < nv; i++)
        {
            if (useVertices[i])
            {
                toFiltrated[i] = result.AddVertex(its.Vertices[i * 3], its.Vertices[(i * 3) + 1], its.Vertices[(i * 3) + 2]);
            }
        }

        for (int f = 0; f < skipIndicies.Length; f++)
        {
            if (skipIndicies[f])
            {
                continue;
            }

            int a = toFiltrated[its.Triangles[f * 3]], b = toFiltrated[its.Triangles[(f * 3) + 1]], c = toFiltrated[its.Triangles[(f * 3) + 2]];
            _ = flip ? result.AddFace(c, b, a) : result.AddFace(a, b, c);
        }

        return result;
    }

    // ---- IntersectingElement 与形状网格 ----

    /// <summary>IntersectingElement::Type（存 3 位）。</summary>
    internal enum ElementType : byte
    {
        Edge1 = 0,
        Face1 = 1,
        Edge2 = 2,
        Face2 = 3,
        Undefined = 4,
    }

    internal readonly record struct IntersectingElement(uint ShapePointIndex, byte Attr)
    {
        public static IntersectingElement Default => new(uint.MaxValue, byte.MaxValue);

        public IntersectingElement SetType(ElementType t) => this with { Attr = unchecked((byte)(Attr + (int)t - (int)Type)) };

        public IntersectingElement SetIsFirst() => this with { Attr = unchecked((byte)(Attr + 8)) };

        public IntersectingElement SetIsLast() => this with { Attr = unchecked((byte)(Attr + 16)) };

        public ElementType Type => (ElementType)(Attr % 8);

        public bool IsFirst => Attr >= 8 && Attr < 16;

        public bool IsLast => Attr >= 16;
    }

    /// <summary>形状侧壁网格与其边、面来源（原版 edge_shape_map / face_shape_map 属性）。</summary>
    private sealed class ShapeMesh(CutMesh mesh)
    {
        public CutMesh Mesh { get; } = mesh;

        /// <summary>按边号；口沿边为 <see cref="IntersectingElement.Default"/>。</summary>
        public List<IntersectingElement> EdgeShape { get; } = [];

        public List<IntersectingElement> FaceShape { get; } = [];
    }

    private static ShapeMesh ToCgal(List<ExPolygon> shapes, IProjection projection)
    {
        var result = new ShapeMesh(new CutMesh());
        if (shapes.Count == 0)
        {
            return result;
        }

        CutMesh mesh = result.Mesh;
        var indices = new List<int>();
        void InsertContour(List<Point2> polygon)
        {
            indices.Clear();
            int numVerticesOld = mesh.VertexCount;
            foreach (Point2 polygonPoint in polygon)
            {
                (Vec3d front, Vec3d back) = projection.CreateFrontBack(polygonPoint);
                indices.Add(mesh.AddVertex(front));
                indices.Add(mesh.AddVertex(back));
            }

            uint contourIndex = (uint)(numVerticesOld / 2);
            for (int i = 0; i < indices.Count; i += 2)
            {
                bool isFirst = i == 0;
                bool isLast = i + 2 >= indices.Count;
                int j = isLast ? 0 : (i + 2);
                int fi1 = mesh.AddFace(indices[i], indices[j], indices[i + 1]);
                int ei1 = FindEdge(mesh, fi1, indices[i + 1], indices[i]);
                int ei2 = FindEdge(mesh, fi1, indices[j], indices[i + 1]);
                int fi2 = mesh.AddFace(indices[j], indices[j + 1], indices[i + 1]);
                var element = new IntersectingElement(contourIndex, (byte)ElementType.Undefined);
                if (isFirst)
                {
                    element = element.SetIsFirst();
                }

                if (isLast)
                {
                    element = element.SetIsLast();
                }

                SetAt(result.EdgeShape, ei1, element = element.SetType(ElementType.Edge1));
                SetAt(result.FaceShape, fi1, element = element.SetType(ElementType.Face1));
                SetAt(result.EdgeShape, ei2, element = element.SetType(ElementType.Edge2));
                SetAt(result.FaceShape, fi2, element.SetType(ElementType.Face2));
                ++contourIndex;
            }
        }

        foreach (ExPolygon shape in shapes)
        {
            InsertContour(shape.Contour);
            foreach (List<Point2> hole in shape.Holes)
            {
                InsertContour(hole);
            }
        }

        while (result.EdgeShape.Count < mesh.EdgeCount)
        {
            result.EdgeShape.Add(IntersectingElement.Default);
        }

        while (result.FaceShape.Count < mesh.FaceCount)
        {
            result.FaceShape.Add(IntersectingElement.Default);
        }

        return result;
    }

    private static int FindEdge(CutMesh mesh, int fi, int from, int to)
    {
        if (fi < 0)
        {
            return -1;
        }

        int hi = CutMesh.Halfedge(fi);
        while (mesh.Target(hi) != to)
        {
            hi = CutMesh.Next(hi);
        }

        return mesh.Edge(hi);
    }

    private static void SetAt(List<IntersectingElement> list, int index, IntersectingElement value)
    {
        if (index < 0)
        {
            return;
        }

        while (list.Count <= index)
        {
            list.Add(IntersectingElement.Default);
        }

        list[index] = value;
    }

    // ---- 模型数据（原版 cgal_model 及其属性 v:IntersectingElement、e:is_constrained） ----

    /// <summary>一个模型的（细分后）网格、交点来源与交线边标记。</summary>
    private sealed class ModelData
    {
        private ModelData(CutMesh mesh, IntersectingElement?[] vertShape, bool[] ecm)
        {
            Mesh = mesh;
            VertShape = vertShape;
            Ecm = ecm;
        }

        public CutMesh Mesh { get; private set; }

        /// <summary>vert_shape_map：交点的来源；原顶点为 null。</summary>
        public IntersectingElement?[] VertShape { get; private set; }

        /// <summary>ecm：按边号的交线边标记。</summary>
        public bool[] Ecm { get; private set; }

        public static ModelData Plain(CutMesh mesh) => new(mesh, new IntersectingElement?[mesh.VertexCount], new bool[mesh.EdgeCount]);

        public void Replace(CutMesh mesh, IntersectingElement?[] vertShape, bool[] ecm)
        {
            Mesh = mesh;
            VertShape = vertShape;
            Ecm = ecm;
        }
    }

    private enum FaceType : byte
    {
        Inside,
        Outside,
        NotConstrained,
        InsideProcessed,
    }

    private sealed record CutAoi(List<int> Faces, List<int> Outlines);

    // ---- cut_from_model ----

    /// <summary>
    /// cut_from_model：模型与形状侧壁求交细分（mcut 接缝，见类说明 1），标内外面，向内泛洪，收集切出区域。
    /// 求交失败或无效时模型保持原样，返回空。
    /// </summary>
    private static List<CutAoi> CutFromModel(List<ModelData> models, int modelIndex, List<ExPolygon> shapes, ShapeMesh cgalShape, ExPolygonsIndices s2i)
    {
        ModelData model = models[modelIndex];
        if (model.Mesh.FaceCount == 0 || cgalShape.Mesh.FaceCount == 0 || !NativeMcut.Available)
        {
            return [];
        }

        if (!Corefine(model, cgalShape))
        {
            return [];
        }

        CutMesh mesh = model.Mesh;
        var faceTypeMap = new FaceType[mesh.FaceCount];
        Array.Fill(faceTypeMap, FaceType.NotConstrained);

        // Select inside and outside face in model
        SetFaceType(faceTypeMap, mesh, model.VertShape, model.Ecm, cgalShape.Mesh, s2i);

        // flood fill the other faces inside the region.
        FloodFillInner(mesh, faceTypeMap);
        return CreateCutAreaOfInterests(mesh, shapes, faceTypeMap);
    }

    /// <summary>容差（相对形状网格包围盒对角线）：交线段中点在侧壁上、交点在形状边上的判定。见类说明 1。</summary>
    private const double CorefineTolerance = 1e-7;

    /// <summary>
    /// corefine 的替代：mcut 源网格接缝 → 细分后的模型网格、ecm、vert_shape_map（见类说明 1）。返回 false 表示原版的"无交 / is_valid = false"（模型不切）。
    /// mcut 1.2.0 拒收多连通分量的切割网格（"Detected multiple connected components"），所以形状网格按连通分量（每条轮廓一根管）依次求交，
    /// 上一步的结果作为下一步的源网格。
    /// </summary>
    private static bool Corefine(ModelData model, ShapeMesh shape)
    {
        CutMesh sm = shape.Mesh;
        CutMesh mesh = model.Mesh;
        var root = new int[mesh.FaceCount];
        for (int f = 0; f < root.Length; f++)
        {
            root[f] = f;
        }

        var vertShape = new List<IntersectingElement?>(new IntersectingElement?[mesh.VertexCount]);
        bool any = false;
        foreach (List<int> component in ShapeComponents(sm))
        {
            int rc = CorefineComponent(ref mesh, ref root, vertShape, shape, component);
            if (rc == NativeMcut.Failed)
            {
                return false;
            }

            any |= rc == NativeMcut.Ok;
        }

        if (!any)
        {
            return false;
        }

        // 侧壁段：两端都是交点、中点在（未扰动的）形状侧壁上。
        var faceBoxes = new double[sm.FaceCount * 6];
        for (int f = 0; f < sm.FaceCount; f++)
        {
            Box(faceBoxes, f, sm.Point(sm.FaceVertex(f, 0)), sm.Point(sm.FaceVertex(f, 1)), sm.Point(sm.FaceVertex(f, 2)));
        }

        double tol = CorefineTolerance * Math.Max(Diagonal(faceBoxes, sm.FaceCount), 1.0);
        double tolSq = tol * tol;
        var faceTree = new PrimitiveTree(faceBoxes);
        bool OnWall(Vec3d pa, Vec3d pb)
        {
            var mid = new Vec3d((pa.X + pb.X) * 0.5, (pa.Y + pb.Y) * 0.5, (pa.Z + pb.Z) * 0.5);
            return faceTree.Nearest(mid, f => CutGeom.TriangleDistanceSq(mid, sm.Point(sm.FaceVertex(f, 0)), sm.Point(sm.FaceVertex(f, 1)), sm.Point(sm.FaceVertex(f, 2)))).DistSq <= tolSq;
        }

        if (!MergeComponentSteps(model.Mesh, ref mesh, root, vertShape, OnWall))
        {
            return false;
        }

        var ecm = new bool[mesh.EdgeCount];
        for (int e = 0; e < mesh.EdgeCount; e++)
        {
            int h = mesh.EdgeHalfedge(e);
            int a = mesh.Source(h), b = mesh.Target(h);
            ecm[e] = vertShape[a] is not null && vertShape[b] is not null && OnWall(mesh.Point(a), mesh.Point(b));
        }

        model.Replace(mesh, [.. vertShape], ecm);
        return true;
    }

    /// <summary>
    /// 逐分量求交后，前几步的三角化边（CGAL 一次求交时不存在）会被后几步的侧壁切出多余交点。按原模型面把三角形重新合并成区域（隔侧壁段分开），
    /// 只保留原顶点、形状边上的交点（edge_1 / edge_2）与原模型边上的交点，再重新剖分（同 <see cref="Retriangulate"/>）。失败时保持原样。
    /// </summary>
    private static bool MergeComponentSteps(CutMesh original, ref CutMesh mesh, int[] root, List<IntersectingElement?> vertShape, Func<Vec3d, Vec3d, bool> onWall)
    {
        int nOrig = original.VertexCount;
        int nv = mesh.VertexCount;
        var pos = new List<Vec3d>(nv);
        for (int v = 0; v < nv; v++)
        {
            pos.Add(mesh.Point(v));
        }

        int nf0 = original.FaceCount;
        var boxes = new double[nf0 * 6];
        for (int f = 0; f < nf0; f++)
        {
            Box(boxes, f, original.Point(original.FaceVertex(f, 0)), original.Point(original.FaceVertex(f, 1)), original.Point(original.FaceVertex(f, 2)));
        }

        double tol = CorefineTolerance * Math.Max(Diagonal(boxes, nf0), 1.0);
        double tolSq = tol * tol;
        var tree = new PrimitiveTree(boxes);
        var hits = new List<int>();
        bool OnOriginalEdge(Vec3d p)
        {
            hits.Clear();
            tree.Query([p.X - tol, p.Y - tol, p.Z - tol, p.X + tol, p.Y + tol, p.Z + tol], hits);
            foreach (int f in hits)
            {
                for (int k = 0; k < 3; k++)
                {
                    if (CutGeom.SegmentDistanceSq(p, original.Point(original.FaceVertex(f, k)), original.Point(original.FaceVertex(f, (k + 1) % 3))) <= tolSq)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        var keep = new bool[nv];
        bool anyDrop = false;
        for (int v = 0; v < nv; v++)
        {
            IntersectingElement? ie = vertShape[v];
            keep[v] = v < nOrig || ie is null
                || ie.Value.Type is ElementType.Edge1 or ElementType.Edge2
                || OnOriginalEdge(pos[v]);
            anyDrop |= !keep[v];
        }

        if (!anyDrop)
        {
            return true;
        }

        int nf = mesh.FaceCount;
        var polys = new List<int>[nf];
        var directed = new Dictionary<long, int>();
        for (int f = 0; f < nf; f++)
        {
            polys[f] = [mesh.FaceVertex(f, 0), mesh.FaceVertex(f, 1), mesh.FaceVertex(f, 2)];
            for (int k = 0; k < 3; k++)
            {
                directed[DirKey(polys[f][k], polys[f][(k + 1) % 3])] = f;
            }
        }

        bool IsWall(int a, int b) => vertShape[a] is not null && vertShape[b] is not null && onWall(pos[a], pos[b]);
        List<(int Orig, int A, int B, int C)>? tris = null;
        for (int attempt = 0; attempt <= nf; attempt++)
        {
            tris = Retriangulate(polys, root, directed, IsWall, keep, pos, original, true, out bool changed);
            if (tris is null || !changed)
            {
                break;
            }
        }

        if (tris is null)
        {
            return true;
        }

        SplitDegenerate(tris, pos);
        Collections.StableSort.SortBy(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(tris), t => t.Orig);
        var result = new CutMesh();
        var final = new int[nv];
        var newShape = new List<IntersectingElement?>(nv);
        for (int v = 0; v < nv; v++)
        {
            final[v] = -1;
            if (keep[v])
            {
                final[v] = result.AddVertex(pos[v]);
                newShape.Add(vertShape[v]);
            }
        }

        foreach ((int _, int a, int b, int c) in tris)
        {
            _ = result.AddFace(final[a], final[b], final[c]);
        }

        mesh = result;
        vertShape.Clear();
        vertShape.AddRange(newShape);
        return true;
    }

    /// <summary>形状网格的连通分量（按面共用顶点），各分量的面号升序，分量按最小面号排列。</summary>
    private static List<List<int>> ShapeComponents(CutMesh sm)
    {
        var parent = new int[sm.VertexCount];
        for (int v = 0; v < parent.Length; v++)
        {
            parent[v] = v;
        }

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }

            return x;
        }

        for (int f = 0; f < sm.FaceCount; f++)
        {
            for (int k = 1; k < 3; k++)
            {
                int a = Find(sm.FaceVertex(f, 0)), b = Find(sm.FaceVertex(f, k));
                if (a != b)
                {
                    parent[Math.Max(a, b)] = Math.Min(a, b);
                }
            }
        }

        var result = new List<List<int>>();
        var index = new Dictionary<int, int>();
        for (int f = 0; f < sm.FaceCount; f++)
        {
            int r = Find(sm.FaceVertex(f, 0));
            if (!index.TryGetValue(r, out int i))
            {
                i = result.Count;
                index[r] = i;
                result.Add([]);
            }

            result[i].Add(f);
        }

        return result;
    }

    /// <summary>
    /// 一个形状分量的求交：mesh 换成细分后的网格（原顶点保持序号、新点追加），root 为各面的原模型面号，vertShape 追加新交点的来源。
    /// 返回 <see cref="NativeMcut.Ok"/>、<see cref="NativeMcut.NoSeam"/>（不相交，网格不变）或 <see cref="NativeMcut.Failed"/>（含原版 is_valid = false）。
    /// </summary>
    private static int CorefineComponent(ref CutMesh mesh, ref int[] root, List<IntersectingElement?> vertShape, ShapeMesh shape, List<int> component)
    {
        CutMesh src = mesh;
        CutMesh sm = shape.Mesh;
        (double[] srcV, uint[] srcF) = src.ToArrays();

        // 分量的切割网格（顶点按首次出现重编号）。
        var local = new Dictionary<int, int>();
        var cutVl = new List<double>();
        var cutF = new uint[component.Count * 3];
        for (int i = 0; i < component.Count; i++)
        {
            for (int k = 0; k < 3; k++)
            {
                int v = sm.FaceVertex(component[i], k);
                if (!local.TryGetValue(v, out int lv))
                {
                    lv = local.Count;
                    local[v] = lv;
                    Vec3d p = sm.Point(v);
                    cutVl.Add(p.X);
                    cutVl.Add(p.Y);
                    cutVl.Add(p.Z);
                }

                cutF[(i * 3) + k] = (uint)lv;
            }
        }

        int rc = NativeMcut.SeamCorefine(srcV, srcF, [.. cutVl], cutF, out NativeMcut.McutComponents seam);
        if (rc != NativeMcut.Ok)
        {
            return rc == NativeMcut.NoSeam ? rc : NativeMcut.Failed;
        }

        Vec3d delta = seam.Perturbation.Length == 3 ? new Vec3d(seam.Perturbation[0], seam.Perturbation[1], seam.Perturbation[2]) : default;
        int nOrig = src.VertexCount;
        int nf = src.FaceCount;

        // 临时顶点：原顶点保持序号，其余（交点、分割点）按 mcut 次序追加。
        var pos = new List<Vec3d>(nOrig + (seam.Vertices.Length / 3));
        for (int v = 0; v < nOrig; v++)
        {
            pos.Add(src.Point(v));
        }

        int nm = seam.Vertices.Length / 3;
        var cvt = new int[nm];
        for (int k = 0; k < nm; k++)
        {
            uint m = seam.VertexMap[k];
            if (m != NativeMcut.McutComponents.Undefined && m < (uint)nOrig)
            {
                cvt[k] = (int)m;
            }
            else
            {
                cvt[k] = pos.Count;
                pos.Add(new Vec3d(seam.Vertices[k * 3], seam.Vertices[(k * 3) + 1], seam.Vertices[(k * 3) + 2]));
            }
        }

        int nt = pos.Count;
        var isSeamT = new bool[nt];
        foreach (uint s in seam.SeamVertices)
        {
            isSeamT[cvt[s]] = true;
        }

        // 源网格面的查询树与容差。
        var srcBoxes = new double[nf * 6];
        for (int f = 0; f < nf; f++)
        {
            Box(srcBoxes, f, src.Point(src.FaceVertex(f, 0)), src.Point(src.FaceVertex(f, 1)), src.Point(src.FaceVertex(f, 2)));
        }

        double srcTol = CorefineTolerance * Math.Max(Diagonal(srcBoxes, nf), 1.0);
        double srcTolSq = srcTol * srcTol;
        var srcTree = new PrimitiveTree(srcBoxes);
        var hits = new List<int>();

        // 分量侧壁（平移到 mcut 实际用的位置）上的最近边 / 面查询；树里的号为分量内序号。
        var sp = new Vec3d[sm.VertexCount];
        for (int v = 0; v < sp.Length; v++)
        {
            Vec3d p = sm.Point(v);
            sp[v] = new Vec3d(p.X + delta.X, p.Y + delta.Y, p.Z + delta.Z);
        }

        var faceBoxes = new double[component.Count * 6];
        var compEdges = new List<int>();
        var seenEdge = new HashSet<int>();
        for (int i = 0; i < component.Count; i++)
        {
            int f = component[i];
            Box(faceBoxes, i, sp[sm.FaceVertex(f, 0)], sp[sm.FaceVertex(f, 1)], sp[sm.FaceVertex(f, 2)]);
            for (int k = 0; k < 3; k++)
            {
                int e = sm.Edge((3 * f) + k);
                if (seenEdge.Add(e))
                {
                    compEdges.Add(e);
                }
            }
        }

        var edgeBoxes = new double[compEdges.Count * 6];
        for (int i = 0; i < compEdges.Count; i++)
        {
            int h = sm.EdgeHalfedge(compEdges[i]);
            Box(edgeBoxes, i, sp[sm.Source(h)], sp[sm.Target(h)], sp[sm.Target(h)]);
        }

        double tol = CorefineTolerance * Math.Max(Diagonal(faceBoxes, component.Count), 1.0);
        double tolSq = tol * tol;
        var faceTree = new PrimitiveTree(faceBoxes);
        var edgeTree = new PrimitiveTree(edgeBoxes);
        double FaceDist(Vec3d p, int i)
        {
            int f = component[i];
            return CutGeom.TriangleDistanceSq(p, sp[sm.FaceVertex(f, 0)], sp[sm.FaceVertex(f, 1)], sp[sm.FaceVertex(f, 2)]);
        }

        double EdgeDist(Vec3d p, int i)
        {
            int h = sm.EdgeHalfedge(compEdges[i]);
            return CutGeom.SegmentDistanceSq(p, sp[sm.Source(h)], sp[sm.Target(h)]);
        }

        (int Index, double DistSq) NearestFace(Vec3d p) => faceTree.Nearest(p, i => FaceDist(p, i));
        (int Index, double DistSq) NearestEdge(Vec3d p) => edgeTree.Nearest(p, i => EdgeDist(p, i));

        bool OnSourceEdge(Vec3d p)
        {
            hits.Clear();
            srcTree.Query([p.X - srcTol, p.Y - srcTol, p.Z - srcTol, p.X + srcTol, p.Y + srcTol, p.Z + srcTol], hits);
            foreach (int f in hits)
            {
                for (int k = 0; k < 3; k++)
                {
                    if (CutGeom.SegmentDistanceSq(p, src.Point(src.FaceVertex(f, k)), src.Point(src.FaceVertex(f, (k + 1) % 3))) <= srcTolSq)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        bool OnFace(int f, List<int> verts)
        {
            Vec3d a = src.Point(src.FaceVertex(f, 0)), b = src.Point(src.FaceVertex(f, 1)), c = src.Point(src.FaceVertex(f, 2));
            foreach (int v in verts)
            {
                if (CutGeom.TriangleDistanceSq(pos[v], a, b, c) > srcTolSq)
                {
                    return false;
                }
            }

            return true;
        }

        // mcut 对"无边被切断而被分割"的源面，其子多边形的 FACE_MAP 偶尔指向相邻源面（实测 a_cube_square），
        // 故源面号按几何重定：多边形的全部顶点都落在（容差内）该源三角形上；mcut 给的面号优先，其次按序号最小。
        int ResolveOrig(uint mapped, List<int> verts)
        {
            if (mapped < (uint)nf && OnFace((int)mapped, verts))
            {
                return (int)mapped;
            }

            double[] qb = [double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity, double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity];
            foreach (int v in verts)
            {
                Vec3d p = pos[v];
                qb[0] = Math.Min(qb[0], p.X - srcTol);
                qb[1] = Math.Min(qb[1], p.Y - srcTol);
                qb[2] = Math.Min(qb[2], p.Z - srcTol);
                qb[3] = Math.Max(qb[3], p.X + srcTol);
                qb[4] = Math.Max(qb[4], p.Y + srcTol);
                qb[5] = Math.Max(qb[5], p.Z + srcTol);
            }

            hits.Clear();
            srcTree.Query(qb, hits);
            foreach (int f in hits)
            {
                if (OnFace(f, verts))
                {
                    return f;
                }
            }

            return mapped < (uint)nf ? (int)mapped : -1;
        }

        // 接缝多边形（临时顶点号）与所属源面。
        int np = seam.FaceSizes.Length;
        var polys = new List<int>[np];
        var polyOrig = new int[np];
        {
            int po = 0;
            for (int p = 0; p < np; p++)
            {
                int size = (int)seam.FaceSizes[p];
                polys[p] = new List<int>(size);
                for (int k = 0; k < size; k++)
                {
                    polys[p].Add(cvt[seam.Faces[po + k]]);
                }

                po += size;
                polyOrig[p] = ResolveOrig(seam.FaceMap[p], polys[p]);
                if (polyOrig[p] < 0)
                {
                    return NativeMcut.Failed;
                }
            }
        }

        // 侧壁段：多边形边恰被同一源三角形的两个多边形共用、两端为交点、中点在侧壁上（排除 mcut 的分割线段）。
        var directed = new Dictionary<long, int>();
        var edgeUse = new Dictionary<long, (int Count, int Orig, bool Same)>();
        for (int p = 0; p < np; p++)
        {
            List<int> poly = polys[p];
            for (int k = 0; k < poly.Count; k++)
            {
                int a = poly[k], b = poly[(k + 1) % poly.Count];
                directed[DirKey(a, b)] = p;
                long key = a < b ? DirKey(a, b) : DirKey(b, a);
                edgeUse[key] = edgeUse.TryGetValue(key, out (int Count, int Orig, bool Same) u)
                    ? (u.Count + 1, u.Orig, u.Same && u.Orig == polyOrig[p])
                    : (1, polyOrig[p], true);
            }
        }

        var wallEdge = new HashSet<long>();
        foreach (KeyValuePair<long, (int Count, int Orig, bool Same)> kv in edgeUse)
        {
            int a = (int)(kv.Key >> 32), b = (int)(kv.Key & 0xFFFFFFFF);
            if (kv.Value.Count != 2 || !kv.Value.Same || !isSeamT[a] || !isSeamT[b])
            {
                continue;
            }

            Vec3d pa = pos[a], pb = pos[b];
            var mid = new Vec3d((pa.X + pb.X) * 0.5, (pa.Y + pb.Y) * 0.5, (pa.Z + pb.Z) * 0.5);
            if (NearestFace(mid).DistSq <= tolSq)
            {
                _ = wallEdge.Add(kv.Key);
            }
        }

        bool IsWall(int a, int b) => wallEdge.Contains(a < b ? DirKey(a, b) : DirKey(b, a));

        // 去掉 mcut 的分割产物（CGAL 不产生）：非交点的新点（分割线落在源边上的点），以及既不在源边上、也不在形状边上的交点（分割线与侧壁的交点）。
        var keep = new bool[nt];
        for (int v = 0; v < nt; v++)
        {
            keep[v] = v < nOrig
                || (isSeamT[v] && (OnSourceEdge(pos[v]) || NearestEdge(pos[v]).DistSq <= tolSq));
        }

        List<(int Orig, int A, int B, int C)>? tris = Retriangulate(polys, polyOrig, directed, IsWall, keep, pos, src);
        if (tris is null)
        {
            // 合并失败（区域不是带孔单多边形或剖分失败）：保留全部点，逐多边形剖分。
            Array.Fill(keep, true);
            tris = Retriangulate(polys, polyOrig, null, IsWall, keep, pos, src);
            if (tris is null)
            {
                return NativeMcut.Failed;
            }
        }

        var covered = new bool[nf];
        foreach (int m in polyOrig)
        {
            covered[m] = true;
        }

        for (int f = 0; f < nf; f++)
        {
            if (!covered[f])
            {
                tris.Add((f, src.FaceVertex(f, 0), src.FaceVertex(f, 1), src.FaceVertex(f, 2)));
            }
        }

        // vert_shape_map 需用扰动位置判定，先算好，再把新点投回未扰动位置。
        var elements = new IntersectingElement?[nt];
        for (int v = nOrig; v < nt; v++)
        {
            if (!keep[v] || !isSeamT[v])
            {
                continue;
            }

            Vec3d p = pos[v];
            (int e, double de) = NearestEdge(p);
            IntersectingElement element;
            if (e >= 0 && de <= tolSq)
            {
                element = shape.EdgeShape[compEdges[e]];
            }
            else
            {
                (int f, _) = NearestFace(p);
                if (f < 0)
                {
                    return NativeMcut.Failed;
                }

                element = shape.FaceShape[component[f]];
            }

            if (element.ShapePointIndex == uint.MaxValue)
            {
                // there is unexpected intersection: Top (or Bottom) shape contour edge (or vertex) intersection
                return NativeMcut.Failed;
            }

            elements[v] = element;
        }

        // 新点一律按约束重算（扰动时投回原位；不扰动时也把 mcut 的舍入误差换成 Cramer 解，轴向平面上精确）。
        Unperturb(pos, keep, nOrig, src, srcTree, srcTol, sm, sp, component, faceTree, tol);

        SplitDegenerate(tris, pos);

        // 面按原模型面号稳定排序。
        int[] oldRoot = root;
        Collections.StableSort.SortBy(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(tris), t => oldRoot[t.Orig]);

        // 新网格：源顶点 + 保留的新点。
        var result = new CutMesh();
        var final = new int[nt];
        Array.Fill(final, -1);
        for (int v = 0; v < nt; v++)
        {
            if (keep[v])
            {
                final[v] = result.AddVertex(pos[v]);
            }
        }

        var newRoot = new int[tris.Count];
        int nfNew = 0;
        foreach ((int o, int a, int b, int c) in tris)
        {
            if (result.AddFace(final[a], final[b], final[c]) >= 0)
            {
                newRoot[nfNew++] = oldRoot[o];
            }
        }

        for (int v = nOrig; v < nt; v++)
        {
            if (keep[v])
            {
                vertShape.Add(elements[v]);
            }
        }

        mesh = result;
        root = newRoot.AsSpan(0, nfNew).ToArray();
        return NativeMcut.Ok;
    }

    /// <summary>
    /// 投回未扰动位置后，恰落在源边上的交点（扰动前的退化位置，如形状角点正在源三角形对角边上）会使一侧三角形面积为零。
    /// 按 CGAL 的结果（该点细分这条源边两侧的面）修正：去掉零面积三角形 (a, b, c)（c 在 ab 上），把隔 ab 相邻的三角形 (b, a, d) 拆成 (b, c, d) 与 (c, a, d)。
    /// </summary>
    private static void SplitDegenerate(List<(int Orig, int A, int B, int C)> tris, List<Vec3d> pos)
    {
        for (int guard = 0; guard < tris.Count; guard++)
        {
            int bad = -1, a = 0, b = 0, c = 0;
            for (int t = 0; t < tris.Count && bad < 0; t++)
            {
                (int _, int x, int y, int z) = tris[t];
                int[] vs = [x, y, z];
                for (int k = 0; k < 3; k++)
                {
                    Vec3d p0 = pos[vs[k]], p1 = pos[vs[(k + 1) % 3]], p2 = pos[vs[(k + 2) % 3]];
                    Vec3d e = CutGeom.Sub(p1, p0);
                    double len2 = CutGeom.Dot(e, e);
                    Vec3d n = CutGeom.Cross(e, CutGeom.Sub(p2, p0));
                    double t2 = CutGeom.Dot(CutGeom.Sub(p2, p0), e);
                    if (len2 > 0 && CutGeom.Dot(n, n) <= 1e-24 * len2 * len2 && t2 > 0 && t2 < len2)
                    {
                        bad = t;
                        a = vs[k];
                        b = vs[(k + 1) % 3];
                        c = vs[(k + 2) % 3];
                        break;
                    }
                }
            }

            if (bad < 0)
            {
                return;
            }

            int nb = -1, d = -1;
            for (int t = 0; t < tris.Count && nb < 0; t++)
            {
                (int _, int x, int y, int z) = tris[t];
                int[] vs = [x, y, z];
                for (int k = 0; k < 3; k++)
                {
                    if (vs[k] == b && vs[(k + 1) % 3] == a)
                    {
                        nb = t;
                        d = vs[(k + 2) % 3];
                        break;
                    }
                }
            }

            if (nb < 0)
            {
                return;
            }

            int orig = tris[nb].Orig;
            tris[nb] = (orig, b, c, d);
            tris.Insert(nb + 1, (orig, c, a, d));
            tris.RemoveAt(bad < nb ? bad : bad + 1);
        }
    }

    private static long DirKey(int a, int b) => ((long)a << 32) | (uint)b;

    private static double Diagonal(double[] boxes, int count)
    {
        double[] b = [double.PositiveInfinity, double.PositiveInfinity, double.PositiveInfinity, double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity];
        for (int i = 0; i < count; i++)
        {
            for (int k = 0; k < 3; k++)
            {
                b[k] = Math.Min(b[k], boxes[(i * 6) + k]);
                b[3 + k] = Math.Max(b[3 + k], boxes[(i * 6) + 3 + k]);
            }
        }

        return count == 0 ? 0 : Math.Sqrt(((b[3] - b[0]) * (b[3] - b[0])) + ((b[4] - b[1]) * (b[4] - b[1])) + ((b[5] - b[2]) * (b[5] - b[2])));
    }

    /// <summary>
    /// 重新三角化接缝多边形（替代 mcut 的 FACE_TRIANGULATION）：同一原三角形内、隔着非交线边相邻的多边形合并成区域，
    /// 区域边界去掉 !keep 的点后按带孔多边形剖分（原面平面内投影、整数化，<see cref="PolygonTriangulation"/>，不加新点）。
    /// CGAL 在原三角形内对交线做约束三角化，同样不加新点，所以三角形数与 CGAL 相同（n + 2h − 2），连线不同。
    /// <paramref name="directed"/> 为 null 时每个多边形单独成区。失败返回 null。
    /// </summary>
    private static List<(int Orig, int A, int B, int C)>? Retriangulate(
        List<int>[] polys, int[] polyOrig, Dictionary<long, int>? directed, Func<int, int, bool> isWall, bool[] keep, List<Vec3d> pos, CutMesh src)
        => Retriangulate(polys, polyOrig, directed, isWall, keep, pos, src, false, out _);

    /// <summary>同上；<paramref name="keepOnFail"/> 时失败的区域（须全为三角形）原样输出、其顶点改为保留（<paramref name="changed"/>），调用方重跑直到不再变化。</summary>
    private static List<(int Orig, int A, int B, int C)>? Retriangulate(
        List<int>[] polys, int[] polyOrig, Dictionary<long, int>? directed, Func<int, int, bool> isWall, bool[] keep, List<Vec3d> pos, CutMesh src,
        bool keepOnFail, out bool changed)
    {
        changed = false;
        int np = polys.Length;
        var parent = new int[np];
        for (int p = 0; p < np; p++)
        {
            parent[p] = p;
        }

        int Find(int x)
        {
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }

            return x;
        }

        if (directed is not null)
        {
            for (int p = 0; p < np; p++)
            {
                List<int> poly = polys[p];
                for (int k = 0; k < poly.Count; k++)
                {
                    int a = poly[k], b = poly[(k + 1) % poly.Count];
                    if (directed.TryGetValue(DirKey(b, a), out int q) && polyOrig[q] == polyOrig[p] && !isWall(a, b))
                    {
                        int ra = Find(p), rb = Find(q);
                        if (ra != rb)
                        {
                            parent[Math.Max(ra, rb)] = Math.Min(ra, rb);
                        }
                    }
                }
            }
        }

        // 区域按首个多边形序号排列。
        var regions = new List<List<int>>();
        var rootRegion = new Dictionary<int, int>();
        for (int p = 0; p < np; p++)
        {
            int r = Find(p);
            if (!rootRegion.TryGetValue(r, out int idx))
            {
                idx = regions.Count;
                rootRegion[r] = idx;
                regions.Add([]);
            }

            regions[idx].Add(p);
        }

        var result = new List<(int Orig, int A, int B, int C)>();
        foreach (List<int> region in regions)
        {
            int orig = polyOrig[region[0]];
            int mark = result.Count;

            // 边界有向边：反向边不在本区域内。
            var inRegion = new HashSet<long>();
            foreach (int p in region)
            {
                List<int> poly = polys[p];
                for (int k = 0; k < poly.Count; k++)
                {
                    _ = inRegion.Add(DirKey(poly[k], poly[(k + 1) % poly.Count]));
                }
            }

            var next = new Dictionary<int, int>();
            var starts = new List<int>();
            foreach (int p in region)
            {
                List<int> poly = polys[p];
                for (int k = 0; k < poly.Count; k++)
                {
                    int a = poly[k], b = poly[(k + 1) % poly.Count];
                    if (inRegion.Contains(DirKey(b, a)))
                    {
                        continue;
                    }

                    if (!next.TryAdd(a, b))
                    {
                        goto RegionFailed; // 区域在顶点处自接触
                    }

                    starts.Add(a);
                }
            }

            // 串成环，跳过 !keep 的点。
            var loops = new List<List<int>>();
            var used = new HashSet<int>();
            foreach (int s0 in starts)
            {
                if (used.Contains(s0))
                {
                    continue;
                }

                var loop = new List<int>();
                int cur = s0;
                while (used.Add(cur))
                {
                    if (keep[cur])
                    {
                        loop.Add(cur);
                    }

                    if (!next.TryGetValue(cur, out cur))
                    {
                        goto RegionFailed;
                    }
                }

                if (cur != s0 || loop.Count < 3)
                {
                    goto RegionFailed;
                }

                loops.Add(loop);
            }

            if (loops.Count == 1 && loops[0].Count == 3)
            {
                // 三角形区域原样输出（mcut 的多边形与源面同向）；零面积的由 SplitDegenerate 处理。
                result.Add((orig, loops[0][0], loops[0][1], loops[0][2]));
                continue;
            }

            // 原面平面内的二维坐标（与面法向同向为逆时针）。
            Vec3d fa = src.Point(src.FaceVertex(orig, 0)), fb = src.Point(src.FaceVertex(orig, 1)), fc = src.Point(src.FaceVertex(orig, 2));
            Vec3d n = CutGeom.Cross(CutGeom.Sub(fb, fa), CutGeom.Sub(fc, fa));
            double ax = Math.Abs(n.X), ay = Math.Abs(n.Y), az = Math.Abs(n.Z);
            (double U, double V) To2d(Vec3d p) =>
                az >= ax && az >= ay ? (n.Z > 0 ? (p.X, p.Y) : (p.Y, p.X))
                : ax >= ay ? (n.X > 0 ? (p.Y, p.Z) : (p.Z, p.Y))
                : (n.Y > 0 ? (p.Z, p.X) : (p.X, p.Z));

            double minU = double.PositiveInfinity, minV = double.PositiveInfinity, maxU = double.NegativeInfinity, maxV = double.NegativeInfinity;
            foreach (List<int> loop in loops)
            {
                foreach (int v in loop)
                {
                    (double u, double w) = To2d(Pos(v));
                    minU = Math.Min(minU, u);
                    maxU = Math.Max(maxU, u);
                    minV = Math.Min(minV, w);
                    maxV = Math.Max(maxV, w);
                }
            }

            double cu = (minU + maxU) * 0.5, cv = (minV + maxV) * 0.5;
            double half = Math.Max(Math.Max(maxU - minU, maxV - minV) * 0.5, 1e-12);
            double scale = (1L << 29) / half;
            Point2 To2i(int v)
            {
                (double u, double w) = To2d(Pos(v));
                return new Point2((long)Math.Floor(((u - cu) * scale) + 0.5), (long)Math.Floor(((w - cv) * scale) + 0.5));
            }

            // 外环（面积最大且为正）在前，其余为孔（负面积）。
            var areas = new double[loops.Count];
            int outer = -1;
            for (int l = 0; l < loops.Count; l++)
            {
                double a2 = 0;
                List<int> loop = loops[l];
                for (int k = 0; k < loop.Count; k++)
                {
                    (double u0, double v0) = To2d(Pos(loop[k]));
                    (double u1, double v1) = To2d(Pos(loop[(k + 1) % loop.Count]));
                    a2 += (u0 * v1) - (u1 * v0);
                }

                areas[l] = a2;
                if (a2 > 0)
                {
                    if (outer >= 0)
                    {
                        goto RegionFailed; // 一个区域只能有一个外环
                    }

                    outer = l;
                }
            }

            if (outer < 0)
            {
                goto RegionFailed;
            }

            var ringLoops = new List<List<int>> { loops[outer] };
            for (int l = 0; l < loops.Count; l++)
            {
                if (l != outer)
                {
                    ringLoops.Add(loops[l]);
                }
            }

            var lengths = new int[ringLoops.Count];
            var offsets = new int[ringLoops.Count];
            int total = 0;
            for (int r = 0; r < ringLoops.Count; r++)
            {
                offsets[r] = total;
                lengths[r] = ringLoops[r].Count;
                total += lengths[r];
            }

            var pts = new Point2[total];
            for (int r = 0; r < ringLoops.Count; r++)
            {
                for (int k = 0; k < lengths[r]; k++)
                {
                    pts[offsets[r] + k] = To2i(ringLoops[r][k]);
                }
            }

            var outTris = new Triangle[PolygonTriangulation.MaxTriangleCount(lengths)];
            TriangulationResult tr = PolygonTriangulation.Triangulate(pts, lengths, outTris);
            if (!tr.IsOk)
            {
                goto RegionFailed;
            }

            for (int t = 0; t < tr.TriangleCount; t++)
            {
                Triangle tri = outTris[t];
                int a = ringLoops[tri.A.Ref.Ring][tri.A.Ref.Vertex];
                int b = ringLoops[tri.B.Ref.Ring][tri.B.Ref.Vertex];
                int c = ringLoops[tri.C.Ref.Ring][tri.C.Ref.Vertex];
                Point2 pa = tri.A.Point, pb = tri.B.Point, pc = tri.C.Point;
                double cross = ((double)(pb.X - pa.X) * (pc.Y - pa.Y)) - ((double)(pb.Y - pa.Y) * (pc.X - pa.X));
                result.Add(cross > 0 ? (orig, a, b, c) : (orig, a, c, b));
            }
            continue;

        RegionFailed:
            result.RemoveRange(mark, result.Count - mark);
            if (!keepOnFail)
            {
                return null;
            }

            foreach (int p in region)
            {
                if (polys[p].Count != 3)
                {
                    return null;
                }

                result.Add((polyOrig[p], polys[p][0], polys[p][1], polys[p][2]));
                foreach (int v in polys[p])
                {
                    if (!keep[v])
                    {
                        keep[v] = true;
                        changed = true;
                    }
                }
            }
        }

        return result;

        Vec3d Pos(int v) => pos[v];
    }

    /// <summary>
    /// mcut 扰动的回退：mcut 在扰动后的形状上求交，新顶点因此偏离原位 |delta|。把每个新顶点投回（最小位移）
    /// 它所在的约束交集：原三角形平面、所在原边（含共面相邻面的对角边）、未扰动的形状侧壁平面（依此优先，最多 3 个独立约束）。
    /// 结果与 CGAL 精确交点仅差舍入；无约束可用的顶点（分割点）只受原平面约束。
    /// </summary>
    private static void Unperturb(List<Vec3d> pos, bool[] keep, int nOrig, CutMesh src, PrimitiveTree srcTree, double srcTol, CutMesh sm, Vec3d[] sp, List<int> component, PrimitiveTree faceTree, double tol)
    {
        var hits = new List<int>();
        var rows = new List<(Vec3d N, double D)>();
        double srcTolSq = srcTol * srcTol, tolSq = tol * tol;
        for (int v = nOrig; v < pos.Count; v++)
        {
            if (!keep[v])
            {
                continue;
            }

            Vec3d p = pos[v];
            rows.Clear();

            // 原面平面
            hits.Clear();
            srcTree.Query([p.X - srcTol, p.Y - srcTol, p.Z - srcTol, p.X + srcTol, p.Y + srcTol, p.Z + srcTol], hits);
            var edgeRows = new List<(Vec3d N, double D)>();
            foreach (int f in hits)
            {
                Vec3d a = src.Point(src.FaceVertex(f, 0)), b = src.Point(src.FaceVertex(f, 1)), c = src.Point(src.FaceVertex(f, 2));
                if (CutGeom.TriangleDistanceSq(p, a, b, c) > srcTolSq)
                {
                    continue;
                }

                Vec3d n = CutGeom.Cross(CutGeom.Sub(b, a), CutGeom.Sub(c, a));
                rows.Add((n, CutGeom.Dot(n, a)));
                Vec3d[] tri = [a, b, c];
                for (int k = 0; k < 3; k++)
                {
                    Vec3d e0 = tri[k], e1 = tri[(k + 1) % 3];
                    if (CutGeom.SegmentDistanceSq(p, e0, e1) <= srcTolSq)
                    {
                        Vec3d en = CutGeom.Cross(CutGeom.Sub(e1, e0), n);
                        edgeRows.Add((en, CutGeom.Dot(en, e0)));
                    }
                }
            }

            rows.AddRange(edgeRows);

            // 未扰动的侧壁平面（用扰动位置判定所在侧壁）
            hits.Clear();
            faceTree.Query([p.X - tol, p.Y - tol, p.Z - tol, p.X + tol, p.Y + tol, p.Z + tol], hits);
            foreach (int i in hits)
            {
                int f = component[i];
                Vec3d pa = sp[sm.FaceVertex(f, 0)], pb = sp[sm.FaceVertex(f, 1)], pc = sp[sm.FaceVertex(f, 2)];
                if (CutGeom.TriangleDistanceSq(p, pa, pb, pc) > tolSq)
                {
                    continue;
                }

                Vec3d a = sm.Point(sm.FaceVertex(f, 0)), b = sm.Point(sm.FaceVertex(f, 1)), c = sm.Point(sm.FaceVertex(f, 2));
                Vec3d n = CutGeom.Cross(CutGeom.Sub(b, a), CutGeom.Sub(c, a));
                rows.Add((n, CutGeom.Dot(n, a)));
            }

            // Gram-Schmidt 只用来挑独立约束（最多 3 个）；求解用原始行（Cramer），轴向平面上的坐标因此精确（如 z = 0 面上 z 恰为 0）。
            var q = new List<Vec3d>(3);
            var chosen = new List<(Vec3d N, double D)>(3);
            foreach ((Vec3d n0, double d0) in rows)
            {
                double len0 = Math.Sqrt(CutGeom.Dot(n0, n0));
                if (len0 == 0)
                {
                    continue;
                }

                Vec3d r = new(n0.X / len0, n0.Y / len0, n0.Z / len0);
                foreach (Vec3d qj in q)
                {
                    double t = CutGeom.Dot(r, qj);
                    r = new Vec3d(r.X - (t * qj.X), r.Y - (t * qj.Y), r.Z - (t * qj.Z));
                }

                double len = Math.Sqrt(CutGeom.Dot(r, r));
                if (len < 1e-6)
                {
                    continue;
                }

                q.Add(new Vec3d(r.X / len, r.Y / len, r.Z / len));
                chosen.Add((n0, d0));
                if (q.Count == 3)
                {
                    break;
                }
            }

            Vec3d x = p;
            if (chosen.Count == 1)
            {
                (Vec3d n, double d) = chosen[0];
                double t = (d - CutGeom.Dot(n, p)) / CutGeom.Dot(n, n);
                x = new Vec3d(p.X + (t * n.X), p.Y + (t * n.Y), p.Z + (t * n.Z));
            }
            else if (chosen.Count >= 2)
            {
                if (chosen.Count == 2)
                {
                    // 两平面的交线上离 p 最近的点：补一个过 p、法向为交线方向的平面。
                    Vec3d dir = CutGeom.Cross(chosen[0].N, chosen[1].N);
                    chosen.Add((dir, CutGeom.Dot(dir, p)));
                }

                (Vec3d n1, double d1) = chosen[0];
                (Vec3d n2, double d2) = chosen[1];
                (Vec3d n3, double d3) = chosen[2];
                double det = Det3(n1.X, n1.Y, n1.Z, n2.X, n2.Y, n2.Z, n3.X, n3.Y, n3.Z);
                if (det != 0)
                {
                    x = new Vec3d(
                        Det3(d1, n1.Y, n1.Z, d2, n2.Y, n2.Z, d3, n3.Y, n3.Z) / det,
                        Det3(n1.X, d1, n1.Z, n2.X, d2, n2.Z, n3.X, d3, n3.Z) / det,
                        Det3(n1.X, n1.Y, d1, n2.X, n2.Y, d2, n3.X, n3.Y, d3) / det);
                }
            }

            pos[v] = x;
        }
    }

    private static double Det3(double a, double b, double c, double d, double e, double f, double g, double h, double i) =>
        (a * ((e * i) - (f * h))) - (b * ((d * i) - (f * g))) + (c * ((d * h) - (e * g)));

    private static void Box(double[] boxes, int i, Vec3d a, Vec3d b, Vec3d c)
    {
        boxes[i * 6] = Math.Min(a.X, Math.Min(b.X, c.X));
        boxes[(i * 6) + 1] = Math.Min(a.Y, Math.Min(b.Y, c.Y));
        boxes[(i * 6) + 2] = Math.Min(a.Z, Math.Min(b.Z, c.Z));
        boxes[(i * 6) + 3] = Math.Max(a.X, Math.Max(b.X, c.X));
        boxes[(i * 6) + 4] = Math.Max(a.Y, Math.Max(b.Y, c.Y));
        boxes[(i * 6) + 5] = Math.Max(a.Z, Math.Max(b.Z, c.Z));
    }

    private static bool IsFaceInside(int hi, CutMesh mesh, CutMesh shapeMesh, IntersectingElement?[] vertexShapeMap, ExPolygonsIndices shape2index)
    {
        int viFrom = mesh.Source(hi);
        int viTo = mesh.Target(hi);

        // This face has a constrained edge.
        IntersectingElement shapeFrom = vertexShapeMap[viFrom] ?? IntersectingElement.Default;
        IntersectingElement shapeTo = vertexShapeMap[viTo] ?? IntersectingElement.Default;

        // index into contour
        uint iFrom = shapeFrom.ShapePointIndex;
        uint iTo = shapeTo.ShapePointIndex;
        ElementType typeFrom = shapeFrom.Type;
        ElementType typeTo = shapeTo.Type;
        if (iFrom == iTo && typeFrom == typeTo)
        {
            // intersecting element must be face; count of vertices is twice as count of point in the contour
            uint i = iFrom * 2;

            // j is next contour point in vertices
            uint j = i + 2;
            if (shapeFrom.IsLast)
            {
                ExPolygonsIndex pointId = shape2index.Cvt(iFrom) with { PointIndex = 0 };
                j = shape2index.Cvt(pointId) * 2;
            }

            // opposit point(in triangle face) to edge
            Vec3d p = mesh.Point(mesh.Target(CutMesh.Next(hi)));

            // abc is source triangle face
            int abcp = typeFrom == ElementType.Face1
                ? CutGeom.Orientation(shapeMesh.Point((int)i), shapeMesh.Point((int)i + 1), shapeMesh.Point((int)j), p)
                : CutGeom.Orientation(shapeMesh.Point((int)j), shapeMesh.Point((int)i + 1), shapeMesh.Point((int)j + 1), p);
            return abcp > 0;
        }
        else if (iFrom < iTo || (iFrom == iTo && typeFrom < typeTo))
        {
            bool isLast = shapeTo.IsLast && shapeFrom.IsFirst;
            return !isLast;
        }
        else
        {
            bool isLast = shapeTo.IsFirst && shapeFrom.IsLast;
            return isLast;
        }
    }

    private static void SetFaceType(FaceType[] faceTypeMap, CutMesh mesh, IntersectingElement?[] vertexShapeMap, bool[] ecm, CutMesh shapeMesh, ExPolygonsIndices shape2index)
    {
        for (int ei = 0; ei < mesh.EdgeCount; ei++)
        {
            if (!ecm[ei])
            {
                continue;
            }

            int hi = mesh.EdgeHalfedge(ei);
            int fi = CutMesh.Face(hi);
            bool isInside = IsFaceInside(hi, mesh, shapeMesh, vertexShapeMap, shape2index);
            faceTypeMap[fi] = isInside ? FaceType.Inside : FaceType.Outside;
            int hiOp = mesh.Opposite(hi);
            if (hiOp < 0)
            {
                continue;
            }

            faceTypeMap[CutMesh.Face(hiOp)] = !isInside ? FaceType.Inside : FaceType.Outside;
        }
    }

    private static void FloodFillInner(CutMesh mesh, FaceType[] faceTypeMap)
    {
        var process = new List<int>(128);
        bool HasInsideNeighbor(int fi)
        {
            int hi = CutMesh.Halfedge(fi);
            for (int k = 0; k < 3; k++, hi = CutMesh.Next(hi))
            {
                int hiOpposite = mesh.Opposite(hi);
                if (hiOpposite >= 0 && faceTypeMap[CutMesh.Face(hiOpposite)] == FaceType.Inside)
                {
                    return true;
                }
            }

            return false;
        }

        for (int fi = 0; fi < mesh.FaceCount; fi++)
        {
            if (faceTypeMap[fi] != FaceType.NotConstrained || !HasInsideNeighbor(fi))
            {
                continue;
            }

            process.Add(fi);
            while (process.Count > 0)
            {
                int processFi = process[^1];
                process.RemoveAt(process.Count - 1);

                // Do not fill twice
                if (faceTypeMap[processFi] == FaceType.Inside)
                {
                    continue;
                }

                faceTypeMap[processFi] = FaceType.Inside;

                // check neighbor triangle
                int hi = CutMesh.Halfedge(processFi);
                for (int k = 0; k < 3; k++, hi = CutMesh.Next(hi))
                {
                    int hiOpposite = mesh.Opposite(hi);
                    if (hiOpposite < 0)
                    {
                        continue;
                    }

                    int fiOpposite = CutMesh.Face(hiOpposite);
                    if (faceTypeMap[fiOpposite] == FaceType.NotConstrained)
                    {
                        process.Add(fiOpposite);
                    }
                }
            }
        }
    }

    private static void CollectSurfaceData(Queue<int> process, List<int> faces, List<int> outlines, FaceType[] faceTypeMap, CutMesh mesh)
    {
        while (process.Count > 0)
        {
            int fi = process.Dequeue();

            // Do not process twice
            if (faceTypeMap[fi] == FaceType.InsideProcessed)
            {
                continue;
            }

            faceTypeMap[fi] = FaceType.InsideProcessed;
            faces.Add(fi);

            // check neighbor triangle
            int hi = CutMesh.Halfedge(fi);
            for (int k = 0; k < 3; k++, hi = CutMesh.Next(hi))
            {
                int hiOpposite = mesh.Opposite(hi);
                if (hiOpposite < 0)
                {
                    // open edge doesn't have opposit half edge
                    outlines.Add(hi);
                    continue;
                }

                FaceType side = faceTypeMap[CutMesh.Face(hiOpposite)];
                if (side == FaceType.Inside)
                {
                    process.Enqueue(CutMesh.Face(hiOpposite));
                }
                else if (side == FaceType.Outside)
                {
                    outlines.Add(hi);
                }
            }
        }
    }

    /// <summary>create_reduce_map：交线上由侧壁对角边（edge_2）产生的点合并到相邻非 edge_2 点（合并不得翻转周围三角形；先到先得）。结果按顶点：−1 为不合并。</summary>
    private static int[] CreateReduceMap(ModelData model)
    {
        CutMesh mesh = model.Mesh;
        IntersectingElement?[] vertShapeMap = model.VertShape;
        bool[] ecm = model.Ecm;
        var reductionMap = new int[mesh.VertexCount];
        Array.Fill(reductionMap, -1);
        List<int>[]? vertexFaces = null;

        bool IsReducibleVertex(int reductionFrom)
        {
            IntersectingElement? ie = vertShapeMap[reductionFrom];
            return ie is not null && ie.Value.Type == ElementType.Edge2;
        }

        void AddReduction(int hi)
        {
            int erase = mesh.Target(hi);
            int left = mesh.Source(hi);

            // check if it is first add
            if (reductionMap[erase] >= 0)
            {
                return;
            }

            // check that all triangles after reduction has 'erase' and 'left' vertex on same side of opposite line of vertex in triangle
            Vec3d vErase = mesh.Point(erase);
            Vec3d vLeft = mesh.Point(left);
            vertexFaces ??= mesh.VertexFaces();
            foreach (int fi in vertexFaces[erase])
            {
                // get vertices of rest
                int viA = -1, viB = -1;
                for (int k = 0; k < 3; k++)
                {
                    int vi = mesh.FaceVertex(fi, k);
                    if (vi == erase)
                    {
                        continue;
                    }

                    if (viA < 0)
                    {
                        viA = vi;
                    }
                    else
                    {
                        viB = vi;
                    }
                }

                // do not check triangle, which will be removed
                if (viA == left || viB == left)
                {
                    continue;
                }

                Vec3d vA = mesh.Point(viA);
                Vec3d vB = mesh.Point(viB);
                Vec3d vAb = CutGeom.Sub(vB, vA);
                Vec3d vAe = CutGeom.Sub(vErase, vA);
                Vec3d vAl = CutGeom.Sub(vLeft, vA);
                Vec3d n1 = CutGeom.Cross(vAb, vAe);
                Vec3d n2 = CutGeom.Cross(vAb, vAl);

                // check that normal has same direction
                if ((n1.X > 0) != (n2.X > 0) || (n1.Y > 0) != (n2.Y > 0) || (n1.Z > 0) != (n2.Z > 0))
                {
                    return; // this reduction will create CCW triangle
                }
            }

            reductionMap[erase] = left;
        }

        for (int ei = 0; ei < ecm.Length; ei++)
        {
            if (!ecm[ei])
            {
                continue;
            }

            int hi = mesh.EdgeHalfedge(ei);
            if (IsReducibleVertex(mesh.Target(hi)))
            {
                AddReduction(hi);
            }

            int hiOp = mesh.Opposite(hi);
            if (hiOp >= 0 && IsReducibleVertex(mesh.Target(hiOp)))
            {
                AddReduction(hiOp);
            }
        }

        return reductionMap;
    }

    private static List<CutAoi> CreateCutAreaOfInterests(CutMesh mesh, List<ExPolygon> shapes, FaceType[] faceTypeMap)
    {
        var result = new List<CutAoi>(shapes.Count * 2);

        // It is faster to use one queue for all cuts
        var process = new Queue<int>();
        for (int fi = 0; fi < mesh.FaceCount; fi++)
        {
            if (faceTypeMap[fi] != FaceType.Inside)
            {
                continue;
            }

            var cut = new CutAoi([], []);
            process.Enqueue(fi);
            CollectSurfaceData(process, cut.Faces, cut.Outlines, faceTypeMap, mesh);
            result.Add(cut);
        }

        return result;
    }
}
