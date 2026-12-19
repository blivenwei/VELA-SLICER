using System;
using System.IO;

namespace SlicerNet.Core.Mdl.Zip;

/// <summary>
/// 导入选项中的容器上限。
/// 负责人 2026-12-18：解压大小默认不设上限（原为模型部件 4 GiB、其他条目 256 MiB、总量 8 GiB），照原版：Snapmaker Orca 2.4.1
/// <c>bbs_3mf.cpp</c> 2431–2476 模型部件经 <c>mz_zip_reader_extract_to_callback</c> 流式读，只拒绝解压大小为 0 的条目，
/// 2499–2501 配置条目按 <c>m_uncomp_size</c> 整条读进 <c>std::string</c>，都不设大小上限。字段留着给测试与调用方显式传入。
/// 压缩比上限保留，与应用打开工程的检查一致（ProjectInputLimits：10 MiB 起、100:1）：原版（bbs_3mf.cpp 与 deps_src/miniz）没有压缩比检查，
/// 去掉大小上限后它是防解压炸弹（极小文件解出极大数据、占满内存或卡住解压）的唯一一道，登记为已知差异（D-PERF-010 §4.17）。
/// 整条目读进内存的地方装不下一个数组或内存不够时报内存不够（<see cref="ZipEntryStream.ReadAllBytes"/>）。
/// </summary>
public sealed record ZipLimits(
    long ModelPartBytes = long.MaxValue,
    long EntryBytes = long.MaxValue,
    long TotalBytes = long.MaxValue,
    long RatioFloorBytes = 10L << 20,
    long Ratio = 100)
{
    public static ZipLimits Default { get; } = new();
}

/// <summary>
/// 条目的解压读取流：Stored 直读 / 自写 DEFLATE，边解压边按固定次序检查：(1) 超过声明的解压大小 → E-ZIP-STRUCT；(2) 单条目上限；
/// (3) 总量上限（以前缀 <c>totalBefore</c> 为起点）；(4) 压缩比：声明的解压大小不小于 <see cref="ZipLimits.RatioFloorBytes"/> 的条目，
/// 声明的解压大小 ÷ 声明的压缩大小（与应用 SafeProjectArchive 同一算法，负责人 2026-12-18；实际解压多于声明报 E-ZIP-STRUCT、
/// 实际读入的压缩字节须恰为声明值，所以声明值就是上界），读出第一块时判定。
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

    /// <summary>
    /// 整条目读成一个字节数组（同时校验 CRC 与上限）。解压大小不设上限后（负责人 2026-12-18），声明的解压大小装不下一个数组，
    /// 或可用内存不够时抛 <see cref="InsufficientMemoryException"/>（<see cref="MemoryCheck"/>），读入边界报 "Not enough memory"。
    /// </summary>
    public byte[] ReadAllBytes()
    {
        ReserveWhole(entry.UncompressedSize);
        using var m = new MemoryStream();
        CopyTo(m);
        return m.ToArray();
    }

    /// <summary>一个字符串最多的字符数（.NET 的字符串长度上限）。</summary>
    private const long MaxStringChars = 0x3FFFFFDF;

    /// <summary>要把 <paramref name="bytes"/> 字节的文本条目整条读成字符串之前调用：UTF-8 的字符数不多于字节数，字节数超过一个字符串的长度上限、
    /// 装不下一个数组或内存不够时抛 <see cref="InsufficientMemoryException"/>（不让 <see cref="StreamReader.ReadToEnd"/> 在半途抛其他异常）。</summary>
    public static void ReserveText(long bytes)
    {
        if (bytes > MaxStringChars)
        {
            throw new InsufficientMemoryException(MemoryCheck.Message);
        }

        ReserveWhole(bytes);
    }

    /// <summary>要把 <paramref name="bytes"/> 字节的条目整条读进内存之前调用：装不下一个数组或内存不够时抛 <see cref="InsufficientMemoryException"/>。</summary>
    public static void ReserveWhole(long bytes)
    {
        if (bytes > Array.MaxLength)
        {
            throw new InsufficientMemoryException(MemoryCheck.Message);
        }

        MemoryCheck.Reserve(bytes);
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (done || buffer.Length == 0)
        {
            return 0;
        }

        int n;
        if (inflater is null)
        {
            long left = entry.CompressedSize - storedRead;
            n = (int)Math.Min(buffer.Length, Math.Min(left, Inflater.ReadChunk));
            if (n > 0)
            {
                source.ReadExactly(entry.DataOffset + storedRead, buffer[..n]);
                storedRead += n;
            }
        }
        else
        {
            n = inflater.Read(buffer);
        }

        if (n == 0)
        {
            Finish();
            return 0;
        }

        produced += n;
        Check();
        crc = Crc32.Update(crc, buffer[..n]);
        return n;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    private void Check()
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

        if (entry.UncompressedSize >= limits.RatioFloorBytes
            && (entry.CompressedSize == 0 || (double)entry.UncompressedSize / entry.CompressedSize > limits.Ratio))
        {
            throw Fail(MdlCodes.LimitRatio, $"compression ratio limit {limits.Ratio}:1 exceeded ({entry.UncompressedSize} bytes from {entry.CompressedSize})");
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
