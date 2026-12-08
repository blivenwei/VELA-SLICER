using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;

namespace SlicerNet.Core.Geo.Region;

/// <summary>区域运算的种类（复现数据与错误消息使用；数值是复现格式的一部分，不得改动）。</summary>
internal enum RegionOpKind : byte
{
    Union = 0,
    Intersection = 1,
    Difference = 2,
    Xor = 3,
    Normalize = 4,
    Offset = 5,
    OffsetPolylines = 6,
    ClipPolylines = 7,
}

/// <summary>一次区域运算的完整参数（复现数据的内容）。</summary>
internal readonly record struct RegionRequest(
    RegionOpKind Op,
    FillRule FillSubject,
    FillRule FillClip,
    long Delta,
    JoinKind Join,
    EndKind End,
    double MiterLimit,
    long ArcTolerance,
    RegionOptions Options,
    ClipKeep Keep = ClipKeep.Inside,
    ArcSide ArcSide = ArcSide.Unspecified);

/// <summary>E-GEO-INTERNAL 的复现数据：版本字节 1；操作与全部参数（定长小端）；主体与裁剪体的原始环（按输入顺序，uint32 环数，每环 uint32 点数加 int64 X、Y）。由任务层写入诊断跟踪目录，不属于产品输出。消息中省略
/// repro 摘要字段。</summary>
internal static class GeoRepro
{
    public const byte Version = 1;

    public static byte[] Encode(in RegionRequest req, IReadOnlyList<Point2[]> subject, IReadOnlyList<Point2[]> clip)
    {
        using var ms = new MemoryStream();
        Span<byte> b = stackalloc byte[8];
        ms.WriteByte(Version);
        ms.WriteByte((byte)req.Op);
        ms.WriteByte((byte)req.FillSubject);
        ms.WriteByte((byte)req.FillClip);
        ms.WriteByte((byte)req.Join);
        ms.WriteByte((byte)req.End);
        ms.WriteByte((byte)req.Keep);
        ms.WriteByte(req.Options.AssumeCanonical ? (byte)1 : (byte)0);
        WriteI64(ms, b, req.Delta);
        WriteI64(ms, b, BitConverter.DoubleToInt64Bits(req.MiterLimit));
        WriteI64(ms, b, req.ArcTolerance);
        WriteI64(ms, b, req.Options.MinArea);
        WriteI64(ms, b, req.Options.EffectiveMinHoleArea);
        WriteI64(ms, b, req.Options.SimplifyTolerance);
        WriteRings(ms, b, subject);
        WriteRings(ms, b, clip);
        return ms.ToArray();
    }

    public static (RegionRequest Request, List<Point2[]> Subject, List<Point2[]> Clip) Decode(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8 + (6 * 8) || data[0] != Version)
        {
            throw new InvalidDataException("unsupported GeoRepro data");
        }

        int pos = 8;
        long delta = ReadI64(data, ref pos);
        double miter = BitConverter.Int64BitsToDouble(ReadI64(data, ref pos));
        long arc = ReadI64(data, ref pos);
        long minArea = ReadI64(data, ref pos);
        long minHole = ReadI64(data, ref pos);
        long simplify = ReadI64(data, ref pos);
        var options = new RegionOptions { MinArea = minArea, MinHoleArea = minHole, SimplifyTolerance = simplify, AssumeCanonical = data[7] == 1 };
        var req = new RegionRequest((RegionOpKind)data[1], (FillRule)data[2], (FillRule)data[3], delta, (JoinKind)data[4], (EndKind)data[5], miter, arc, options, (ClipKeep)data[6]);
        List<Point2[]> subject = ReadRings(data, ref pos);
        List<Point2[]> clip = ReadRings(data, ref pos);
        return (req, subject, clip);
    }

    private static void WriteI64(Stream s, Span<byte> b, long v)
    {
        BinaryPrimitives.WriteInt64LittleEndian(b, v);
        s.Write(b);
    }

    private static void WriteRings(Stream s, Span<byte> b, IReadOnlyList<Point2[]> rings)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)rings.Count);
        s.Write(b[..4]);
        foreach (Point2[] ring in rings)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(b, (uint)ring.Length);
            s.Write(b[..4]);
            foreach (Point2 p in ring)
            {
                WriteI64(s, b, p.X);
                WriteI64(s, b, p.Y);
            }
        }
    }

    private static long ReadI64(ReadOnlySpan<byte> d, ref int pos)
    {
        long v = BinaryPrimitives.ReadInt64LittleEndian(d[pos..]);
        pos += 8;
        return v;
    }

    private static List<Point2[]> ReadRings(ReadOnlySpan<byte> d, ref int pos)
    {
        uint n = BinaryPrimitives.ReadUInt32LittleEndian(d[pos..]);
        pos += 4;
        var rings = new List<Point2[]>((int)Math.Min(n, 1u << 16));
        for (uint r = 0; r < n; r++)
        {
            uint m = BinaryPrimitives.ReadUInt32LittleEndian(d[pos..]);
            pos += 4;
            var ring = new Point2[m];
            for (uint i = 0; i < m; i++)
            {
                long x = ReadI64(d, ref pos);
                long y = ReadI64(d, ref pos);
                ring[i] = new Point2(x, y);
            }

            rings.Add(ring);
        }

        return rings;
    }
}
