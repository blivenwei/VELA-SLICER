using System;
using System.Collections.Generic;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Paint;

/// <summary>细分新增节点超过 <see cref="TriangleSelector.SplitBudget"/>。</summary>
internal sealed class SplitBudgetExceededException() : Exception("Triangle selector split budget exceeded");

/// <summary>涂色结果的三角集：顶点（float）与三角形顶点下标（原版 indexed_triangle_set）。</summary>
internal sealed class PaintFacets
{
    /// <summary>顶点。</summary>
    public List<Vec3f> Vertices { get; } = [];

    /// <summary>三角形（三个顶点下标）。</summary>
    public List<Vec3i> Indices { get; } = [];

    /// <summary>顶点平铺为 xyz 数组。</summary>
    public float[] VertexArray()
    {
        var a = new float[Vertices.Count * 3];
        for (int i = 0; i < Vertices.Count; i++)
        {
            a[i * 3] = Vertices[i].X;
            a[(i * 3) + 1] = Vertices[i].Y;
            a[(i * 3) + 2] = Vertices[i].Z;
        }

        return a;
    }

    /// <summary>三角形平铺为下标数组。</summary>
    public int[] IndexArray()
    {
        var a = new int[Indices.Count * 3];
        for (int i = 0; i < Indices.Count; i++)
        {
            a[i * 3] = Indices[i].X;
            a[(i * 3) + 1] = Indices[i].Y;
            a[(i * 3) + 2] = Indices[i].Z;
        }

        return a;
    }
}

/// <summary>
/// 三角面涂色选择器：记录网格各三角形的涂色状态，按需递归细分使选区更细，并能压缩存取细分树
/// 〔照 Lix TriangleSelector.hpp/.cpp，逐函数翻译；SavedPainting 与调试用 verify_* 未译〕。
/// 原版以 tbb 并行的 remap_triangle_state 这里顺序执行（各三角形互不相干，结果相同）。
/// </summary>
internal sealed partial class TriangleSelector
{
    internal enum CursorType
    {
        /// <summary>圆（投影到视平面）。</summary>
        Circle,

        /// <summary>球。</summary>
        Sphere,

        /// <summary>指针。</summary>
        Pointer,

        /// <summary>高度区间（BBS）。</summary>
        HeightRange,

        /// <summary>填缝（BBS）。</summary>
        GapFill,
    }

    private enum Partition
    {
        First,
        Second,
    }

    /// <summary>三角形及其细分信息。由 PushTriangle 创建（顺带维护顶点引用计数）。释放后 C0 作空闲链表的 next。</summary>
    internal struct Triangle
    {
        /// <summary>顶点下标（指向 m_vertices）。</summary>
        internal int V0, V1, V2;

        /// <summary>未细分原始网格中的源三角形。</summary>
        internal int SourceTriangle;

        /// <summary>子三角形。</summary>
        internal int C0, C1, C2, C3;

        /// <summary>细分边数（0 = 叶）。</summary>
        internal int NumberOfSplits;

        /// <summary>一边细分时为被分边对顶点，二边细分时为两分边公共顶点，三边细分恒为 0。</summary>
        internal int SpecialSideIdx;

        /// <summary>是否被种子填充选中。</summary>
        internal bool SelectedBySeedFill;

        /// <summary>是否有效（false = 已释放待回收）。</summary>
        internal bool Valid;

        /// <summary>涂色状态（只对叶有意义）。</summary>
        internal EnforcerBlockerType State;

        /// <summary>新三角形：未细分、未选、有效；子下标未定义（这里为 0）。</summary>
        internal Triangle(int a, int b, int c, int sourceTriangle, EnforcerBlockerType initState)
        {
            V0 = a;
            V1 = b;
            V2 = c;
            SourceTriangle = sourceTriangle;
            State = initState;
            Valid = true;
        }

        /// <summary>第 i 个顶点下标。</summary>
        internal readonly int Vert(int i) => i == 0 ? V0 : (i == 1 ? V1 : V2);

        /// <summary>第 i 个子三角形。</summary>
        internal readonly int Child(int i) => i switch
        {
            0 => C0,
            1 => C1,
            2 => C2,
            _ => C3,
        };

        /// <summary>设第 i 个子三角形。</summary>
        internal void SetChild(int i, int value)
        {
            switch (i)
            {
                case 0:
                    C0 = value;
                    break;
                case 1:
                    C1 = value;
                    break;
                case 2:
                    C2 = value;
                    break;
                default:
                    C3 = value;
                    break;
            }
        }

        /// <summary>是否已细分。</summary>
        internal readonly bool IsSplit => NumberOfSplits != 0;

        internal void SetDivision(int sidesToSplit, int specialSideIdx)
        {
            NumberOfSplits = sidesToSplit;
            SpecialSideIdx = specialSideIdx;
        }
    }

    /// <summary>顶点：坐标 + 引用计数；释放后坐标 X 的位模式存空闲链表 next。</summary>
    internal struct Vertex
    {
        /// <summary>坐标。</summary>
        internal Vec3f V;

        /// <summary>引用计数。</summary>
        internal int RefCnt;

        /// <summary>新顶点，引用计数 0。</summary>
        internal Vertex(Vec3f v)
        {
            V = v;
        }
    }

    private readonly float[] _meshVertices;
    private readonly int[] _meshIndices;
    private readonly Vec3i[] _neighbors;
    private readonly Vec3f[] _faceNormals;

    private Vertex[] _vertices = [];
    private int _vertexCount;
    private Triangle[] _triangles = [];
    private int _triangleCount;

    // 失效三角形数（触发垃圾回收）。
    private int _invalidTriangles;

    // 边长下限的平方（原版初值 1，构造时不按 edge_limit 设置）。
    private float _edgeLimitSqr = 1f;

    private int _origSizeVertices;
    private int _origSizeIndices;

    private Cursor? _cursor;

    // 0 表示未初始化。
    private float _oldCursorRadiusSqr;

    private int _freeTrianglesHead = -1;
    private int _freeVerticesHead = -1;

    private long _splitNodes;

    /// <summary>
    /// 在网格上建选择器：<paramref name="vertices"/> 为 xyz 平铺 float，<paramref name="indices"/> 每 3 个一面。
    /// 邻面表同 its_face_neighbors，面法向同 its_face_normals。网格数组被引用保存，调用方不得再改。
    /// </summary>
    public TriangleSelector(float[] vertices, int[] indices, float edgeLimit = 0.6f)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        ArgumentNullException.ThrowIfNull(indices);
        _meshVertices = vertices;
        _meshIndices = indices;
        EdgeLimit = edgeLimit;

        int faces = indices.Length / 3;
        int[] flat = MeshSplit.FaceNeighbors(vertices.Length / 3, indices);
        _neighbors = new Vec3i[faces];
        _faceNormals = new Vec3f[faces];
        for (int f = 0; f < faces; f++)
        {
            _neighbors[f] = new Vec3i(flat[f * 3], flat[(f * 3) + 1], flat[(f * 3) + 2]);
            _faceNormals[f] = FaceNormal(MeshVertex(indices[f * 3]), MeshVertex(indices[(f * 3) + 1]), MeshVertex(indices[(f * 3) + 2]));
        }

        Reset();
    }

    /// <summary>构造时给定的边长参数（原版 m_edge_limit，只存不用）。</summary>
    public float EdgeLimit { get; }

    /// <summary>当前三角形总数（含细分节点与失效项）。</summary>
    public int TriangleCount => _triangleCount;

    /// <summary>当前顶点总数（含已释放项）。</summary>
    public int VertexCount => _vertexCount;

    /// <summary>原始网格三角形数。</summary>
    public int OriginalTriangleCount => _origSizeIndices;

    // face_normal_normalized：((v1 − v0) × (v2 − v1)).normalized().normalized()。
    private static Vec3f FaceNormal(Vec3f v0, Vec3f v1, Vec3f v2) => (v1 - v0).Cross(v2 - v1).Normalized().Normalized();

    private Vec3f MeshVertex(int i) => new(_meshVertices[i * 3], _meshVertices[(i * 3) + 1], _meshVertices[(i * 3) + 2]);

    private static int NextIdxModulo(int i, int n) => i + 1 == n ? 0 : i + 1;

    private static int PrevIdxModulo(int i, int n) => i == 0 ? n - 1 : i - 1;

    // ---- 存储 ----

    private void EnsureTriangleCapacity(int n)
    {
        if (_triangles.Length < n)
        {
            int cap = Math.Max(n, Math.Max(16, _triangles.Length * 2));
            Array.Resize(ref _triangles, cap);
        }
    }

    private void EnsureVertexCapacity(int n)
    {
        if (_vertices.Length < n)
        {
            int cap = Math.Max(n, Math.Max(16, _vertices.Length * 2));
            Array.Resize(ref _vertices, cap);
        }
    }

    private int AddTriangle(Triangle t)
    {
        EnsureTriangleCapacity(_triangleCount + 1);
        _triangles[_triangleCount] = t;
        return _triangleCount++;
    }

    private int AddVertex(Vec3f v)
    {
        EnsureVertexCapacity(_vertexCount + 1);
        _vertices[_vertexCount] = new Vertex(v);
        return _vertexCount++;
    }

    /// <summary>细分新增节点的预算：缺省不限；超过时细分抛 <see cref="SplitBudgetExceededException"/>。</summary>
    public long SplitBudget { get; set; } = long.MaxValue;

    /// <summary>累计新增的细分节点数（只增不减）。</summary>
    public long SplitNodes => _splitNodes;

    /// <summary>着色叶计数（只读计数器，不改选择行为）：启用时，三顶点全在内而赋状态、部分相交而叶已是目标状态提前返回，各计一次。</summary>
    public bool CountLanding { get; set; }

    /// <summary>着色叶数（见 <see cref="CountLanding"/>），调用方自行清零。</summary>
    public long LandedLeaves { get; set; }

    /// <summary>设细分边长下限（存其平方）。</summary>
    public void SetEdgeLimit(float edgeLimit) => _edgeLimitSqr = edgeLimit * edgeLimit;

    public void Reset()
    {
        _vertexCount = 0;
        _triangleCount = 0;
        _invalidTriangles = 0;
        _freeTrianglesHead = -1;
        _freeVerticesHead = -1;
        int nv = _meshVertices.Length / 3;
        EnsureVertexCapacity(nv);
        for (int i = 0; i < nv; i++)
        {
            AddVertex(MeshVertex(i));
        }

        int nf = _meshIndices.Length / 3;
        EnsureTriangleCapacity(nf);
        for (int i = 0; i < nf; i++)
        {
            PushTriangle(_meshIndices[i * 3], _meshIndices[(i * 3) + 1], _meshIndices[(i * 3) + 2], i);
        }

        _origSizeVertices = _vertexCount;
        _origSizeIndices = _triangleCount;
    }

    // 新三角形（优先复用空闲链表），三个顶点引用计数加一。
    private int PushTriangle(int a, int b, int c, int sourceTriangle, EnforcerBlockerType state = EnforcerBlockerType.None)
    {
        ++_vertices[a].RefCnt;
        ++_vertices[b].RefCnt;
        ++_vertices[c].RefCnt;
        int idx;
        if (_freeTrianglesHead == -1)
        {
            idx = AddTriangle(new Triangle(a, b, c, sourceTriangle, state));
        }
        else
        {
            idx = _freeTrianglesHead;
            _freeTrianglesHead = _triangles[idx].C0;
            --_invalidTriangles;
            _triangles[idx] = new Triangle(a, b, c, sourceTriangle, state);
        }

        return idx;
    }

    // ---- 邻接与中点 ----

    // 三角形 tr 在逆时针边 (vertexi, vertexj) 上的子三角形（前半或后半）；该边未分则 −1。
    private int NeighborChild(in Triangle tr, int vertexi, int vertexj, Partition partition)
    {
        if (tr.NumberOfSplits == 0)
        {
            return -1;
        }

        int edge = tr.V0 == vertexi ? 0 : (tr.V1 == vertexi ? 1 : 2);
        int childIdx;
        if (tr.NumberOfSplits == 1)
        {
            if (edge != NextIdxModulo(tr.SpecialSideIdx, 3))
            {
                // 子三角形在这条边上可能已再分。
                return NeighborChild(in _triangles[tr.Child(edge == tr.SpecialSideIdx ? 0 : 1)], vertexi, vertexj, partition);
            }

            childIdx = partition == Partition.First ? 0 : 1;
        }
        else if (tr.NumberOfSplits == 2)
        {
            if (edge == NextIdxModulo(tr.SpecialSideIdx, 3))
            {
                return NeighborChild(in _triangles[tr.C2], vertexi, vertexj, partition);
            }

            childIdx = edge == tr.SpecialSideIdx
                ? (partition == Partition.First ? 0 : 1)
                : (partition == Partition.First ? 2 : 0);
        }
        else
        {
            childIdx = edge switch
            {
                0 => partition == Partition.First ? 0 : 1,
                1 => partition == Partition.First ? 1 : 2,
                _ => partition == Partition.First ? 2 : 0,
            };
        }

        return tr.Child(childIdx);
    }

    private int NeighborChild(int itriangle, int vertexi, int vertexj, Partition partition) =>
        itriangle == -1 ? -1 : NeighborChild(in _triangles[itriangle], vertexi, vertexj, partition);

    // 贴着边 (vertexi, vertexj) 的一或两个子三角形。
    private static (int First, int Second) TriangleSubtriangles(in Triangle tr, int vertexi, int vertexj)
    {
        if (tr.NumberOfSplits == 0)
        {
            return (-1, -1);
        }

        int edge = tr.V0 == vertexi ? 0 : (tr.V1 == vertexi ? 1 : 2);
        if (tr.NumberOfSplits == 1)
        {
            return edge == NextIdxModulo(tr.SpecialSideIdx, 3)
                ? (tr.C0, tr.C1)
                : (tr.Child(edge == tr.SpecialSideIdx ? 0 : 1), -1);
        }

        if (tr.NumberOfSplits == 2)
        {
            return edge == NextIdxModulo(tr.SpecialSideIdx, 3) ? (tr.C2, -1)
                : edge == tr.SpecialSideIdx ? (tr.C0, tr.C1)
                : (tr.C2, tr.C0);
        }

        return edge == 0 ? (tr.C0, tr.C1)
            : edge == 1 ? (tr.C1, tr.C2)
            : (tr.C2, tr.C0);
    }

    private (int First, int Second) TriangleSubtriangles(int itriangle, int vertexi, int vertexj) =>
        itriangle == -1 ? (-1, -1) : TriangleSubtriangles(in _triangles[itriangle], vertexi, vertexj);

    // 逆时针边 (vertexi, vertexj) 已有的中点；未分则 −1。
    private int TriangleMidpoint(in Triangle tr, int vertexi, int vertexj)
    {
        if (tr.NumberOfSplits == 0)
        {
            return -1;
        }

        int edge = tr.V0 == vertexi ? 0 : (tr.V1 == vertexi ? 1 : 2);
        if (tr.NumberOfSplits == 1)
        {
            return edge == NextIdxModulo(tr.SpecialSideIdx, 3)
                ? _triangles[tr.C0].V2
                : TriangleMidpoint(in _triangles[tr.Child(edge == tr.SpecialSideIdx ? 0 : 1)], vertexi, vertexj);
        }

        if (tr.NumberOfSplits == 2)
        {
            return edge == NextIdxModulo(tr.SpecialSideIdx, 3)
                ? TriangleMidpoint(in _triangles[tr.C2], vertexi, vertexj)
                : edge == tr.SpecialSideIdx
                    ? _triangles[tr.C0].V1
                    : _triangles[tr.C1].V2;
        }

        return edge == 0 ? _triangles[tr.C0].V1
            : edge == 1 ? _triangles[tr.C1].V2
            : _triangles[tr.C2].V2;
    }

    private int TriangleMidpoint(int itriangle, int vertexi, int vertexj) =>
        itriangle == -1 ? -1 : TriangleMidpoint(in _triangles[itriangle], vertexi, vertexj);

    // 取已有中点，没有则新建（优先复用空闲顶点链表）。
    private int TriangleMidpointOrAllocate(int itriangle, int vertexi, int vertexj)
    {
        int midpoint = TriangleMidpoint(itriangle, vertexi, vertexj);
        if (midpoint == -1)
        {
            Vec3f c = 0.5f * (_vertices[vertexi].V + _vertices[vertexj].V);
            if (_freeVerticesHead == -1)
            {
                midpoint = AddVertex(c);
            }
            else
            {
                midpoint = _freeVerticesHead;
                _freeVerticesHead = BitConverter.SingleToInt32Bits(_vertices[midpoint].V.X);
                _vertices[midpoint].V = c;
            }
        }

        return midpoint;
    }

    // 第 child_idx 个子三角形的邻面（与之同深度者；不存在为 −1），分法同 split_triangle。
    private Vec3i ChildNeighbors(in Triangle tr, Vec3i neighbors, int childIdx)
    {
        int i = tr.SpecialSideIdx;
        int j = NextIdxModulo(i, 3);
        int k = NextIdxModulo(j, 3);
        switch (tr.NumberOfSplits)
        {
            case 1:
                return childIdx == 0
                    ? new Vec3i(neighbors[i], NeighborChild(neighbors[j], tr.Vert(k), tr.Vert(j), Partition.Second), tr.C1)
                    : new Vec3i(NeighborChild(neighbors[j], tr.Vert(k), tr.Vert(j), Partition.First), neighbors[k], tr.C0);
            case 2:
                return childIdx switch
                {
                    0 => new Vec3i(
                        NeighborChild(neighbors[i], tr.Vert(j), tr.Vert(i), Partition.Second),
                        tr.C1,
                        NeighborChild(neighbors[k], tr.Vert(i), tr.Vert(k), Partition.First)),
                    1 => new Vec3i(NeighborChild(neighbors[i], tr.Vert(j), tr.Vert(i), Partition.First), tr.C2, tr.C0),
                    _ => new Vec3i(neighbors[j], NeighborChild(neighbors[k], tr.Vert(i), tr.Vert(k), Partition.Second), tr.C1),
                };
            case 3:
                return childIdx switch
                {
                    0 => new Vec3i(
                        NeighborChild(neighbors[0], tr.V1, tr.V0, Partition.Second),
                        tr.C3,
                        NeighborChild(neighbors[2], tr.V0, tr.V2, Partition.First)),
                    1 => new Vec3i(
                        NeighborChild(neighbors[0], tr.V1, tr.V0, Partition.First),
                        NeighborChild(neighbors[1], tr.V2, tr.V1, Partition.Second),
                        tr.C3),
                    2 => new Vec3i(
                        NeighborChild(neighbors[1], tr.V2, tr.V1, Partition.First),
                        NeighborChild(neighbors[2], tr.V0, tr.V2, Partition.Second),
                        tr.C3),
                    _ => new Vec3i(tr.C1, tr.C2, tr.C0),
                };
            default:
                // 原版 assert(false)，out 未初始化。
                return Vec3i.None;
        }
    }

    // 同上，但同深度不存在时取上一层传下来的邻面。
    private static Vec3i ChildNeighborsPropagated(in Triangle tr, Vec3i neighborsPropagated, int childIdx, Vec3i childNeighbors)
    {
        int i = tr.SpecialSideIdx;
        int j = NextIdxModulo(i, 3);
        int k = NextIdxModulo(j, 3);
        int o0 = childNeighbors.X, o1 = childNeighbors.Y, o2 = childNeighbors.Z;

        void Replace(ref int slot, int neighborIdx)
        {
            if (slot == -1)
            {
                slot = neighborsPropagated[neighborIdx];
            }
        }

        switch (tr.NumberOfSplits)
        {
            case 1:
                if (childIdx == 0)
                {
                    Replace(ref o0, i);
                    Replace(ref o1, j);
                }
                else
                {
                    Replace(ref o0, j);
                    Replace(ref o1, k);
                }

                break;
            case 2:
                if (childIdx == 0)
                {
                    Replace(ref o0, i);
                    Replace(ref o2, k);
                }
                else if (childIdx == 1)
                {
                    Replace(ref o0, i);
                }
                else
                {
                    Replace(ref o0, j);
                    Replace(ref o1, k);
                }

                break;
            case 3:
                if (childIdx == 0)
                {
                    Replace(ref o0, 0);
                    Replace(ref o2, 2);
                }
                else if (childIdx == 1)
                {
                    Replace(ref o0, 0);
                    Replace(ref o1, 1);
                }
                else if (childIdx == 2)
                {
                    Replace(ref o0, 1);
                    Replace(ref o1, 2);
                }

                break;
            default:
                break;
        }

        return new Vec3i(o0, o1, o2);
    }

    // ---- 选择 ----

    /// <summary>含命中点 <paramref name="hit"/> 的未细分（叶）三角形，找不到为 −1。</summary>
    public int SelectUnsplitTriangle(Vec3f hit, int facetIdx)
    {
        if (!_triangles[facetIdx].Valid)
        {
            return -1;
        }

        return SelectUnsplitTriangle(hit, facetIdx, _neighbors[facetIdx]);
    }

    /// <summary>同上，给定该三角形的邻面。</summary>
    public int SelectUnsplitTriangle(Vec3f hit, int facetIdx, Vec3i neighbors)
    {
        ref readonly Triangle tr = ref _triangles[facetIdx];
        if (!tr.Valid)
        {
            return -1;
        }

        if (!tr.IsSplit)
        {
            return IsPointInsideTriangle(hit, _vertices[tr.V0].V, _vertices[tr.V1].V, _vertices[tr.V2].V) ? facetIdx : -1;
        }

        int numOfChildren = tr.NumberOfSplits + 1;
        if (numOfChildren != 1)
        {
            for (int i = 0; i < numOfChildren; ++i)
            {
                ref readonly Triangle ch = ref _triangles[tr.Child(i)];
                if (IsPointInsideTriangle(hit, _vertices[ch.V0].V, _vertices[ch.V1].V, _vertices[ch.V2].V))
                {
                    return SelectUnsplitTriangle(hit, tr.Child(i), ChildNeighbors(in tr, neighbors, i));
                }
            }
        }

        return -1;
    }

    // Barycentric::calc 静态版 + 三个分量都在 [0, 1]。
    private static bool IsPointInsideTriangle(Vec3f pt, Vec3f p1, Vec3f p2, Vec3f p3)
    {
        Vec3f v0 = p2 - p1, v1 = p3 - p1, v2 = pt - p1;
        float d00 = v0.Dot(v0);
        float d01 = v0.Dot(v1);
        float d11 = v1.Dot(v1);
        float d20 = v2.Dot(v0);
        float d21 = v2.Dot(v1);
        float denom = (d00 * d11) - (d01 * d01);
        float v = ((d11 * d20) - (d01 * d21)) / denom;
        float w = ((d00 * d21) - (d01 * d20)) / denom;
        float u = 1f - v - w;
        return InUnit(u) && InUnit(v) && InUnit(w);
    }

    private static bool InUnit(float c) => 0f <= c && c <= 1.0f;

    /// <summary>
    /// 光标涂选：自 <paramref name="facetStart"/>（面积光标——高度区间与贴花——则为所有与之相交、朝向可见的原始面）广度优先向邻面扩展，
    /// 选中完全在光标内的三角形，部分在内的按需细分。
    /// <paramref name="touched"/> 非 null 时记下被选中（<c>SelectTriangle</c> 返回真）的原始面。
    /// </summary>
    public void SelectPatch(
        int facetStart,
        Cursor cursor,
        EnforcerBlockerType newState,
        Affine34 trafoNoTranslate,
        bool triangleSplitting,
        float highlightByAngleDeg = 0f,
        bool selectPartially = false,
        bool[]? touched = null)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        _cursor = cursor;
        bool isAreaCursor = cursor is HeightRange or DecalCursor;

        // 光标大小变了则更新边长下限（比较光标内部半径，世界半径在缩放后不变）。贴花光标不重设，用调用方 SetEdgeLimit 的值。
        if (cursor is not DecalCursor && _oldCursorRadiusSqr != cursor.RadiusSqr)
        {
            if (cursor is not HeightRange)
            {
                float a = MathF.Sqrt(cursor.RadiusSqr) / 5f;
                SetEdgeLimit(0.05f < a ? 0.05f : a);
                _oldCursorRadiusSqr = cursor.RadiusSqr;
            }
            else
            {
                SetEdgeLimit(0.1f);
                _oldCursorRadiusSqr = 0.1f;
            }
        }

        float highlightAngleLimit = -MathF.Cos(Deg2Rad(highlightByAngleDeg));

        var startFacets = new List<int>();
        if (isAreaCursor)
        {
            // 从全部原始面播种：有边进入光标、或光标边界伸进面内（整个图形落在一个大面里），且朝向可见。高度区间的后两项恒假 / 恒真，行为不变。
            for (int facetId = 0; facetId < _origSizeIndices; facetId++)
            {
                if ((cursor.IsEdgeInsideCursor(in _triangles[facetId], _vertices) || cursor.IsPointerInTriangle(in _triangles[facetId], _vertices))
                    && cursor.IsFacetVisible(facetId, _faceNormals))
                {
                    startFacets.Add(facetId);
                }
            }
        }
        else
        {
            startFacets.Add(facetStart);
        }

        // 原版在循环内每次重算，结果相同。
        Mat3f normalMatrix = PaintLinAlg.NormalMatrix(trafoNoTranslate);
        var visited = new bool[_origSizeIndices];
        for (int i = 0; i < startFacets.Count; i++)
        {
            int startFacetId = startFacets[i];
            if (visited[startFacetId])
            {
                continue;
            }

            var facetsToCheck = new List<int>(16) { startFacetId };
            int facetIdx = 0;
            while (facetIdx < facetsToCheck.Count)
            {
                int facet = facetsToCheck[facetIdx];
                Vec3f facetNormal = _faceNormals[_triangles[facet].SourceTriangle];
                float worldNormalZ = normalMatrix.Mul(facetNormal).Normalized().Z;
                if (!visited[facet] && (highlightByAngleDeg == 0f || worldNormalZ < highlightAngleLimit))
                {
                    if (SelectTriangle(facet, newState, triangleSplitting, selectPartially))
                    {
                        if (touched is not null)
                        {
                            touched[facet] = true;
                        }

                        Vec3i n = _neighbors[facet];
                        for (int e = 0; e < 3; e++)
                        {
                            int neighborIdx = n[e];
                            if (neighborIdx >= 0 && cursor.IsFacetVisible(neighborIdx, _faceNormals))
                            {
                                facetsToCheck.Add(neighborIdx);
                            }
                        }
                    }
                }

                visited[facet] = true;
                ++facetIdx;
            }
        }
    }

    // Geometry::deg2rad<float>：T(PI)·angle / T(180)。
    private static float Deg2Rad(float angle) => (float)Math.PI * angle / 180f;

    // 三角形任一顶点被裁剪面裁掉。
    private bool IsFacetClipped(int facetIdx, ClippingPlane clp)
    {
        ref readonly Triangle tr = ref _triangles[facetIdx];
        for (int i = 0; i < 3; i++)
        {
            if (clp.IsActive && clp.IsMeshPointClipped(_vertices[tr.Vert(i)].V))
            {
                return true;
            }
        }

        return false;
    }

    // 整个选中（丢弃子树）或递归细分只选光标内的子三角形；三角形在光标外返回 false。
    private bool SelectTriangle(int facetIdx, EnforcerBlockerType type, bool triangleSplitting, bool selectPartially)
    {
        if (!_triangles[facetIdx].Valid)
        {
            return false;
        }

        Vec3i neighbors = _neighbors[facetIdx];
        if (!SelectTriangleRecursive(facetIdx, neighbors, type, triangleSplitting, selectPartially))
        {
            return false;
        }

        // 子三角形都是同状态叶时并回父三角形。
        RemoveUselessChildren(facetIdx);

        if (2 * _invalidTriangles > _triangleCount)
        {
            GarbageCollect();
        }

        return true;
    }

    private bool SelectTriangleRecursive(int facetIdx, Vec3i neighbors, EnforcerBlockerType type, bool triangleSplitting, bool selectPartially)
    {
        if (!_triangles[facetIdx].Valid)
        {
            return false;
        }

        Cursor cursor = _cursor!;
        int numOfInsideVertices = cursor.VerticesInside(in _triangles[facetIdx], _vertices);

        if (numOfInsideVertices == 0
            && !cursor.IsPointerInTriangle(in _triangles[facetIdx], _vertices)
            && !cursor.IsEdgeInsideCursor(in _triangles[facetIdx], _vertices))
        {
            return false;
        }

        // 凹的、带孔的光标：三顶点都在内而光标边界伸进三角形时不算整片在内，改走细分。
        bool wholeTriangleInside = numOfInsideVertices == 3;
        if (wholeTriangleInside && !cursor.AllVerticesInsideImpliesWholeTriangleInside && cursor.IsPointerInTriangle(in _triangles[facetIdx], _vertices))
        {
            wholeTriangleInside = false;
        }

        if (wholeTriangleInside)
        {
            // 丢弃细分，整个选中。
            UndivideTriangle(facetIdx);
            _triangles[facetIdx].State = type;
            if (CountLanding)
            {
                LandedLeaves++;
            }
        }
        else
        {
            // 部分在内：细分（若尚未）后递归选子三角形。
            if (!_triangles[facetIdx].IsSplit && _triangles[facetIdx].State == type)
            {
                // 叶且整体已是目标状态，无需细分。
                if (CountLanding)
                {
                    LandedLeaves++;
                }

                return true;
            }

            if (triangleSplitting)
            {
                SplitTriangle(facetIdx, neighbors);
            }

            if ((!triangleSplitting || selectPartially) && !_triangles[facetIdx].IsSplit)
            {
                _triangles[facetIdx].State = type;
                return true;
            }

            int numOfChildren = _triangles[facetIdx].NumberOfSplits + 1;
            if (numOfChildren != 1)
            {
                for (int i = 0; i < numOfChildren; ++i)
                {
                    // 每次重取：递归可能使数组重新分配。
                    int child = _triangles[facetIdx].Child(i);
                    Vec3i cn = ChildNeighbors(in _triangles[facetIdx], neighbors, i);
                    SelectTriangleRecursive(child, cn, type, triangleSplitting, selectPartially);
                }
            }
        }

        return true;
    }

    /// <summary>设原始三角形的状态（先去掉其细分）。</summary>
    public void SetFacet(int facetIdx, EnforcerBlockerType state)
    {
        UndivideTriangle(facetIdx);
        _triangles[facetIdx].State = state;
    }

    // 定哪几条边要分（边长平方超过下限者）并执行细分。
    private void SplitTriangle(int facetIdx, Vec3i neighbors)
    {
        if (_triangles[facetIdx].IsSplit)
        {
            return;
        }

        ref Triangle tr = ref _triangles[facetIdx];
        EnforcerBlockerType oldType = tr.State;
        double limitSquared = _edgeLimitSqr;
        Cursor? cursor = _cursor;

        Vec3f p0 = _vertices[tr.V0].V, p1 = _vertices[tr.V1].V, p2 = _vertices[tr.V2].V;

        // 非均匀缩放时变换到世界坐标；没有光标（按区域涂色）时按网格本地长度量。
        if (cursor is not null && !cursor.UniformScaling)
        {
            p0 = cursor.Trafo.Apply(p0);
            p1 = cursor.Trafo.Apply(p1);
            p2 = cursor.Trafo.Apply(p2);
        }

        double s0 = (p2 - p1).SquaredNorm(), s1 = (p0 - p2).SquaredNorm(), s2 = (p1 - p0).SquaredNorm();
        int count = 0, first = -1, sideToKeep = -1;
        for (int ptIdx = 0; ptIdx < 3; ++ptIdx)
        {
            double side = ptIdx == 0 ? s0 : (ptIdx == 1 ? s1 : s2);
            if (side > limitSquared)
            {
                if (count == 0)
                {
                    first = ptIdx;
                }

                count++;
            }
            else
            {
                sideToKeep = ptIdx;
            }
        }

        if (count == 0)
        {
            tr.SetDivision(0, 0);
            return;
        }

        // 第二参数只对一、二边细分有意义。
        tr.SetDivision(count, count == 2 ? sideToKeep : first);
        PerformSplit(facetIdx, neighbors, oldType);
    }

    // 按 NumberOfSplits / SpecialSideIdx 分配子三角形与中点（中点经邻面子树复用）。
    private void PerformSplit(int facetIdx, Vec3i neighbors, EnforcerBlockerType oldState)
    {
        // 叶数上限：累计新增节点超过预算即抛出；次序固定，同一输入同一位置失败。
        _splitNodes += _triangles[facetIdx].NumberOfSplits + 1;
        if (_splitNodes > SplitBudget)
        {
            throw new SplitBudgetExceededException();
        }

        // 先预留，保证下面对本三角形的引用不失效。
        EnsureTriangleCapacity(_triangleCount + _triangles[facetIdx].NumberOfSplits + 1);
        ref Triangle tr = ref _triangles[facetIdx];

        int ss = tr.SpecialSideIdx;
        int v0 = tr.Vert(ss), v1 = tr.Vert(NextIdxModulo(ss, 3)), v2 = tr.Vert(NextIdxModulo(NextIdxModulo(ss, 3), 3));
        int src = tr.SourceTriangle;

        switch (tr.NumberOfSplits)
        {
            case 1:
            {
                // verts = [v0, v1, m, v2]
                int m = TriangleMidpointOrAllocate(neighbors[NextIdxModulo(ss, 3)], v2, v1);
                tr.C0 = PushTriangle(v0, v1, m, src, oldState);
                tr.C1 = PushTriangle(m, v2, v0, src, oldState);
                break;
            }

            case 2:
            {
                // verts = [v0, m1, v1, v2, m2]
                int m1 = TriangleMidpointOrAllocate(neighbors[ss], v1, v0);
                int m2 = TriangleMidpointOrAllocate(neighbors[PrevIdxModulo(ss, 3)], v0, v2);
                tr.C0 = PushTriangle(v0, m1, m2, src, oldState);
                tr.C1 = PushTriangle(m1, v1, m2, src, oldState);
                tr.C2 = PushTriangle(v1, v2, m2, src, oldState);
                break;
            }

            case 3:
            {
                // verts = [v0, m1, v1, m2, v2, m3]
                int m1 = TriangleMidpointOrAllocate(neighbors[0], v1, v0);
                int m2 = TriangleMidpointOrAllocate(neighbors[1], v2, v1);
                int m3 = TriangleMidpointOrAllocate(neighbors[2], v0, v2);
                tr.C0 = PushTriangle(v0, m1, m3, src, oldState);
                tr.C1 = PushTriangle(m1, v1, m2, src, oldState);
                tr.C2 = PushTriangle(m2, v2, m3, src, oldState);
                tr.C3 = PushTriangle(m1, m2, m3, src, oldState);
                break;
            }

            default:
                break;
        }
    }

    // 递归删除全部子三角形；释放的顶点与三角形串入各自空闲链表。
    private void UndivideTriangle(int facetIdx)
    {
        ref Triangle tr = ref _triangles[facetIdx];
        if (!tr.IsSplit)
        {
            return;
        }

        for (int i = 0; i <= tr.NumberOfSplits; ++i)
        {
            int child = tr.Child(i);
            UndivideTriangle(child);
            ref Triangle childTr = ref _triangles[child];
            for (int j = 0; j < 3; ++j)
            {
                int iv = childTr.Vert(j);
                if (--_vertices[iv].RefCnt == 0)
                {
                    // 释放顶点：坐标 X 的位模式存链表 next。
                    Vec3f old = _vertices[iv].V;
                    _vertices[iv].V = new Vec3f(BitConverter.Int32BitsToSingle(_freeVerticesHead), old.Y, old.Z);
                    _freeVerticesHead = iv;
                }
            }

            // 释放三角形：经 children[0] 串链。
            childTr.Valid = false;
            childTr.C0 = _freeTrianglesHead;
            _freeTrianglesHead = child;
            ++_invalidTriangles;
        }

        tr.SetDivision(0, 0);
    }

    // 子三角形都是同状态叶时（必要时先递归化简）删去之。
    private void RemoveUselessChildren(int facetIdx)
    {
        if (!_triangles[facetIdx].IsSplit)
        {
            return;
        }

        int n = _triangles[facetIdx].NumberOfSplits;
        for (int childIdx = 0; childIdx <= n; ++childIdx)
        {
            int child = _triangles[facetIdx].Child(childIdx);
            if (_triangles[child].IsSplit)
            {
                RemoveUselessChildren(child);
            }
        }

        EnforcerBlockerType firstChildType = EnforcerBlockerType.None;
        for (int childIdx = 0; childIdx <= n; ++childIdx)
        {
            ref readonly Triangle ch = ref _triangles[_triangles[facetIdx].Child(childIdx)];
            if (ch.IsSplit)
            {
                return;
            }

            if (childIdx == 0)
            {
                firstChildType = ch.State;
            }
            else if (ch.State != firstChildType)
            {
                return;
            }
        }

        UndivideTriangle(facetIdx);
        _triangles[facetIdx].State = firstChildType;
    }

    /// <summary>回收失效三角形与无引用顶点并重排下标（原始部分不动）。</summary>
    public void GarbageCollect()
    {
        int newIdx = _origSizeIndices;
        var newTriangleIndices = new int[_triangleCount];
        Array.Fill(newTriangleIndices, -1);
        for (int i = _origSizeIndices; i < _triangleCount; ++i)
        {
            if (_triangles[i].Valid)
            {
                newTriangleIndices[i] = newIdx++;
            }
        }

        newIdx = _origSizeVertices;
        var newVerticesIndices = new int[_vertexCount];
        Array.Fill(newVerticesIndices, -1);
        for (int i = _origSizeVertices; i < _vertexCount; ++i)
        {
            if (_vertices[i].RefCnt != 0)
            {
                newVerticesIndices[i] = newIdx++;
            }
        }

        // remove_if：保序压紧。
        int w = _origSizeIndices;
        for (int i = _origSizeIndices; i < _triangleCount; ++i)
        {
            if (_triangles[i].Valid)
            {
                _triangles[w++] = _triangles[i];
            }
        }

        _triangleCount = w;
        w = _origSizeVertices;
        for (int i = _origSizeVertices; i < _vertexCount; ++i)
        {
            if (_vertices[i].RefCnt != 0)
            {
                _vertices[w++] = _vertices[i];
            }
        }

        _vertexCount = w;

        for (int t = 0; t < _triangleCount; ++t)
        {
            ref Triangle tr = ref _triangles[t];
            if (tr.IsSplit)
            {
                for (int j = 0; j <= tr.NumberOfSplits; ++j)
                {
                    tr.SetChild(j, newTriangleIndices[tr.Child(j)]);
                }
            }

            // 原始顶点从不移动。
            if (tr.V0 >= _origSizeVertices)
            {
                tr.V0 = newVerticesIndices[tr.V0];
            }

            if (tr.V1 >= _origSizeVertices)
            {
                tr.V1 = newVerticesIndices[tr.V1];
            }

            if (tr.V2 >= _origSizeVertices)
            {
                tr.V2 = newVerticesIndices[tr.V2];
            }
        }

        _invalidTriangles = 0;
        _freeTrianglesHead = -1;
        _freeVerticesHead = -1;
    }

    /// <summary>按状态表重映射全部有效三角形的状态（原版 tbb 并行，这里顺序）。</summary>
    public void RemapTriangleState(EnforcerBlockerType[] stateMap)
    {
        ArgumentNullException.ThrowIfNull(stateMap);
        for (int i = 0; i < _triangleCount; ++i)
        {
            ref Triangle tr = ref _triangles[i];
            if (tr.Valid)
            {
                tr.State = stateMap[(int)tr.State];
            }
        }
    }

    /// <summary>把 ≥ threshold 的非 None 叶状态加 delta（结果为负则不改；插入料时用）。</summary>
    public void ShiftStatesAbove(EnforcerBlockerType threshold, int delta)
    {
        for (int i = 0; i < _triangleCount; ++i)
        {
            ref Triangle tr = ref _triangles[i];
            if (tr.IsSplit || !tr.Valid)
            {
                continue;
            }

            EnforcerBlockerType s = tr.State;
            if (s >= threshold && s != EnforcerBlockerType.None)
            {
                int newVal = (int)s + delta;
                if (newVal >= 0)
                {
                    tr.State = (EnforcerBlockerType)newVal;
                }
            }
        }
    }

    // ---- 查询与导出 ----

    /// <summary>是否存在该状态的叶三角形。</summary>
    public bool HasFacets(EnforcerBlockerType state)
    {
        for (int i = 0; i < _triangleCount; ++i)
        {
            ref readonly Triangle tr = ref _triangles[i];
            if (tr.Valid && !tr.IsSplit && tr.State == state)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>该状态的叶三角形数。</summary>
    public int NumFacets(EnforcerBlockerType state)
    {
        int cnt = 0;
        for (int i = 0; i < _triangleCount; ++i)
        {
            ref readonly Triangle tr = ref _triangles[i];
            if (tr.Valid && !tr.IsSplit && tr.State == state)
            {
                ++cnt;
            }
        }

        return cnt;
    }

    /// <summary>该状态的叶三角形（不剖 T 形接点），顶点按首次出现次序去重。</summary>
    public PaintFacets GetFacets(EnforcerBlockerType state)
    {
        var output = new PaintFacets();
        var vertexMap = new int[_vertexCount];
        Array.Fill(vertexMap, -1);
        AppendFacets(state, output, vertexMap);
        return output;
    }

    /// <summary>按状态 0..最大出现状态各出一组叶三角形（BBS）。</summary>
    public List<PaintFacets> GetFacetsPerType()
    {
        var facetsPerType = new List<PaintFacets>();
        int maxState = (int)EnforcerBlockerType.None;
        for (int i = 0; i < _triangleCount; ++i)
        {
            ref readonly Triangle tr = ref _triangles[i];
            if (tr.Valid && !tr.IsSplit)
            {
                maxState = Math.Max(maxState, (int)tr.State);
            }
        }

        for (int type = (int)EnforcerBlockerType.None; type <= maxState; ++type)
        {
            var its = new PaintFacets();
            var vertexMap = new int[_vertexCount];
            Array.Fill(vertexMap, -1);
            AppendFacets((EnforcerBlockerType)type, its, vertexMap);
            facetsPerType.Add(its);
        }

        return facetsPerType;
    }

    private void AppendFacets(EnforcerBlockerType state, PaintFacets output, int[] vertexMap)
    {
        for (int t = 0; t < _triangleCount; ++t)
        {
            ref readonly Triangle tr = ref _triangles[t];
            if (tr.Valid && !tr.IsSplit && tr.State == state)
            {
                int a = MapVertex(tr.V0, output, vertexMap);
                int b = MapVertex(tr.V1, output, vertexMap);
                int c = MapVertex(tr.V2, output, vertexMap);
                output.Indices.Add(new Vec3i(a, b, c));
            }
        }
    }

    private int MapVertex(int j, PaintFacets output, int[] vertexMap)
    {
        if (vertexMap[j] == -1)
        {
            vertexMap[j] = output.Vertices.Count;
            output.Vertices.Add(_vertices[j].V);
        }

        return vertexMap[j];
    }

    /// <summary>该状态的叶三角形，并按邻面的细分剖开 T 形接点；顶点为全部有引用的顶点（按下标次序）。</summary>
    public PaintFacets GetFacetsStrict(EnforcerBlockerType state)
    {
        var output = new PaintFacets();
        var vertexMap = new int[_vertexCount];
        Array.Fill(vertexMap, -1);
        for (int i = 0; i < _vertexCount; ++i)
        {
            if (_vertices[i].RefCnt > 0)
            {
                vertexMap[i] = output.Vertices.Count;
                output.Vertices.Add(_vertices[i].V);
            }
        }

        var tris = new List<Vec3i>();
        for (int itriangle = 0; itriangle < _origSizeIndices; ++itriangle)
        {
            GetFacetsStrictRecursive(itriangle, _neighbors[itriangle], state, tris);
        }

        foreach (Vec3i t in tris)
        {
            output.Indices.Add(new Vec3i(vertexMap[t.X], vertexMap[t.Y], vertexMap[t.Z]));
        }

        return output;
    }

    private void GetFacetsStrictRecursive(int itr, Vec3i neighbors, EnforcerBlockerType state, List<Vec3i> outTriangles)
    {
        ref readonly Triangle tr = ref _triangles[itr];
        if (tr.IsSplit)
        {
            for (int i = 0; i <= tr.NumberOfSplits; ++i)
            {
                GetFacetsStrictRecursive(tr.Child(i), ChildNeighbors(in tr, neighbors, i), state, outTriangles);
            }
        }
        else if (tr.State == state)
        {
            GetFacetsSplitByTjoints(new Vec3i(tr.V0, tr.V1, tr.V2), neighbors, outTriangles);
        }
    }

    // 先收集三边上的 T 形接点再输出（递归剖分）。
    private void GetFacetsSplitByTjoints(Vec3i vertices, Vec3i neighbors, List<Vec3i> outTriangles)
    {
        var midpoints = new Vec3i(
            TriangleMidpoint(neighbors[0], vertices[1], vertices[0]),
            TriangleMidpoint(neighbors[1], vertices[2], vertices[1]),
            TriangleMidpoint(neighbors[2], vertices[0], vertices[2]));
        int splits = (midpoints[0] != -1 ? 1 : 0) + (midpoints[1] != -1 ? 1 : 0) + (midpoints[2] != -1 ? 1 : 0);
        switch (splits)
        {
            case 0:
                outTriangles.Add(new Vec3i(vertices[0], vertices[1], vertices[2]));
                break;
            case 1:
            {
                int i = midpoints[0] != -1 ? 2 : (midpoints[1] != -1 ? 0 : 1);
                int j = NextIdxModulo(i, 3);
                int k = NextIdxModulo(j, 3);
                GetFacetsSplitByTjoints(
                    new Vec3i(vertices[i], vertices[j], midpoints[j]),
                    new Vec3i(neighbors[i], NeighborChild(neighbors[j], vertices[k], vertices[j], Partition.Second), -1),
                    outTriangles);
                GetFacetsSplitByTjoints(
                    new Vec3i(midpoints[j], vertices[k], vertices[i]),
                    new Vec3i(NeighborChild(neighbors[j], vertices[k], vertices[j], Partition.First), neighbors[k], -1),
                    outTriangles);
                break;
            }

            case 2:
            {
                int i = midpoints[0] == -1 ? 2 : (midpoints[1] == -1 ? 0 : 1);
                int j = NextIdxModulo(i, 3);
                int k = NextIdxModulo(j, 3);
                GetFacetsSplitByTjoints(
                    new Vec3i(vertices[i], midpoints[i], midpoints[k]),
                    new Vec3i(
                        NeighborChild(neighbors[i], vertices[j], vertices[i], Partition.Second),
                        -1,
                        NeighborChild(neighbors[k], vertices[i], vertices[k], Partition.First)),
                    outTriangles);
                GetFacetsSplitByTjoints(
                    new Vec3i(midpoints[i], vertices[j], midpoints[k]),
                    new Vec3i(NeighborChild(neighbors[i], vertices[j], vertices[i], Partition.First), -1, -1),
                    outTriangles);
                GetFacetsSplitByTjoints(
                    new Vec3i(vertices[j], vertices[k], midpoints[k]),
                    new Vec3i(neighbors[j], NeighborChild(neighbors[k], vertices[i], vertices[k], Partition.Second), -1),
                    outTriangles);
                break;
            }

            default:
                GetFacetsSplitByTjoints(
                    new Vec3i(vertices[0], midpoints[0], midpoints[2]),
                    new Vec3i(
                        NeighborChild(neighbors[0], vertices[1], vertices[0], Partition.Second),
                        -1,
                        NeighborChild(neighbors[2], vertices[0], vertices[2], Partition.First)),
                    outTriangles);
                GetFacetsSplitByTjoints(
                    new Vec3i(midpoints[0], vertices[1], midpoints[1]),
                    new Vec3i(
                        NeighborChild(neighbors[0], vertices[1], vertices[0], Partition.First),
                        NeighborChild(neighbors[1], vertices[2], vertices[1], Partition.Second),
                        -1),
                    outTriangles);
                GetFacetsSplitByTjoints(
                    new Vec3i(midpoints[1], vertices[2], midpoints[2]),
                    new Vec3i(
                        NeighborChild(neighbors[1], vertices[2], vertices[1], Partition.First),
                        NeighborChild(neighbors[2], vertices[0], vertices[2], Partition.Second),
                        -1),
                    outTriangles);
                outTriangles.Add(midpoints);
                break;
        }
    }
}
