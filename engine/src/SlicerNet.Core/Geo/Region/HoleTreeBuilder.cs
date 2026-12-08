using System;
using System.Collections.Generic;
using System.Threading;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Geo.Region;

/// <summary>
/// 孔洞树。前置条件：环集合严格简单（P4a 无缺陷）。
/// 代表点取每个环自规范起点（字典序最小顶点）的第一条边的中点 m：它在该边开内部，既不是其他环的顶点，也不在其他环的边上，
/// 所以对任何其他环 m 要么严格在内、要么严格在外，一次精确测试即可判定包含关系，共享顶点的情形不需要特判。
/// 父节点为包含 m 的环中 |面积| 最小者（最紧包含者）；深度 = 父深度 + 1。方向与深度奇偶不一致即嵌套错误。
/// 候选：按包围盒 min.x 排序的区间扫描，只对包围盒含 m 且面积更大的环做精确测试。
/// </summary>
internal sealed class HoleTreeBuilder
{
    private int[] _parent = new int[16];
    private int[] _depth = new int[16];
    private Int128[] _area = new Int128[16];
    private Point2[] _repA = new Point2[16];
    private Point2[] _repB = new Point2[16];
    private BoundingBox2[] _box = new BoundingBox2[16];
    private readonly List<int> _byMinX = new();
    private readonly List<int> _byQuery = new();
    private readonly List<int> _active = new();
    private readonly List<int> _byArea = new();

    public ReadOnlySpan<int> Parent => _parent;

    public ReadOnlySpan<int> Depth => _depth;

    public ReadOnlySpan<Int128> Area2 => _area;

    /// <summary>建树。返回 D-N 缺陷（方向与深度不一致，或代表点落在边上）；无缺陷时返回 null。</summary>
    public Defect? Build(RingBuffer rings, CancellationToken ct)
    {
        int n = rings.RingCount;
        if (_parent.Length < n)
        {
            int m = Math.Max(n, _parent.Length * 2);
            _parent = new int[m];
            _depth = new int[m];
            _area = new Int128[m];
            _repA = new Point2[m];
            _repB = new Point2[m];
            _box = new BoundingBox2[m];
        }

        _byMinX.Clear();
        _byQuery.Clear();
        for (int r = 0; r < n; r++)
        {
            ReadOnlySpan<Point2> ring = rings.Ring(r);
            _area[r] = Predicates.SignedArea2(ring);
            _box[r] = BoundingBox2.Of(ring);
            int i0 = 0;
            for (int i = 1; i < ring.Length; i++)
            {
                if (ring[i] < ring[i0])
                {
                    i0 = i;
                }
            }

            _repA[r] = ring[i0];
            _repB[r] = ring[i0 + 1 == ring.Length ? 0 : i0 + 1];
            _parent[r] = -1;
            _byMinX.Add(r);
            _byQuery.Add(r);
        }

        StableSort.Sort(_byMinX, Comparer<int>.Create((x, y) => _box[x].Min.X.CompareTo(_box[y].Min.X)));
        StableSort.Sort(_byQuery, Comparer<int>.Create((x, y) => (_repA[x].X + _repB[x].X).CompareTo(_repA[y].X + _repB[y].X)));

        Defect? defect = null;
        _active.Clear();
        int next = 0;
        int iter = 0;
        foreach (int q in _byQuery)
        {
            long mx2 = _repA[q].X + _repB[q].X;
            long my2 = _repA[q].Y + _repB[q].Y;
            while (next < n && 2 * _box[_byMinX[next]].Min.X <= mx2)
            {
                _active.Add(_byMinX[next++]);
            }

            Int128 aq = Int128.Abs(_area[q]);
            Int128 bestArea = Int128.MaxValue;
            int best = -1;
            int w = 0;
            for (int k = 0; k < _active.Count; k++)
            {
                int s = _active[k];
                if (2 * _box[s].Max.X < mx2)
                {
                    continue; // 已离开扫描区间
                }

                _active[w++] = s;
                if (s == q || 2 * _box[s].Min.Y > my2 || 2 * _box[s].Max.Y < my2)
                {
                    continue;
                }

                Int128 a = Int128.Abs(_area[s]);
                if (a <= aq || a >= bestArea)
                {
                    continue;
                }

                if ((++iter & 4095) == 0)
                {
                    ct.ThrowIfCancellationRequested();
                }

                bool inside = Predicates.EdgeMidpointInRing(_repA[q], _repB[q], rings.Ring(s), out bool onBoundary);
                if (onBoundary)
                {
                    defect = Min(defect, new Defect(DefectKind.Nesting, RationalPoint.Of(_repA[q]), q, -1, s, -1));
                }

                if (inside)
                {
                    best = s;
                    bestArea = a;
                }
            }

            _active.RemoveRange(w, _active.Count - w);
            _parent[q] = best;
        }

        // 深度：按 |面积| 降序处理，父节点（面积更大）先于子节点。
        _byArea.Clear();
        for (int r = 0; r < n; r++)
        {
            _byArea.Add(r);
        }

        StableSort.Sort(_byArea, Comparer<int>.Create((x, y) => Int128.Abs(_area[y]).CompareTo(Int128.Abs(_area[x]))));
        foreach (int r in _byArea)
        {
            _depth[r] = _parent[r] < 0 ? 0 : _depth[_parent[r]] + 1;
            bool wantCcw = (_depth[r] & 1) == 0;
            if ((_area[r] > 0) != wantCcw)
            {
                defect = Min(defect, new Defect(DefectKind.Nesting, RationalPoint.Of(_repA[r]), r, -1, _parent[r], -1));
            }
        }

        return defect;
    }

    private static Defect Min(Defect? a, Defect b)
    {
        if (a is null)
        {
            return b;
        }

        int c = RationalPoint.Compare(a.Value.Point, b.Point);
        return c < 0 || (c == 0 && a.Value.Ring <= b.Ring) ? a.Value : b;
    }
}
