using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;
using SlicerNet.Core.Mdl.Xml;
using SlicerNet.Core.Mdl.Zip;
using SlicerNet.Core.Session;

namespace SlicerNet.Core.Mdl.ThreeMf;

/// <summary>
/// model_settings 里浮雕元素（<c>slic3rpe:shape</c> / <c>slic3rpe:text</c>）的原文截取：条目按声明的编码解成字符串，XmlReader 从该字符串读；
/// 读到浮雕元素时用 <see cref="IXmlLineInfo"/> 的行列（XmlReader 的换行计法：<c>\r\n</c>、<c>\r</c>、<c>\n</c> 各算一行）定位起点 '&lt;'，
/// 按 XML 词法（引号内的 '&gt;' 不算）扫到自闭合 <c>/&gt;</c> 或配对结束标签的 '&gt;'。使用 <c>slic3rpe</c> 以外前缀的片段不截取（写回会产生未绑定前缀），记一条提示。
/// </summary>
internal sealed class EmbossRaw
{
    private readonly string text;
    private readonly int[] lineStarts;
    private readonly Func<string, (string Name, byte[] Bytes)?>? files;
    private readonly List<string> notices;
    private readonly Dictionary<string, EmbossFile?> fileCache = new(StringComparer.Ordinal);

    public EmbossRaw(string text, Func<string, (string Name, byte[] Bytes)?>? files, List<string> notices)
    {
        this.text = text;
        this.files = files;
        this.notices = notices;
        lineStarts = LineStarts(text);
    }

    /// <summary>条目字节 → 字符串：编码照 XML 声明（无声明或 BOM 时 UTF-8）。读首个节点就出错（含声明了本平台不支持的编码）按现有读入失败处理（E-XML-MALFORMED）。</summary>
    public static string DecodeDocument(Stream guarded, string path)
    {
        byte[] bytes;
        using (guarded)
        using (var m = new MemoryStream())
        {
            guarded.CopyTo(m);
            bytes = m.ToArray();
        }

        Encoding? encoding;
        using (var probe = new XmlTextReader(new MemoryStream(bytes)) { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null })
        {
            try
            {
                probe.Read();
            }
            catch (XmlException e)
            {
                throw XmlReaderFactory.Malformed(e, path);
            }

            encoding = probe.Encoding;
        }

        using var reader = new StreamReader(new MemoryStream(bytes), encoding ?? new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// 读取器停在浮雕元素的开始标记上：截取原文并把读取器推进到它的结束标记（空元素不动），同 <see cref="XmlSkip.Subtree"/> 的约定。
    /// 片段（元素名、属性名、子元素）用了 <c>slic3rpe</c> 以外的前缀、或定位失败时返回 null（前者记提示）。
    /// </summary>
    public string? Capture(XmlReader r, int objectId, int partId)
    {
        var info = (IXmlLineInfo)r;
        int start = TagStart(info.LineNumber, info.LinePosition, 1);
        bool foreign = Foreign(r);
        int end;
        if (r.IsEmptyElement)
        {
            end = start < 0 ? -1 : EmbossXml.TagEnd(text, start);
        }
        else
        {
            int depth = r.Depth;
            while (r.Read())
            {
                if (r.NodeType == XmlNodeType.Element)
                {
                    foreign |= Foreign(r);
                }
                else if (r.NodeType == XmlNodeType.EndElement && r.Depth == depth)
                {
                    break;
                }
            }

            int close = TagStart(info.LineNumber, info.LinePosition, 2);
            end = start < 0 || close < start ? -1 : EmbossXml.TagEnd(text, close);
        }

        if (foreign)
        {
            notices.Add("Text/SVG metadata of part " + partId.ToString(CultureInfo.InvariantCulture) + " in object " + objectId.ToString(CultureInfo.InvariantCulture)
                + " uses a namespace prefix other than slic3rpe and was not kept.");
            return null;
        }

        return start < 0 || end < 0 ? null : text[start..(end + 1)];
    }

    /// <summary>零件的透传记录：没有元素时 null；shape 引用的包内条目按路径（写出器的折叠名）去重、同一路径只读一次。</summary>
    public EmbossPassthrough? Passthrough(List<string> elements, List<string> svgPaths)
    {
        if (elements.Count == 0)
        {
            return null;
        }

        var list = ImmutableArray.CreateBuilder<EmbossFile>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string p in svgPaths)
        {
            string name = p.TrimStart('/');
            string fold = PartNames.FoldAscii(name);
            if (!seen.Add(fold))
            {
                continue;
            }

            if (!fileCache.TryGetValue(fold, out EmbossFile? file))
            {
                file = files?.Invoke(name) is { } hit ? new EmbossFile(hit.Name, ImmutableArray.Create(hit.Bytes)) : null;
                fileCache[fold] = file;
            }

            if (file is not null && seen.Add("\0" + PartNames.FoldAscii(file.Path)))
            {
                list.Add(file);
            }
        }

        return new EmbossPassthrough([.. elements], list.ToImmutable());
    }

    // 元素名或属性名用了 slic3rpe 以外的前缀（xml: 为保留前缀，恒有绑定），或 slic3rpe 前缀被局部改绑到别的命名空间。
    // 命名空间声明（xmlns / xmlns:x）本身不是带前缀的属性：就地声明 slic3rpe 为原命名空间、或声明未被使用的其他前缀，元素原文照样可写回。
    private static bool Foreign(XmlReader r)
    {
        bool foreign = r.Prefix.Length > 0 && (r.Prefix != "slic3rpe" || r.NamespaceURI != ModelPart.LbNs);
        if (r.MoveToFirstAttribute())
        {
            do
            {
                if (r.NamespaceURI == XmlnsNs)
                {
                    foreign |= r.LocalName == "slic3rpe" && r.Value != ModelPart.LbNs;
                }
                else if (r.Prefix.Length > 0)
                {
                    foreign |= r.Prefix == "slic3rpe" ? r.NamespaceURI != ModelPart.LbNs : r.Prefix != "xml";
                }
            }
            while (r.MoveToNextAttribute());

            r.MoveToElement();
        }

        return foreign;
    }

    private const string XmlnsNs = "http://www.w3.org/2000/xmlns/";

    // 行列 → '<' 的下标：XmlReader 给的列是名字首字符（1 起），开始标记的 '<' 在其前 1 个字符，结束标记的 '</' 在其前 2 个字符。
    private int TagStart(int line, int column, int back)
    {
        if (line < 1 || line > lineStarts.Length || column < 1)
        {
            return -1;
        }

        int at = lineStarts[line - 1] + column - 1 - back;
        return at >= 0 && at < text.Length && text[at] == '<' ? at : -1;
    }

    private static int[] LineStarts(string s)
    {
        var starts = new List<int> { 0 };
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\r')
            {
                if (i + 1 < s.Length && s[i + 1] == '\n')
                {
                    i++;
                }

                starts.Add(i + 1);
            }
            else if (s[i] == '\n')
            {
                starts.Add(i + 1);
            }
        }

        return [.. starts];
    }
}

public static class EmbossXml
{
    /// <summary>从 <paramref name="start"/>（'&lt;'）起找该标记的结束 '&gt;'（引号内的不算）；没有时 −1。</summary>
    public static int TagEnd(string text, int start)
    {
        ArgumentNullException.ThrowIfNull(text);
        char quote = '\0';
        for (int i = start + 1; i < text.Length; i++)
        {
            char c = text[i];
            if (quote != '\0')
            {
                quote = c == quote ? '\0' : quote;
            }
            else if (c is '"' or '\'')
            {
                quote = c;
            }
            else if (c == '>')
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>开始标记里各属性的名字与值的原文位置（值不含引号，按出现次序）。</summary>
    public static List<(string Name, int ValueStart, int ValueEnd, char Quote)> Attributes(string element)
    {
        ArgumentNullException.ThrowIfNull(element);
        var result = new List<(string, int, int, char)>();
        int end = TagEnd(element, 0);
        int i = 1;
        while (i < end && !IsSpace(element[i]))
        {
            i++; // 元素名
        }

        while (i < end)
        {
            while (i < end && IsSpace(element[i]))
            {
                i++;
            }

            int nameStart = i;
            while (i < end && element[i] != '=' && !IsSpace(element[i]) && element[i] != '/' && element[i] != '>')
            {
                i++;
            }

            if (i == nameStart)
            {
                i++;
                continue;
            }

            string name = element[nameStart..i];
            while (i < end && IsSpace(element[i]))
            {
                i++;
            }

            if (i >= end || element[i] != '=')
            {
                continue;
            }

            i++;
            while (i < end && IsSpace(element[i]))
            {
                i++;
            }

            if (i >= end || element[i] is not ('"' or '\''))
            {
                continue;
            }

            char q = element[i++];
            int vs = i;
            while (i < end && element[i] != q)
            {
                i++;
            }

            result.Add((name, vs, i, q));
            i++;
        }

        return result;
    }

    /// <summary>把开始标记里属性 <paramref name="name"/> 的值改成 <paramref name="value"/>（按 XML 转义，其余字符不动）；没有该属性时原样返回。</summary>
    public static string ReplaceAttribute(string element, string name, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        foreach ((string n, int vs, int ve, char q) in Attributes(element))
        {
            if (n == name)
            {
                return string.Concat(element.AsSpan(0, vs), EscapeAttribute(value, q), element.AsSpan(ve));
            }
        }

        return element;
    }

    /// <summary>属性值的 XML 转义（引号按所用的引号转义，换行、回车、制表写字符引用以免读回被规范化）。</summary>
    public static string EscapeAttribute(string value, char quote = '"')
    {
        ArgumentNullException.ThrowIfNull(value);
        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            sb.Append(c switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' when quote == '"' => "&quot;",
                '\'' when quote == '\'' => "&apos;",
                '\n' => "&#xA;",
                '\r' => "&#xD;",
                '\t' => "&#x9;",
                _ => c.ToString(),
            });
        }

        return sb.ToString();
    }

    private static bool IsSpace(char c) => c is ' ' or '\t' or '\r' or '\n';
}
