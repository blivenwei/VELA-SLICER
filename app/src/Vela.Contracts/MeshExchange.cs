using System.Runtime.InteropServices;

namespace Vela.Contracts;

public sealed record MeshData
{
    public FrozenBuffer<float> Vertices { get; }
    public FrozenBuffer<uint> Indices { get; }
    public MeshData(float[] vertices, uint[] indices) : this(vertices,indices,false) { }
    private MeshData(float[] vertices, uint[] indices, bool owned)
    { Vertices=new(vertices,owned); Indices=new(indices,owned); }
    internal static MeshData Adopt(float[] vertices,uint[] indices) => new(vertices,indices,true);
}

/// <summary>Versioned little-endian copy-out snapshot; file ownership belongs to the requesting client.</summary>
public static class MeshExchange
{
    /// <summary>Snapshot cap, 1 GiB (was 128 MiB, which refused parts the original opens; engine D-WRK-002). The engine admits at most
    /// 20 M scene triangles and a part keeps only the vertices it uses (V &lt;= 3T), so any importable part is at most
    /// 16 + 12 * 60 M + 12 * 20 M = 960 000 016 bytes; the cap only guards corrupt counts. Each array's byte count (12V, 12T) stays
    /// below 2 GiB, so the byte spans over float[3V] / uint[3T] cannot overflow. Same value as the engine's OmshWriter.MaximumBytes.</summary>
    public const int MaximumBytes = 1 << 30;
    private const uint Magic = 0x48534D4F;

    public static void Write(string path, MeshData mesh)
    {
        Validate(mesh);
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("Little-endian mesh exchange required.");
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var header = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        header.Write(Magic);
        header.Write(1);
        header.Write(mesh.Vertices.Length / 3);
        header.Write(mesh.Indices.Length / 3);
        header.Flush();
        stream.Write(MemoryMarshal.AsBytes(mesh.Vertices.AsSpan()));
        stream.Write(MemoryMarshal.AsBytes(mesh.Indices.AsSpan()));
        stream.Flush(flushToDisk: true);
    }

    private const int ProgressChunk = 1024 * 1024;

    public static MeshData Read(string path, Action<long, long>? progress = null)
    {
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException("Little-endian mesh exchange required.");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length < 16 || stream.Length > MaximumBytes) throw new InvalidDataException("Invalid mesh file length.");
        using var header = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        if (header.ReadUInt32() != Magic || header.ReadInt32() != 1) throw new InvalidDataException("Incompatible mesh snapshot.");
        var vertices = header.ReadInt32();
        var triangles = header.ReadInt32();
        if (vertices < 0 || triangles < 0 || 16L + vertices * 12L + triangles * 12L != stream.Length)
            throw new InvalidDataException("Mesh counts do not match file length.");
        var xyz = new float[checked(vertices * 3)];
        var indices = new uint[checked(triangles * 3)];
        if (progress is null)
        {
            stream.ReadExactly(MemoryMarshal.AsBytes(xyz.AsSpan()));
            stream.ReadExactly(MemoryMarshal.AsBytes(indices.AsSpan()));
        }
        else
        {
            var length = stream.Length;
            progress(stream.Position, length);
            ReadReporting(stream, MemoryMarshal.AsBytes(xyz.AsSpan()), length, progress);
            ReadReporting(stream, MemoryMarshal.AsBytes(indices.AsSpan()), length, progress);
        }
        var result = MeshData.Adopt(xyz,indices);
        Validate(result);
        return result;
    }

    private static void ReadReporting(Stream stream, Span<byte> target, long length, Action<long, long> progress)
    {
        while (!target.IsEmpty)
        {
            var chunk = target[..Math.Min(target.Length, ProgressChunk)];
            stream.ReadExactly(chunk);
            target = target[chunk.Length..];
            progress(stream.Position, length);
        }
    }

    private static void Validate(MeshData mesh)
    {
        if (mesh.Vertices.Length % 3 != 0 || mesh.Indices.Length % 3 != 0 ||
            16L + mesh.Vertices.LongLength * 4 + mesh.Indices.LongLength * 4 > MaximumBytes)
            throw new InvalidDataException("Invalid or excessive mesh counts.");
        var count = mesh.Vertices.Length / 3;
        foreach (var vertex in mesh.Vertices)
            if (!float.IsFinite(vertex)) throw new InvalidDataException("Non-finite mesh coordinate.");
        foreach (var index in mesh.Indices)
            if (index >= count) throw new InvalidDataException("Triangle references a missing vertex.");
    }
}
