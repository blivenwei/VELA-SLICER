using System;
using System.IO;
using SlicerNet.Core.GCode;

namespace SlicerNet.Core.Estimate;

/// <summary>
/// 出口自检的对照文本：只依赖 <see cref="GcStream"/>，
/// 按"每行 <c>Text</c> + LF，再写其每条 <c>After</c> + LF"生成。刻意不引用装配代码与装配中间数据，避免自检变成自己跟自己比。
/// </summary>
internal static class StreamReference
{
    public static byte[] Render(GcStream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var ms = new MemoryStream();
        foreach (GcStreamLine line in stream.Lines)
        {
            if (!line.Dropped)
            {
                ms.Write(line.Text);
                ms.WriteByte((byte)'\n');
            }

            foreach (byte[] after in line.After)
            {
                ms.Write(after);
                ms.WriteByte((byte)'\n');
            }
        }

        return ms.ToArray();
    }
}
