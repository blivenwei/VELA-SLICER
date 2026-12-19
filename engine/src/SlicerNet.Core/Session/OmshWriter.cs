using System;
using System.Buffers.Binary;
using System.IO;

namespace SlicerNet.Core.Session;

/// <summary>
/// <c>mesh</c> 命令的 OMSH 快照：小端，头 = 魔数 0x48534D4F、版本 1、顶点数 V、三角形数 T（各 4 字节），随后 3V 个 float32 部件本地坐标（毫米），再 3T 个 uint32 下标。总长 16 + 12V
/// + 12T，上限 <see cref="MaximumBytes"/>（1 GiB，D-WRK-002）。
/// </summary>
public static class OmshWriter
{
    internal const uint Magic = 0x48534D4F;

    internal const int Version = 1;

    /// <summary>
    /// 快照上限 1 GiB（原 128 MiB，D-WRK-002）。会话只收场景三角形不超过 DocumentImport.MaxTriangles（2000 万，2026-12-18 起撤掉）的文件，部件网格只含用到的顶点（V ≤ 3T），
    /// 所以导入能收的任何部件最大 16 + 12·6000 万 + 12·2000 万 = 960 000 016 字节，都在上限内；上限只挡坏计数。应用读取端 MeshExchange.MaximumBytes 同值，
    /// 两段数组各自的字节数（12V、12T）都小于 2 GiB，Span 不会溢出。原版没有快照，部件网格不设上限。
    /// </summary>
    internal const long MaximumBytes = 1L << 30;

    private const int HeaderBytes = 16;

    private const int ChunkBytes = 1 << 16;

    /// <summary>
    /// 把部件 (<paramref name="objectIndex"/>, <paramref name="volumeIndex"/>) 的网格写成新文件 <paramref name="path"/>（目标已存在则失败，不覆盖）。
    /// 成功时 <paramref name="errorCode"/> = "Success"、返回 null；失败返回消息（下标越界为 null，文件错误为 .NET 异常消息，同原版）。失败时删除本次新建的半截文件。
    /// 空网格写出 16 字节文件（应用读取端接受 V = T = 0；原版此处回 InternalError）。
    /// </summary>
    public static string? TryWriteFile(DocumentState s, int objectIndex, int volumeIndex, string path, out string errorCode)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (objectIndex < 0 || objectIndex >= s.Objects.Length
            || volumeIndex < 0 || volumeIndex >= s.Objects[objectIndex].Volumes.Length)
        {
            errorCode = "InvalidArgument";
            return null; // 原版 orca_copy_mesh 只回 InvalidArgument，不带消息
        }

        DocumentMesh mesh = s.Objects[objectIndex].Volumes[volumeIndex].Mesh;
        if (ByteLength(mesh) > MaximumBytes)
        {
            errorCode = "Unsupported";
            return "Mesh exceeds snapshot limit.";
        }

        // 原版 Worker 遇坏数据抛未捕获异常而崩溃；这里回错误码。
        if (!IsValid(mesh))
        {
            errorCode = "InvalidArgument";
            return "Mesh contains non-finite coordinates or invalid indices.";
        }

        if (string.IsNullOrEmpty(path))
        {
            errorCode = "IoError";
            return "Mesh output file could not be created.";
        }

        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.None);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 原版 Worker 把 IOException / UnauthorizedAccessException 的 .NET 消息原样回 IoError（"The file '…' already exists." 等）。
            errorCode = "IoError";
            return DotNetIoMessage(e, path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException)
        {
            errorCode = "InvalidArgument";
            return e.Message;
        }

        try
        {
            using (stream)
            {
                Write(mesh, stream);
                stream.Flush(flushToDisk: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            TryDelete(path);
            errorCode = "IoError";
            return DotNetIoMessage(e, path);
        }

        errorCode = "Success";
        return null;
    }

    /// <summary>
    /// 原版 Worker 回的 .NET 异常消息（英文资源文本）。本程序以 UseSystemResourceKeys 发布，异常消息只剩资源键，
    /// 常见几类按 .NET 英文资源原文写出（"The file '…' already exists." 等），其余用异常自带消息。
    /// </summary>
    internal static string DotNetIoMessage(Exception e, string path) => e switch
    {
        UnauthorizedAccessException => "Access to the path '" + path + "' is denied.",
        DirectoryNotFoundException => "Could not find a part of the path '" + path + "'.",
        IOException when File.Exists(path) => "The file '" + path + "' already exists.",
        _ => e.Message,
    };

    /// <summary>写 OMSH 字节到 <paramref name="output"/>；数据不合法（非有限坐标、越界下标、超过上限）抛 <see cref="InvalidDataException"/>。</summary>
    internal static void Write(DocumentMesh mesh, Stream output)
    {
        ArgumentNullException.ThrowIfNull(mesh);
        ArgumentNullException.ThrowIfNull(output);
        if (ByteLength(mesh) > MaximumBytes || !IsValid(mesh))
        {
            throw new InvalidDataException("Mesh cannot be written as an OMSH snapshot.");
        }

        double[] coords = mesh.CoordinatesMm;
        int[] tris = mesh.Triangles;
        byte[] buf = new byte[ChunkBytes];
        Span<byte> head = buf.AsSpan(0, HeaderBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(head, Magic);
        BinaryPrimitives.WriteInt32LittleEndian(head[4..], Version);
        BinaryPrimitives.WriteInt32LittleEndian(head[8..], mesh.VertexCount);
        BinaryPrimitives.WriteInt32LittleEndian(head[12..], mesh.TriangleCount);
        int used = HeaderBytes;

        int coordCount = mesh.VertexCount * 3;
        for (int p = 0; p < coordCount; p++)
        {
            if (used == ChunkBytes)
            {
                output.Write(buf, 0, used);
                used = 0;
            }

            BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(used), (float)coords[p]);
            used += 4;
        }

        int indexCount = mesh.TriangleCount * 3;
        for (int p = 0; p < indexCount; p++)
        {
            if (used == ChunkBytes)
            {
                output.Write(buf, 0, used);
                used = 0;
            }

            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(used), (uint)tris[p]);
            used += 4;
        }

        if (used > 0)
        {
            output.Write(buf, 0, used);
        }
    }

    private static long ByteLength(DocumentMesh mesh) => SnapshotBytes(mesh.VertexCount, mesh.TriangleCount);

    /// <summary>V 个顶点、T 个三角形的快照字节数（16 + 12V + 12T）。</summary>
    internal static long SnapshotBytes(long vertices, long triangles) => HeaderBytes + (12L * vertices) + (12L * triangles);

    /// <summary>坐标转 float32 后仍有限、下标在 [0, V) 内（应用读取端 MeshExchange.Validate 的同一要求）。</summary>
    private static bool IsValid(DocumentMesh mesh)
    {
        double[] coords = mesh.CoordinatesMm;
        int coordCount = mesh.VertexCount * 3;
        for (int p = 0; p < coordCount; p++)
        {
            if (!float.IsFinite((float)coords[p]))
            {
                return false;
            }
        }

        int[] tris = mesh.Triangles;
        int indexCount = mesh.TriangleCount * 3;
        uint v = (uint)mesh.VertexCount;
        for (int p = 0; p < indexCount; p++)
        {
            if ((uint)tris[p] >= v)
            {
                return false;
            }
        }

        return true;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 尽力清理；失败不改变已返回的错误码。
        }
    }
}
