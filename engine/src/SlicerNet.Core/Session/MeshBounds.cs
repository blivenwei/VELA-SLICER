using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Session;

/// <summary>
/// 网格顶点在某个矩阵下的包围盒，按（网格对象, 矩阵）记忆（D-PERF-010 第 4 期）。会话网格不可变，同一网格同一矩阵的盒子相同；克隆的物体共用网格，
/// 每份一个矩阵，故每个网格记最近 <see cref="PerMesh"/> 个。结果与逐顶点现算逐位相同（同一顺序的同一运算）。
/// </summary>
internal static class MeshBounds
{
    internal readonly record struct Box(double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ);

    private const int PerMesh = 64;

    private static readonly ConditionalWeakTable<DocumentMesh, List<(Affine34 Matrix, bool Local, Box? Box)>> Memo = new();

    /// <summary>变换后的包围盒；<paramref name="local"/> 时不变换（取原坐标，忽略 <paramref name="m"/>）。没有顶点为 null。</summary>
    internal static Box? Of(DocumentMesh mesh, Affine34 m, bool local = false)
    {
        Affine34 key = local ? Affine34.Identity : m;
        List<(Affine34 Matrix, bool Local, Box? Box)> memo = Memo.GetValue(mesh, static _ => []);
        lock (memo)
        {
            foreach ((Affine34 matrix, bool isLocal, Box? box) in memo)
            {
                if (isLocal == local && SameBits(matrix, key))
                {
                    return box;
                }
            }
        }

        Box? fresh = Compute(mesh.CoordinatesMm, m, local);
        lock (memo)
        {
            memo.Insert(0, (key, local, fresh));
            if (memo.Count > PerMesh)
            {
                memo.RemoveAt(memo.Count - 1);
            }
        }

        return fresh;
    }

    /// <summary>
    /// 逐位相同（+0 与 −0 不同）：矩阵相等但零的符号不同，变换出的坐标可能差一个零的符号，盒子要与现算逐位相同就不能共用（Codex 第 4 期审查）。
    /// </summary>
    private static bool SameBits(in Affine34 a, in Affine34 b) =>
        Bits(a.A00) == Bits(b.A00) && Bits(a.A01) == Bits(b.A01) && Bits(a.A02) == Bits(b.A02) && Bits(a.A03) == Bits(b.A03)
        && Bits(a.A10) == Bits(b.A10) && Bits(a.A11) == Bits(b.A11) && Bits(a.A12) == Bits(b.A12) && Bits(a.A13) == Bits(b.A13)
        && Bits(a.A20) == Bits(b.A20) && Bits(a.A21) == Bits(b.A21) && Bits(a.A22) == Bits(b.A22) && Bits(a.A23) == Bits(b.A23);

    private static long Bits(double v) => BitConverter.DoubleToInt64Bits(v);

    private static Box? Compute(double[] c, Affine34 m, bool local)
    {
        if (c.Length < 3)
        {
            return null;
        }

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
        for (int p = 0; p + 2 < c.Length; p += 3)
        {
            (double x, double y, double z) = local ? (c[p], c[p + 1], c[p + 2]) : m.Apply(c[p], c[p + 1], c[p + 2]);
            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            minZ = Math.Min(minZ, z);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
            maxZ = Math.Max(maxZ, z);
        }

        return new Box(minX, minY, minZ, maxX, maxY, maxZ);
    }
}
