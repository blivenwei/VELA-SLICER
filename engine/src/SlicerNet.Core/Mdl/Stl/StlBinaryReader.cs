using System;
using System.Buffers.Binary;
using System.Globalization;
using SlicerNet.Core.Mdl.Zip;

namespace SlicerNet.Core.Mdl.Stl;

/// <summary>
/// 二进制 STL：80 字节头 + uint32 N + N × 50 字节，小端。
/// 法向非有限只计 <c>W-STL-NORMAL</c>；属性字节（含颜色位）忽略。N = 0 → <c>E-FMT-EMPTY</c>；N 超过三角形上限在分配前判。成块读取，不一次读入整个文件。
/// </summary>
internal static class StlBinaryReader
{
    private const int Record = 50;
    private const int RecordsPerChunk = 1310;

    /// <summary>读出每个三角形三个角点的 binary32 坐标（9 个一组）与法向非有限的三角形数。</summary>
    public static float[] Read(IPackageSource source, uint n, long maxTriangles, out long badNormals)
    {
        badNormals = 0;
        if (n == 0)
        {
            throw new ImportException(MdlCodes.FmtEmpty, "binary STL declares 0 triangles");
        }

        if (n > maxTriangles)
        {
            throw new ImportException(MdlCodes.LimitExpandTriangles, string.Create(CultureInfo.InvariantCulture, $"triangle count limit {maxTriangles} exceeded: binary STL declares {n}"));
        }

        MemoryCheck.Reserve(36L * n); // 内存不够时先报（MemoryCheck），不分配到一半
        var coords = new float[9L * n];
        var chunk = new byte[Record * RecordsPerChunk];
        long done = 0;
        while (done < n)
        {
            int count = (int)Math.Min(RecordsPerChunk, n - done);
            source.ReadExactly(84 + (Record * done), chunk.AsSpan(0, Record * count));
            for (int k = 0; k < count; k++)
            {
                ReadOnlySpan<byte> r = chunk.AsSpan(Record * k, Record);
                if (!float.IsFinite(F(r, 0)) || !float.IsFinite(F(r, 4)) || !float.IsFinite(F(r, 8)))
                {
                    badNormals++;
                }

                long t = done + k;
                for (int c = 0; c < 9; c++)
                {
                    coords[(9 * t) + c] = F(r, 12 + (4 * c));
                }
            }

            done += count;
        }

        return coords;
    }

    private static float F(ReadOnlySpan<byte> r, int at) => BinaryPrimitives.ReadSingleLittleEndian(r[at..]);
}
