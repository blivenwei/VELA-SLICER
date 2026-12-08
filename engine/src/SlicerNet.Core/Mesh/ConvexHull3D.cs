using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Mesh;

/// <summary>
/// 点集的三维凸包，输出三角化的外表面（每个三角形逆时针朝外）。顶替原版 <c>its_convex_hull</c>〔Lix TriangleMesh.cpp：qhull "Qt"，
/// qhull 失败（点少于 4 个、全部共面等）时返回空网格〕。算法为 Quickhull；判定"在面外"的容差取坐标量级的 1e-6
/// （输入是单精度网格顶点，共面面片上的顶点只有单精度舍入的离面量，不应长出细碎面）。共面面的三角剖分与 qhull 不同，
/// 但每个方向上的面积和与各面的高度相同，这是自动朝向（<see cref="Orientation.AutoOrienter"/>）用到的全部信息。
/// </summary>
public static class ConvexHull3D
{
    /// <summary>
    /// 求 <paramref name="xyz"/>（x, y, z 连续）的凸包。返回凸包顶点（单精度，xyz 连续）与三角形顶点下标；退化时两者都为空。
    /// </summary>
    public static (float[] Vertices, int[] Triangles) Compute(ReadOnlySpan<float> xyz)
    {
        int n = xyz.Length / 3;
        if (n < 4)
        {
            return ([], []);
        }

        var px = new double[n];
        var py = new double[n];
        var pz = new double[n];
        double scale = 0;
        for (int i = 0; i < n; i++)
        {
            px[i] = xyz[3 * i];
            py[i] = xyz[(3 * i) + 1];
            pz[i] = xyz[(3 * i) + 2];
            if (!double.IsFinite(px[i]) || !double.IsFinite(py[i]) || !double.IsFinite(pz[i]))
            {
                return ([], []);
            }

            scale = Math.Max(scale, Math.Max(Math.Abs(px[i]), Math.Max(Math.Abs(py[i]), Math.Abs(pz[i]))));
        }

        var hull = new Hull(px, py, pz, 1e-6 * Math.Max(1, scale));
        return hull.Run() ? hull.Output() : ([], []);
    }

    private sealed class Face
    {
        public int A;
        public int B;
        public int C;
        public double Nx;
        public double Ny;
        public double Nz;
        public double D;
        public bool Dead;
        public List<int>? Outside;
    }

    private sealed class Hull(double[] px, double[] py, double[] pz, double eps)
    {
        private readonly List<Face> faces = [];
        // 有向边 (a, b) → 所在面。键是 (a << 32) | b；long 自带的散列是 a ^ b，相邻编号的顶点对落进极少几个桶，
        // 规整的网格（UV 球）退化成近乎线性查找：5 万点的球要几十秒。表只查不遍历，换散列不改结果。
        private readonly Dictionary<long, int> edges = new(EdgeKeyComparer.Instance);
        private readonly Stack<int> pending = new();

        public bool Run()
        {
            if (!Seed(out int p0, out int p1, out int p2, out int p3))
            {
                return false;
            }

            // 初始四面体，各面朝外（第四点在面的背面）。
            (double nx, double ny, double nz) = Normal(p0, p1, p2);
            double side = (nx * (px[p3] - px[p0])) + (ny * (py[p3] - py[p0])) + (nz * (pz[p3] - pz[p0]));
            if (side > 0)
            {
                (p1, p2) = (p2, p1);
            }

            AddFace(p0, p1, p2);
            AddFace(p0, p3, p1);
            AddFace(p1, p3, p2);
            AddFace(p2, p3, p0);

            var all = new List<int>(px.Length);
            for (int i = 0; i < px.Length; i++)
            {
                if (i != p0 && i != p1 && i != p2 && i != p3)
                {
                    all.Add(i);
                }
            }

            Assign(all, 0, faces.Count, -1);
            for (int f = 0; f < faces.Count; f++)
            {
                pending.Push(f);
            }

            var visible = new List<int>();
            var horizon = new List<(int U, int V)>();
            var orphans = new List<int>();
            var mark = new List<bool>();
            while (pending.Count > 0)
            {
                int fi = pending.Pop();
                Face f = faces[fi];
                if (f.Dead || f.Outside is not { Count: > 0 })
                {
                    continue;
                }

                // 该面外最远的点。
                int eye = -1;
                double best = double.NegativeInfinity;
                foreach (int p in f.Outside)
                {
                    double d = Distance(f, p);
                    if (d > best)
                    {
                        best = d;
                        eye = p;
                    }
                }

                // 从该面出发找出所有能看见 eye 的面（连通），其边界即地平线。
                visible.Clear();
                horizon.Clear();
                while (mark.Count < faces.Count)
                {
                    mark.Add(false);
                }

                var stack = new Stack<int>();
                stack.Push(fi);
                mark[fi] = true;
                while (stack.Count > 0)
                {
                    int g = stack.Pop();
                    visible.Add(g);
                    Face gf = faces[g];
                    foreach ((int u, int v) in Edges(gf))
                    {
                        if (!edges.TryGetValue(Key(v, u), out int h))
                        {
                            continue;
                        }

                        if (mark[h])
                        {
                            continue;
                        }

                        if (Distance(faces[h], eye) > eps)
                        {
                            mark[h] = true;
                            stack.Push(h);
                        }
                    }
                }

                foreach (int g in visible)
                {
                    foreach ((int u, int v) in Edges(faces[g]))
                    {
                        if (!edges.TryGetValue(Key(v, u), out int h) || !mark[h])
                        {
                            horizon.Add((u, v));
                        }
                    }
                }

                orphans.Clear();
                foreach (int g in visible)
                {
                    Face gf = faces[g];
                    gf.Dead = true;
                    mark[g] = false;
                    foreach ((int u, int v) in Edges(gf))
                    {
                        if (edges.TryGetValue(Key(u, v), out int owner) && owner == g)
                        {
                            edges.Remove(Key(u, v));
                        }
                    }

                    if (gf.Outside is not null)
                    {
                        foreach (int p in gf.Outside)
                        {
                            if (p != eye)
                            {
                                orphans.Add(p);
                            }
                        }

                        gf.Outside = null;
                    }
                }

                int first = faces.Count;
                foreach ((int u, int v) in horizon)
                {
                    AddFace(u, v, eye);
                }

                Assign(orphans, first, faces.Count, eye);
                for (int g = first; g < faces.Count; g++)
                {
                    pending.Push(g);
                }
            }

            return true;
        }

        public (float[] Vertices, int[] Triangles) Output()
        {
            var map = new Dictionary<int, int>();
            var verts = new List<float>();
            var tris = new List<int>();
            foreach (Face f in faces)
            {
                if (f.Dead)
                {
                    continue;
                }

                foreach (int p in (ReadOnlySpan<int>)[f.A, f.B, f.C])
                {
                    if (!map.TryGetValue(p, out int k))
                    {
                        k = verts.Count / 3;
                        map[p] = k;
                        verts.Add((float)px[p]);
                        verts.Add((float)py[p]);
                        verts.Add((float)pz[p]);
                    }

                    tris.Add(k);
                }
            }

            return ([.. verts], [.. tris]);
        }

        private static long Key(int a, int b) => ((long)a << 32) | (uint)b;

        private static (int, int)[] Edges(Face f) => [(f.A, f.B), (f.B, f.C), (f.C, f.A)];

        private double Distance(Face f, int p) => (f.Nx * px[p]) + (f.Ny * py[p]) + (f.Nz * pz[p]) - f.D;

        private (double X, double Y, double Z) Normal(int a, int b, int c)
        {
            double ux = px[b] - px[a], uy = py[b] - py[a], uz = pz[b] - pz[a];
            double vx = px[c] - px[a], vy = py[c] - py[a], vz = pz[c] - pz[a];
            double nx = (uy * vz) - (uz * vy), ny = (uz * vx) - (ux * vz), nz = (ux * vy) - (uy * vx);
            double len = Math.Sqrt((nx * nx) + (ny * ny) + (nz * nz));
            return len > 0 ? (nx / len, ny / len, nz / len) : (0, 0, 0);
        }

        private void AddFace(int a, int b, int c)
        {
            (double nx, double ny, double nz) = Normal(a, b, c);
            var f = new Face { A = a, B = b, C = c, Nx = nx, Ny = ny, Nz = nz, D = (nx * px[a]) + (ny * py[a]) + (nz * pz[a]) };
            int index = faces.Count;
            faces.Add(f);
            edges[Key(a, b)] = index;
            edges[Key(b, c)] = index;
            edges[Key(c, a)] = index;
        }

        /// <summary>把各点分给 [<paramref name="from"/>, <paramref name="to"/>) 中离它最远且在其外的面；都不在外的点丢弃（在凸包内）。</summary>
        private void Assign(List<int> points, int from, int to, int skip)
        {
            foreach (int p in points)
            {
                if (p == skip)
                {
                    continue;
                }

                int bestFace = -1;
                double best = eps;
                for (int fi = from; fi < to; fi++)
                {
                    Face f = faces[fi];
                    if (f.Dead)
                    {
                        continue;
                    }

                    double d = Distance(f, p);
                    if (d > best)
                    {
                        best = d;
                        bestFace = fi;
                    }
                }

                if (bestFace >= 0)
                {
                    (faces[bestFace].Outside ??= []).Add(p);
                }
            }
        }

        /// <summary>初始四面体的四点：轴向极值点中相距最远的两点、离其连线最远的点、离三点平面最远的点。不成四面体时 false。</summary>
        private bool Seed(out int p0, out int p1, out int p2, out int p3)
        {
            p0 = p1 = p2 = p3 = -1;
            int n = px.Length;
            var extremes = new int[6];
            for (int i = 1; i < n; i++)
            {
                if (px[i] < px[extremes[0]])
                {
                    extremes[0] = i;
                }

                if (px[i] > px[extremes[1]])
                {
                    extremes[1] = i;
                }

                if (py[i] < py[extremes[2]])
                {
                    extremes[2] = i;
                }

                if (py[i] > py[extremes[3]])
                {
                    extremes[3] = i;
                }

                if (pz[i] < pz[extremes[4]])
                {
                    extremes[4] = i;
                }

                if (pz[i] > pz[extremes[5]])
                {
                    extremes[5] = i;
                }
            }

            double far = -1;
            for (int a = 0; a < 6; a++)
            {
                for (int b = a + 1; b < 6; b++)
                {
                    int i = extremes[a], j = extremes[b];
                    double dx = px[i] - px[j], dy = py[i] - py[j], dz = pz[i] - pz[j];
                    double d = (dx * dx) + (dy * dy) + (dz * dz);
                    if (d > far)
                    {
                        far = d;
                        p0 = i;
                        p1 = j;
                    }
                }
            }

            if (!(Math.Sqrt(far) > eps))
            {
                return false;
            }

            double lx = px[p1] - px[p0], ly = py[p1] - py[p0], lz = pz[p1] - pz[p0];
            double ll = Math.Sqrt((lx * lx) + (ly * ly) + (lz * lz));
            far = -1;
            for (int i = 0; i < n; i++)
            {
                double ax = px[i] - px[p0], ay = py[i] - py[p0], az = pz[i] - pz[p0];
                double cx = (ay * lz) - (az * ly), cy = (az * lx) - (ax * lz), cz = (ax * ly) - (ay * lx);
                double d = Math.Sqrt((cx * cx) + (cy * cy) + (cz * cz)) / ll;
                if (d > far)
                {
                    far = d;
                    p2 = i;
                }
            }

            if (!(far > eps))
            {
                return false;
            }

            (double nx, double ny, double nz) = Normal(p0, p1, p2);
            far = -1;
            for (int i = 0; i < n; i++)
            {
                double d = Math.Abs((nx * (px[i] - px[p0])) + (ny * (py[i] - py[p0])) + (nz * (pz[i] - pz[p0])));
                if (d > far)
                {
                    far = d;
                    p3 = i;
                }
            }

            return far > eps;
        }
    }

    /// <summary>边键 (a &lt;&lt; 32) | b 的散列：乘黄金比例常数取高 32 位（Fibonacci hashing），相邻下标对也均匀分散。</summary>
    private sealed class EdgeKeyComparer : IEqualityComparer<long>
    {
        public static readonly EdgeKeyComparer Instance = new();

        public bool Equals(long x, long y) => x == y;

        public int GetHashCode(long obj) => (int)(((ulong)obj * 0x9E3779B97F4A7C15UL) >> 32);
    }
}
