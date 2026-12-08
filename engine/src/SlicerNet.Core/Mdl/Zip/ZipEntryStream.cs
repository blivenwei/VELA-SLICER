using System;
using System.IO;

namespace SlicerNet.Core.Mdl.Zip;

/// <summary>导入选项中的容器上限。</summary>
public sealed record ZipLimits(
    long ModelPartBytes = 4L << 30,
    long EntryBytes = 256L << 20,
    long TotalBytes = 8L << 30,
    long RatioFloorBytes = 64L << 20,
    long Ratio = 250)
{
    public static ZipLimits Default { get; } = new();
}

/// <summary>
/// 条目的解压读取流：Stored 直读 / 自写 DEFLATE，边解压边按固定次序检查：(1) 超过声明的解压大小 → E-ZIP-STRUCT；(2) 单条目上限；
/// (3) 总量上限（以前缀 <c>totalBefore</c> 为起点）；(4) 已解压 &gt; 64 MiB 后压缩比（分母为已读入解压器的压缩字节）。
/// 结束时核对解压字节数、压缩数据恰好用完与 CRC32。
/// </summary>
public sealed class ZipEntryStream : Stream
{
    private readonly IPackageSource source;
    private readonly ZipEntry entry;
    private readonly ZipLimits limits;
    private readonly long totalBefore;
    private readonly bool isModelPart;
    private readonly Inflater? inflater;
    private long storedRead;
    private long produced;
    private uint crc = Crc32.Initial;
    private bool done;

    public ZipEntryStream(IPackageSource source, ZipEntry entry, ZipLimits limits, long totalBefore, bool isModelPart)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(limits);
        this.source = source;
        this.entry = entry;
        this.limits = limits;
        this.totalBefore = totalBefore;
        this.isModelPart = isModelPart;
        // 方法 8 且压缩大小为 0 的条目：部分写出器对空文件不写任何 DEFLATE 字节。只在声明解压大小也为 0 时按空条目接受；
        // 声明非 0 时由结束检查报 E-ZIP-STRUCT。
        if (entry.Method == 8 && entry.CompressedSize > 0)
        {
            inflater = new Inflater(source, entry.DataOffset, entry.CompressedSize, entry.Name);
        }
    }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => produced;
        set => throw new NotSupportedException();
    }

    /// <summary>完整读完并丢弃（只为校验 CRC 与上限）。</summary>
    public static void Verify(IPackageSource source, ZipEntry entry, ZipLimits limits, long totalBefore, bool isModelPart)
    {
        using var s = new ZipEntryStream(source, entry, limits, totalBefore, isModelPart);
        var scratch = new byte[64 * 1024];
        while (s.Read(scratch, 0, scratch.Length) > 0)
        {
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (done || buffer.Length == 0)
        {
            return 0;
        }

        int n;
        long compressedRead;
        if (inflater is null)
        {
            long left = entry.CompressedSize - storedRead;
            n = (int)Math.Min(buffer.Length, Math.Min(left, Inflater.ReadChunk));
            if (n > 0)
            {
                source.ReadExactly(entry.DataOffset + storedRead, buffer[..n]);
                storedRead += n;
            }

            compressedRead = storedRead;
        }
        else
        {
            n = inflater.Read(buffer);
            compressedRead = inflater.CompressedRead;
        }

        if (n == 0)
        {
            Finish();
            return 0;
        }

        produced += n;
        Check(compressedRead);
        crc = Crc32.Update(crc, buffer[..n]);
        return n;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private void Check(long compressedRead)
    {
        if (produced > entry.UncompressedSize)
        {
            throw Fail(MdlCodes.ZipStruct, "entry decompresses to more bytes than declared");
        }

        long cap = isModelPart ? limits.ModelPartBytes : limits.EntryBytes;
        if (produced > cap)
        {
            throw Fail(isModelPart ? MdlCodes.LimitModelSize : MdlCodes.LimitEntrySize, $"entry size limit {cap} exceeded (at least {produced} bytes)");
        }

        if (totalBefore + produced > limits.TotalBytes)
        {
            throw Fail(MdlCodes.LimitTotalSize, $"total size limit {limits.TotalBytes} exceeded (at least {totalBefore + produced} bytes)");
        }

        if (produced > limits.RatioFloorBytes && compressedRead > 0 && produced / limits.Ratio >= compressedRead
            && produced > limits.Ratio * compressedRead)
        {
            throw Fail(MdlCodes.LimitRatio, $"compression ratio limit {limits.Ratio}:1 exceeded ({produced} bytes from {compressedRead})");
        }
    }

    private void Finish()
    {
        done = true;
        if (inflater is null && storedRead != entry.CompressedSize)
        {
            throw Fail(MdlCodes.ZipStruct, "stored entry shorter than declared");
        }

        if (produced != entry.UncompressedSize)
        {
            throw Fail(MdlCodes.ZipStruct, "entry decompresses to fewer bytes than declared");
        }

        if (inflater is null && entry.Method == 0 && entry.CompressedSize != entry.UncompressedSize)
        {
            throw Fail(MdlCodes.ZipStruct, "stored entry sizes differ");
        }

        if (Crc32.Finish(crc) != entry.Crc32)
        {
            throw Fail(MdlCodes.ZipCrc, "CRC-32 mismatch");
        }
    }

    private ImportException Fail(string code, string message) => new(code, message, entry.Name, entry.LocalHeaderOffset);
}
