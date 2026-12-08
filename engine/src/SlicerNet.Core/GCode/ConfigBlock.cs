using System;

namespace SlicerNet.Core.GCode;

/// <summary>
/// <c>gcode_skip_config_block</c>：输出不含配置块。原版此时不写 <c>; CONFIG_BLOCK_START</c> 至 <c>; CONFIG_BLOCK_END</c> 及其后的空行，
/// 可执行段之后直接是尾部统计。这里从定稿字节中整段去掉同一些行，其余字节不变。
/// </summary>
internal static class ConfigBlock
{
    public static byte[] Strip(byte[] text)
    {
        ArgumentNullException.ThrowIfNull(text);
        int start = LineStart(text, "; CONFIG_BLOCK_START\n"u8, 0);
        if (start < 0)
        {
            return text;
        }

        int end = LineStart(text, "; CONFIG_BLOCK_END\n"u8, start);
        if (end < 0)
        {
            throw new InvalidOperationException("configuration block without ; CONFIG_BLOCK_END");
        }

        int stop = end + "; CONFIG_BLOCK_END\n".Length;
        if (stop < text.Length && text[stop] == (byte)'\n')
        {
            stop++; // 原版块后的空行随块不写
        }

        byte[] result = new byte[text.Length - (stop - start)];
        text.AsSpan(0, start).CopyTo(result);
        text.AsSpan(stop).CopyTo(result.AsSpan(start));
        return result;
    }

    private static int LineStart(byte[] text, ReadOnlySpan<byte> line, int from)
    {
        int pos = from;
        while (pos < text.Length)
        {
            if ((pos == 0 || text[pos - 1] == (byte)'\n') && text.AsSpan(pos).StartsWith(line))
            {
                return pos;
            }

            int next = Array.IndexOf(text, (byte)'\n', pos);
            if (next < 0)
            {
                return -1;
            }

            pos = next + 1;
        }

        return -1;
    }
}
