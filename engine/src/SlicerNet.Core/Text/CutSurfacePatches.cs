using System;
using System.Collections.Generic;
using System.Linq;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mesh.Boolean;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Text;

internal static partial class SurfaceCutter
{
    private sealed class SurfacePatch(CutMesh mesh, int[] cvt)
    {
        public CutMesh Mesh { get; set; } = mesh;

        /// <summary>patch_source：本网格顶点 → 来源模型顶点（无则 −1）。</summary>
        public int[] Cvt { get; set; } = cvt;

        public List<List<int>> Loops { get; set; } = [];

        public BoundingBoxf3 Bb { get; set; }

        public int ModelId { get; set; }

        public int AoiId { get; set; }

        public int ShapeId { get; set; }

        public bool IsWholeAoi { get; set; } = true;

        /// <summary>diff_models 用：整块在其他模型内（删）。</summary>
        public bool FullInside { get; set; }

        /// <summary>diff_models 用：刚被裁过，可能分成多块。</summary>
        public bool JustCliped { get; set; }
    }

    private sealed class ModelCut2Index
    {
        public ModelCut2Index(List<List<CutAoi>> cuts)
        {
            Offsets = new List<int>(cuts.Count);
            int offset = 0;
            foreach (List<CutAoi> modelCuts in cuts)
            {
                Offsets.Add(offset);
                offset += modelCuts.Count;
            }

            Count = offset;
        }

        public List<int> Offsets { get; }

        public int Count { get; }
    }

    private static BoundingBoxf3 BoundingBox(CutAoi cut, CutMesh mesh)
    {
        Vec3d first = mesh.Point(mesh.FaceVertex(cut.Faces[0], 0));
        double[] min = [first.X, first.Y, first.Z];
        double[] max = [first.X, first.Y, first.Z];
        foreach (int fi in cut.Faces)
        {
            for (int k = 0; k < 3; k++)
            {
                Grow(min, max, mesh.Point(mesh.FaceVertex(fi, k)));
            }
        }

        return new BoundingBoxf3(new Vec3d(min[0], min[1], min[2]), new Vec3d(max[0], max[1], max[2]));
    }

    private static BoundingBoxf3 BoundingBox(CutMesh mesh)
    {
        if (mesh.VertexCount == 0)
        {
            return default;
        }

        Vec3d first = mesh.Point(0);
        double[] min = [first.X, first.Y, first.Z];
        double[] max = [first.X, first.Y, first.Z];
        for (int v = 0; v < mesh.VertexCount; v++)
        {
            Grow(min, max, mesh.Point(v));
        }

        return new BoundingBoxf3(new Vec3d(min[0], min[1], min[2]), new Vec3d(max[0], max[1], max[2]));
    }

    private static void Grow(double[] min, double[] max, Vec3d p)
    {
        for (int i = 0; i < 3; i++)
        {
            double c = At(p, i);
            if (min[i] > c)
            {
                min[i] = c;
            }

            if (max[i] < c)
            {
                max[i] = c;
            }
        }
    }

    /// <summary>create_surface_patch：按面集合建新网格（顶点按首次出现编号）；给了约简表时先替换顶点、丢掉退化三角形。</summary>
    private static SurfacePatch CreateSurfacePatch(List<int> fis, CutMesh mesh, int[]? rmap = null)
    {
        var cm = new CutMesh();
        var mesh2result = new Dictionary<int, int>();
        var cvt = new List<int>();
        Span<int> t = stackalloc int[3];
        foreach (int fi in fis)
        {
            bool existReduction = false;
            for (int k = 0; k < 3; k++)
            {
                int vi = mesh.FaceVertex(fi, k);
                if (rmap is not null && rmap[vi] >= 0)
                {
                    existReduction = true;
                    vi = rmap[vi];
                }

                if (!mesh2result.TryGetValue(vi, out int viCvt))
                {
                    viCvt = cm.AddVertex(mesh.Point(vi));
                    mesh2result[vi] = viCvt;
                    cvt.Add(vi);
                }

                t[k] = viCvt;
            }

            // prevent add reduced triangle
            if (existReduction && (t[0] == t[1] || t[1] == t[2] || t[2] == t[0]))
            {
                continue;
            }

            _ = cm.AddFace(t[0], t[1], t[2]);
        }

        return new SurfacePatch(cm, [.. cvt]);
    }

    private static List<BoundingBoxf3> CreateBbs(List<List<CutAoi>> cuts, List<ModelData> cutModels)
    {
        var bbs = new List<BoundingBoxf3>();
        for (int modelIndex = 0; modelIndex < cutModels.Count; ++modelIndex)
        {
            foreach (CutAoi cut in cuts[modelIndex])
            {
                bbs.Add(BoundingBox(cut, cutModels[modelIndex].Mesh));
            }
        }

        return bbs;
    }

    private static bool HasBbIntersection(BoundingBoxf3 bb, int modelIndex, List<BoundingBoxf3> bbs, ModelCut2Index m2i)
    {
        int start = m2i.Offsets[modelIndex];
        int next = modelIndex + 1;
        int end = next < m2i.Offsets.Count ? m2i.Offsets[next] : m2i.Count;
        for (int bbIndex = start; bbIndex < end; bbIndex++)
        {
            if (bb.Intersects(bbs[bbIndex]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// is_patch_inside_of_model：从切出面第 0 个顶点沿投影方向发射线，与模型三角形相交个数为奇则在内。
    /// 原版 AABB_tree::number_of_intersected_primitives 数相交图元（闭集，过边时两侧各算一次）；这里逐面精确判定，结果相同。
    /// </summary>
    private static bool IsPatchInsideOfModel(SurfacePatch patch, CutMesh model, IProject3d projection)
    {
        Vec3d a = patch.Mesh.Point(0);
        Vec3d b = projection.Project(a);
        int count = 0;
        for (int f = 0; f < model.FaceCount; f++)
        {
            if (CutGeom.RayHitsTriangle(a, b, model.Point(model.FaceVertex(f, 0)), model.Point(model.FaceVertex(f, 1)), model.Point(model.FaceVertex(f, 2))))
            {
                ++count;
            }
        }

        return (count % 2) == 1;
    }

    private static int GetShapePointIndex(CutAoi cut, ModelData model)
    {
        foreach (int hi in cut.Outlines)
        {
            IntersectingElement? ie = model.VertShape[model.Mesh.Source(hi)];
            if (ie is not null)
            {
                return (int)ie.Value.ShapePointIndex;
            }
        }

        return 0;
    }

    /// <summary>
    /// clip_cut：切出面减去另一模型（clipper 为翻转的模型，保留其体内 = 原模型外的部分）。mcut 代替 PMP::clip，见类说明 2。
    /// 成功裁剪返回 true；不可用、自交、无交或 mcut 失败时保持原样返回 false。裁剪后为空（整块在模型内）时标 <see cref="SurfacePatch.FullInside"/>。
    /// </summary>
    private static bool ClipCut(SurfacePatch cut, CutMesh clipper, IProject3d projection)
    {
        CutMesh tm = cut.Mesh;
        static bool IsMeshUsableForClip(CutMesh mesh) => !mesh.IsEmpty && mesh.VertexCount >= 3 && mesh.FaceCount > 0;
        if (!IsMeshUsableForClip(tm) || !IsMeshUsableForClip(clipper))
        {
            return false;
        }

        (double[] tv, uint[] tf) = tm.ToArrays();
        (double[] cv, uint[] cf) = clipper.ToArrays();

        // Hard-stop pathological inputs before entering corefinement internals.
        if (SelfIntersection.DoesSelfIntersect(tv, tm.TriangleArray()) || SelfIntersection.DoesSelfIntersect(cv, clipper.TriangleArray()))
        {
            return false;
        }

        // mcut 1.2.0 拒收多连通分量的源网格与切割网格：clipper 按连通分量逐个裁剪（保留各壳之外的部分，依次求交）；
        // 前一分量可能把切出面切成几块，之后每次裁剪前切出面也按连通分量拆开逐块裁剪再拼回。
        List<CutMesh> parts = ConnectedParts(clipper, out _);
        if (parts.Count == 1)
        {
            return ClipCutPart(cut, tv, tf, cv, cf);
        }

        bool clipped = false;
        foreach (CutMesh part in parts)
        {
            if (ClipPieces(cut, part, projection))
            {
                clipped = true;
                if (cut.FullInside)
                {
                    break;
                }
            }
        }

        return clipped;
    }

    /// <summary>
    /// 切出面按连通分量逐块用单分量 clipper 裁剪；未被切到的块再按 <see cref="IsPatchInsideOfModel"/> 判是否整块在该分量内（同 PMP::clip 去掉体内的分量）。
    /// 整块在内的丢弃，全部丢弃时标 <see cref="SurfacePatch.FullInside"/>。
    /// </summary>
    private static bool ClipPieces(SurfacePatch cut, CutMesh clipper, IProject3d projection)
    {
        (double[] qv, uint[] qf) = clipper.ToArrays();
        List<CutMesh> pieces = ConnectedParts(cut.Mesh, out List<int[]> maps);
        if (pieces.Count == 1)
        {
            (double[] pv, uint[] pf) = cut.Mesh.ToArrays();
            if (ClipCutPart(cut, pv, pf, qv, qf))
            {
                return true;
            }

            if (IsPatchInsideOfModel(cut, clipper, projection))
            {
                cut.FullInside = true;
                return true;
            }

            return false;
        }

        bool clipped = false;
        var result = new CutMesh();
        var cvt = new List<int>();
        for (int i = 0; i < pieces.Count; i++)
        {
            int[] map = maps[i];
            var piece = new SurfacePatch(pieces[i], [.. map.Select(v => cut.Cvt[v])]);
            (double[] pv, uint[] pf) = piece.Mesh.ToArrays();
            if (ClipCutPart(piece, pv, pf, qv, qf))
            {
                clipped = true;
            }
            else if (IsPatchInsideOfModel(piece, clipper, projection))
            {
                piece.FullInside = true;
                clipped = true;
            }

            if (piece.FullInside)
            {
                continue;
            }

            int vBase = result.VertexCount;
            for (int v = 0; v < piece.Mesh.VertexCount; v++)
            {
                _ = result.AddVertex(piece.Mesh.Point(v));
            }

            for (int f = 0; f < piece.Mesh.FaceCount; f++)
            {
                _ = result.AddFace(vBase + piece.Mesh.FaceVertex(f, 0), vBase + piece.Mesh.FaceVertex(f, 1), vBase + piece.Mesh.FaceVertex(f, 2));
            }

            cvt.AddRange(piece.Cvt);
        }

        if (!clipped)
        {
            return false;
        }

        if (result.FaceCount == 0)
        {
            cut.FullInside = true;
            return true;
        }

        cut.Mesh = result;
        cut.Cvt = [.. cvt];
        return true;
    }

    /// <summary>网格的连通分量（共用顶点）；只有一个时返回原网格。顶点与面在分量内保持原相对次序，<paramref name="vertexMaps"/> 为各分量的局部 → 原顶点号。</summary>
    private static List<CutMesh> ConnectedParts(CutMesh mesh, out List<int[]> vertexMaps)
    {
        vertexMaps = [];
        int nv = mesh.VertexCount;
        var parent = new int[nv];
        for (int v = 0; v < nv; v++)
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

        for (int f = 0; f < mesh.FaceCount; f++)
        {
            int a = Find(mesh.FaceVertex(f, 0));
            for (int k = 1; k < 3; k++)
            {
                int b = Find(mesh.FaceVertex(f, k));
                if (a != b)
                {
                    parent[Math.Max(a, b)] = Math.Min(a, b);
                    a = Math.Min(a, b);
                }
            }
        }

        var partOf = new Dictionary<int, int>();
        var faces = new List<List<int>>();
        for (int f = 0; f < mesh.FaceCount; f++)
        {
            int root = Find(mesh.FaceVertex(f, 0));
            if (!partOf.TryGetValue(root, out int id))
            {
                id = faces.Count;
                partOf[root] = id;
                faces.Add([]);
            }

            faces[id].Add(f);
        }

        if (faces.Count <= 1)
        {
            vertexMaps.Add([.. Enumerable.Range(0, nv)]);
            return [mesh];
        }

        var parts = new List<CutMesh>(faces.Count);
        var local = new int[nv];
        foreach (List<int> fs in faces)
        {
            var used = new SortedSet<int>();
            foreach (int f in fs)
            {
                for (int k = 0; k < 3; k++)
                {
                    _ = used.Add(mesh.FaceVertex(f, k));
                }
            }

            var part = new CutMesh();
            foreach (int v in used)
            {
                local[v] = part.AddVertex(mesh.Point(v));
            }

            foreach (int f in fs)
            {
                _ = part.AddFace(local[mesh.FaceVertex(f, 0)], local[mesh.FaceVertex(f, 1)], local[mesh.FaceVertex(f, 2)]);
            }

            parts.Add(part);
            vertexMaps.Add([.. used]);
        }

        return parts;
    }

    /// <summary>clip_cut 对单连通分量 clipper 的一次 mcut 裁剪（tv / tf 为 cut.Mesh 的数组）。</summary>
    private static bool ClipCutPart(SurfacePatch cut, double[] tv, uint[] tf, double[] cv, uint[] cf)
    {
        CutMesh tm = cut.Mesh;
        if (!NativeMcut.Available || NativeMcut.ClipFragments(tv, tf, cv, cf, out NativeMcut.McutComponents r) != NativeMcut.Ok)
        {
            return false;
        }

        // 无碎片 = 无交（原版访问器未见交点）；有部分切割的碎片时按无交处理（见类说明 2）。
        if (r.ComponentLocation.Length == 0)
        {
            return false;
        }

        foreach (uint loc in r.ComponentLocation)
        {
            if (loc != 1 && loc != 2)
            {
                return false;
            }
        }

        // 取 BELOW 碎片：原顶点按原序号次序在前，新点按 mcut 次序在后（Surface_mesh 删元素后 vertices() 仍按原序号遍历，新点追加在后）。
        int nSrc = tm.VertexCount;
        var keepOrig = new bool[nSrc];
        var tris = new List<(uint Orig, int A, int B, int C)>();
        var newKey = new Dictionary<(double, double, double), int>();
        var newPoints = new List<Vec3d>();
        int vBase = 0, tBase = 0;
        for (int c = 0; c < r.ComponentLocation.Length; c++)
        {
            int nv = (int)r.ComponentVertexCount[c];
            int nt = (int)r.ComponentTriangleCount[c];
            if (r.ComponentLocation[c] == 2)
            {
                var local = new int[nv];
                for (int k = 0; k < nv; k++)
                {
                    uint m = r.VertexMap[vBase + k];
                    if (m != NativeMcut.McutComponents.Undefined && m < (uint)nSrc)
                    {
                        keepOrig[m] = true;
                        local[k] = (int)m;
                    }
                    else
                    {
                        var key = (r.Vertices[(vBase + k) * 3], r.Vertices[((vBase + k) * 3) + 1], r.Vertices[((vBase + k) * 3) + 2]);
                        if (!newKey.TryGetValue(key, out int id))
                        {
                            id = -1 - newPoints.Count;
                            newKey[key] = id;
                            newPoints.Add(new Vec3d(key.Item1, key.Item2, key.Item3));
                        }

                        local[k] = id;
                    }
                }

                for (int t = 0; t < nt; t++)
                {
                    int g = tBase + t;
                    tris.Add((r.TriangleMap[g], local[(int)r.Triangles[g * 3] - vBase], local[(int)r.Triangles[(g * 3) + 1] - vBase], local[(int)r.Triangles[(g * 3) + 2] - vBase]));
                }
            }

            vBase += nv;
            tBase += nt;
        }

        var result = new CutMesh();
        var origTo = new int[nSrc];
        var newCvt = new List<int>();
        for (int v = 0; v < nSrc; v++)
        {
            if (keepOrig[v])
            {
                origTo[v] = result.AddVertex(tm.Point(v));
                newCvt.Add(cut.Cvt[v]);
            }
        }

        int newBase = result.VertexCount;
        foreach (Vec3d p in newPoints)
        {
            result.AddVertex(p);
            newCvt.Add(-1);
        }

        Collections.StableSort.SortBy(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(tris), x => x.Orig);
        int Map(int id) => id >= 0 ? origTo[id] : newBase + (-1 - id);
        foreach ((uint _, int a, int b, int c) in tris)
        {
            _ = result.AddFace(Map(a), Map(b), Map(c));
        }

        if (result.FaceCount == 0)
        {
            cut.FullInside = true; // 原版 clip 后 tm 为空，divide_patch / bounding_box 无定义；这里当作整块被覆盖删去
            return true;
        }

        cut.Mesh = result;
        cut.Cvt = [.. newCvt];
        return true;
    }

    private static SurfacePatch SeparatePatch(List<int> fis, SurfacePatch patch, int[] cvtFrom)
    {
        SurfacePatch patchNew = CreateSurfacePatch(fis, patch.Mesh);
        patchNew.Bb = BoundingBox(patchNew.Mesh);
        patchNew.AoiId = patch.AoiId;
        patchNew.ModelId = patch.ModelId;
        patchNew.ShapeId = patch.ShapeId;
        int[] cvt = patchNew.Cvt;
        for (int i = 0; i < cvt.Length; i++)
        {
            if (cvt[i] >= 0)
            {
                cvt[i] = cvtFrom[cvt[i]];
            }
        }

        return patchNew;
    }

    private static void DividePatch(int i, List<SurfacePatch> patches)
    {
        SurfacePatch patch = patches[i];
        patch.JustCliped = false;
        CutMesh cm = patch.Mesh;
        var isProcessed = new bool[cm.FaceCount];
        int[] cvtFrom = patch.Cvt;
        var fis = new List<int>(cm.FaceCount);
        var newPatches = new List<SurfacePatch>();
        var queue = new List<int>();
        for (int fiCm = 0; fiCm < cm.FaceCount; fiCm++)
        {
            if (isProcessed[fiCm])
            {
                continue;
            }

            queue.Add(fiCm);
            if (fis.Count != 0)
            {
                SurfacePatch patchN = SeparatePatch(fis, patch, cvtFrom);
                patchN.IsWholeAoi = false;
                newPatches.Add(patchN);
                fis.Clear();
            }

            // flood fill from triangle fi_cm to surrounding
            do
            {
                int fiQ = queue[^1];
                queue.RemoveAt(queue.Count - 1);
                if (isProcessed[fiQ])
                {
                    continue;
                }

                isProcessed[fiQ] = true;
                fis.Add(fiQ);

                // faces_around_face(halfedge(f))：依次为 3f+2、3f、3f+1 的对面
                int hi = CutMesh.Halfedge(fiQ);
                for (int k = 0; k < 3; k++, hi = CutMesh.Next(hi))
                {
                    int op = cm.Opposite(hi);
                    if (op < 0)
                    {
                        continue;
                    }

                    int fi = CutMesh.Face(op);
                    if (!isProcessed[fi])
                    {
                        queue.Add(fi);
                    }
                }
            }
            while (queue.Count > 0);
        }

        // speed up for only one patch - no dividing (the most common)
        if (newPatches.Count == 0)
        {
            patch.Bb = BoundingBox(cm);
            patch.IsWholeAoi = false;
        }
        else
        {
            // 原版 patch = separate_patch(...)：新对象的 is_whole_aoi 为缺省 true（照抄）
            patches[i] = SeparatePatch(fis, patch, cvtFrom);
            patches.AddRange(newPatches);
        }
    }

    private static void CollectOpenEdges(List<SurfacePatch> patches)
    {
        var openHalfEdges = new List<int>();
        foreach (SurfacePatch patch in patches)
        {
            openHalfEdges.Clear();
            CutMesh mesh = patch.Mesh;
            for (int fi = 0; fi < mesh.FaceCount; fi++)
            {
                int hi = CutMesh.Halfedge(fi);
                for (int k = 0; k < 3; k++, hi = CutMesh.Next(hi))
                {
                    if (mesh.Opposite(hi) < 0)
                    {
                        openHalfEdges.Add(hi);
                    }
                }
            }

            patch.Loops = CreateLoops(openHalfEdges, mesh);
        }
    }

    private static List<SurfacePatch> DiffModels(List<List<CutAoi>> cuts, List<ModelData> cutModels, List<CutMesh> models, IProject3d projection)
    {
        var m2i = new ModelCut2Index(cuts);
        List<BoundingBoxf3> bbs = CreateBbs(cuts, cutModels);
        var patches = new List<SurfacePatch>(m2i.Count);
        var aoiPatches = new List<SurfacePatch>();
        int index = 0;
        for (int modelIndex = 0; modelIndex < models.Count; ++modelIndex)
        {
            List<CutAoi> modelCuts = cuts[modelIndex];
            ModelData cutModel = cutModels[modelIndex];
            int[] vertexReductionMap = CreateReduceMap(cutModel);
            for (int cutIndex = 0; cutIndex < modelCuts.Count; ++cutIndex, ++index)
            {
                CutAoi cut = modelCuts[cutIndex];
                SurfacePatch patch = CreateSurfacePatch(cut.Faces, cutModel.Mesh, vertexReductionMap);
                patch.Bb = bbs[index];
                patch.AoiId = cutIndex;
                patch.ModelId = modelIndex;
                patch.ShapeId = GetShapePointIndex(cut, cutModel);
                patch.IsWholeAoi = true;

                aoiPatches.Clear();
                aoiPatches.Add(patch);
                for (int modelIndex2 = 0; modelIndex2 < models.Count; ++modelIndex2)
                {
                    // do not clip source model itself
                    if (modelIndex == modelIndex2)
                    {
                        continue;
                    }

                    foreach (SurfacePatch p in aoiPatches)
                    {
                        if (HasBbIntersection(p.Bb, modelIndex2, bbs, m2i) && ClipCut(p, models[modelIndex2], projection))
                        {
                            p.JustCliped = !p.FullInside;
                        }
                        else if (IsPatchInsideOfModel(p, models[modelIndex2], projection))
                        {
                            p.FullInside = true;
                        }
                    }

                    // erase full inside
                    for (int i = aoiPatches.Count; i != 0; --i)
                    {
                        if (aoiPatches[i - 1].FullInside)
                        {
                            aoiPatches.RemoveAt(i - 1);
                        }
                    }

                    // detection of full AOI inside of model
                    if (aoiPatches.Count == 0)
                    {
                        break;
                    }

                    // divide cliped into parts
                    int end = aoiPatches.Count;
                    for (int i = 0; i < end; ++i)
                    {
                        if (aoiPatches[i].JustCliped)
                        {
                            DividePatch(i, aoiPatches);
                        }
                    }
                }

                patches.AddRange(aoiPatches);
            }
        }

        // Also use outline inside of patches(made by non manifold models)
        CollectOpenEdges(patches);
        return patches;
    }

    private static bool IsOverWholeExpoly(SurfacePatch patch, List<List<CutAoi>> cutAois, List<ModelData> meshes) =>
        patch.IsWholeAoi && IsOverWholeExpoly(cutAois[patch.ModelId][patch.AoiId], meshes[patch.ModelId]);

    private static bool IsOverWholeExpoly(CutAoi cutAoi, ModelData model)
    {
        CutMesh mesh = model.Mesh;
        IntersectingElement?[] vertShapeMap = model.VertShape;
        foreach (int hi in cutAoi.Outlines)
        {
            IntersectingElement? ies = vertShapeMap[mesh.Source(hi)];
            IntersectingElement? iet = vertShapeMap[mesh.Target(hi)];
            if (ies is null || iet is null)
            {
                return false;
            }

            IntersectingElement ieS = ies.Value, ieT = iet.Value;
            uint iS = ieS.ShapePointIndex;
            uint iT = ieT.ShapePointIndex;
            if (iS == uint.MaxValue || iT == uint.MaxValue)
            {
                return false;
            }

            // made by same index
            if (iS == iT)
            {
                continue;
            }

            // order from source to target
            if (iS > iT)
            {
                (iS, iT) = (iT, iS);
                (ieS, ieT) = (ieT, ieS);
            }

            // Must be after fix order !!
            bool isLastPolygonSegment = ieS.IsFirst && ieT.IsLast;
            if (isLastPolygonSegment)
            {
                (iS, iT) = (iT, iS);
                (ieS, ieT) = (ieT, ieS);
            }

            // Is continous indices
            if (!isLastPolygonSegment && (ieS.IsLast || (iS + 1) != iT))
            {
                return false;
            }

            ElementType tS = ieS.Type;
            ElementType tT = ieT.Type;
            if (tS == ElementType.Undefined || tT == ElementType.Undefined)
            {
                return false;
            }

            // next segment must start with edge intersection
            if (tT != ElementType.Edge1)
            {
                return false;
            }

            // After face1 must be edge2 or face2
            if (tS == ElementType.Face1)
            {
                return false;
            }
        }

        // When all open edges are on contour than there is NO holes is shape
        bool IsOpen(int hi) => mesh.Opposite(hi) < 0;
        var opens = new HashSet<int>();
        foreach (int hi in cutAoi.Outlines)
        {
            if (IsOpen(hi))
            {
                opens.Add(hi);
            }
        }

        foreach (int fi in cutAoi.Faces)
        {
            int hi = CutMesh.Halfedge(fi);
            for (int k = 0; k < 3; k++, hi = CutMesh.Next(hi))
            {
                if (IsOpen(hi) && !opens.Contains(hi))
                {
                    return false; // not in contour
                }
            }
        }

        return true;
    }

    private static bool[] SelectPatches(
        ProjectionDistance[] bestDistances,
        List<SurfacePatch> patches,
        List<ExPolygon> shapes,
        Point2 bbMin,
        Point2 bbMax,
        ExPolygonsIndices s2i,
        List<List<CutAoi>> cutAois,
        List<ModelData> meshes,
        IProjection projection)
    {
        // extension to cover numerical mistake made by back projection patch from 3d to 2d
        long sx = bbMax.X - bbMin.X, sy = bbMax.Y - bbMin.Y;
        float extendDelta = (float)(sx + sy) / (float)(2 * 100);

        // vector of patches for shape
        var usedShapesPatches = new List<uint>[shapes.Count];
        for (int i = 0; i < usedShapesPatches.Length; i++)
        {
            usedShapesPatches[i] = [];
        }

        var inDistances = new bool[patches.Count];
        for (int di = 0; di < bestDistances.Length; di++)
        {
            ProjectionDistance d = bestDistances[di];
            if (d.PatchIndex == uint.MaxValue || inDistances[d.PatchIndex])
            {
                continue;
            }

            inDistances[d.PatchIndex] = true;
            ExPolygonsIndex id = s2i.Cvt((uint)di);
            usedShapesPatches[id.ExpolygonsIndex].Add(d.PatchIndex);
        }

        var shapesPatches = new List<uint>[shapes.Count];
        for (int i = 0; i < shapesPatches.Length; i++)
        {
            shapesPatches[i] = [];
        }

        for (int p = 0; p < patches.Count; p++)
        {
            shapesPatches[patches[p].ShapeId].Add((uint)p);
        }

        for (int shapeIndex = 0; shapeIndex < shapes.Count; shapeIndex++)
        {
            ExPolygon shape = shapes[shapeIndex];
            List<uint> usedShapePatches = usedShapesPatches[shapeIndex];
            if (usedShapePatches.Count == 0)
            {
                continue;
            }

            // is used all exist patches?（原版比较的是外层表的大小 used_shapes_patches.size()，即形状个数；照抄）
            if (usedShapesPatches.Length == shapesPatches[shapeIndex].Count)
            {
                continue;
            }

            if (usedShapePatches.Count == 1 && IsOverWholeExpoly(patches[(int)usedShapePatches[0]], cutAois, meshes))
            {
                continue;
            }

            // only shapes containing multiple patches or not full filled are back projected (hard processed)
            var fill = new List<ExPolygon>(usedShapePatches.Count);

            // Heuristics to predict which patch to be used need average patch depth
            double[] usedPatchesDepth = [double.MaxValue, DoubleMinNormal];
            foreach (uint patchIndex in usedShapePatches)
            {
                ExPolygon patchArea = ToExpoly(patches[(int)patchIndex], projection, usedPatchesDepth);
                fill.AddRange(EmbossClipper.OffsetEx(patchArea, extendDelta));
            }

            fill = EmbossClipper.UnionEx(fill);

            // not cutted area of expolygon
            List<ExPolygon> rest = EmbossClipper.DiffEx([shape], fill, safetyOffset: true);

            // already filled by multiple patches
            if (rest.Count == 0)
            {
                continue;
            }

            var patchShapes = new List<(uint PatchIndex, List<ExPolygon> Intersection, double DepthRangeCenterDistance)>();
            double usedPatchesDepthCenter = (usedPatchesDepth[0] + usedPatchesDepth[1]) / 2;

            // sort used_patches for faster search
            Collections.StableSort.Sort(usedShapePatches);
            foreach (uint patchIndex in shapesPatches[shapeIndex])
            {
                // check is patch already used
                if (usedShapePatches.BinarySearch(patchIndex) >= 0)
                {
                    continue;
                }

                double[] patcheDepthRange = [double.MaxValue, DoubleMinNormal];
                ExPolygon patchShape = ToExpoly(patches[(int)patchIndex], projection, patcheDepthRange);
                double depthCenter = (patcheDepthRange[0] + patcheDepthRange[1]) / 2;
                double depthRangeCenterDistance = Math.Abs(usedPatchesDepthCenter - depthCenter);
                List<ExPolygon> patchIntersection = EmbossClipper.IntersectionEx([patchShape], rest);
                if (patchIntersection.Count == 0)
                {
                    continue;
                }

                patchShapes.Add((patchIndex, patchIntersection, depthRangeCenterDistance));
            }

            // nothing to add
            if (patchShapes.Count == 0)
            {
                continue;
            }

            // only one solution to add
            if (patchShapes.Count == 1)
            {
                usedShapePatches.Add(patchShapes[0].PatchIndex);
                continue;
            }

            // Idea: Get depth range of used patches and add patches in order by distance to used depth center（原版 std::sort 不稳定，这里稳定）
            Collections.StableSort.SortBy(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(patchShapes), x => x.DepthRangeCenterDistance);
            foreach ((uint patchIndex, List<ExPolygon> intersectionArea, double _) in patchShapes)
            {
                // Check when exist some place to fill
                if (EmbossClipper.IntersectionEx(intersectionArea, rest).Count == 0)
                {
                    continue;
                }

                // Extend for sure
                List<ExPolygon> intersection = EmbossClipper.OffsetEx(intersectionArea, extendDelta);
                rest = EmbossClipper.DiffEx(rest, intersection, safetyOffset: true);
                usedShapePatches.Add(patchIndex);
                if (rest.Count == 0)
                {
                    break;
                }
            }
        }

        var result = new bool[patches.Count];
        foreach (List<uint> list in usedShapesPatches)
        {
            foreach (uint patchIndex in list)
            {
                result[patchIndex] = true;
            }
        }

        return result;
    }

    /// <summary>std::numeric_limits&lt;double&gt;::min()（最小正规数，不是最负值）。</summary>
    private const double DoubleMinNormal = 2.2250738585072014E-308;

    private static List<List<int>> CreateLoops(List<int> outlines, CutMesh mesh)
    {
        var loops = new List<List<int>>();
        var unclosed = new List<List<int>>();
        foreach (int hi in outlines)
        {
            int viS = mesh.Source(hi);
            int viT = mesh.Target(hi);
            int loopMove = -1;
            int loopConnect = -1;
            for (int c = 0; c < unclosed.Count; c++)
            {
                List<int> cut = unclosed[c];
                if (cut[^1] != viS)
                {
                    continue;
                }

                if (cut[0] == viT)
                {
                    loopMove = c; // cut closing
                }
                else
                {
                    loopConnect = c;
                }

                break;
            }

            if (loopMove >= 0)
            {
                loops.Add(unclosed[loopMove]);
                unclosed.RemoveAt(loopMove);
            }
            else if (loopConnect >= 0)
            {
                // try find tail to connect cut
                int loopTail = -1;
                for (int c = 0; c < unclosed.Count; c++)
                {
                    if (unclosed[c][0] == viT)
                    {
                        loopTail = c;
                        break;
                    }
                }

                if (loopTail >= 0)
                {
                    unclosed[loopConnect].AddRange(unclosed[loopTail]);
                    unclosed.RemoveAt(loopTail);
                }
                else
                {
                    unclosed[loopConnect].Add(viT);
                }
            }
            else
            {
                bool createCut = true;

                // try to insert to front of cut
                foreach (List<int> cut in unclosed)
                {
                    if (cut[0] != viT)
                    {
                        continue;
                    }

                    cut.Insert(0, viS);
                    createCut = false;
                    break;
                }

                if (createCut)
                {
                    unclosed.Add([viS, viT]);
                }
            }
        }

        return loops;
    }

    private static List<List<Point2>> UnprojectLoops(SurfacePatch patch, IProjection projection, double[] depthRange)
    {
        var polys = new List<List<Point2>>(patch.Loops.Count);
        var depth = new double[1];
        foreach (List<int> l in patch.Loops)
        {
            var pts = new List<Point2>(l.Count);
            foreach (int vi in l)
            {
                Vec3d p = patch.Mesh.Point(vi);
                depth[0] = 0;
                (double X, double Y)? p2 = projection.Unproject(p, depth);
                if (depthRange[0] > depth[0])
                {
                    depthRange[0] = depth[0];
                }

                if (depthRange[1] < depth[0])
                {
                    depthRange[1] = depth[0];
                }

                if (p2 is null)
                {
                    continue;
                }

                pts.Add(new Point2((long)p2.Value.X, (long)p2.Value.Y));
            }

            // minimal is triangle
            if (pts.Count < 3)
            {
                continue;
            }

            polys.Add(pts);
        }

        return polys;
    }

    private static ExPolygon ToExpoly(SurfacePatch patch, IProjection projection, double[] depthRange)
    {
        List<List<Point2>> polys = UnprojectLoops(patch, projection, depthRange);
        List<ExPolygon> expolys = EmbossClipper.UnionEx(polys, C1.PolyFillType.pftEvenOdd);
        if (expolys.Count == 1)
        {
            return expolys[0];
        }

        if (expolys.Count == 0)
        {
            return new ExPolygon([]);
        }

        // find biggest
        ExPolygon biggest = expolys[0];
        for (int index = 1; index < expolys.Count; ++index)
        {
            if (biggest.Contour.Count < expolys[index].Contour.Count)
            {
                biggest = expolys[index];
            }
        }

        return biggest;
    }

    private static SurfaceCut Patch2Cut(SurfacePatch patch)
    {
        CutMesh mesh = patch.Mesh;
        var vertices = new float[mesh.VertexCount * 3];
        for (int v = 0; v < mesh.VertexCount; v++)
        {
            Vec3d p = mesh.Point(v);
            vertices[v * 3] = (float)p.X;
            vertices[(v * 3) + 1] = (float)p.Y;
            vertices[(v * 3) + 2] = (float)p.Z;
        }

        var indices = new int[mesh.FaceCount * 3];
        for (int f = 0; f < mesh.FaceCount; f++)
        {
            int hi = CutMesh.Halfedge(f);
            indices[f * 3] = mesh.Source(hi);
            indices[(f * 3) + 1] = mesh.Target(hi);
            indices[(f * 3) + 2] = mesh.Target(CutMesh.Next(hi));
        }

        var contours = new List<int[]>(patch.Loops.Count);
        foreach (List<int> loop in patch.Loops)
        {
            contours.Add([.. loop]);
        }

        return new SurfaceCut(vertices, indices, contours);
    }

    private static SurfaceCut MergePatches(List<SurfacePatch> patches, bool[] mask)
    {
        var vertices = new List<float>();
        var indices = new List<int>();
        var contours = new List<int[]>();
        for (int index = 0; index < patches.Count; index++)
        {
            if (!mask[index])
            {
                continue;
            }

            SurfaceCut add = Patch2Cut(patches[index]);
            int offset = vertices.Count / 3;
            foreach (int[] c in add.Contours)
            {
                for (int i = 0; i < c.Length; i++)
                {
                    c[i] += offset;
                }

                contours.Add(c);
            }

            vertices.AddRange(add.Vertices);
            foreach (int t in add.Triangles)
            {
                indices.Add(t + offset);
            }
        }

        return new SurfaceCut([.. vertices], [.. indices], contours);
    }
}
