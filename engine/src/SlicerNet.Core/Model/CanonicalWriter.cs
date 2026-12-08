using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Model;

/// <summary>规范字节写入器：整数小端，集合先写 uint32 长度，字符串为 UTF-8 并先写字节数。不按内存布局取字节，不写对象引用或哈希容器的枚举顺序。逐阶段指纹即这些字节的哈希。</summary>
public sealed class CanonicalWriter
{
    private readonly IBufferWriter<byte> _out;

    public CanonicalWriter(IBufferWriter<byte> output)
    {
        ArgumentNullException.ThrowIfNull(output);
        _out = output;
    }

    public IBufferWriter<byte> Output => _out;

    public void WriteByte(byte value)
    {
        _out.GetSpan(1)[0] = value;
        _out.Advance(1);
    }

    public void WriteBool(bool value) => WriteByte(value ? (byte)1 : (byte)0);

    public void WriteInt32(int value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(_out.GetSpan(4), value);
        _out.Advance(4);
    }

    public void WriteInt64(long value)
    {
        BinaryPrimitives.WriteInt64LittleEndian(_out.GetSpan(8), value);
        _out.Advance(8);
    }

    public void WriteCount(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        BinaryPrimitives.WriteUInt32LittleEndian(_out.GetSpan(4), (uint)count);
        _out.Advance(4);
    }

    /// <summary>可空整数：标志字节 0 / 1，随后为值。</summary>
    public void WriteOptionalInt32(int? value)
    {
        WriteBool(value.HasValue);
        if (value.HasValue)
        {
            WriteInt32(value.Value);
        }
    }

    public void WriteString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        int n = Encoding.UTF8.GetByteCount(value);
        WriteCount(n);
        int written = Encoding.UTF8.GetBytes(value, _out.GetSpan(n));
        _out.Advance(written);
    }

    /// <summary>顶点序列：uint32 个数 + 每点 int64 X、int64 Y（与 PolygonSet 的环写法相同）。</summary>
    public void WritePoints(ReadOnlySpan<Point2> points)
    {
        WriteCount(points.Length);
        Span<byte> span = _out.GetSpan(16 * points.Length);
        int pos = 0;
        foreach (Point2 p in points)
        {
            BinaryPrimitives.WriteInt64LittleEndian(span[pos..], p.X);
            BinaryPrimitives.WriteInt64LittleEndian(span[(pos + 8)..], p.Y);
            pos += 16;
        }

        _out.Advance(pos);
    }

    public void WritePolygonSet(PolygonSet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        set.WriteCanonicalBytes(_out);
    }
}

/// <summary>可写出规范字节的类型。</summary>
public interface ICanonicalWritable
{
    public void WriteCanonical(CanonicalWriter writer);
}
