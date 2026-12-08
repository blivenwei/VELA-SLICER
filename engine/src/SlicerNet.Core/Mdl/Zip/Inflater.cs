using System;

namespace SlicerNet.Core.Mdl.Zip;

/// <summary>
/// 原始 DEFLATE 解码器（RFC 1951），自写：输入按 ≤ 64 KiB 的块从有界区间读入，读入字节数精确可知；数据损坏、截断或在区间末尾之前/之后结束都给出
/// <c>E-ZIP-STRUCT</c>，不抛框架异常。窗口 32 KiB。拉取式：<see cref="Read"/> 每次返回一段输出，可随时停止。
/// </summary>
internal sealed class Inflater
{
    public const int ReadChunk = 64 * 1024;

    private const int WindowSize = 32 * 1024;
    private const int OutSize = 128 * 1024;
    private const int FlushAt = OutSize - 258 - 1;

    private static readonly ushort[] LengthBase = [3, 4, 5, 6, 7, 8, 9, 10, 11, 13, 15, 17, 19, 23, 27, 31, 35, 43, 51, 59, 67, 83, 99, 115, 131, 163, 195, 227, 258];
    private static readonly byte[] LengthExtra = [0, 0, 0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3, 4, 4, 4, 4, 5, 5, 5, 5, 0];
    private static readonly ushort[] DistBase = [1, 2, 3, 4, 5, 7, 9, 13, 17, 25, 33, 49, 65, 97, 129, 193, 257, 385, 513, 769, 1025, 1537, 2049, 3073, 4097, 6145, 8193, 12289, 16385, 24577];
    private static readonly byte[] DistExtra = [0, 0, 0, 0, 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6, 7, 7, 8, 8, 9, 9, 10, 10, 11, 11, 12, 12, 13, 13];
    private static readonly byte[] CodeLengthOrder = [16, 17, 18, 0, 8, 7, 9, 6, 10, 5, 11, 4, 12, 3, 13, 2, 14, 1, 15];

    private static readonly HuffmanTable FixedLit = BuildFixedLit();
    private static readonly HuffmanTable FixedDist = BuildFixedDist();

    private readonly IPackageSource source;
    private readonly long start;
    private readonly long length;
    private readonly string partPath;
    private readonly byte[] input = new byte[ReadChunk];
    private readonly byte[] output = new byte[OutSize];
    private readonly HuffmanTable dynLit = new(15);
    private readonly HuffmanTable dynDist = new(15);
    private readonly HuffmanTable codeLen = new(7);

    private long fetched;      // 已读入解压器的压缩字节
    private int inPos;
    private int inLen;
    private ulong bitBuf;
    private int bitCount;
    private int outPos;
    private int flushed;
    private long totalOut;
    private int state;          // 0 块头，1 stored，2 codes，3 结束
    private bool lastBlock;
    private int storedLeft;
    private HuffmanTable? curLit;
    private HuffmanTable? curDist;

    public Inflater(IPackageSource source, long start, long length, string partPath)
    {
        this.source = source;
        this.start = start;
        this.length = length;
        this.partPath = partPath;
    }

    /// <summary>已读入解压器的压缩字节数。</summary>
    public long CompressedRead => fetched;

    /// <summary>精确消耗的压缩字节数（按位向上取整到字节）。</summary>
    public long CompressedConsumed => fetched - inLen + inPos - (bitCount / 8);

    /// <summary>解压是否已结束（末块处理完且区间恰好用完）。</summary>
    public bool Finished => state == 3 && flushed == outPos;

    /// <summary>
    /// 取下一段输出，写入 <paramref name="dest"/>，返回字节数；0 表示流已结束（此时已核对恰好用完区间）。
    /// </summary>
    public int Read(Span<byte> dest)
    {
        while (flushed == outPos)
        {
            if (state == 3)
            {
                return 0;
            }

            Compact();
            Step();
        }

        int n = Math.Min(dest.Length, outPos - flushed);
        output.AsSpan(flushed, n).CopyTo(dest);
        flushed += n;
        return n;
    }

    // 解码直到输出缓冲接近满、或一块结束、或流结束。
    private void Step()
    {
        switch (state)
        {
            case 0:
                if (lastBlock)
                {
                    state = 3;
                    if (CompressedConsumed != length)
                    {
                        throw Corrupt("deflate stream does not end at the end of the entry data");
                    }

                    return;
                }

                lastBlock = Bits(1) == 1;
                switch ((int)Bits(2))
                {
                    case 0:
                        StartStored();
                        state = 1;
                        break;
                    case 1:
                        (curLit, curDist) = (FixedLit, FixedDist);
                        state = 2;
                        break;
                    case 2:
                        ReadDynamic();
                        (curLit, curDist) = (dynLit, dynDist);
                        state = 2;
                        break;
                    default:
                        throw Corrupt("invalid block type");
                }

                break;
            case 1:
                if (Stored())
                {
                    state = 0;
                }

                break;
            case 2:
                if (Codes(curLit!, curDist!))
                {
                    state = 0;
                }

                break;
        }
    }

    // 已交出的输出只保留最后 32 KiB 作为窗口。
    private void Compact()
    {
        if (outPos >= FlushAt && outPos > WindowSize)
        {
            Buffer.BlockCopy(output, outPos - WindowSize, output, 0, WindowSize);
            outPos = WindowSize;
            flushed = outPos;
        }
    }

    private ImportException Corrupt(string what) =>
        new(MdlCodes.ZipStruct, "corrupt deflate data: " + what, partPath, CompressedConsumed);

    private void Need(int n)
    {
        while (bitCount < n)
        {
            if (inPos == inLen && !Refill())
            {
                throw Corrupt("unexpected end of data");
            }

            bitBuf |= (ulong)input[inPos++] << bitCount;
            bitCount += 8;
        }
    }

    // 尽量填满位缓冲（≤ 56 位），不因输入耗尽报错。
    private void Fill()
    {
        while (bitCount <= 56)
        {
            if (inPos == inLen && !Refill())
            {
                return;
            }

            bitBuf |= (ulong)input[inPos++] << bitCount;
            bitCount += 8;
        }
    }

    private bool Refill()
    {
        long remaining = length - fetched;
        if (remaining <= 0)
        {
            return false;
        }

        int n = (int)Math.Min(remaining, ReadChunk);
        source.ReadExactly(start + fetched, input.AsSpan(0, n));
        fetched += n;
        inPos = 0;
        inLen = n;
        return true;
    }

    private uint Bits(int n)
    {
        if (n == 0)
        {
            return 0;
        }

        Need(n);
        uint v = (uint)(bitBuf & ((1UL << n) - 1));
        bitBuf >>= n;
        bitCount -= n;
        return v;
    }

    private int Decode(HuffmanTable t)
    {
        Fill();
        int entry = t.Entries[(int)(bitBuf & (ulong)t.Mask)];
        int len = entry & 15;
        if (len == 0)
        {
            throw Corrupt("invalid huffman code");
        }

        if (len > bitCount)
        {
            throw Corrupt("unexpected end of data");
        }

        bitBuf >>= len;
        bitCount -= len;
        return entry >> 4;
    }

    private void StartStored()
    {
        int drop = bitCount & 7;
        bitBuf >>= drop;
        bitCount -= drop;
        uint len = Bits(16);
        uint nlen = Bits(16);
        if ((len ^ 0xFFFF) != nlen)
        {
            throw Corrupt("stored block length check failed");
        }

        storedLeft = (int)len;
    }

    // 返回 true 表示本块结束。
    private bool Stored()
    {
        while (storedLeft > 0)
        {
            if (outPos >= FlushAt)
            {
                return false;
            }

            int room = Math.Min(storedLeft, FlushAt - outPos + 1);
            int n;
            if (bitCount > 0)
            {
                n = 0;
                while (bitCount >= 8 && n < room)
                {
                    output[outPos + n] = (byte)bitBuf;
                    bitBuf >>= 8;
                    bitCount -= 8;
                    n++;
                }
            }
            else
            {
                if (inPos == inLen && !Refill())
                {
                    throw Corrupt("unexpected end of data in stored block");
                }

                n = Math.Min(room, inLen - inPos);
                Buffer.BlockCopy(input, inPos, output, outPos, n);
                inPos += n;
            }

            outPos += n;
            totalOut += n;
            storedLeft -= n;
        }

        return true;
    }

    // 返回 true 表示本块结束。
    private bool Codes(HuffmanTable lit, HuffmanTable dist)
    {
        byte[] o = output;
        while (true)
        {
            if (outPos >= FlushAt)
            {
                return false;
            }

            int sym = Decode(lit);
            if (sym < 256)
            {
                o[outPos++] = (byte)sym;
                totalOut++;
                continue;
            }

            if (sym == 256)
            {
                return true;
            }

            sym -= 257;
            if (sym >= 29)
            {
                throw Corrupt("invalid length symbol");
            }

            int len = LengthBase[sym] + (int)Bits(LengthExtra[sym]);
            int ds = Decode(dist);
            if (ds >= 30)
            {
                throw Corrupt("invalid distance symbol");
            }

            int d = DistBase[ds] + (int)Bits(DistExtra[ds]);
            if (d > totalOut)
            {
                throw Corrupt("distance too far back");
            }

            int from = outPos - d;
            if (d >= len)
            {
                Buffer.BlockCopy(o, from, o, outPos, len);
            }
            else
            {
                for (int i = 0; i < len; i++)
                {
                    o[outPos + i] = o[from + i];
                }
            }

            outPos += len;
            totalOut += len;
        }
    }

    private void ReadDynamic()
    {
        int hlit = (int)Bits(5) + 257;
        int hdist = (int)Bits(5) + 1;
        int hclen = (int)Bits(4) + 4;
        if (hlit > 286 || hdist > 30)
        {
            throw Corrupt("too many length or distance codes");
        }

        Span<byte> lengths = stackalloc byte[286 + 30];
        lengths.Clear();
        Span<byte> cl = stackalloc byte[19];
        cl.Clear();
        for (int i = 0; i < hclen; i++)
        {
            cl[CodeLengthOrder[i]] = (byte)Bits(3);
        }

        if (!codeLen.Build(cl, allowIncomplete: false))
        {
            throw Corrupt("invalid code length code");
        }

        int n = 0;
        while (n < hlit + hdist)
        {
            int sym = Decode(codeLen);
            if (sym < 16)
            {
                lengths[n++] = (byte)sym;
                continue;
            }

            int repeat;
            byte value = 0;
            if (sym == 16)
            {
                if (n == 0)
                {
                    throw Corrupt("repeat with no previous length");
                }

                value = lengths[n - 1];
                repeat = 3 + (int)Bits(2);
            }
            else if (sym == 17)
            {
                repeat = 3 + (int)Bits(3);
            }
            else
            {
                repeat = 11 + (int)Bits(7);
            }

            if (n + repeat > hlit + hdist)
            {
                throw Corrupt("code lengths overflow");
            }

            lengths.Slice(n, repeat).Fill(value);
            n += repeat;
        }

        if (lengths[256] == 0)
        {
            throw Corrupt("missing end-of-block code");
        }

        if (!dynLit.Build(lengths[..hlit], allowIncomplete: true) || !dynDist.Build(lengths.Slice(hlit, hdist), allowIncomplete: true))
        {
            throw Corrupt("invalid literal/length or distance code");
        }
    }

    private static HuffmanTable BuildFixedLit()
    {
        Span<byte> l = stackalloc byte[288];
        l[..144].Fill(8);
        l[144..256].Fill(9);
        l[256..280].Fill(7);
        l[280..].Fill(8);
        var t = new HuffmanTable(15);
        if (!t.Build(l, allowIncomplete: false))
        {
            throw new InvalidOperationException("fixed literal table");
        }

        return t;
    }

    private static HuffmanTable BuildFixedDist()
    {
        // 固定距离码：32 个 5 位码（30、31 不会出现在合法数据中，Codes 中拒绝），码是完整的。
        Span<byte> l = stackalloc byte[32];
        l.Fill(5);
        var t = new HuffmanTable(15);
        if (!t.Build(l, allowIncomplete: false))
        {
            throw new InvalidOperationException("fixed distance table");
        }

        return t;
    }

    /// <summary>
    /// 规范哈夫曼码的直接查表：表长 2^maxLen（maxLen 为实际最长码长），项 = 符号 &lt;&lt; 4 | 码长，0 为无效。
    /// 过度订阅拒绝；不完整的码只在恰有一个长度为 1 的码时接受（RFC 1951 3.2.7 的单距离码情形）或全无码时接受。
    /// </summary>
    internal sealed class HuffmanTable(int capacityBits)
    {
        public int[] Entries { get; } = new int[1 << capacityBits];

        public int Mask { get; private set; }

        public bool Build(ReadOnlySpan<byte> lengths, bool allowIncomplete)
        {
            Span<int> count = stackalloc int[16];
            count.Clear();
            int maxLen = 0;
            foreach (byte b in lengths)
            {
                count[b]++;
                if (b > maxLen)
                {
                    maxLen = b;
                }
            }

            count[0] = 0;
            int left = 1;
            for (int len = 1; len <= 15; len++)
            {
                left = (left << 1) - count[len];
                if (left < 0)
                {
                    return false;
                }
            }

            int bits = Math.Max(maxLen, 1);
            Mask = (1 << bits) - 1;
            Array.Clear(Entries, 0, 1 << bits);
            if (left > 0)
            {
                bool single = maxLen == 1 && count[1] == 1;
                if (!(allowIncomplete && (maxLen == 0 || single)))
                {
                    return false;
                }
            }

            Span<int> next = stackalloc int[16];
            int code = 0;
            for (int len = 1; len <= 15; len++)
            {
                code = (code + count[len - 1]) << 1;
                next[len] = code;
            }

            for (int sym = 0; sym < lengths.Length; sym++)
            {
                int len = lengths[sym];
                if (len == 0)
                {
                    continue;
                }

                int c = next[len]++;
                int rev = 0;
                for (int i = 0; i < len; i++)
                {
                    rev = (rev << 1) | ((c >> i) & 1);
                }

                int entry = (sym << 4) | len;
                for (int i = rev; i <= Mask; i += 1 << len)
                {
                    Entries[i] = entry;
                }
            }

            return true;
        }
    }
}
