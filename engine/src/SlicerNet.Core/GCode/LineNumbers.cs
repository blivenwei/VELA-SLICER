using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace SlicerNet.Core.GCode;

/// <summary><c>gcode_add_line_number</c>：定稿文件每一行（含注释、空行与尾部统计段）前加 <c>N{序号} </c>，序号从 1 起，每行以 LF 结束〔照 Lix
/// PostProcessor.cpp〕。只改输出字节；估时、预览等仍取加行号之前的文本。</summary>
internal static class LineNumbers
{
    public static byte[] Apply(byte[] text)
    {
        ArgumentNullException.ThrowIfNull(text);
        using var ms = new MemoryStream(text.Length + (text.Length / 4));
        int start = 0;
        long n = 1;
        while (start < text.Length)
        {
            int end = Array.IndexOf(text, (byte)'\n', start);
            int stop = end < 0 ? text.Length : end;
            ms.Write(Encoding.ASCII.GetBytes("N" + n.ToString(CultureInfo.InvariantCulture) + " "));
            ms.Write(text, start, stop - start);
            ms.WriteByte((byte)'\n'); // 原版末行没有 LF 时也补上
            n++;
            start = stop + 1;
        }

        return ms.ToArray();
    }
}
