using System;
using System.Collections.Generic;
using System.Text;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 把"行请求"变成指令流中的行：引擎行一律经行族渲染，模板文本按行原样写入。
/// 持有当前区段、输出层号与当前工具，供 <see cref="GcStreamLine"/> 的归类字段使用。
/// </summary>
internal sealed class GcEmitter
{
    private readonly byte[] _buffer = new byte[1 << 20];   // 配置块中的模板值可能很长

    public GcEmitter(LineFamilyTable families, GcStream stream)
    {
        Families = families ?? throw new ArgumentNullException(nameof(families));
        Stream = stream ?? throw new ArgumentNullException(nameof(stream));
    }

    public LineFamilyTable Families { get; }

    public GcStream Stream { get; }

    public StreamSection Section { get; set; } = StreamSection.Header;

    public int OutputLayer { get; set; } = -1;

    public FilamentId Tool { get; set; }

    public bool Comments { get; set; }

    /// <summary>模板族的一行（参数按名称）。</summary>
    public void Line(string familyId, params ReadOnlySpan<KeyValuePair<string, GcArg>> args) => CommentedLine(familyId, null, args);

    /// <summary>
    /// 同 <see cref="Line"/>；<see cref="Comments"/> 开且 <paramref name="comment"/> 非空时行尾加 <c> ; {comment}</c>。
    /// 原版直写的固定注释同样以 <c>" ; "</c> 起头，故都按此写：如 <c>"adjust ACCEL_TO_DECEL ; adjust acceleration"</c>、<c>" ; unretract"</c>（原版双分隔）、<c>"enable additional fan "</c>（尾空格）。
    /// </summary>
    public void CommentedLine(string familyId, string? comment, params ReadOnlySpan<KeyValuePair<string, GcArg>> args)
    {
        LineFamily f = Families[familyId];
        int n = LineFamilyTable.RenderTemplate(f, args, _buffer);
        n = AppendComment(_buffer, n, comment);
        Stream.Add(_buffer.AsSpan(0, n), LineOrigin.Engine, Section, OutputLayer, Tool, false);
    }

    /// <summary>已由 <see cref="MotionState"/> 等渲染好的运动行。</summary>
    public void Motion(ReadOnlySpan<byte> text, long durationUs = 0) => Motion(text, durationUs, null);

    public void Motion(ReadOnlySpan<byte> text, long durationUs, string? comment)
    {
        if (!Comments || string.IsNullOrEmpty(comment))
        {
            Stream.Add(text, LineOrigin.Engine, Section, OutputLayer, Tool, true, durationUs);
            return;
        }

        text.CopyTo(_buffer);
        int n = AppendComment(_buffer, text.Length, comment);
        Stream.Add(_buffer.AsSpan(0, n), LineOrigin.Engine, Section, OutputLayer, Tool, true, durationUs);
    }

    private int AppendComment(byte[] buffer, int n, string? comment)
    {
        if (!Comments || string.IsNullOrEmpty(comment))
        {
            return n;
        }

        buffer[n++] = (byte)' ';
        buffer[n++] = (byte)';';
        buffer[n++] = (byte)' ';
        return n + Encoding.UTF8.GetBytes(comment, buffer.AsSpan(n));
    }

    /// <summary>渲染一行模板族的字节（不写入流；用于附属行与占位行改写）。</summary>
    public byte[] Render(string familyId, params ReadOnlySpan<KeyValuePair<string, GcArg>> args) => RenderCommented(familyId, null, args);

    public byte[] RenderCommented(string familyId, string? comment, params ReadOnlySpan<KeyValuePair<string, GcArg>> args)
    {
        LineFamily f = Families[familyId];
        int n = LineFamilyTable.RenderTemplate(f, args, _buffer);
        n = AppendComment(_buffer, n, comment);
        return _buffer.AsSpan(0, n).ToArray();
    }

    /// <summary>空行。</summary>
    public void Blank() => Stream.AddBlank(Section, OutputLayer, Tool);

    /// <summary>
    /// 模板展开文本（已规范化：LF、非空时以 LF 结尾）按行写入；空文本不写任何行。
    /// 每行是否为运动行按行首命令词粗判（只用于 P9 的插入点归类，不参与位置状态）。
    /// </summary>
    public void TemplateText(string text)
    {
        if (text.Length == 0)
        {
            return;
        }

        if (text[^1] != '\n')
        {
            throw new ArgumentException("normalized template text must end with LF", nameof(text));
        }

        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        int start = 0;
        for (int i = 0; i < utf8.Length; i++)
        {
            if (utf8[i] != (byte)'\n')
            {
                continue;
            }

            ReadOnlySpan<byte> line = utf8.AsSpan(start, i - start);
            Stream.Add(line, LineOrigin.Template, Section, OutputLayer, Tool, IsMotionLine(line));
            start = i + 1;
        }
    }

    /// <summary>
    /// 引擎直出的文本（type1 塔段经后处理的 G-code，照 Lix GCode.cpp）按行写入，行来源记为引擎；
    /// 规则同 <see cref="TemplateText"/>（LF 结尾，空文本不写）。
    /// </summary>
    public void EngineText(string text)
    {
        if (text.Length == 0)
        {
            return;
        }

        if (text[^1] != '\n')
        {
            throw new ArgumentException("engine text must end with LF", nameof(text));
        }

        byte[] utf8 = Encoding.UTF8.GetBytes(text);
        int start = 0;
        for (int i = 0; i < utf8.Length; i++)
        {
            if (utf8[i] != (byte)'\n')
            {
                continue;
            }

            ReadOnlySpan<byte> line = utf8.AsSpan(start, i - start);
            Stream.Add(line, LineOrigin.Engine, Section, OutputLayer, Tool, IsMotionLine(line));
            start = i + 1;
        }
    }

    public static KeyValuePair<string, GcArg> A(string name, long value) => new(name, GcArg.Of(value));

    public static KeyValuePair<string, GcArg> A(string name, string value) => new(name, GcArg.Of(value));

    public static KeyValuePair<string, GcArg> A(string name, double value) => new(name, GcArg.Of(value));

    /// <summary>行首（跳过空白）为 G0 / G1（不区分大小写，数字按数值）时为运动行（M73 可插入点）。</summary>
    private static bool IsMotionLine(ReadOnlySpan<byte> line)
    {
        int i = 0;
        while (i < line.Length && (line[i] == (byte)' ' || line[i] == (byte)'\t'))
        {
            i++;
        }

        if (i >= line.Length || (line[i] | 0x20) != (byte)'g')
        {
            return false;
        }

        i++;
        int start = i;
        int value = 0;
        while (i < line.Length && line[i] >= (byte)'0' && line[i] <= (byte)'9' && value < 1000)
        {
            value = (value * 10) + (line[i] - (byte)'0');
            i++;
        }

        bool endOfWord = i == line.Length || line[i] == (byte)' ' || line[i] == (byte)';';
        return i > start && endOfWord && (value == 0 || value == 1);
    }
}
