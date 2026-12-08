using System;
using System.IO;

namespace SlicerNet.Core.Validation.Parsing;

/// <summary>字节层的行标志。</summary>
[Flags]
public enum RawLineTraits : byte
{
    None = 0,

    /// <summary>行以 CR LF 结束（CR 已去掉）。</summary>
    CrLf = 1,

    /// <summary>行长超过上限，只保留了开头部分。</summary>
    Overlong = 2,

    /// <summary>文件末行，没有 LF。</summary>
    NoNewline = 4,
}

/// <summary>
/// 流式把字节切成行：LF 结束；LF 前的单个 CR 去掉并记标志；超长行只保留前若干字节、其余丢弃到下一个 LF，不缓冲整行。
/// 一次只持有一行；<see cref="Current"/> 在下一次 <see cref="MoveNext"/> 前有效。
/// </summary>
internal sealed class LineReader
{
    /// <summary>超长行保留的字节数（报告中的片段长度）。</summary>
    public const int OverlongKeepBytes = 120;

    private readonly Stream stream;
    private readonly int maxLineBytes;
    private readonly byte[] readBuffer = new byte[64 * 1024];
    private int readPos;
    private int readLen;
    private bool eof;
    private byte[] line = new byte[4096];
    private int lineLen;

    public LineReader(Stream stream, int maxLineBytes)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLineBytes, OverlongKeepBytes);
        this.stream = stream;
        this.maxLineBytes = maxLineBytes;
    }

    /// <summary>当前行内容（不含行尾）。</summary>
    public ReadOnlySpan<byte> Current => line.AsSpan(0, lineLen);

    /// <summary>当前行的原始字节数（不含 LF；含被去掉的 CR 与被丢弃的超长部分）。</summary>
    public long CurrentRawLength { get; private set; }

    public RawLineTraits CurrentTraits { get; private set; }

    /// <summary>当前行号（从 1 起）。</summary>
    public long LineNumber { get; private set; }

    /// <summary>当前行首的字节偏移。</summary>
    public long LineOffset { get; private set; }

    /// <summary>已读字节总数。</summary>
    public long BytesRead { get; private set; }

    public bool MoveNext()
    {
        lineLen = 0;
        long raw = 0;
        var traits = RawLineTraits.None;
        bool any = false;
        long start = BytesRead;
        while (true)
        {
            if (readPos == readLen)
            {
                if (eof || !Fill())
                {
                    if (!any)
                    {
                        return false;
                    }

                    traits |= RawLineTraits.NoNewline;
                    break;
                }
            }

            any = true;
            var span = readBuffer.AsSpan(readPos, readLen - readPos);
            int lf = span.IndexOf((byte)'\n');
            int take = lf < 0 ? span.Length : lf;
            Append(span[..take], ref traits);
            raw += take;
            readPos += take;
            BytesRead += take;
            if (lf >= 0)
            {
                readPos++;
                BytesRead++;
                break;
            }
        }

        if (lineLen > 0 && line[lineLen - 1] == (byte)'\r' && (traits & RawLineTraits.Overlong) == 0)
        {
            lineLen--;
            traits |= RawLineTraits.CrLf;
        }

        LineNumber++;
        LineOffset = start;
        CurrentRawLength = raw;
        CurrentTraits = traits;
        return true;
    }

    private void Append(ReadOnlySpan<byte> data, ref RawLineTraits traits)
    {
        if (data.IsEmpty)
        {
            return;
        }

        if ((traits & RawLineTraits.Overlong) != 0)
        {
            return;
        }

        if ((long)lineLen + data.Length > maxLineBytes)
        {
            traits |= RawLineTraits.Overlong;
            int keep = Math.Max(0, OverlongKeepBytes - lineLen);
            keep = Math.Min(keep, data.Length);
            EnsureCapacity(lineLen + keep);
            data[..keep].CopyTo(line.AsSpan(lineLen));
            lineLen = Math.Min(lineLen + keep, OverlongKeepBytes);
            return;
        }

        EnsureCapacity(lineLen + data.Length);
        data.CopyTo(line.AsSpan(lineLen));
        lineLen += data.Length;
    }

    private void EnsureCapacity(int needed)
    {
        if (needed <= line.Length)
        {
            return;
        }

        int size = line.Length;
        while (size < needed)
        {
            size = size > int.MaxValue / 2 ? int.MaxValue : size * 2;
        }

        Array.Resize(ref line, size);
    }

    private bool Fill()
    {
        readPos = 0;
        readLen = stream.Read(readBuffer, 0, readBuffer.Length);
        if (readLen <= 0)
        {
            readLen = 0;
            eof = true;
            return false;
        }

        return true;
    }
}
