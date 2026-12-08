using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Session;

internal static partial class DecalSolid
{
    private sealed class PartMesh
    {
        private readonly Ctx _c;
        public readonly List<int> Global = [];
        public readonly List<double> X = [], Y = [], Z = [], U = [], V = [];
        public readonly List<Src> Source = [];
        public readonly List<int> Tri = [];
        public readonly List<int> Face = [];
        public readonly List<DecalVec> Top = [], Bottom = [];

        public PartMesh(Ctx c, Cover cover, List<int> tris)
        {
            _c = c;
            var local = new Dictionary<int, int>();
            Weld w = cover.W;
            foreach (int t in tris)
            {
                for (int j = 0; j < 3; j++)
                {
                    int g = cover.Tri[(3 * t) + j];
                    if (!local.TryGetValue(g, out int lv))
                    {
                        lv = Add(w.X(g), w.Y(g), w.Z(g), w.U(g), w.V(g), w.SourceOf(g), g);
                        local.Add(g, lv);
                    }

                    Tri.Add(lv);
                }

                Face.Add(cover.Face[t]);
            }
        }

        public int Count => X.Count;

        private int Add(double x, double y, double z, double u, double v, Src src, int global)
        {
            X.Add(x);
            Y.Add(y);
            Z.Add(z);
            U.Add(u);
            V.Add(v);
            Source.Add(src);
            Global.Add(global);
            Top.Add(default);
            Bottom.Add(default);
            return X.Count - 1;
        }

        /// <summary>
        /// 底面边（三维）长于 <paramref name="limit"/> 的边按中点细分（限深后再加密）：中点的表面落点取两端落点的中点（在同一宿主面上），来源按同一规则，
        /// 高度由 <paramref name="heights"/> 重算。次序按边的（小序号, 大序号）。没有长边返回 false。
        /// </summary>
        public bool SplitLongBottom(double limit, Action<int> heights, Func<int, int, bool> eligible)
        {
            var mids = new SortedDictionary<(int, int), int>();
            for (int t = 0; t < Tri.Count / 3; t++)
            {
                for (int j = 0; j < 3; j++)
                {
                    int a = Tri[(3 * t) + j], b = Tri[(3 * t) + ((j + 1) % 3)];
                    var key = (Math.Min(a, b), Math.Max(a, b));
                    if (!mids.ContainsKey(key) && (Bottom[a] - Bottom[b]).Norm() > limit && eligible(key.Item1, key.Item2))
                    {
                        mids.Add(key, t);
                    }
                }
            }

            if (mids.Count == 0)
            {
                return false;
            }

            var made = new Dictionary<(int, int), int>();
            foreach (KeyValuePair<(int, int), int> kv in mids)
            {
                (int a, int b) = kv.Key;
                double x = (X[a] + X[b]) * 0.5, y = (Y[a] + Y[b]) * 0.5, z = (Z[a] + Z[b]) * 0.5;
                (double u, double v) = _c.Card(x, y, z);
                int m = Add(x, y, z, u, v, Between(Source[a], Source[b], Face[kv.Value], _c.Host), -1);
                heights(m);
                made.Add(kv.Key, m);
            }

            var tri = new List<int>(Tri.Count * 2);
            var face = new List<int>(Face.Count * 2);
            void Emit(int a, int b, int c, int f)
            {
                tri.Add(a);
                tri.Add(b);
                tri.Add(c);
                face.Add(f);
            }

            for (int t = 0; t < Tri.Count / 3; t++)
            {
                int a = Tri[3 * t], b = Tri[(3 * t) + 1], c = Tri[(3 * t) + 2], f = Face[t];
                int ab = made.GetValueOrDefault((Math.Min(a, b), Math.Max(a, b)), -1);
                int bc = made.GetValueOrDefault((Math.Min(b, c), Math.Max(b, c)), -1);
                int ca = made.GetValueOrDefault((Math.Min(c, a), Math.Max(c, a)), -1);
                int n = (ab >= 0 ? 1 : 0) + (bc >= 0 ? 1 : 0) + (ca >= 0 ? 1 : 0);
                if (n == 0)
                {
                    Emit(a, b, c, f);
                }
                else if (n == 3)
                {
                    Emit(a, ab, ca, f);
                    Emit(b, bc, ab, f);
                    Emit(c, ca, bc, f);
                    Emit(ab, bc, ca, f);
                }
                else
                {
                    // 旋转到 a→b 为第一条被分的边。
                    for (int r = 0; r < 3 && ab < 0; r++)
                    {
                        (a, b, c) = (b, c, a);
                        (ab, bc, ca) = (bc, ca, ab);
                    }

                    if (n == 1)
                    {
                        Emit(a, ab, c, f);
                        Emit(ab, b, c, f);
                    }
                    else if (bc >= 0)
                    {
                        Emit(a, ab, c, f);
                        Emit(ab, b, bc, f);
                        Emit(ab, bc, c, f);
                    }
                    else
                    {
                        Emit(a, ab, ca, f);
                        Emit(ab, b, c, f);
                        Emit(ab, c, ca, f);
                    }
                }
            }

            Tri.Clear();
            Tri.AddRange(tri);
            Face.Clear();
            Face.AddRange(face);
            return true;
        }

        /// <summary>连通的岛（按共用顶点），每岛的局部顶点升序。</summary>
        public List<List<int>> Islands()
        {
            var parent = new int[Count];
            for (int i = 0; i < Count; i++)
            {
                parent[i] = i;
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

            for (int t = 0; t < Tri.Count; t += 3)
            {
                int r = Find(Tri[t]);
                parent[Find(Tri[t + 1])] = r;
                parent[Find(Tri[t + 2])] = Find(Tri[t]);
            }

            var islands = new SortedDictionary<int, List<int>>();
            var used = new bool[Count];
            foreach (int v in Tri)
            {
                used[v] = true;
            }

            for (int v = 0; v < Count; v++)
            {
                if (!used[v])
                {
                    continue;
                }

                int r = Find(v);
                if (!islands.TryGetValue(r, out List<int>? list))
                {
                    islands[r] = list = [];
                }

                list.Add(v);
            }

            return [.. islands.Values];
        }

        /// <summary>
        /// 捏点分离（照 Clay）：顶点周围的面按"共用一条从它出发的边"分成扇；多于一扇时除第一扇外各扇另得一份顶点，每份（含第一扇）
        /// 向扇内（扇中其他顶点的平均）移 min(0.01, 0.25·距离) mm，顶与底随之平移。扇的次序按其最小面号（Clay 用无序表，改为确定次序）。
        /// </summary>
        public void SplitPinches()
        {
            int nv = Count;
            var vt = new List<int>[nv];
            for (int v = 0; v < nv; v++)
            {
                vt[v] = [];
            }

            for (int t = 0; t < Tri.Count / 3; t++)
            {
                for (int j = 0; j < 3; j++)
                {
                    vt[Tri[(3 * t) + j]].Add(t);
                }
            }

            for (int v = 0; v < nv; v++)
            {
                List<int> fs = vt[v];
                if (fs.Count < 2)
                {
                    continue;
                }

                var fp = new int[fs.Count];
                for (int i = 0; i < fp.Length; i++)
                {
                    fp[i] = i;
                }

                int Ff(int x)
                {
                    while (fp[x] != x)
                    {
                        fp[x] = fp[fp[x]];
                        x = fp[x];
                    }

                    return x;
                }

                var byOther = new Dictionary<int, int>();
                for (int i = 0; i < fs.Count; i++)
                {
                    for (int j = 0; j < 3; j++)
                    {
                        int o = Tri[(3 * fs[i]) + j];
                        if (o == v)
                        {
                            continue;
                        }

                        if (byOther.TryGetValue(o, out int other))
                        {
                            fp[Ff(i)] = Ff(other);
                        }
                        else
                        {
                            byOther[o] = i;
                        }
                    }
                }

                var fans = new SortedDictionary<int, List<int>>();
                for (int i = 0; i < fs.Count; i++)
                {
                    int r = Ff(i);
                    if (!fans.TryGetValue(r, out List<int>? list))
                    {
                        fans[r] = list = [];
                    }

                    list.Add(fs[i]);
                }

                if (fans.Count < 2)
                {
                    continue;
                }

                var p = new DecalVec(X[v], Y[v], Z[v]);
                DecalVec top = Top[v], bottom = Bottom[v];
                bool first = true;
                foreach (List<int> fan in fans.Values)
                {
                    int id = v;
                    if (!first)
                    {
                        id = Add(X[v], Y[v], Z[v], U[v], V[v], Source[v], Global[v]);
                    }

                    double cx = 0, cy = 0, cz = 0;
                    int nc = 0;
                    foreach (int t in fan)
                    {
                        for (int j = 0; j < 3; j++)
                        {
                            int o = Tri[(3 * t) + j];
                            if (o != v)
                            {
                                cx += X[o];
                                cy += Y[o];
                                cz += Z[o];
                                nc++;
                            }
                        }

                        for (int j = 0; j < 3; j++)
                        {
                            if (Tri[(3 * t) + j] == v)
                            {
                                Tri[(3 * t) + j] = id;
                            }
                        }
                    }

                    DecalVec dv = new DecalVec(cx / Math.Max(nc, 1), cy / Math.Max(nc, 1), cz / Math.Max(nc, 1)) - p;
                    double l = dv.Norm();
                    DecalVec move = l > 1e-9 ? dv * (Math.Min(0.01, 0.25 * l) / l) : default;
                    X[id] = p.X + move.X;
                    Y[id] = p.Y + move.Y;
                    Z[id] = p.Z + move.Z;
                    Top[id] = top + move;
                    Bottom[id] = bottom + move;
                    first = false;
                }
            }
        }

        /// <summary>
        /// 封闭实体（照 Clay）：顶皮（原绕向，顶点 0..n−1）、底皮（反绕向，n..2n−1）、每条边界边（只属一个三角形）两个侧壁三角形。
        /// <c>Owner</c>[k] 为第 k 个面所属的覆盖三角形（皮面即该三角形，侧壁为该边界边所在的三角形；自检用）。
        /// </summary>
        public (double[] Xyz, int[] Tri, int[] Owner) Solid()
        {
            int n = Count;
            var xyz = new double[n * 6];
            for (int i = 0; i < n; i++)
            {
                xyz[3 * i] = Top[i].X;
                xyz[(3 * i) + 1] = Top[i].Y;
                xyz[(3 * i) + 2] = Top[i].Z;
                xyz[3 * (i + n)] = Bottom[i].X;
                xyz[(3 * (i + n)) + 1] = Bottom[i].Y;
                xyz[(3 * (i + n)) + 2] = Bottom[i].Z;
            }

            var edges = new Dictionary<(int, int), int>();
            for (int t = 0; t < Tri.Count; t += 3)
            {
                for (int j = 0; j < 3; j++)
                {
                    int a = Tri[t + j], b = Tri[t + ((j + 1) % 3)];
                    var key = (Math.Min(a, b), Math.Max(a, b));
                    edges[key] = edges.GetValueOrDefault(key) + 1;
                }
            }

            var tri = new List<int>(Tri.Count * 3);
            var owner = new List<int>(Tri.Count);
            tri.AddRange(Tri);
            for (int t = 0; t < Tri.Count; t += 3)
            {
                owner.Add(t / 3);
            }

            for (int t = 0; t < Tri.Count; t += 3)
            {
                tri.Add(Tri[t + 2] + n);
                tri.Add(Tri[t + 1] + n);
                tri.Add(Tri[t] + n);
                owner.Add(t / 3);
            }

            for (int t = 0; t < Tri.Count; t += 3)
            {
                for (int j = 0; j < 3; j++)
                {
                    int a = Tri[t + j], b = Tri[t + ((j + 1) % 3)];
                    if (edges[(Math.Min(a, b), Math.Max(a, b))] == 1)
                    {
                        tri.Add(b);
                        tri.Add(a);
                        tri.Add(a + n);
                        tri.Add(b);
                        tri.Add(a + n);
                        tri.Add(b + n);
                        owner.Add(t / 3);
                        owner.Add(t / 3);
                    }
                }
            }

            return (xyz, [.. tri], [.. owner]);
        }
    }
}
