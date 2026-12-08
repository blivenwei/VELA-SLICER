using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Orientation;

/// <summary>
/// 自动朝向的参数〔照 Lix Orient.hpp OrientParams，缺省值逐个照抄〕。<see cref="MinimalSupportArea"/> 为盘工具"自动朝向"用的
/// "最小支撑面积"一组〔照 Lix OrientJob.cpp setMinimalSupportAreaPrams〕。
/// </summary>
public sealed class OrientParams
{
    public float TarA { get; set; } = 0.01f;

    public float TarB { get; set; } = 0.177f;

    public float RelativeF { get; set; } = 6.610621027964314f;

    public float ContourF { get; set; } = 0.23228623269775997f;

    public float BottomF { get; set; } = 1.167152017941474f;

    public float BottomHullF { get; set; } = 0.1f;

    public float TarC { get; set; } = 0.24308070476924726f;

    public float TarD { get; set; } = 0.6284515508160871f;

    public float TarE { get; set; }

    public float FirstLayH { get; set; } = 0.2f;

    public float VectorTol { get; set; } = -0.0011163303070972383f;

    public float NeglFaceSize { get; set; } = 0.1f;

    public float Ascent { get; set; } = -0.5f;

    public float PlafondAdv { get; set; } = 0.04079208948120519f;

    public float ContourAmount { get; set; } = 0.0101472219892684f;

    public float OvH { get; set; } = 1.0370178217794535f;

    public float HeightOffset { get; set; } = 2.7417608343142073f;

    public float HeightLog { get; set; } = 0.06442030687034085f;

    public float HeightLogK { get; set; } = 0.3933594673063997f;

    public float LafMax { get; set; } = 0.999f;

    public float LafMin { get; set; } = 0.9703f;

    public float TarLaf { get; set; } = 0.01f;

    public float TarProjArea { get; set; } = 0.1f;

    public float BottomMin { get; set; } = 0.1f;

    public float BottomMax { get; set; } = 2000;

    public float HeightToBottomHullRatioMin { get; set; } = 1;

    public float BottomHullMax { get; set; } = 2000;

    public float ApperanceFaceSupp { get; set; } = 3;

    public float OverhangAngle { get; set; } = 60f;

    public bool UseLowAngleFace { get; set; } = true;

    public bool MinVolume { get; set; }

    /// <summary>原版 <c>parallel</c>：并行时还按冷却风向转 z 轴（原版只在并行分支里做，见 <see cref="AutoOrienter.Orient"/>）。</summary>
    public bool Parallel { get; set; }

    /// <summary>〔照 Lix OrientJob.cpp setMinimalSupportAreaPrams〕，并行开。</summary>
    public static OrientParams MinimalSupportArea() => new()
    {
        TarA = 0.015f, TarB = 0.177f, RelativeF = 20, ContourF = 0.5f, BottomF = 2.5f, BottomHullF = 0.1f,
        TarC = 0.1f, TarD = 1, TarE = 0.0115f, FirstLayH = 0.2f, VectorTol = -0.00083f, NeglFaceSize = 0.01f,
        Ascent = -0.5f, PlafondAdv = 0.0599f, ContourAmount = 0.0182427f, OvH = 2.574f, HeightOffset = 2.3728f,
        HeightLog = 0.041375f, HeightLogK = 1.9325457f, LafMax = 0.999f, LafMin = 0.97f, TarLaf = 0.001f,
        TarProjArea = 0.1f, BottomMin = 0.1f, BottomMax = 2000, HeightToBottomHullRatioMin = 1, BottomHullMax = 2000,
        ApperanceFaceSupp = 3, OverhangAngle = 60f, UseLowAngleFace = true, MinVolume = false, Parallel = true,
    };
}

/// <summary>
/// 一个待朝向的网格与结果〔照 Lix Orient.hpp OrientMesh〕。<see cref="Vertices"/> 为单精度 xyz 连续，<see cref="Triangles"/> 三个一组。
/// 结果：<see cref="Rotation"/>（3×3 行优先）把最优朝向转到 +z，<see cref="RotationVertical"/> 再绕 z 转向冷却风向。
/// </summary>
public sealed class OrientMesh(float[] vertices, int[] triangles)
{
    public float[] Vertices { get; } = vertices;

    public int[] Triangles { get; } = triangles;

    public string Name { get; init; } = string.Empty;

    /// <summary>支撑阈值角（度），缺省 30。</summary>
    public double OverhangAngle { get; init; } = 30;

    /// <summary>冷却风来向（(±1, 0, 0) 或零）。</summary>
    public (double X, double Y, double Z) CoolingDirection { get; init; }

    public bool HasCoolingFan { get; init; }

    public double Angle { get; internal set; }

    public (double X, double Y, double Z) Axis { get; internal set; } = (0, 0, 1);

    public (double X, double Y, double Z) Orientation { get; internal set; } = (0, 0, 1);

    public (double X, double Y, double Z) OrientationVertical { get; internal set; } = (-1, 0, 0);

    public double AngleVertical { get; internal set; }

    public (double X, double Y, double Z) AxisVertical { get; internal set; } = (0, 0, 1);

    public double[] Rotation { get; internal set; } = [1, 0, 0, 0, 1, 0, 0, 0, 1];

    public double[] RotationVertical { get; internal set; } = [1, 0, 0, 0, 1, 0, 0, 0, 1];
}

/// <summary>
/// 自动朝向〔照 Lix Orient.cpp，逐段照译〕：在候选方向（面积最大的若干法向、凸包的若干法向、18 个补充方向）中取"不可打印度"最小的作为朝下的方向。
/// 与原版的差别只在数值细节：
/// <list type="bullet">
/// <item>面积求和用双精度累加后转单精度（原版 Eigen 单精度向量化求和，次序依实现）。</item>
/// <item>原版的方向表与结果表是 unordered_map，同分时的先后依哈希表遍历次序；这里按首次出现的次序稳定排序。</item>
/// <item>凸包由 <see cref="ConvexHull3D"/> 求（原版 qhull）。</item>
/// <item>冷却风向那一步原版把网格按欧拉角三次旋转；这里直接乘该旋转阵，数学上相同。</item>
/// </list>
/// 原版的 <c>stopcondition</c> 在 AutoOrienter 里并不使用；这里只在进度回调前后看 <paramref name="cancel"/>。
/// </summary>
public static class AutoOrienter
{
    private const double Epsilon = 1e-4;

    /// <summary>
    /// 逐个网格求朝向，结果写回各 <see cref="OrientMesh"/>。<paramref name="progress"/> 在每个网格开始时以其下标调用（并行时可能来自多个线程）。
    /// </summary>
    public static void Orient(IReadOnlyList<OrientMesh> items, OrientParams parameters, Action<int>? progress, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(parameters);
        if (!parameters.Parallel)
        {
            for (int i = 0; i < items.Count; i++)
            {
                cancel.ThrowIfCancellationRequested();
                progress?.Invoke(i);
                OrientOne(items[i], parameters, false);
            }

            return;
        }

        var options = new ParallelOptions { CancellationToken = cancel };
        Parallel.For(0, items.Count, options, i =>
        {
            progress?.Invoke(i);
            OrientOne(items[i], parameters, true);
        });
    }

    private static void OrientOne(OrientMesh m, OrientParams parameters, bool parallel)
    {
        var orienter = new Orienter(m, parameters);
        (double X, double Y, double Z) o = orienter.Process();
        m.Orientation = o;
        Quaternion q = Quaternion.FromTwoVectors(o, (0, 0, 1));
        m.Rotation = q.ToRotationMatrix();
        (m.Axis, m.Angle) = AngleAxisOf(m.Rotation);
        if (parallel && m.HasCoolingFan)
        {
            // 欧拉角只用于把网格副本转到最优朝向，再找冷却风向。
            m.OrientationVertical = orienter.FindCoolingDirection(m.Rotation);
            Quaternion qv = Quaternion.FromTwoVectors(m.OrientationVertical, m.CoolingDirection);
            m.RotationVertical = qv.ToRotationMatrix();
            (m.AxisVertical, m.AngleVertical) = AngleAxisOf(m.RotationVertical);
        }
    }

    private static ((double X, double Y, double Z) Axis, double Angle) AngleAxisOf(double[] r)
    {
        Quaternion q = Quaternion.FromRotationMatrix(r);
        double n = Math.Sqrt((q.X * q.X) + (q.Y * q.Y) + (q.Z * q.Z));
        if (n != 0)
        {
            double angle = 2 * Math.Atan2(n, Math.Abs(q.W));
            return q.W < 0 ? ((-q.X / n, -q.Y / n, -q.Z / n), angle) : ((q.X / n, q.Y / n, q.Z / n), angle);
        }

        return ((1, 0, 0), 0);
    }

    private readonly record struct V3(float X, float Y, float Z)
    {
        public static V3 operator -(V3 a, V3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

        public static V3 operator -(V3 a) => new(-a.X, -a.Y, -a.Z);

        public float Dot(V3 b) => (X * b.X) + (Y * b.Y) + (Z * b.Z);

        public V3 Cross(V3 b) => new((Y * b.Z) - (Z * b.Y), (Z * b.X) - (X * b.Z), (X * b.Y) - (Y * b.X));

        public float SquaredNorm => (X * X) + (Y * Y) + (Z * Z);

        /// <summary>Eigen normalized()：模为 0 时原样返回。</summary>
        public V3 Normalized()
        {
            float z = SquaredNorm;
            if (!(z > 0))
            {
                return this;
            }

            float s = MathF.Sqrt(z);
            return new V3(X / s, Y / s, Z / s);
        }

        /// <summary>Eigen isApprox(other, prec)。</summary>
        public bool IsApprox(V3 b, float prec) => (this - b).SquaredNorm <= prec * prec * MathF.Min(SquaredNorm, b.SquaredNorm);
    }

    private sealed class CostItems
    {
        public float Overhang;
        public float Bottom;
        public float BottomHull;
        public float Contour;
        public float AreaLaf;
        public float Unprintability;
        public float[]? AreasCooling;
    }

    private sealed class Orienter
    {
        private readonly OrientMesh mesh;
        private readonly OrientParams p;
        private readonly bool hasCoolingFan;
        private readonly V3[] faceVertices;     // 每面 3 个
        private readonly V3[] faceNormals;
        private readonly V3[] normalsQuantize;
        private readonly float[] areas;
        private readonly V3[] hullFaceVertices;
        private readonly V3[] faceNormalsHull;
        private readonly V3[] normalsHullQuantize;
        private readonly float[] areasHull;
        private readonly List<V3> orientations = [];
        private readonly float ascent;
        private float[] zMax = [];
        private float[] zMaxHull = [];
        private float totalMinZ;
        private float[]? areasCooling;

        public Orienter(OrientMesh mesh, OrientParams parameters)
        {
            this.mesh = mesh;
            p = parameters;
            hasCoolingFan = mesh.HasCoolingFan;

            // 按物体的支撑阈值角。
            ascent = (float)Math.Cos(Math.PI - (mesh.OverhangAngle * Math.PI / 180));

            (faceVertices, faceNormals, normalsQuantize, areas) = Faces(mesh.Vertices, mesh.Triangles);
            (float[] hv, int[] ht) = ConvexHull3D.Compute(mesh.Vertices);
            (hullFaceVertices, faceNormalsHull, normalsHullQuantize, areasHull) = Faces(hv, ht);
        }

        public (double X, double Y, double Z) Process()
        {
            orientations.Clear();
            orientations.Add(new V3(0, 0, -1));
            AreaCumulationAccurate(faceNormals, normalsQuantize, areas, 10);
            AreaCumulationAccurate(faceNormalsHull, normalsHullQuantize, areasHull, 14);
            AddSupplements();
            RemoveDuplicates(0.0000001f);
            if (areas.Length == 0)
            {
                // 无面的网格（原版此处读空数组的最小值，未定义）：保持原朝向。
                return (0, 0, 1);
            }

            var results = new List<(V3 Orientation, CostItems Cost)>(orientations.Count);
            foreach (V3 o in orientations)
            {
                V3 orientation = -o;
                ProjectVertices(orientation);
                CostItems cost = GetFeatures(orientation, p.MinVolume);
                TargetFunction(cost, p.MinVolume);
                results.Add((orientation, cost));
            }

            (V3 Orientation, CostItems Cost)[] sorted = [.. results];
            StableSort.Sort<(V3 Orientation, CostItems Cost)>(sorted, Comparer<(V3 Orientation, CostItems Cost)>.Create((a, b) => a.Cost.Unprintability.CompareTo(b.Cost.Unprintability)));

            // 避免翻面：与最优同分的方向中有原朝向时取原朝向。
            var n1 = new V3(0, 0, 1);
            V3 best = sorted[0].Orientation;
            int bestIndex = 0;
            for (int i = 1; i < sorted.Length - 1; i++)
            {
                if (Math.Abs(sorted[i].Cost.Unprintability - sorted[0].Cost.Unprintability) < Epsilon && Math.Abs(sorted[0].Orientation.Dot(n1) - 1) > Epsilon)
                {
                    if (Math.Abs(sorted[i].Orientation.Dot(n1) - 1) < Epsilon * Epsilon)
                    {
                        best = n1;
                        bestIndex = i;
                        break;
                    }
                }
                else
                {
                    break;
                }
            }

            areasCooling = sorted[bestIndex].Cost.AreasCooling;
            return (best.X, best.Y, best.Z);
        }

        /// <summary>照 Lix find_cooling_direction2：<paramref name="rotation"/> 为把最优朝向转到 +z 的旋转阵（行优先）。</summary>
        public (double X, double Y, double Z) FindCoolingDirection(double[] rotation)
        {
            var machine = new V3((float)mesh.CoolingDirection.X, (float)mesh.CoolingDirection.Y, (float)mesh.CoolingDirection.Z);
            int numFaces = areas.Length;
            var bestDirection = new V3(0, 0, 0);
            float[] areasIn = areasCooling ?? new float[numFaces];

            // 1. 网格副本转到最优朝向后的各面法向（平移不影响法向）。
            var normalsCopy = new V3[numFaces];
            for (int f = 0; f < numFaces; f++)
            {
                V3 a = Rotate(rotation, faceVertices[3 * f]), b = Rotate(rotation, faceVertices[(3 * f) + 1]), c = Rotate(rotation, faceVertices[(3 * f) + 2]);
                normalsCopy[f] = (b - a).Cross(c - b).Normalized().Normalized();
            }

            // 2–3. 180 个水平方向上累加加权悬垂投影，取最大者。
            const int SampleNums = 180;
            float projectedMax = 0f;
            float projectedOrigin = 0f;
            for (int i = 0; i < SampleNums; i++)
            {
                float angleDeg = (float)(i * (360.0 / SampleNums));
                float angleRad = (float)(angleDeg * (Math.PI / 180.0));
                var coolDir = new V3(MathF.Cos(angleRad), MathF.Sin(angleRad), 0);
                float tmp = 0f;
                for (int f = 0; f < numFaces; f++)
                {
                    float projection = normalsCopy[f].Dot(coolDir);
                    if (areasIn[f] > 0 && projection > 0)
                    {
                        tmp += areasIn[f] * projection;
                    }
                }

                if (tmp > projectedMax)
                {
                    projectedMax = tmp;
                    bestDirection = coolDir;
                }

                if (coolDir.Dot(machine) > 0.999)
                {
                    projectedOrigin = tmp;
                }
            }

            // 对称的模型各方向投影相近，不必绕 z 转。
            if (Math.Abs(projectedOrigin - projectedMax) < 1.0f)
            {
                bestDirection = machine;
            }

            return (bestDirection.X, bestDirection.Y, bestDirection.Z);
        }

        private static V3 Rotate(double[] r, V3 v) => new(
            (float)((r[0] * v.X) + (r[1] * v.Y) + (r[2] * v.Z)),
            (float)((r[3] * v.X) + (r[4] * v.Y) + (r[5] * v.Z)),
            (float)((r[6] * v.X) + (r[7] * v.Y) + (r[8] * v.Z)));

        /// <summary>preprocess 的逐面量：顶点、单位法向（its_face_normal）、量化法向、面积（facet_area）。</summary>
        private static (V3[] Vertices, V3[] Normals, V3[] Quantized, float[] Areas) Faces(float[] xyz, int[] tris)
        {
            int count = tris.Length / 3;
            var verts = new V3[count * 3];
            var normals = new V3[count];
            var quantized = new V3[count];
            var area = new float[count];
            for (int f = 0; f < count; f++)
            {
                V3 v0 = Vertex(xyz, tris[3 * f]), v1 = Vertex(xyz, tris[(3 * f) + 1]), v2 = Vertex(xyz, tris[(3 * f) + 2]);
                verts[3 * f] = v0;
                verts[(3 * f) + 1] = v1;
                verts[(3 * f) + 2] = v2;

                // face_normal_normalized：(v1 − v0) × (v2 − v1)，归一化两次。
                V3 n = (v1 - v0).Cross(v2 - v1).Normalized().Normalized();
                normals[f] = n;
                quantized[f] = Quantize(n);

                // stl.h facet_area：|(v0 − v1) × (v0 − v2)| / 2。
                area[f] = MathF.Abs(MathF.Sqrt((v0 - v1).Cross(v0 - v2).SquaredNorm)) / 2;
            }

            return (verts, normals, quantized, area);
        }

        private static V3 Vertex(float[] xyz, int i) => new(xyz[3 * i], xyz[(3 * i) + 1], xyz[(3 * i) + 2]);

        private static V3 Quantize(V3 n) => new(MathF.Floor(n.X * 1000) / 1000, MathF.Floor(n.Y * 1000) / 1000, MathF.Floor(n.Z * 1000) / 1000);

        /// <summary>按量化法向聚类累加面积，取面积和最大的 <paramref name="numDirections"/> 类，每类以其中面积最大的面的精确法向为代表。</summary>
        private void AreaCumulationAccurate(V3[] normals, V3[] quantized, float[] faceAreas, int numDirections)
        {
            var index = new Dictionary<V3, int>();
            var groups = new List<(double Total, float MaxArea, V3 Normal)>();
            for (int i = 0; i < faceAreas.Length; i++)
            {
                if (!index.TryGetValue(quantized[i], out int g))
                {
                    g = groups.Count;
                    index[quantized[i]] = g;
                    groups.Add((0, 0, new V3(0, 0, 0)));
                }

                (double total, float maxArea, V3 normal) = groups[g];
                total += faceAreas[i];
                if (faceAreas[i] > maxArea)
                {
                    normal = normals[i];
                    maxArea = faceAreas[i];
                }

                groups[g] = (total, maxArea, normal);
            }

            (double Total, float MaxArea, V3 Normal)[] sorted = [.. groups];
            StableSort.Sort<(double Total, float MaxArea, V3 Normal)>(sorted, Comparer<(double Total, float MaxArea, V3 Normal)>.Create((a, b) => ((float)b.Total).CompareTo((float)a.Total)));
            int n = Math.Min(numDirections, sorted.Length);
            for (int i = 0; i < n; i++)
            {
                orientations.Add(sorted[i].Normal);
            }
        }

        private void AddSupplements()
        {
            const float H = 0.70710678f;
            orientations.AddRange(
            [
                new(0, 0, -1), new(H, 0, -H), new(0, H, -H), new(-H, 0, -H), new(0, -H, -H),
                new(1, 0, 0), new(H, H, 0), new(0, 1, 0), new(-H, H, 0), new(-1, 0, 0), new(-H, -H, 0), new(0, -1, 0), new(H, -H, 0),
                new(H, 0, H), new(0, H, H), new(-H, 0, H), new(0, -H, H), new(0, 0, 1),
            ]);
        }

        /// <summary>去掉与前面某个近似相同的方向与零向量（第一个不查）。</summary>
        private void RemoveDuplicates(float tol)
        {
            var zero = new V3(0, 0, 0);
            for (int i = 1; i < orientations.Count;)
            {
                bool duplicate = false;
                for (int j = 0; j < i; j++)
                {
                    if (orientations[j].IsApprox(orientations[i], tol))
                    {
                        duplicate = true;
                        break;
                    }
                }

                if (duplicate || orientations[i].IsApprox(zero, tol))
                {
                    orientations.RemoveAt(i);
                }
                else
                {
                    i++;
                }
            }
        }

        /// <summary>各面顶点在方向上的投影（只留后面用到的最小值与最大值）。</summary>
        private void ProjectVertices(V3 orientation)
        {
            int faceCount = areas.Length;
            if (zMax.Length != faceCount)
            {
                zMax = new float[faceCount];
            }

            float min = float.PositiveInfinity;
            for (int i = 0; i < faceCount; i++)
            {
                float z0 = faceVertices[3 * i].Dot(orientation);
                float z1 = faceVertices[(3 * i) + 1].Dot(orientation);
                float z2 = faceVertices[(3 * i) + 2].Dot(orientation);
                zMax[i] = MathF.Max(MathF.Max(z0, z1), z2);
                min = MathF.Min(min, MathF.Min(MathF.Min(z0, z1), z2));
            }

            totalMinZ = min;
            int hullCount = areasHull.Length;
            if (zMaxHull.Length != hullCount)
            {
                zMaxHull = new float[hullCount];
            }

            for (int i = 0; i < hullCount; i++)
            {
                float z0 = hullFaceVertices[3 * i].Dot(orientation);
                float z1 = hullFaceVertices[(3 * i) + 1].Dot(orientation);
                float z2 = hullFaceVertices[(3 * i) + 2].Dot(orientation);
                zMaxHull[i] = MathF.Max(MathF.Max(z0, z1), z2);
            }
        }

        /// <summary>get_features 的 <paramref name="minVolume"/> 为 false 的分支（体积、总面积、半径不进目标函数，不算）。</summary>
        private CostItems GetFeatures(V3 orientation, bool minVolume)
        {
            var costs = new CostItems();
            int faceCount = areas.Length;

            // 底面：首层高度以下的面（及其一半高度以下的再计一次）。阈值同原版：单精度和减双精度 EPSILON 后转回单精度。
            float bottomThreshold = (float)((double)(totalMinZ + p.FirstLayH) - Epsilon);
            float bottomThreshold2nd = (float)((double)(totalMinZ + (p.FirstLayH / 2f)) - Epsilon);
            var bottom2nd = new bool[faceCount];
            double bottomSum = 0, bottom2ndSum = 0, overhangSum = 0, lafSum = 0;
            float[]? cooling = hasCoolingFan ? new float[faceCount] : null;
            float lafHeight = totalMinZ + p.FirstLayH;
            for (int i = 0; i < faceCount; i++)
            {
                bool bottom = zMax[i] < bottomThreshold;
                bool second = zMax[i] < bottomThreshold2nd;
                bottom2nd[i] = second;
                if (bottom)
                {
                    bottomSum += areas[i];
                }

                if (second)
                {
                    bottom2ndSum += areas[i];
                }

                float projection = faceNormals[i].Dot(orientation);

                // 悬垂：法向低于 ascent 且不在底面的面，外观面加权（会话网格无外观面标记，权重为 1）。
                if (projection < ascent && !second)
                {
                    overhangSum += Math.Abs(areas[i]);
                }

                float abs = MathF.Abs(projection);
                if (abs < p.LafMax && abs > p.LafMin && zMax[i] > lafHeight)
                {
                    lafSum += areas[i];
                }

                if (cooling is not null)
                {
                    const float AngleThresHigh = -0.6427f;
                    const float AngleThresLow = -0.97f;
                    cooling[i] = projection < AngleThresHigh && projection > AngleThresLow && !second ? areas[i] * (1f - projection) : 0f;
                }
            }

            costs.Bottom = (float)(((float)bottomSum * 0.5) + (float)bottom2ndSum);
            costs.Overhang = minVolume ? 0f : (float)overhangSum;
            costs.Contour = 4 * MathF.Sqrt(costs.Bottom);

            double hullSum = 0;
            for (int i = 0; i < zMaxHull.Length; i++)
            {
                if (zMaxHull[i] < bottomThreshold)
                {
                    hullSum += areasHull[i];
                }
            }

            costs.BottomHull = (float)hullSum;
            costs.AreaLaf = (float)lafSum;
            costs.AreasCooling = cooling;
            return costs;
        }

        /// <summary>原版 CostItems::area_projected 从不赋值，恒为 0。</summary>
        private const float AreaProjected = 0f;

        private void TargetFunction(CostItems costs, bool minVolume)
        {
            float cost;
            float bottom = costs.Bottom;
            float bottomHull = costs.BottomHull;
            float laf = p.TarLaf * costs.AreaLaf * (p.UseLowAngleFace ? 1 : 0);
            if (minVolume)
            {
                float overhang = costs.Overhang / 25;
                cost = (p.TarA * (overhang + p.TarB)) + (p.RelativeF * ((overhang * p.TarC) + p.TarD + laf)
                    / (p.TarD + (p.ContourF * costs.Contour) + (p.BottomF * bottom) + (p.BottomHullF * bottomHull) + (p.TarE * overhang) + (p.TarProjArea * AreaProjected)));
            }
            else
            {
                cost = p.RelativeF * ((costs.Overhang * p.TarC) + p.TarD + laf)
                    / (p.TarD + (p.ContourF * costs.Contour) + (p.BottomF * bottom) + (p.BottomHullF * bottomHull) + (p.TarProjArea * AreaProjected));
            }

            cost += (costs.Bottom < p.BottomMin ? 1 : 0) * 100;
            costs.Unprintability = cost;
        }
    }

    private readonly record struct Quaternion(double W, double X, double Y, double Z)
    {
        /// <summary>Eigen makeHouseholder 的容差 numeric_limits&lt;double&gt;::min()。</summary>
        private const double MinNormal = 2.2250738585072014E-308;

        /// <summary>Eigen setFromTwoVectors：近乎反向（c &lt; −1 + 1e-12）时转轴取 [v0ᵀ; v1ᵀ] 的 JacobiSVD 的 V 第 3 列，即列主元 Householder QR 中 Q 的第 3
        /// 列（之后的 2×2 Jacobi 旋转只动前两列）。</summary>
        public static Quaternion FromTwoVectors((double X, double Y, double Z) a, (double X, double Y, double Z) b)
        {
            (double X, double Y, double Z) v0 = Normalize(a), v1 = Normalize(b);
            double c = (v1.X * v0.X) + (v1.Y * v0.Y) + (v1.Z * v0.Z);
            if (c < -1 + 1e-12)
            {
                c = Math.Max(c, -1);
                (double X, double Y, double Z) axis = NullAxis(v0, v1);
                double w2 = (1 + c) * 0.5;
                double s = Math.Sqrt(1 - w2);
                return new Quaternion(Math.Sqrt(w2), axis.X * s, axis.Y * s, axis.Z * s);
            }

            double cx = (v0.Y * v1.Z) - (v0.Z * v1.Y), cy = (v0.Z * v1.X) - (v0.X * v1.Z), cz = (v0.X * v1.Y) - (v0.Y * v1.X);
            double sq = Math.Sqrt((1 + c) * 2);
            double invs = 1 / sq;
            return new Quaternion(sq * 0.5, cx * invs, cy * invs, cz * invs);
        }

        /// <summary>Eigen toRotationMatrix（行优先）。</summary>
        public double[] ToRotationMatrix()
        {
            double tx = 2 * X, ty = 2 * Y, tz = 2 * Z;
            double twx = tx * W, twy = ty * W, twz = tz * W;
            double txx = tx * X, txy = ty * X, txz = tz * X;
            double tyy = ty * Y, tyz = tz * Y, tzz = tz * Z;
            return
            [
                1 - (tyy + tzz), txy - twz, txz + twy,
                txy + twz, 1 - (txx + tzz), tyz - twx,
                txz - twy, tyz + twx, 1 - (txx + tyy),
            ];
        }

        /// <summary>Eigen quaternionbase_assign_impl（由 3×3 旋转阵，行优先）。</summary>
        public static Quaternion FromRotationMatrix(double[] m)
        {
            double t = m[0] + m[4] + m[8];
            if (t > 0)
            {
                t = Math.Sqrt(t + 1.0);
                double w = 0.5 * t;
                t = 0.5 / t;
                return new Quaternion(w, (m[7] - m[5]) * t, (m[2] - m[6]) * t, (m[3] - m[1]) * t);
            }

            int i = 0;
            if (m[4] > m[0])
            {
                i = 1;
            }

            if (m[8] > m[(3 * i) + i])
            {
                i = 2;
            }

            int j = (i + 1) % 3, k = (j + 1) % 3;
            double[] q = new double[3];
            t = Math.Sqrt(m[(3 * i) + i] - m[(3 * j) + j] - m[(3 * k) + k] + 1.0);
            q[i] = 0.5 * t;
            t = 0.5 / t;
            double qw = (m[(3 * k) + j] - m[(3 * j) + k]) * t;
            q[j] = (m[(3 * j) + i] + m[(3 * i) + j]) * t;
            q[k] = (m[(3 * k) + i] + m[(3 * i) + k]) * t;
            return new Quaternion(qw, q[0], q[1], q[2]);
        }

        private static (double X, double Y, double Z) Normalize((double X, double Y, double Z) v)
        {
            double z = (v.X * v.X) + (v.Y * v.Y) + (v.Z * v.Z);
            if (!(z > 0))
            {
                return v;
            }

            double s = Math.Sqrt(z);
            return (v.X / s, v.Y / s, v.Z / s);
        }

        /// <summary>A = [v0, v1]（3×2）的列主元 Householder QR 中 Q 的第 3 列（Eigen ColPivHouseholderQR、makeHouseholder）。</summary>
        private static (double X, double Y, double Z) NullAxis((double X, double Y, double Z) v0, (double X, double Y, double Z) v1)
        {
            double[] c0 = [v0.X, v0.Y, v0.Z];
            double[] c1 = [v1.X, v1.Y, v1.Z];
            double n0 = Math.Sqrt((c0[0] * c0[0]) + (c0[1] * c0[1]) + (c0[2] * c0[2]));
            double n1 = Math.Sqrt((c1[0] * c1[0]) + (c1[1] * c1[1]) + (c1[2] * c1[2]));
            if (n1 > n0)
            {
                (c0, c1) = (c1, c0);
            }

            (double tau0, double e01, double e02) = MakeHouseholder(c0[0], c0[1], c0[2]);
            double dot = c1[0] + (e01 * c1[1]) + (e02 * c1[2]);
            double r1 = c1[1] - (tau0 * e01 * dot);
            double r2 = c1[2] - (tau0 * e02 * dot);

            (double tau1, double e1) = MakeHouseholder2(r1, r2);

            // Q 的第 3 列 = H0 · H1 · e2。
            double x0 = 0, x1 = -tau1 * e1, x2 = 1 - (tau1 * e1 * e1);
            double d = x0 + (e01 * x1) + (e02 * x2);
            return (x0 - (tau0 * d), x1 - (tau0 * e01 * d), x2 - (tau0 * e02 * d));
        }

        private static (double Tau, double E1, double E2) MakeHouseholder(double c0, double t1, double t2)
        {
            double tail = (t1 * t1) + (t2 * t2);
            if (tail <= MinNormal)
            {
                return (0, 0, 0);
            }

            double beta = Math.Sqrt((c0 * c0) + tail);
            if (c0 >= 0)
            {
                beta = -beta;
            }

            return ((beta - c0) / beta, t1 / (c0 - beta), t2 / (c0 - beta));
        }

        private static (double Tau, double E) MakeHouseholder2(double c0, double t)
        {
            double tail = t * t;
            if (tail <= MinNormal)
            {
                return (0, 0);
            }

            double beta = Math.Sqrt((c0 * c0) + tail);
            if (c0 >= 0)
            {
                beta = -beta;
            }

            return ((beta - c0) / beta, t / (c0 - beta));
        }
    }
}
