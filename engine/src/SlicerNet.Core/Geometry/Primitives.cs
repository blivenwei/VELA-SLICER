using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Geometry;

/// <summary>一个三角网格：单精度顶点（xyz 连续）与三角形顶点下标（三个一组），同原版 <c>indexed_triangle_set</c>。</summary>
public sealed record PrimitiveMesh(float[] Vertices, int[] Triangles)
{
    public int VertexCount => Vertices.Length / 3;

    public int TriangleCount => Triangles.Length / 3;
}

/// <summary>
/// 基本体网格（官方 Snapmaker Orca 2.4.1 <c>libslic3r/TriangleMesh.cpp</c> 的 <c>its_make_*</c> 逐行翻译，
/// 顶点与三角形次序、单精度取整的位置都照原版）。尺寸由 <see cref="Create"/> 照 <c>create_mesh</c>〔<c>GUI_ObjectList.cpp</c>〕给出。
/// </summary>
public static class Primitives
{
    public static readonly IReadOnlyList<string> Shapes = ["Cube", "Cylinder", "Sphere", "Cone", "Disc", "Torus"];

    private const double DefaultFa = 2 * Math.PI / 180;

    /// <summary>
    /// 照 <c>create_mesh</c> 生成名为 <paramref name="shape"/> 的基本体，<paramref name="side"/> 为 0.1 × 床包围盒长边
    /// 〔<c>GLCanvas3D.cpp</c> <c>get_size_proportional_to_max_bed_size(0.1)</c>〕。名称不认识时为 null。
    /// </summary>
    public static PrimitiveMesh? Create(string shape, double side) => shape switch
    {
        "Cube" => Cube(side, side, side),
        "Cylinder" => Cylinder(0.5 * side, side),
        "Sphere" => Sphere(0.5 * side, Math.PI / 90),
        "Cone" => Cone(0.5 * side, side),
        "Disc" => Cylinder(0.5 * side, 0.2f), // 原版实参为 0.2f（单精度常量）
        "Torus" => Torus(0.5 * side, 0.125 * side, Math.PI / 60),
        _ => null,
    };

    /// <summary><c>its_make_cube</c>：一角在原点。</summary>
    public static PrimitiveMesh Cube(double xd, double yd, double zd)
    {
        float x = (float)xd, y = (float)yd, z = (float)zd;
        return new PrimitiveMesh(
            [x, y, 0, x, 0, 0, 0, 0, 0, 0, y, 0, x, y, z, 0, y, z, 0, 0, z, x, 0, z],
            [0, 1, 2, 0, 2, 3, 4, 5, 6, 4, 6, 7, 0, 4, 7, 0, 7, 1, 1, 7, 6, 1, 6, 2, 2, 6, 5, 2, 5, 3, 4, 0, 3, 4, 3, 5]);
    }

    /// <summary><c>its_make_cylinder</c>：底面中心在原点，分段数 ceil(2π / fa)。</summary>
    public static PrimitiveMesh Cylinder(double r, double h, double fa = DefaultFa)
    {
        int nSteps = (int)Math.Ceiling(2.0 * Math.PI / fa);
        double angleStep = 2.0 * Math.PI / nSteps;
        var v = new List<float>((2 * nSteps + 2) * 3);
        var f = new List<int>(4 * nSteps * 3);
        Add(v, 0f, 0f, 0f);
        Add(v, 0f, 0f, (float)h);

        // Eigen::Rotation2Df(a) * Vector2f(0, r)：单精度旋转，x = -sin(a)·r，y = cos(a)·r。
        (float px, float py) = Rot(0f, (float)r);
        Add(v, px, py, 0f);
        Add(v, px, py, (float)h);
        for (int i = 1; i < nSteps; ++i)
        {
            (px, py) = Rot((float)(angleStep * i), (float)r);
            Add(v, px, py, 0f);
            Add(v, px, py, (float)h);
            int id = (v.Count / 3) - 1;
            Tri(f, 0, id - 1, id - 3); // top
            Tri(f, id, 1, id - 2); // bottom
            Tri(f, id, id - 2, id - 3); // upper-right of side
            Tri(f, id, id - 3, id - 1); // bottom-left of side
        }

        int last = (v.Count / 3) - 1;
        Tri(f, 0, 2, last - 1);
        Tri(f, 3, 1, last);
        Tri(f, last, 2, 3);
        Tri(f, last, last - 1, 2);
        return new PrimitiveMesh([.. v], [.. f]);
    }

    /// <summary><c>its_make_torus</c>：环半径 r、管半径 h，中心在原点。</summary>
    public static PrimitiveMesh Torus(double r, double h, double fa)
    {
        int nMajor = (int)Math.Ceiling(2.0 * Math.PI / fa);
        int nMinor = (int)Math.Ceiling(2.0 * Math.PI / fa);
        double majorStep = 2.0 * Math.PI / nMajor;
        double minorStep = 2.0 * Math.PI / nMinor;
        var v = new List<float>(nMajor * nMinor * 3);
        var f = new List<int>(nMajor * nMinor * 6);
        for (int i = 0; i < nMajor; ++i)
        {
            double majorAngle = i * majorStep;
            double cosMajor = Math.Cos(majorAngle);
            double sinMajor = Math.Sin(majorAngle);
            for (int j = 0; j < nMinor; ++j)
            {
                double minorAngle = j * minorStep;
                double cosMinor = Math.Cos(minorAngle);
                double sinMinor = Math.Sin(minorAngle);
                Add(v, (float)((r + (h * cosMinor)) * cosMajor), (float)((r + (h * cosMinor)) * sinMajor), (float)(h * sinMinor));
            }
        }

        for (int i = 0; i < nMajor; ++i)
        {
            int inext = (i + 1) % nMajor;
            for (int j = 0; j < nMinor; ++j)
            {
                int jnext = (j + 1) % nMinor;
                int v0 = (i * nMinor) + j;
                int v1 = (inext * nMinor) + j;
                int v2 = (inext * nMinor) + jnext;
                int v3 = (i * nMinor) + jnext;
                Tri(f, v0, v1, v2);
                Tri(f, v0, v2, v3);
            }
        }

        return new PrimitiveMesh([.. v], [.. f]);
    }

    /// <summary><c>its_make_cone</c>：底面中心在原点、顶点在 (0, 0, h)；角度按 fa 累加到 2π 为止（同原版的浮点累加）。</summary>
    public static PrimitiveMesh Cone(double r, double h, double fa = DefaultFa)
    {
        var v = new List<float>();
        var f = new List<int>();
        Add(v, 0f, 0f, 0f);
        Add(v, 0f, 0f, (float)h);
        int i = 0;
        for (double angle = 0; angle < 2 * Math.PI; angle += fa)
        {
            Add(v, (float)(r * Math.Cos(angle)), (float)(r * Math.Sin(angle)), 0f);
            if (angle > 0.0)
            {
                Tri(f, 0, i + 2, i + 1);
                Tri(f, 1, i + 1, i + 2);
            }

            ++i;
        }

        Tri(f, 0, 2, i + 1); // close the shape
        Tri(f, 1, i + 1, 2);
        return new PrimitiveMesh([.. v], [.. f]);
    }

    /// <summary><c>its_make_sphere</c>：中心在原点；两极各一个顶点。</summary>
    public static PrimitiveMesh Sphere(double radius, double fa)
    {
        int sectorCount = (int)Math.Ceiling(2.0 * Math.PI / fa);
        int stackCount = (int)Math.Ceiling(Math.PI / fa);
        float sectorStep = (float)(2.0 * Math.PI / sectorCount);
        float stackStep = (float)(Math.PI / stackCount);
        var v = new List<float>((((stackCount - 1) * sectorCount) + 2) * 3);
        for (int i = 0; i <= stackCount; ++i)
        {
            // from pi/2 to -pi/2；原版 stackStep * i 为单精度乘法。
            double stackAngle = (0.5 * Math.PI) - (float)(stackStep * i);
            double xy = radius * Math.Cos(stackAngle);
            double z = radius * Math.Sin(stackAngle);
            if (i == 0 || i == stackCount)
            {
                Add(v, (float)xy, 0f, (float)z);
            }
            else
            {
                for (int j = 0; j < sectorCount; ++j)
                {
                    double sectorAngle = (float)(sectorStep * j); // 单精度乘法后转双精度
                    Add(v, (float)(xy * Math.Cos(sectorAngle)), (float)(xy * Math.Sin(sectorAngle)), (float)z);
                }
            }
        }

        var f = new List<int>(2 * (stackCount - 1) * sectorCount * 3);
        for (int i = 0; i < stackCount; ++i)
        {
            int k1 = (i == 0) ? 0 : (1 + ((i - 1) * sectorCount));
            int k1First = k1;
            int k2 = (i == 0) ? 1 : (k1 + sectorCount);
            int k2First = k2;
            for (int j = 0; j < sectorCount; ++j)
            {
                int k1Next = k1;
                int k2Next = k2;
                if (i != 0)
                {
                    k1Next = (j + 1 == sectorCount) ? k1First : (k1 + 1);
                    Tri(f, k1, k2, k1Next);
                }

                if (i + 1 != stackCount)
                {
                    k2Next = (j + 1 == sectorCount) ? k2First : (k2 + 1);
                    Tri(f, k1Next, k2, k2Next);
                }

                k1 = k1Next;
                k2 = k2Next;
            }
        }

        return new PrimitiveMesh([.. v], [.. f]);
    }

    private static (float X, float Y) Rot(float angle, float r)
    {
        // Eigen Rotation2D<float>::toRotationMatrix：[c -s; s c]，c、s 为单精度 cos、sin。
        float c = MathF.Cos(angle), s = MathF.Sin(angle);
        return ((c * 0f) + (-s * r), (s * 0f) + (c * r));
    }

    private static void Add(List<float> v, float x, float y, float z)
    {
        v.Add(x);
        v.Add(y);
        v.Add(z);
    }

    private static void Tri(List<int> f, int a, int b, int c)
    {
        f.Add(a);
        f.Add(b);
        f.Add(c);
    }
}
