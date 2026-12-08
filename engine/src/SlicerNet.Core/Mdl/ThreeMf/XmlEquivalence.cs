using System;
using System.Collections.Generic;
using System.IO;
using System.Xml;
using SlicerNet.Core.Mdl.Xml;

namespace SlicerNet.Core.Mdl.ThreeMf;

/// <summary>
/// 模型部件的独立结构等价比较：对 F 与 F′ 的部件**各自独立**以通用方式解析
/// （不经导入用的读取器与轻量树，读取器丢掉的内容在这里仍可见），比较限定名、属性集合与值、子节点顺序与文本。
/// 注释、处理指令与 XML 声明不比较；只含元素的内容中的空白文本不比较。顶点坐标与变换按原始值比较（binary64 按位相等，−0 = +0）。
/// </summary>
internal static class XmlEquivalence
{
    private sealed class Node(string prefix, string local, string ns, List<XAttr> attrs)
    {
        public string Prefix { get; } = prefix;

        public string Local { get; } = local;

        public string Ns { get; } = ns;

        public List<XAttr> Attrs { get; } = attrs;

        public List<object> Children { get; } = [];
    }

    public static void Compare(Stream a, Stream b, string entry, List<RoundTripDifference> d)
    {
        Node na = Parse(a), nb = Parse(b);
        Walk(na, nb, entry, "/" + Q(na), d);
    }

    private static string Q(Node n) => n.Prefix.Length == 0 ? n.Local : n.Prefix + ":" + n.Local;

    private static Node Parse(Stream s)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            IgnoreWhitespace = false,
        };
        using XmlReader r = XmlReader.Create(s, settings);
        r.MoveToContent();
        return Element(r);
    }

    // 深度受导入守卫同一上限约束（输入已通过导入），递归有界。
    private static Node Element(XmlReader r)
    {
        var attrs = new List<XAttr>();
        if (r.MoveToFirstAttribute())
        {
            do
            {
                attrs.Add(new XAttr(r.Prefix, r.LocalName, r.NamespaceURI, r.Value));
            }
            while (r.MoveToNextAttribute());
            r.MoveToElement();
        }

        var n = new Node(r.Prefix, r.LocalName, r.NamespaceURI, attrs);
        if (r.IsEmptyElement)
        {
            return n;
        }

        int depth = r.Depth;
        bool anyElement = false, anyText = false;
        while (r.Read() && r.Depth > depth)
        {
            switch (r.NodeType)
            {
                case XmlNodeType.Element:
                    anyElement = true;
                    n.Children.Add(Element(r));
                    break;
                case XmlNodeType.Text:
                case XmlNodeType.CDATA:
                    anyText = true;
                    n.Children.Add(r.Value);
                    break;
                case XmlNodeType.Whitespace:
                case XmlNodeType.SignificantWhitespace:
                    n.Children.Add(r.Value);
                    break;
            }
        }

        if (anyElement && !anyText)
        {
            n.Children.RemoveAll(static c => c is string);
        }

        return n;
    }

    private static void Walk(Node a, Node b, string entry, string path, List<RoundTripDifference> d)
    {
        string check = path.StartsWith("/model/metadata", StringComparison.Ordinal) ? "e" : "g";
        if (a.Local != b.Local || a.Ns != b.Ns || a.Prefix != b.Prefix)
        {
            d.Add(new RoundTripDifference(check, entry, path + " element name"));
            return;
        }

        if (!SameAttributes(a, b))
        {
            d.Add(new RoundTripDifference(a.Local is "vertex" or "triangle" ? "b" : check, entry, path + " attributes"));
        }

        if (a.Children.Count != b.Children.Count)
        {
            d.Add(new RoundTripDifference(check, entry, path + " child count"));
            return;
        }

        for (int i = 0; i < a.Children.Count; i++)
        {
            object ca = a.Children[i], cb = b.Children[i];
            if (ca is string sa && cb is string sb)
            {
                if (sa != sb)
                {
                    d.Add(new RoundTripDifference(check, entry, path + " text"));
                }
            }
            else if (ca is Node xa && cb is Node xb)
            {
                Walk(xa, xb, entry, path + "/" + Q(xa), d);
            }
            else
            {
                d.Add(new RoundTripDifference(check, entry, path + " node kind"));
            }

            if (d.Count > 1000)
            {
                return; // 报告上限：差异过多时不再展开
            }
        }
    }

    private static bool SameAttributes(Node a, Node b)
    {
        if (a.Attrs.Count != b.Attrs.Count)
        {
            return false;
        }

        foreach (XAttr x in a.Attrs)
        {
            XAttr? y = null;
            foreach (XAttr z in b.Attrs)
            {
                if (z.LocalName == x.LocalName && z.Ns == x.Ns && z.Prefix == x.Prefix)
                {
                    y = z;
                    break;
                }
            }

            if (y is null || !SameValue(a, x, y))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameValue(Node owner, XAttr x, XAttr y)
    {
        bool core = owner.Ns == ModelPart.CoreNs && x.Ns.Length == 0;
        if (core && owner.Local == "vertex" && x.LocalName is "x" or "y" or "z")
        {
            return SameNumbers(x.Value, y.Value);
        }

        if (core && owner.Local is "component" or "item" && x.LocalName == "transform")
        {
            return SameNumbers(x.Value, y.Value);
        }

        return x.Value == y.Value;
    }

    private static bool SameNumbers(string p, string q)
    {
        string[] a = p.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        string[] b = q.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (a.Length != b.Length)
        {
            return false;
        }

        for (int i = 0; i < a.Length; i++)
        {
            if (!StNumber.IsValid(a[i]) || !StNumber.IsValid(b[i]))
            {
                return a[i] == b[i];
            }

            double u = StNumber.Parse(a[i], string.Empty, "value"), v = StNumber.Parse(b[i], string.Empty, "value");
            if (BitConverter.DoubleToInt64Bits(u) != BitConverter.DoubleToInt64Bits(v) && !(u == 0 && v == 0))
            {
                return false;
            }
        }

        return true;
    }
}
