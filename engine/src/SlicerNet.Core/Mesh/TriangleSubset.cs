using System;

namespace SlicerNet.Core.Mesh;

/// <summary>零件所用的三角形：全部、半开区间 [first, end)，或升序下标数组。下标指场景网格的三角形数组。</summary>
public sealed class TriangleSubset
{
    private readonly int[]? indices;

    private TriangleSubset(int first, int end, int[]? indices)
    {
        First = first;
        End = end;
        this.indices = indices;
    }

    public static TriangleSubset All { get; } = new(0, -1, null);

    /// <summary>首个三角形下标（区间形式）。</summary>
    public int First { get; }

    /// <summary>区间末端（不含）；−1 表示到网格末尾。</summary>
    public int End { get; }

    public bool IsAll => indices is null && First == 0 && End < 0;

    public static TriangleSubset Range(int first, int end)
    {
        if (first < 0 || end < first)
        {
            throw new ArgumentOutOfRangeException(nameof(end));
        }

        return new TriangleSubset(first, end, null);
    }

    public static TriangleSubset Of(int[] ascending)
    {
        ArgumentNullException.ThrowIfNull(ascending);
        for (int i = 1; i < ascending.Length; i++)
        {
            if (ascending[i] <= ascending[i - 1])
            {
                throw new ArgumentException("indices must be strictly ascending", nameof(ascending));
            }
        }

        return new TriangleSubset(0, 0, (int[])ascending.Clone());
    }

    /// <summary>同一子集：同一写法、同一区间与下标。</summary>
    internal bool SameAs(TriangleSubset other) =>
        First == other.First && End == other.End && (indices is null) == (other.indices is null) && indices.AsSpan().SequenceEqual(other.indices);

    /// <summary>展开为场景网格三角形下标（升序）。</summary>
    public int[] Resolve(int triangleCount)
    {
        if (indices is not null)
        {
            foreach (int t in indices)
            {
                if (t < 0 || t >= triangleCount)
                {
                    throw new ArgumentOutOfRangeException(nameof(triangleCount), "subset index out of mesh");
                }
            }

            return indices;
        }

        int end = End < 0 ? triangleCount : End;
        if (end > triangleCount)
        {
            throw new ArgumentOutOfRangeException(nameof(triangleCount), "subset range out of mesh");
        }

        var r = new int[end - First];
        for (int i = 0; i < r.Length; i++)
        {
            r[i] = First + i;
        }

        return r;
    }
}
