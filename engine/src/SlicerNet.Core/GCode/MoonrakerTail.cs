using System;

namespace SlicerNet.Core.GCode;

/// <summary>
/// U1 主机读文件尾时的 UTF-8 断字。U1 固件的 Moonraker 对大于 2 MiB 的文件按严格 UTF-8 文本打开，读完头部后 <c>f.seek(size - READ_SIZE)</c>（字节偏移，<c>READ_SIZE</c> = 1
/// MiB）再 <c>f.read()</c>
/// 〔Snapmaker u1-moonraker metadata.py get_slicer〕；偏移落在多字节字符中间（后续字节 0x80–0xBF）时解码抛错，整份元数据（估时、缩略图）丢失。
/// 这里在定稿字节的最后一行（空行）行尾补 1–3 个空格，使偏移落到字符开头；其余字节与行数不变。原版 Snapmaker Orca 2.4.1 有同样的暴露，不补（已知差异）。
/// </summary>
public static class MoonrakerTail
{
    /// <summary>Moonraker 的 <c>READ_SIZE</c>（1 MiB）。</summary>
    public const int ReadSize = 1024 * 1024;

    /// <summary>要补的字节数：文件不大于 2 MiB 或偏移处不是后续字节时为 0；否则为使偏移前移到字符开头所需的 1–3；偏移之后连着 4 个以上后续字节（非法 UTF-8）时为 0。</summary>
    public static int PaddingNeeded(ReadOnlySpan<byte> gcode)
    {
        if (gcode.Length <= 2 * ReadSize)
        {
            return 0;
        }

        int offset = gcode.Length - ReadSize;
        for (int k = 0; k <= 3; k++)
        {
            if ((gcode[offset + k] & 0xC0) != 0x80)
            {
                return k;
            }
        }

        return 0;
    }

    /// <summary>
    /// 需要时返回补齐后的新数组，不需要时返回 <paramref name="gcode"/> 本身（对补齐后的结果再调用也返回其本身）。空格插在最后一行的行结束符（LF 或 CRLF）之前，
    /// 前提是这一行是空白行（可带 <c>N{行号} </c> 前缀），否则追加在文件末尾。插入点在 Moonraker 的偏移之后，所以补 k 字节后偏移处的字节就是原偏移之后第 k 个字节。
    /// </summary>
    public static byte[] Pad(byte[] gcode)
    {
        ArgumentNullException.ThrowIfNull(gcode);
        int k = PaddingNeeded(gcode);
        return k == 0 ? gcode : Insert(gcode, InsertionPoint(gcode), k);
    }

    /// <summary>
    /// <see cref="Pad"/> 的逆：恰是某份文件经 <see cref="Pad"/> 补了 1–3 个空格的结果时返回那份文件，否则 null。末行原有空格时可能有几份文件补成同一结果：从多往少试，取去掉空格最多的那份。
    /// </summary>
    public static byte[]? Unpad(byte[] gcode)
    {
        ArgumentNullException.ThrowIfNull(gcode);
        if (gcode.Length <= 2 * ReadSize)
        {
            return null;
        }

        for (int k = 3; k >= 1; k--)
        {
            foreach (int at in (ReadOnlySpan<int>)[TerminatorStart(gcode) - k, gcode.Length - k])
            {
                if (at < 0 || !gcode.AsSpan(at, k).SequenceEqual("   "u8[..k]))
                {
                    continue;
                }

                var original = new byte[gcode.Length - k];
                gcode.AsSpan(0, at).CopyTo(original);
                gcode.AsSpan(at + k).CopyTo(original.AsSpan(at));
                if (PaddingNeeded(original) == k && InsertionPoint(original) == at)
                {
                    return original;
                }
            }
        }

        return null;
    }

    /// <summary>最后一个行结束符（LF 或 CRLF）的起点；不以 LF 结尾时为文件长度。</summary>
    private static int TerminatorStart(byte[] gcode)
    {
        int n = gcode.Length;
        if (n == 0 || gcode[n - 1] != (byte)'\n')
        {
            return n;
        }

        return n >= 2 && gcode[n - 2] == (byte)'\r' ? n - 2 : n - 1;
    }

    /// <summary>补齐空格的插入点：最后一行是空白行时为其行结束符的起点，否则为文件末尾。</summary>
    private static int InsertionPoint(byte[] gcode)
    {
        int end = TerminatorStart(gcode);
        if (end == gcode.Length)
        {
            return end;
        }

        int start = end;
        while (start > 0 && gcode[start - 1] == (byte)' ')
        {
            start--;
        }

        // gcode_add_line_number = 1 时空行也带 `N{行号} ` 前缀（LineNumbers）：去掉前缀再看。
        int digits = start;
        while (digits > 0 && gcode[digits - 1] is >= (byte)'0' and <= (byte)'9')
        {
            digits--;
        }

        if (start < end && digits < start && digits > 0 && gcode[digits - 1] == (byte)'N' && (digits == 1 || gcode[digits - 2] == (byte)'\n'))
        {
            start = digits - 1;
        }

        return start == 0 || gcode[start - 1] == (byte)'\n' ? end : gcode.Length;
    }

    private static byte[] Insert(byte[] gcode, int at, int k)
    {
        var padded = new byte[gcode.Length + k];
        gcode.AsSpan(0, at).CopyTo(padded);
        padded.AsSpan(at, k).Fill((byte)' ');
        gcode.AsSpan(at).CopyTo(padded.AsSpan(at + k));
        return padded;
    }
}
