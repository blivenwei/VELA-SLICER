using System;
using System.Buffers.Binary;
using System.IO;
using System.Threading;

namespace SlicerNet.Core.Mdl.Stl;

/// <summary>
/// 二进制 STL 写出〔2.4.1 TriangleMesh.cpp <c>its_write_stl_binary</c>〕：80 字节全 0 文件头、小端 uint32 三角形数，每个三角形 50 字节（法向 + 三顶点，单精度小端 + 2 字节 0）。
/// 法向按单精度算 <c>(v1 − v0) × (v2 − v1)</c> 再单位化（Eigen <c>normalized()</c>：模方不大于 0 时原样返回，即零向量写 0）。
/// 先写临时文件再改名替换目标；失败或取消时删掉临时文件，原有目标不动。
/// </summary>
internal static class StlBinaryWriter
{
    private const int Record = 50;

    public static void Write(string path, ReadOnlySpan<float> vertices, ReadOnlySpan<int> triangles, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(path);
        string full = Path.GetFullPath(path);
        string temporary = full + "." + Guid.NewGuid().ToString("N") + ".partial";
        bool done = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
            {
                WriteTo(stream, vertices, triangles, cancel);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, full, overwrite: true);
            done = true;
        }
        finally
        {
            if (!done)
            {
                try
                {
                    File.Delete(temporary);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // 临时文件删不掉不影响结果（目标没有被改）。
                }
            }
        }
    }

    /// <summary>写到流（不关闭流）。</summary>
    public static void WriteTo(Stream stream, ReadOnlySpan<float> vertices, ReadOnlySpan<int> triangles, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(stream);
        int count = triangles.Length / 3;
        Span<byte> head = stackalloc byte[84];
        head.Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(head[80..], (uint)count);
        stream.Write(head);

        const int perChunk = 1024;
        byte[] chunk = new byte[Record * perChunk];
        int used = 0;
        for (int t = 0; t < count; t++)
        {
            if ((t & 0xFFFF) == 0)
            {
                cancel.ThrowIfCancellationRequested();
            }

            int a = triangles[3 * t] * 3, b = triangles[(3 * t) + 1] * 3, c = triangles[(3 * t) + 2] * 3;
            float ax = vertices[a], ay = vertices[a + 1], az = vertices[a + 2];
            float bx = vertices[b], by = vertices[b + 1], bz = vertices[b + 2];
            float cx = vertices[c], cy = vertices[c + 1], cz = vertices[c + 2];
            (float nx, float ny, float nz) = Normal(ax, ay, az, bx, by, bz, cx, cy, cz);
            Span<byte> r = chunk.AsSpan(used * Record, Record);
            Put(r, 0, nx, ny, nz);
            Put(r, 12, ax, ay, az);
            Put(r, 24, bx, by, bz);
            Put(r, 36, cx, cy, cz);
            r[48] = 0;
            r[49] = 0;
            if (++used == perChunk)
            {
                stream.Write(chunk, 0, used * Record);
                used = 0;
            }
        }

        stream.Write(chunk, 0, used * Record);
    }

    internal static (float X, float Y, float Z) Normal(float ax, float ay, float az, float bx, float by, float bz, float cx, float cy, float cz)
    {
        float ux = bx - ax, uy = by - ay, uz = bz - az;
        float vx = cx - bx, vy = cy - by, vz = cz - bz;
        float nx = (uy * vz) - (uz * vy);
        float ny = (uz * vx) - (ux * vz);
        float nz = (ux * vy) - (uy * vx);
        float squared = (nx * nx) + (ny * ny) + (nz * nz);
        if (!(squared > 0f))
        {
            return (nx, ny, nz);
        }

        float norm = MathF.Sqrt(squared);
        return (nx / norm, ny / norm, nz / norm);
    }

    private static void Put(Span<byte> r, int at, float x, float y, float z)
    {
        BinaryPrimitives.WriteSingleLittleEndian(r[at..], x);
        BinaryPrimitives.WriteSingleLittleEndian(r[(at + 4)..], y);
        BinaryPrimitives.WriteSingleLittleEndian(r[(at + 8)..], z);
    }
}
