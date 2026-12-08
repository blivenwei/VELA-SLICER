using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Xml;
using SlicerNet.Core.Mdl.Xml;

namespace SlicerNet.Core.Mdl.ThreeMf;

/// <summary>一条关系。</summary>
internal sealed record Relationship(string Id, string Type, string Target);

internal static class Opc
{
    public const string RelsNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    public const string ModelRelType = "http://schemas.microsoft.com/3dmanufacturing/2013/01/3dmodel";

    public static List<Relationship> ReadRels(Stream guarded, string path, long maxChars)
    {
        var list = new List<Relationship>();
        using XmlReader r = XmlReaderFactory.Create(guarded, maxChars, new NameTable());
        try
        {
            while (r.Read())
            {
                if (r.NodeType == XmlNodeType.Element && r.LocalName == "Relationship" && r.NamespaceURI == RelsNs)
                {
                    string? id = r.GetAttribute("Id");
                    string? type = r.GetAttribute("Type");
                    string? target = r.GetAttribute("Target");
                    if (id is null || type is null || target is null)
                    {
                        throw new ImportException(MdlCodes.OpcRels, "relationship lacks Id, Type or Target", path);
                    }

                    foreach (Relationship x in list)
                    {
                        if (string.Equals(x.Id, id, StringComparison.Ordinal))
                        {
                            throw new ImportException(MdlCodes.OpcRels, "duplicate relationship Id", path);
                        }
                    }

                    list.Add(new Relationship(id, type, target));
                }
            }
        }
        catch (XmlException e)
        {
            throw XmlReaderFactory.Malformed(e, path);
        }

        return list;
    }

    /// <summary>把关系目标相对源部件解析为包内部件名（不带前导 /）：相对解析（含 . / .. 段）→ 百分号解码（UTF-8）。<paramref name="sourcePart"/> 为 null
    /// 表示包根（_rels/.rels）。无法解析返回 null。</summary>
    public static string? Resolve(string? sourcePart, string target)
    {
        string t = target;
        int hash = t.IndexOf('#', StringComparison.Ordinal);
        if (hash >= 0)
        {
            t = t[..hash];
        }

        var segs = new List<string>();
        if (!t.StartsWith('/') && sourcePart is not null)
        {
            string[] baseSegs = sourcePart.Split('/');
            for (int i = 0; i < baseSegs.Length - 1; i++)
            {
                segs.Add(baseSegs[i]);
            }
        }

        foreach (string s in t.Split('/'))
        {
            if (s.Length == 0 || s == ".")
            {
                continue;
            }

            if (s == "..")
            {
                if (segs.Count == 0)
                {
                    return null;
                }

                segs.RemoveAt(segs.Count - 1);
                continue;
            }

            segs.Add(s);
        }

        string joined = string.Join('/', segs);
        return PercentDecode(joined);
    }

    public static string? PercentDecode(string s)
    {
        if (!s.Contains('%', StringComparison.Ordinal))
        {
            return s;
        }

        var bytes = new List<byte>(s.Length);
        Span<byte> tmp = stackalloc byte[4];
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '%')
            {
                if (i + 2 >= s.Length || !IsHex(s[i + 1]) || !IsHex(s[i + 2]))
                {
                    return null;
                }

                bytes.Add((byte)((Hex(s[i + 1]) << 4) | Hex(s[i + 2])));
                i += 2;
            }
            else
            {
                int n = Encoding.UTF8.GetBytes([c], tmp);
                for (int k = 0; k < n; k++)
                {
                    bytes.Add(tmp[k]);
                }
            }
        }

        try
        {
            return new UTF8Encoding(false, true).GetString(bytes.ToArray());
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static bool IsHex(char c) => c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F');

    private static int Hex(char c) => c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10;
}
