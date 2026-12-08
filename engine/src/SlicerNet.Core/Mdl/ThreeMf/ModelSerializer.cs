using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SlicerNet.Core.Mdl.Xml;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Mdl.ThreeMf;

/// <summary>模型部件的逐字节序列化：自研 UTF-8 写出，不用 XmlWriter。首行 XML 声明，LF，无 BOM；只含元素的内容每元素一行、每层缩进 1
/// 空格；含非空白文本或混合内容的元素整段写在一行；顶点坐标与变换写原始值的最短往返文本（<see cref="ShortestDecimal"/>）。</summary>
internal static class ModelSerializer
{
    private const string XmlNs = "http://www.w3.org/XML/1998/namespace";
    private static readonly UTF8Encoding Utf8 = new(false);

    public static byte[] Serialize(XElem root)
    {
        ArgumentNullException.ThrowIfNull(root);
        using var ms = new MemoryStream();
        var w = new Writer(ms);
        w.Raw("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        WriteBlock(w, root, 0);
        return ms.ToArray();
    }

    private static bool HasNonWhitespaceText(XElem e)
    {
        foreach (object c in e.Children)
        {
            if (c is string s && s.Length > 0)
            {
                return true;
            }
        }

        return false;
    }

    // 块模式：本元素独占若干行。
    private static void WriteBlock(Writer w, XElem e, int depth)
    {
        w.Indent(depth);
        if (e.Children.Count == 0)
        {
            StartTag(w, e, selfClose: true);
            w.Raw("\n");
            return;
        }

        if (HasNonWhitespaceText(e))
        {
            WriteInline(w, e);
            w.Raw("\n");
            return;
        }

        if (e.Children.Count == 1 && e.Children[0] is XVertices gv && gv.Generic is not null)
        {
            WriteGenericBlock(w, e, gv.Generic, depth, gv.Coordinates, null);
            return;
        }

        if (e.Children.Count == 1 && e.Children[0] is XTriangles gt && gt.Generic is not null)
        {
            WriteGenericBlock(w, e, gt.Generic, depth, null, gt.Indices);
            return;
        }

        if (e.Children.Count == 1 && e.Children[0] is XVertices v)
        {
            if (v.Coordinates.Length == 0)
            {
                StartTag(w, e, selfClose: true);
                w.Raw("\n");
                return;
            }

            StartTag(w, e, selfClose: false);
            w.Raw("\n");
            WriteVertices(w, v, depth + 1);
            EndTag(w, e, depth);
            return;
        }

        if (e.Children.Count == 1 && e.Children[0] is XTriangles t)
        {
            if (t.Indices.Length == 0)
            {
                StartTag(w, e, selfClose: true);
                w.Raw("\n");
                return;
            }

            StartTag(w, e, selfClose: false);
            w.Raw("\n");
            WriteTriangles(w, t, depth + 1);
            EndTag(w, e, depth);
            return;
        }

        StartTag(w, e, selfClose: false);
        w.Raw("\n");
        foreach (object c in e.Children)
        {
            if (c is XElem ce)
            {
                WriteBlock(w, ce, depth + 1);
            }
        }

        EndTag(w, e, depth);
    }

    private static void WriteInline(Writer w, XElem e)
    {
        if (e.Children.Count == 0)
        {
            StartTag(w, e, selfClose: true);
            return;
        }

        StartTag(w, e, selfClose: false);
        foreach (object c in e.Children)
        {
            if (c is string s)
            {
                w.Text(s);
            }
            else if (c is XElem ce)
            {
                WriteInline(w, ce);
            }
            else
            {
                throw new InvalidOperationException("mesh block in mixed content");
            }
        }

        w.Raw("</");
        w.Str(e.QualifiedName);
        w.Raw(">");
    }

    // 通用模式的网格块：子节点按读入顺序；vertex / triangle 的数值属性取自数组（最短往返文本），其余属性与子节点原样。
    private static void WriteGenericBlock(Writer w, XElem block, List<object> items, int depth, double[]? coords, int[]? indices)
    {
        bool mixed = items.Exists(static c => c is string);
        var counter = new int[1];
        if (items.Count == 0)
        {
            StartTag(w, block, selfClose: true);
            w.Raw("\n");
            return;
        }

        StartTag(w, block, selfClose: false);
        if (mixed)
        {
            foreach (object c in items)
            {
                if (c is string s)
                {
                    w.Text(s);
                }
                else
                {
                    WriteItem(w, (XElem)c, coords, indices, counter, inline: true, depth: 0);
                }
            }

            w.Raw("</");
            w.Str(block.QualifiedName);
            w.Raw(">\n");
            return;
        }

        w.Raw("\n");
        foreach (object c in items)
        {
            WriteItem(w, (XElem)c, coords, indices, counter, inline: false, depth: depth + 1);
        }

        EndTag(w, block, depth);
    }

    private static void WriteItem(Writer w, XElem e, double[]? coords, int[]? indices, int[] counter, bool inline, int depth)
    {
        bool isVertex = coords is not null && e.Ns == ModelPart.CoreNs && e.LocalName == "vertex";
        bool isTriangle = indices is not null && e.Ns == ModelPart.CoreNs && e.LocalName == "triangle";
        if (!isVertex && !isTriangle)
        {
            if (inline)
            {
                WriteInline(w, e);
            }
            else
            {
                WriteBlock(w, e, depth);
            }

            return;
        }

        int k = counter[0]++;
        if (!inline)
        {
            w.Indent(depth);
        }

        w.Raw("<");
        w.Str(e.QualifiedName);
        if (isVertex)
        {
            w.Raw(" x=\"");
            w.Number(coords![3 * k]);
            w.Raw("\" y=\"");
            w.Number(coords[(3 * k) + 1]);
            w.Raw("\" z=\"");
            w.Number(coords[(3 * k) + 2]);
            w.Raw("\"");
        }
        else
        {
            w.Raw(" v1=\"");
            w.Int(indices![3 * k]);
            w.Raw("\" v2=\"");
            w.Int(indices[(3 * k) + 1]);
            w.Raw("\" v3=\"");
            w.Int(indices[(3 * k) + 2]);
            w.Raw("\"");
        }

        var rest = new List<XAttr>();
        var knownAttrs = new List<XAttr>();
        foreach (XAttr a in e.Attributes)
        {
            bool core = a.Ns.Length == 0;
            if (core && (isVertex ? a.LocalName is "x" or "y" or "z" : a.LocalName is "v1" or "v2" or "v3"))
            {
                continue;
            }

            if (isTriangle && core && a.LocalName is "p1" or "p2" or "p3" or "pid")
            {
                knownAttrs.Add(a);
            }
            else
            {
                rest.Add(a);
            }
        }

        foreach (string kn in new[] { "p1", "p2", "p3", "pid" })
        {
            foreach (XAttr a in knownAttrs)
            {
                if (a.LocalName == kn)
                {
                    WriteAttr(w, a);
                }
            }
        }

        foreach (XAttr a in rest)
        {
            WriteAttr(w, a);
        }

        if (e.Children.Count == 0)
        {
            w.Raw("/>");
        }
        else
        {
            w.Raw(">");
            foreach (object c in e.Children)
            {
                if (c is string s)
                {
                    w.Text(s);
                }
                else if (c is XElem ce)
                {
                    WriteInline(w, ce);
                }
            }

            w.Raw("</");
            w.Str(e.QualifiedName);
            w.Raw(">");
        }

        if (!inline)
        {
            w.Raw("\n");
        }
    }

    private static void WriteAttr(Writer w, XAttr a)
    {
        w.Raw(" ");
        w.Str(a.QualifiedName);
        w.Raw("=\"");
        w.AttrValue(a.Value);
        w.Raw("\"");
    }

    private static void EndTag(Writer w, XElem e, int depth)
    {
        w.Indent(depth);
        w.Raw("</");
        w.Str(e.QualifiedName);
        w.Raw(">\n");
    }

    private static void StartTag(Writer w, XElem e, bool selfClose)
    {
        w.Raw("<");
        w.Str(e.QualifiedName);
        foreach (XAttr a in Ordered(e))
        {
            w.Raw(" ");
            w.Str(a.QualifiedName);
            w.Raw("=\"");
            if (IsTransform(e, a))
            {
                w.Raw(FormatTransform(a.Value));
            }
            else
            {
                w.AttrValue(a.Value);
            }

            w.Raw("\"");
        }

        w.Raw(selfClose ? "/>" : ">");
    }

    private static bool IsTransform(XElem e, XAttr a) =>
        e.Ns == ModelPart.CoreNs && (e.LocalName == "component" || e.LocalName == "item") && a.LocalName == "transform" && a.Ns.Length == 0;

    private static string FormatTransform(string text)
    {
        var sb = new StringBuilder();
        foreach (Range r in text.AsSpan().SplitAny(" \t\r\n"))
        {
            ReadOnlySpan<char> tok = text.AsSpan()[r];
            if (tok.Length == 0)
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append(' ');
            }

            sb.Append(ShortestDecimal.ToText(StNumber.Parse(tok, string.Empty, "transform")));
        }

        return sb.ToString();
    }

    // 字段表顺序：已知属性在前，其余按读入顺序。
    private static List<XAttr> Ordered(XElem e)
    {
        (string Local, string Ns)[]? known = e.Ns != ModelPart.CoreNs ? null : e.LocalName switch
        {
            "model" => [("unit", string.Empty), ("lang", XmlNs), ("*ns", string.Empty), ("requiredextensions", string.Empty)],
            "metadata" => [("name", string.Empty), ("preserve", string.Empty), ("type", string.Empty)],
            "object" => [("id", string.Empty), ("name", string.Empty), ("type", string.Empty), ("pid", string.Empty), ("pindex", string.Empty), ("UUID", ModelPart.ProductionNs), ("uuid", ModelPart.ProductionNs)],
            "component" => [("path", ModelPart.ProductionNs), ("objectid", string.Empty), ("UUID", ModelPart.ProductionNs), ("transform", string.Empty)],
            "build" => [("UUID", ModelPart.ProductionNs)],
            "item" => [("objectid", string.Empty), ("UUID", ModelPart.ProductionNs), ("path", ModelPart.ProductionNs), ("transform", string.Empty), ("printable", string.Empty)],
            _ => null,
        };
        if (known is null)
        {
            return e.Attributes;
        }

        var result = new List<XAttr>(e.Attributes.Count);
        var used = new bool[e.Attributes.Count];
        foreach ((string local, string ns) in known)
        {
            for (int i = 0; i < e.Attributes.Count; i++)
            {
                XAttr a = e.Attributes[i];
                bool match = local == "*ns" ? a.IsNamespaceDeclaration : a.LocalName == local && a.Ns == ns;
                if (!used[i] && match)
                {
                    used[i] = true;
                    result.Add(a);
                }
            }
        }

        for (int i = 0; i < e.Attributes.Count; i++)
        {
            if (!used[i])
            {
                result.Add(e.Attributes[i]);
            }
        }

        return result;
    }

    private static void WriteVertices(Writer w, XVertices v, int depth)
    {
        double[] c = v.Coordinates;
        string tag = v.VertexPrefix.Length == 0 ? "vertex" : v.VertexPrefix + ":vertex";
        for (int i = 0; i < c.Length / 3; i++)
        {
            w.Indent(depth);
            w.Raw("<");
            w.Str(tag);
            w.Raw(" x=\"");
            w.Number(c[3 * i]);
            w.Raw("\" y=\"");
            w.Number(c[(3 * i) + 1]);
            w.Raw("\" z=\"");
            w.Number(c[(3 * i) + 2]);
            w.Raw("\"");
            foreach (XAttr a in v.Extras.Of(i))
            {
                w.Raw(" ");
                w.Str(a.QualifiedName);
                w.Raw("=\"");
                w.AttrValue(a.Value);
                w.Raw("\"");
            }

            w.Raw("/>\n");
        }
    }

    private static void WriteTriangles(Writer w, XTriangles t, int depth)
    {
        int[] ix = t.Indices;
        string tag = t.TrianglePrefix.Length == 0 ? "triangle" : t.TrianglePrefix + ":triangle";
        for (int i = 0; i < ix.Length / 3; i++)
        {
            w.Indent(depth);
            w.Raw("<");
            w.Str(tag);
            w.Raw(" v1=\"");
            w.Int(ix[3 * i]);
            w.Raw("\" v2=\"");
            w.Int(ix[(3 * i) + 1]);
            w.Raw("\" v3=\"");
            w.Int(ix[(3 * i) + 2]);
            w.Raw("\"");
            foreach (XAttr a in t.Known.Of(i))
            {
                w.Raw(" ");
                w.Str(a.QualifiedName);
                w.Raw("=\"");
                w.AttrValue(a.Value);
                w.Raw("\"");
            }

            foreach (XAttr a in t.Extras.Of(i))
            {
                w.Raw(" ");
                w.Str(a.QualifiedName);
                w.Raw("=\"");
                w.AttrValue(a.Value);
                w.Raw("\"");
            }

            w.Raw("/>\n");
        }
    }

    private sealed class Writer(Stream s)
    {
        private readonly byte[] num = new byte[ShortestDecimal.MaxLength];

        public void Raw(string ascii)
        {
            foreach (char c in ascii)
            {
                s.WriteByte((byte)c);
            }
        }

        public void Str(string text) => s.Write(Utf8.GetBytes(text));

        public void Indent(int depth)
        {
            for (int i = 0; i < depth; i++)
            {
                s.WriteByte((byte)' ');
            }
        }

        public void Number(double v)
        {
            int n = ShortestDecimal.Format(v, num);
            s.Write(num, 0, n);
        }

        public void Int(int v)
        {
            Span<byte> b = stackalloc byte[11];
            if (!v.TryFormat(b, out int n, default, System.Globalization.CultureInfo.InvariantCulture))
            {
                throw new InvalidOperationException("int format");
            }

            s.Write(b[..n]);
        }

        public void AttrValue(string v)
        {
            var sb = new StringBuilder(v.Length + 8);
            foreach (char c in v)
            {
                sb.Append(c switch
                {
                    '&' => "&amp;",
                    '<' => "&lt;",
                    '>' => "&gt;",
                    '"' => "&quot;",
                    '\t' => "&#9;",
                    '\n' => "&#10;",
                    '\r' => "&#13;",
                    _ => c.ToString(),
                });
            }

            Str(sb.ToString());
        }

        // 文本节点中 & < > 写实体。
        public void Text(string v)
        {
            var sb = new StringBuilder(v.Length + 8);
            foreach (char c in v)
            {
                sb.Append(c switch
                {
                    '&' => "&amp;",
                    '<' => "&lt;",
                    '>' => "&gt;",
                    _ => c.ToString(),
                });
            }

            Str(sb.ToString());
        }
    }
}
