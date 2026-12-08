using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Mdl.Zip;

/// <summary>中央目录中的一个条目（Z4–Z6 校验后）。</summary>
public sealed record ZipEntry(
    int Index,
    string Name,
    bool IsDirectory,
    int Method,
    uint Crc32,
    long CompressedSize,
    long UncompressedSize,
    long LocalHeaderOffset,
    long DataOffset,
    long End,
    bool DescriptorMissing = false);

/// <summary>
/// zip 容器的结构解析与一致性检查 Z1–Z7。全部 64 位算术先判溢出、先判越界再读；中央目录按块顺序读取，不按声明大小一次分配。
/// </summary>
public sealed class ZipDirectory
{
    public const int DefaultMaxEntries = 20_000;

    private const uint SigEocd = 0x06054b50;
    private const uint SigZip64Locator = 0x07064b50;
    private const uint SigZip64Eocd = 0x06064b50;
    private const uint SigCentral = 0x02014b50;
    private const uint SigLocal = 0x04034b50;
    private const uint SigDescriptor = 0x08074b50;

    private ZipDirectory(IReadOnlyList<ZipEntry> entries, IReadOnlyList<string> warnings)
    {
        Entries = entries;
        Warnings = warnings;
    }

    /// <summary>按中央目录顺序。</summary>
    public IReadOnlyList<ZipEntry> Entries { get; }

    /// <summary>W-ZIP-NAME-UTF8 等警告（代码），按条目序。</summary>
    public IReadOnlyList<string> Warnings { get; }

    public static ZipDirectory Read(IPackageSource source, int maxEntries = DefaultMaxEntries)
    {
        ArgumentNullException.ThrowIfNull(source);
        long fileLength = source.Length;

        // Z1：EOCD 反向查找，要求唯一候选使"注释长度 = 其后剩余字节数"。
        int tail = (int)Math.Min(fileLength, 22 + 65535);
        if (tail < 22)
        {
            throw Struct("file too short for end of central directory record", 0);
        }

        var buf = new byte[tail];
        source.ReadExactly(fileLength - tail, buf);
        int found = -1;
        for (int i = tail - 22; i >= 0; i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(i)) == SigEocd
                && BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(i + 20)) == tail - i - 22)
            {
                if (found >= 0)
                {
                    throw Struct("ambiguous end of central directory record", fileLength - tail + i);
                }

                found = i;
            }
        }

        if (found < 0)
        {
            throw Struct("end of central directory record not found", fileLength);
        }

        long eocdPos = fileLength - tail + found;
        ReadOnlySpan<byte> e = buf.AsSpan(found, 22);
        uint disk = U16(e, 4), cdDisk = U16(e, 6);
        ulong entriesOnDisk = U16(e, 8), totalEntries = U16(e, 10);
        ulong cdSize = U32(e, 12), cdOffset = U32(e, 16);
        long cdLimit = eocdPos;

        // Z2：ZIP64。
        bool needs64 = disk == 0xFFFF || cdDisk == 0xFFFF || entriesOnDisk == 0xFFFF || totalEntries == 0xFFFF
            || cdSize == 0xFFFFFFFF || cdOffset == 0xFFFFFFFF;
        if (needs64)
        {
            if (eocdPos < 20)
            {
                throw Struct("missing zip64 end of central directory locator", eocdPos);
            }

            Span<byte> loc = stackalloc byte[20];
            source.ReadExactly(eocdPos - 20, loc);
            if (BinaryPrimitives.ReadUInt32LittleEndian(loc) != SigZip64Locator || U32(loc, 4) != 0 || U32(loc, 16) != 1)
            {
                throw Struct("invalid zip64 end of central directory locator", eocdPos - 20);
            }

            ulong recPos = BinaryPrimitives.ReadUInt64LittleEndian(loc[8..]);
            if (recPos > (ulong)(eocdPos - 20 - 56))
            {
                throw Struct("zip64 end of central directory record out of range", eocdPos - 20);
            }

            Span<byte> rec = stackalloc byte[56];
            source.ReadExactly((long)recPos, rec);
            ulong recSize = BinaryPrimitives.ReadUInt64LittleEndian(rec[4..]);
            if (BinaryPrimitives.ReadUInt32LittleEndian(rec) != SigZip64Eocd || recSize < 44 || recSize > (ulong)(eocdPos - 20) - recPos - 12)
            {
                throw Struct("invalid zip64 end of central directory record", (long)recPos);
            }

            uint disk64 = U32(rec, 16), cdDisk64 = U32(rec, 20);
            ulong onDisk64 = BinaryPrimitives.ReadUInt64LittleEndian(rec[24..]);
            ulong total64 = BinaryPrimitives.ReadUInt64LittleEndian(rec[32..]);
            ulong size64 = BinaryPrimitives.ReadUInt64LittleEndian(rec[40..]);
            ulong off64 = BinaryPrimitives.ReadUInt64LittleEndian(rec[48..]);
            if ((disk != 0xFFFF && disk != disk64) || (cdDisk != 0xFFFF && cdDisk != cdDisk64)
                || (entriesOnDisk != 0xFFFF && entriesOnDisk != onDisk64) || (totalEntries != 0xFFFF && totalEntries != total64)
                || (cdSize != 0xFFFFFFFF && cdSize != size64) || (cdOffset != 0xFFFFFFFF && cdOffset != off64))
            {
                throw Struct("zip64 record contradicts end of central directory record", (long)recPos);
            }

            disk = disk64;
            cdDisk = cdDisk64;
            entriesOnDisk = onDisk64;
            totalEntries = total64;
            cdSize = size64;
            cdOffset = off64;
            cdLimit = (long)recPos;
        }

        if (disk != 0 || cdDisk != 0 || entriesOnDisk != totalEntries)
        {
            throw Struct("multi-disk archives are not supported", eocdPos);
        }

        if (cdOffset > (ulong)cdLimit || cdSize > (ulong)cdLimit - cdOffset)
        {
            throw Struct("central directory out of range", eocdPos);
        }

        // Z3：先判上限再逐条解析。
        if (totalEntries > (ulong)maxEntries)
        {
            throw new ImportException(MdlCodes.LimitEntries, $"entry count {totalEntries} exceeds limit {maxEntries}");
        }

        var entries = new List<ZipEntry>((int)totalEntries);
        var warnings = new List<string>();
        var cd = new SequentialReader(source, (long)cdOffset, (long)cdSize);
        for (int index = 0; index < (int)totalEntries; index++)
        {
            entries.Add(ReadCentral(source, cd, index, (long)cdOffset, warnings));
        }

        if (cd.Remaining != 0)
        {
            throw Struct("central directory size does not match its entries", cd.Position);
        }

        CheckIntervals(entries, (long)cdOffset);
        CheckNames(entries);
        return new ZipDirectory(entries, warnings);
    }

    internal static ImportException Struct(string message, long position, string? part = null) =>
        new(MdlCodes.ZipStruct, message, part, position);

    private static uint U16(ReadOnlySpan<byte> b, int o) => BinaryPrimitives.ReadUInt16LittleEndian(b[o..]);

    private static uint U32(ReadOnlySpan<byte> b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b[o..]);

    private static ZipEntry ReadCentral(IPackageSource source, SequentialReader cd, int index, long cdOffset, List<string> warnings)
    {
        long at = cd.Position;
        Span<byte> h = stackalloc byte[46];
        cd.Read(h);
        if (U32(h, 0) != SigCentral)
        {
            throw Struct("bad central directory header signature", at);
        }

        uint flags = U16(h, 8), method = U16(h, 10), crc = U32(h, 16);
        ulong csize = U32(h, 20), usize = U32(h, 24);
        int nameLen = (int)U16(h, 28), extraLen = (int)U16(h, 30), commentLen = (int)U16(h, 32);
        uint diskStart = U16(h, 34);
        ulong localOffset = U32(h, 42);
        var rawName = new byte[nameLen];
        cd.Read(rawName);
        var extra = new byte[extraLen];
        cd.Read(extra);
        cd.Skip(commentLen);

        // Z4：加密先于方法（AES 等强加密以方法 99 出现，按加密报告）。
        if ((flags & 0x1) != 0 || (flags & 0x40) != 0)
        {
            throw new ImportException(MdlCodes.ZipEncrypted, "encrypted entries are not supported", null, at);
        }

        if (method != 0 && method != 8)
        {
            throw new ImportException(MdlCodes.ZipMethod, $"unsupported compression method {method}", null, at);
        }

        bool zip64 = false;
        if (usize == 0xFFFFFFFF || csize == 0xFFFFFFFF || localOffset == 0xFFFFFFFF || diskStart == 0xFFFF)
        {
            ReadOnlySpan<byte> z = FindExtra(extra, 0x0001, at);
            int p = 0;
            usize = Take64(z, ref p, usize == 0xFFFFFFFF, usize, at);
            csize = Take64(z, ref p, csize == 0xFFFFFFFF, csize, at);
            localOffset = Take64(z, ref p, localOffset == 0xFFFFFFFF, localOffset, at);
            if (diskStart == 0xFFFF)
            {
                if (p + 4 > z.Length)
                {
                    throw Struct("zip64 extra field too short", at);
                }

                diskStart = U32(z, p);
            }

            zip64 = true;
        }

        if (diskStart != 0)
        {
            throw Struct("entry on another disk", at);
        }

        string name = DecodeName(rawName, (flags & 0x800) != 0, at, warnings);
        if (csize > long.MaxValue || usize > long.MaxValue || localOffset >= (ulong)cdOffset)
        {
            throw Struct("entry offset or size out of range", at, name);
        }

        // Z5：本地头。
        long lo = (long)localOffset;
        if (lo > cdOffset - 30)
        {
            throw Struct("local header out of range", at, name);
        }

        Span<byte> l = stackalloc byte[30];
        source.ReadExactly(lo, l);
        if (U32(l, 0) != SigLocal)
        {
            throw Struct("bad local header signature", lo, name);
        }

        uint lflags = U16(l, 6), lmethod = U16(l, 8), lcrc = U32(l, 14);
        ulong lcsize = U32(l, 18), lusize = U32(l, 22);
        int lnameLen = (int)U16(l, 26), lextraLen = (int)U16(l, 28);
        long dataOffset = lo + 30 + lnameLen + lextraLen;
        if (dataOffset > cdOffset)
        {
            throw Struct("local header out of range", lo, name);
        }

        var lname = new byte[lnameLen];
        source.ReadExactly(lo + 30, lname);
        if (!lname.AsSpan().SequenceEqual(rawName) || lmethod != method || ((lflags ^ flags) & 0x8) != 0)
        {
            throw Struct("local header does not match central directory", lo, name);
        }

        if (csize > (ulong)(cdOffset - dataOffset))
        {
            throw Struct("entry data out of range", lo, name);
        }

        long end = dataOffset + (long)csize;
        bool descriptor = (flags & 0x8) != 0;
        bool missing = false;
        if (!descriptor)
        {
            if (lcsize == 0xFFFFFFFF || lusize == 0xFFFFFFFF)
            {
                var lextra = new byte[lextraLen];
                source.ReadExactly(lo + 30 + lnameLen, lextra);
                ReadOnlySpan<byte> z = FindExtra(lextra, 0x0001, lo);
                int p = 0;
                lusize = Take64(z, ref p, lusize == 0xFFFFFFFF, lusize, lo);
                lcsize = Take64(z, ref p, lcsize == 0xFFFFFFFF, lcsize, lo);
            }

            if (lcrc != crc || lcsize != csize || lusize != usize)
            {
                throw Struct("local header does not match central directory", lo, name);
            }
        }
        else
        {
            // 数据描述符：可带签名；ZIP64 条目大小为 8 字节。
            int sizeBytes = zip64 ? 8 : 4;
            int plain = 4 + (2 * sizeBytes);
            long avail = cdOffset - end;
            Span<byte> d = stackalloc byte[4 + plain];
            int got = (int)Math.Min(avail, d.Length);
            if (got > 0)
            {
                source.ReadExactly(end, d[..got]);
            }

            // 先按带签名解释，不符再按不带签名解释（CRC 恰等于签名值时两种都要试）。
            int o = got >= 4 + plain && U32(d, 0) == SigDescriptor && DescriptorMatches(d[4..], zip64, crc, csize, usize) ? 4
                : got >= plain && DescriptorMatches(d, zip64, crc, csize, usize) ? 0 : -1;
            if (o >= 0)
            {
                end += o + plain;
            }
            else if (DescriptorMissing(d[..got], avail))
            {
                // 描述符缺失（E-14）：按中央目录的 CRC 与大小读，解压时照常核对 CRC（ZipEntryStream）。
                // 紧跟的必须真是下一条目的本地头或中央目录起点，由 Z6 按区间核对（CheckIntervals）。
                missing = true;
            }
            else
            {
                throw Struct(got < plain ? "data descriptor out of range" : "data descriptor does not match central directory", end, name);
            }
        }

        bool isDir = name.EndsWith('/');
        return new ZipEntry(index, name, isDir, (int)method, crc, (long)csize, (long)usize, lo, dataOffset, end, missing);
    }

    /// <summary>
    /// 数据描述符缺失（E-14）：通用标志 bit 3 置位而数据之后紧跟另一条记录（本地头 <c>PK\x03\x04</c> 或中央目录 <c>PK\x01\x02</c>），或数据恰好到中央目录为止。
    /// .NET <c>ZipArchiveMode.Update</c> 只追加条目时会把最后一个旧条目的描述符覆盖成新条目的本地头。
    /// 原版（miniz）只读中央目录，不看描述符〔Lix miniz.c〕；本引擎只放宽这一种情形，其余（带 <c>PK\x07\x08</c> 签名而值不同、不带签名的 12 / 20 字节与中央目录不同）仍判结构错误。
    /// 这里只看签名；Z6 再核对数据结束处恰是另一条目的本地头偏移或中央目录起点。
    /// </summary>
    private static bool DescriptorMissing(ReadOnlySpan<byte> next, long avail) =>
        avail == 0 || (next.Length >= 4 && U32(next, 0) is SigLocal or SigCentral);

    private static bool DescriptorMatches(ReadOnlySpan<byte> d, bool zip64, uint crc, ulong csize, ulong usize)
    {
        int sizeBytes = zip64 ? 8 : 4;
        uint dcrc = U32(d, 0);
        ulong dcs = zip64 ? BinaryPrimitives.ReadUInt64LittleEndian(d[4..]) : U32(d, 4);
        ulong dus = zip64 ? BinaryPrimitives.ReadUInt64LittleEndian(d[(4 + sizeBytes)..]) : U32(d, 4 + sizeBytes);
        return dcrc == crc && dcs == csize && dus == usize;
    }

    private static ReadOnlySpan<byte> FindExtra(ReadOnlySpan<byte> extra, ushort id, long at)
    {
        int p = 0;
        while (p + 4 <= extra.Length)
        {
            ushort hid = BinaryPrimitives.ReadUInt16LittleEndian(extra[p..]);
            int len = BinaryPrimitives.ReadUInt16LittleEndian(extra[(p + 2)..]);
            if (p + 4 + len > extra.Length)
            {
                throw Struct("extra field overruns its area", at);
            }

            if (hid == id)
            {
                return extra.Slice(p + 4, len);
            }

            p += 4 + len;
        }

        throw Struct("required zip64 extra field missing", at);
    }

    private static ulong Take64(ReadOnlySpan<byte> z, ref int p, bool present, ulong fallback, long at)
    {
        if (!present)
        {
            return fallback;
        }

        if (p + 8 > z.Length)
        {
            throw Struct("zip64 extra field too short", at);
        }

        ulong v = BinaryPrimitives.ReadUInt64LittleEndian(z[p..]);
        p += 8;
        return v;
    }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static string DecodeName(byte[] raw, bool utf8Flag, long at, List<string> warnings)
    {
        bool ascii = true;
        foreach (byte b in raw)
        {
            if (b >= 0x80)
            {
                ascii = false;
                break;
            }
        }

        if (ascii)
        {
            return Encoding.ASCII.GetString(raw);
        }

        string s;
        try
        {
            s = StrictUtf8.GetString(raw);
        }
        catch (DecoderFallbackException)
        {
            throw new ImportException(MdlCodes.ZipName, "entry name is not valid UTF-8", null, at);
        }

        if (!utf8Flag)
        {
            warnings.Add(MdlCodes.WarnZipNameUtf8);
        }

        return s;
    }

    // Z6：区间按偏移排序后两两不相交，且都在中央目录之前（ReadCentral 已保证后者）。
    // 描述符缺失的条目（E-14）：数据结束处必须恰是下一条目的本地头，最后一个条目则恰是中央目录起点。
    private static void CheckIntervals(List<ZipEntry> entries, long cdOffset)
    {
        var order = new ZipEntry[entries.Count];
        entries.CopyTo(order);
        StableSort.SortBy<ZipEntry, long>(order, x => x.LocalHeaderOffset);
        for (int i = 1; i < order.Length; i++)
        {
            if (order[i].LocalHeaderOffset < order[i - 1].End)
            {
                throw Struct("entry data regions overlap", order[i].LocalHeaderOffset, order[i].Name);
            }
        }

        for (int i = 0; i < order.Length; i++)
        {
            long next = i + 1 < order.Length ? order[i + 1].LocalHeaderOffset : cdOffset;
            if (order[i].DescriptorMissing && order[i].End != next)
            {
                throw Struct("data descriptor does not match central directory", order[i].End, order[i].Name);
            }
        }

        if (order.Length > 0 && order[^1].End > cdOffset)
        {
            throw Struct("entry data overlaps the central directory", order[^1].LocalHeaderOffset, order[^1].Name);
        }
    }

    // Z7：部件名文法与 ASCII 不区分大小写去重（排序，不用哈希容器）。
    private static void CheckNames(List<ZipEntry> entries)
    {
        foreach (ZipEntry en in entries)
        {
            if (!PartNames.IsValidZipName(en.Name, en.IsDirectory))
            {
                throw new ImportException(MdlCodes.ZipPath, "invalid part name", en.Name, en.LocalHeaderOffset);
            }
        }

        var folded = new string[entries.Count];
        for (int i = 0; i < folded.Length; i++)
        {
            folded[i] = PartNames.FoldAscii(entries[i].Name);
        }

        StableSort.Sort(folded, StringComparer.Ordinal);
        for (int i = 1; i < folded.Length; i++)
        {
            if (string.Equals(folded[i], folded[i - 1], StringComparison.Ordinal))
            {
                throw new ImportException(MdlCodes.ZipDup, "duplicate part name (ASCII case-insensitive)", folded[i]);
            }
        }
    }

    /// <summary>有界顺序读取器：按 ≤ 64 KiB 的块读，不按声明大小一次分配。</summary>
    private sealed class SequentialReader
    {
        private readonly IPackageSource source;
        private readonly long start;
        private readonly long length;
        private readonly byte[] buffer;
        private long bufStart;
        private int bufLen;

        public SequentialReader(IPackageSource source, long start, long length)
        {
            this.source = source;
            this.start = start;
            this.length = length;
            buffer = new byte[(int)Math.Min(length, 64 * 1024)];
            bufStart = start;
        }

        private int pos;

        public long Position => bufStart + pos;

        public long Remaining => start + length - Position;

        public void Read(Span<byte> dest)
        {
            if (dest.Length > Remaining)
            {
                throw Struct("central directory truncated", Position);
            }

            while (dest.Length > 0)
            {
                if (pos == bufLen)
                {
                    bufStart += bufLen;
                    pos = 0;
                    bufLen = (int)Math.Min(buffer.Length, start + length - bufStart);
                    source.ReadExactly(bufStart, buffer.AsSpan(0, bufLen));
                }

                int n = Math.Min(dest.Length, bufLen - pos);
                buffer.AsSpan(pos, n).CopyTo(dest);
                pos += n;
                dest = dest[n..];
            }
        }

        public void Skip(int n)
        {
            if (n > Remaining)
            {
                throw Struct("central directory truncated", Position);
            }

            while (n > 0)
            {
                if (pos == bufLen)
                {
                    bufStart += bufLen;
                    pos = 0;
                    bufLen = (int)Math.Min(buffer.Length, start + length - bufStart);
                    source.ReadExactly(bufStart, buffer.AsSpan(0, bufLen));
                }

                int k = Math.Min(n, bufLen - pos);
                pos += k;
                n -= k;
            }
        }
    }
}
