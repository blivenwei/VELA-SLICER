using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;

namespace SlicerNet.Core.Mdl.Zip;

/// <summary>
/// 只写的 zip 容器（D-PERF-010 4.3）：本地头 + 数据 + 中央目录 + 目录尾，方法 8（deflate 原始流）或 0（存储），需要时 Zip64。
/// 与 <see cref="ZipArchive"/> 不同，可以写入已压缩好的数据（<see cref="AddCompressed"/>）。输出须可定位：流式条目写完数据后回填本地头的 CRC 与大小，
/// 不用数据描述符。条目时间、属性固定（同 <see cref="ZipArchive"/> 写出时设置的）；名字非 ASCII 时置通用标志 bit 11（UTF-8）。
/// </summary>
internal sealed class ZipWriter
{
    private const uint SigLocal = 0x04034b50;
    private const uint SigCentral = 0x02014b50;
    private const uint SigEocd = 0x06054b50;
    private const uint SigZip64Eocd = 0x06064b50;
    private const uint SigZip64Locator = 0x07064b50;
    private const ushort MethodStored = 0;
    private const ushort MethodDeflate = 8;
    private const uint Max32 = 0xFFFFFFFF;
    private const ushort Zip64Version = 45;

    private readonly Stream output;
    private readonly ushort dosTime;
    private readonly ushort dosDate;
    private readonly List<Record> records = [];

    /// <param name="output">可定位、可写的输出，从当前位置起写。</param>
    /// <param name="entryTime">各条目的修改时间（按其钟面时间换成 DOS 时间，同 <see cref="ZipArchive"/>）。</param>
    internal ZipWriter(Stream output, DateTimeOffset entryTime)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!output.CanSeek || !output.CanWrite)
        {
            throw new ArgumentException("zip output must be seekable and writable", nameof(output));
        }

        this.output = output;
        DateTime t = entryTime.DateTime;
        dosTime = (ushort)((t.Hour << 11) | (t.Minute << 5) | (t.Second / 2));
        dosDate = (ushort)(((t.Year - 1980) << 9) | (t.Month << 5) | t.Day);
    }

    /// <summary>
    /// 流式写一个条目：<paramref name="write"/> 写入未压缩字节，这里边写边压缩、算 CRC-32。<paramref name="level"/> 为
    /// <see cref="CompressionLevel.NoCompression"/> 时存储（方法 0），否则 deflate。<paramref name="reserveZip64"/> 为 true 时本地头带 Zip64 扩展
    /// （大小可能超过 4 GiB 的条目）；不预留而实际超过时抛 <see cref="IOException"/>。<paramref name="capture"/> 非 null 时同时收下写出的压缩字节。
    /// </summary>
    internal Written Add(string name, CompressionLevel level, bool reserveZip64, Action<Stream> write, ChunkCapture? capture)
    {
        ArgumentNullException.ThrowIfNull(write);
        ushort method = level == CompressionLevel.NoCompression ? MethodStored : MethodDeflate;
        byte[] nameBytes = NameBytes(name);
        ushort flags = Flags(name);
        long headerAt = output.Position;
        WriteLocalHeader(nameBytes, flags, method, 0, 0, 0, reserveZip64);
        long dataAt = output.Position;
        var counting = new CountingStream(output, capture);
        var crc = new CrcStream(method == MethodDeflate ? new DeflateStream(counting, level, leaveOpen: true) : counting);
        try
        {
            write(crc);
        }
        finally
        {
            if (!ReferenceEquals(crc.Inner, counting))
            {
                crc.Inner.Dispose(); // 写出 deflate 的结尾块
            }
        }

        long csize = output.Position - dataAt;
        long usize = crc.Count;
        uint sum = Crc32.Finish(crc.State);
        if (!reserveZip64 && (csize >= Max32 || usize >= Max32))
        {
            throw new IOException("zip entry " + name + " exceeds 4 GiB");
        }

        long end = output.Position;
        output.Position = headerAt;
        WriteLocalHeader(nameBytes, flags, method, sum, csize, usize, reserveZip64);
        output.Position = end;
        records.Add(new Record(nameBytes, flags, method, sum, csize, usize, headerAt));
        return new Written(sum, usize, csize);
    }

    /// <summary>写一个已压缩好的条目（<paramref name="chunks"/> 依次为 deflate 原始流，方法 8）。每块之前查 <paramref name="cancel"/>。</summary>
    internal void AddCompressed(string name, uint crc, long usize, long csize, IReadOnlyList<byte[]> chunks, int lastChunkLength, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        byte[] nameBytes = NameBytes(name);
        ushort flags = Flags(name);
        bool zip64 = csize >= Max32 || usize >= Max32;
        long headerAt = output.Position;
        WriteLocalHeader(nameBytes, flags, MethodDeflate, crc, csize, usize, zip64);
        for (int i = 0; i < chunks.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            output.Write(chunks[i], 0, i == chunks.Count - 1 ? lastChunkLength : chunks[i].Length);
        }

        records.Add(new Record(nameBytes, flags, MethodDeflate, crc, csize, usize, headerAt));
    }

    /// <summary>写中央目录与目录尾（条目数、目录偏移或大小超出 16 / 32 位时另写 Zip64 目录尾记录与定位器）。</summary>
    internal void Finish()
    {
        long cdAt = output.Position;
        Span<byte> h = stackalloc byte[46];
        Span<byte> extra = stackalloc byte[28];
        foreach (Record r in records)
        {
            bool bigU = r.Usize >= Max32, bigC = r.Csize >= Max32, bigO = r.Offset >= Max32;
            int n = 0;
            if (bigU || bigC || bigO)
            {
                BinaryPrimitives.WriteUInt16LittleEndian(extra, 0x0001);
                n = 4;
                if (bigU)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(extra[n..], (ulong)r.Usize);
                    n += 8;
                }

                if (bigC)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(extra[n..], (ulong)r.Csize);
                    n += 8;
                }

                if (bigO)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(extra[n..], (ulong)r.Offset);
                    n += 8;
                }

                BinaryPrimitives.WriteUInt16LittleEndian(extra[2..], (ushort)(n - 4));
            }

            ushort needed = n > 0 ? Zip64Version : Needed(r.Method);
            BinaryPrimitives.WriteUInt32LittleEndian(h, SigCentral);
            BinaryPrimitives.WriteUInt16LittleEndian(h[4..], Zip64Version); // 生成版本 4.5，主机 MS-DOS
            BinaryPrimitives.WriteUInt16LittleEndian(h[6..], needed);
            BinaryPrimitives.WriteUInt16LittleEndian(h[8..], r.Flags);
            BinaryPrimitives.WriteUInt16LittleEndian(h[10..], r.Method);
            BinaryPrimitives.WriteUInt16LittleEndian(h[12..], dosTime);
            BinaryPrimitives.WriteUInt16LittleEndian(h[14..], dosDate);
            BinaryPrimitives.WriteUInt32LittleEndian(h[16..], r.Crc);
            BinaryPrimitives.WriteUInt32LittleEndian(h[20..], bigC ? Max32 : (uint)r.Csize);
            BinaryPrimitives.WriteUInt32LittleEndian(h[24..], bigU ? Max32 : (uint)r.Usize);
            BinaryPrimitives.WriteUInt16LittleEndian(h[28..], (ushort)r.Name.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(h[30..], (ushort)n);
            BinaryPrimitives.WriteUInt16LittleEndian(h[32..], 0); // 注释
            BinaryPrimitives.WriteUInt16LittleEndian(h[34..], 0); // 起始盘
            BinaryPrimitives.WriteUInt16LittleEndian(h[36..], 0); // 内部属性
            BinaryPrimitives.WriteUInt32LittleEndian(h[38..], 0); // 外部属性
            BinaryPrimitives.WriteUInt32LittleEndian(h[42..], bigO ? Max32 : (uint)r.Offset);
            output.Write(h);
            output.Write(r.Name);
            output.Write(extra[..n]);
        }

        long cdEnd = output.Position;
        long cdSize = cdEnd - cdAt;
        long count = records.Count;
        bool zip64 = count >= 0xFFFF || cdAt >= Max32 || cdSize >= Max32;
        if (zip64)
        {
            Span<byte> z = stackalloc byte[56];
            BinaryPrimitives.WriteUInt32LittleEndian(z, SigZip64Eocd);
            BinaryPrimitives.WriteUInt64LittleEndian(z[4..], 44);
            BinaryPrimitives.WriteUInt16LittleEndian(z[12..], Zip64Version);
            BinaryPrimitives.WriteUInt16LittleEndian(z[14..], Zip64Version);
            BinaryPrimitives.WriteUInt32LittleEndian(z[16..], 0);
            BinaryPrimitives.WriteUInt32LittleEndian(z[20..], 0);
            BinaryPrimitives.WriteUInt64LittleEndian(z[24..], (ulong)count);
            BinaryPrimitives.WriteUInt64LittleEndian(z[32..], (ulong)count);
            BinaryPrimitives.WriteUInt64LittleEndian(z[40..], (ulong)cdSize);
            BinaryPrimitives.WriteUInt64LittleEndian(z[48..], (ulong)cdAt);
            output.Write(z);
            Span<byte> loc = stackalloc byte[20];
            BinaryPrimitives.WriteUInt32LittleEndian(loc, SigZip64Locator);
            BinaryPrimitives.WriteUInt32LittleEndian(loc[4..], 0);
            BinaryPrimitives.WriteUInt64LittleEndian(loc[8..], (ulong)cdEnd);
            BinaryPrimitives.WriteUInt32LittleEndian(loc[16..], 1);
            output.Write(loc);
        }

        Span<byte> e = stackalloc byte[22];
        ushort shortCount = count >= 0xFFFF ? (ushort)0xFFFF : (ushort)count;
        BinaryPrimitives.WriteUInt32LittleEndian(e, SigEocd);
        BinaryPrimitives.WriteUInt16LittleEndian(e[4..], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(e[6..], 0);
        BinaryPrimitives.WriteUInt16LittleEndian(e[8..], shortCount);
        BinaryPrimitives.WriteUInt16LittleEndian(e[10..], shortCount);
        BinaryPrimitives.WriteUInt32LittleEndian(e[12..], cdSize >= Max32 ? Max32 : (uint)cdSize);
        BinaryPrimitives.WriteUInt32LittleEndian(e[16..], cdAt >= Max32 ? Max32 : (uint)cdAt);
        BinaryPrimitives.WriteUInt16LittleEndian(e[20..], 0);
        output.Write(e);
    }

    private static ushort Flags(string name)
    {
        foreach (char c in name)
        {
            if (c > 0x7F)
            {
                return 0x800;
            }
        }

        return 0;
    }

    /// <summary>条目名的 UTF-8 字节；头里长度字段只有 16 位，更长的名字拒收（同 <see cref="System.IO.Compression.ZipArchive"/>）。</summary>
    private static byte[] NameBytes(string name)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(name);
        if (bytes.Length > ushort.MaxValue)
        {
            throw new ArgumentException("Zip entry name is longer than 65535 bytes.", nameof(name));
        }

        return bytes;
    }

        private static ushort Needed(ushort method) => method == MethodDeflate ? (ushort)20 : (ushort)10;

    private void WriteLocalHeader(byte[] name, ushort flags, ushort method, uint crc, long csize, long usize, bool zip64)
    {
        Span<byte> h = stackalloc byte[30 + 20];
        BinaryPrimitives.WriteUInt32LittleEndian(h, SigLocal);
        BinaryPrimitives.WriteUInt16LittleEndian(h[4..], zip64 ? Zip64Version : Needed(method));
        BinaryPrimitives.WriteUInt16LittleEndian(h[6..], flags);
        BinaryPrimitives.WriteUInt16LittleEndian(h[8..], method);
        BinaryPrimitives.WriteUInt16LittleEndian(h[10..], dosTime);
        BinaryPrimitives.WriteUInt16LittleEndian(h[12..], dosDate);
        BinaryPrimitives.WriteUInt32LittleEndian(h[14..], crc);
        BinaryPrimitives.WriteUInt32LittleEndian(h[18..], zip64 ? Max32 : (uint)csize);
        BinaryPrimitives.WriteUInt32LittleEndian(h[22..], zip64 ? Max32 : (uint)usize);
        BinaryPrimitives.WriteUInt16LittleEndian(h[26..], (ushort)name.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(h[28..], zip64 ? (ushort)20 : (ushort)0);
        output.Write(h[..30]);
        output.Write(name);
        if (zip64)
        {
            // 本地头的 Zip64 扩展须同时给出未压缩与压缩大小（APPNOTE 4.5.3）。
            Span<byte> x = h[30..];
            BinaryPrimitives.WriteUInt16LittleEndian(x, 0x0001);
            BinaryPrimitives.WriteUInt16LittleEndian(x[2..], 16);
            BinaryPrimitives.WriteUInt64LittleEndian(x[4..], (ulong)usize);
            BinaryPrimitives.WriteUInt64LittleEndian(x[12..], (ulong)csize);
            output.Write(x);
        }
    }

    /// <summary>一个流式条目写出后的 CRC-32、未压缩与压缩大小。</summary>
    internal readonly record struct Written(uint Crc, long Length, long CompressedLength);

    private sealed record Record(byte[] Name, ushort Flags, ushort Method, uint Crc, long Csize, long Usize, long Offset);

    /// <summary>未压缩一侧：边写边算 CRC-32 与长度。</summary>
    private sealed class CrcStream(Stream inner) : WriteOnlyStream
    {
        public Stream Inner { get; } = inner;

        public uint State { get; private set; } = Crc32.Initial;

        public long Count { get; private set; }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            State = Crc32.Update(State, buffer);
            Count += buffer.Length;
            Inner.Write(buffer);
        }

        public override void Flush() => Inner.Flush();
    }

    /// <summary>压缩一侧：写到输出，同时交给收集器（若有）。</summary>
    private sealed class CountingStream(Stream output, ChunkCapture? capture) : WriteOnlyStream
    {
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            output.Write(buffer);
            capture?.Append(buffer);
        }

        public override void Flush()
        {
            // 输出由写出器统一落盘。
        }
    }
}

/// <summary>只写流的公共部分。</summary>
internal abstract class WriteOnlyStream : Stream
{
    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void WriteByte(byte value)
    {
        ReadOnlySpan<byte> one = [value];
        Write(one);
    }

    public abstract override void Write(ReadOnlySpan<byte> buffer);
}

/// <summary>
/// 按 1 MiB 分块收下写出的字节，总量不超过 <see cref="Limit"/>；超过即放弃（<see cref="Abandoned"/>），已收的块释放。
/// 用于把压缩后的子模型同时记入缓存，大条目不整段进内存。
/// </summary>
internal sealed class ChunkCapture(long limit)
{
    internal const int ChunkSize = 1 << 20;

    private List<byte[]>? chunks = [];
    private int used = ChunkSize; // 末块已用字节；起始视为满，首次写入新开一块
    private bool isSealed;

    public long Limit { get; } = limit;

    public long Length { get; private set; }

    public bool Abandoned => chunks is null;

    /// <summary>收下的块（末块只用前 <see cref="LastChunkLength"/> 字节）；放弃后为空。</summary>
    public IReadOnlyList<byte[]> Chunks => chunks ?? [];

    public int LastChunkLength => chunks is { Count: > 0 } ? used : 0;

    /// <summary>写完后调用：末块截到实际长度，缓存只占用真实字节（小条目不各占 1 MiB）。之后不能再 <see cref="Append"/>。</summary>
    public void Seal()
    {
        if (chunks is { Count: > 0 } && used < ChunkSize)
        {
            byte[] last = chunks[^1];
            Array.Resize(ref last, used);
            chunks[^1] = last;
        }

        isSealed = true;
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        if (isSealed)
        {
            throw new InvalidOperationException("Capture is sealed.");
        }

        if (chunks is null)
        {
            return;
        }

        if (Length + data.Length > Limit)
        {
            chunks = null;
            return;
        }

        Length += data.Length;
        while (data.Length > 0)
        {
            if (used == ChunkSize)
            {
                chunks.Add(new byte[ChunkSize]);
                used = 0;
            }

            int n = Math.Min(ChunkSize - used, data.Length);
            data[..n].CopyTo(chunks[^1].AsSpan(used));
            used += n;
            data = data[n..];
        }
    }
}
