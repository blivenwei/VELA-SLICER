using System.Collections.Generic;

namespace SlicerNet.Core.Mdl.Xml;

public sealed record XAttr(string Prefix, string LocalName, string Ns, string Value)
{
    public const string XmlnsNs = "http://www.w3.org/2000/xmlns/";

    public bool IsNamespaceDeclaration => Ns == XmlnsNs;

    public string QualifiedName => Prefix.Length == 0 ? LocalName : Prefix + ":" + LocalName;
}

/// <summary>模型部件的轻量树。子节点为 <see cref="XElem"/>、文本 <see cref="string"/>，或网格的扁平块 <see cref="XVertices"/> / <see
/// cref="XTriangles"/>（大网格不逐元素建对象）。</summary>
public sealed class XElem
{
    public XElem(string prefix, string localName, string ns, List<XAttr> attributes)
    {
        Prefix = prefix;
        LocalName = localName;
        Ns = ns;
        Attributes = attributes;
    }

    public string Prefix { get; }

    public string LocalName { get; }

    public string Ns { get; }

    public List<XAttr> Attributes { get; }

    public List<object> Children { get; } = [];

    public string QualifiedName => Prefix.Length == 0 ? LocalName : Prefix + ":" + LocalName;

    public bool NumericFromArrays { get; init; }

    public string? Attr(string localName, string ns = "")
    {
        foreach (XAttr a in Attributes)
        {
            if (a.LocalName == localName && a.Ns == ns)
            {
                return a.Value;
            }
        }

        return null;
    }

    public IEnumerable<XElem> Elements()
    {
        foreach (object c in Children)
        {
            if (c is XElem e)
            {
                yield return e;
            }
        }
    }
}

/// <summary>逐元素的附加属性（顶点或三角形上除已知属性之外的属性，按原顺序）：名字表 + 值表（去重）+ 每元素区间。</summary>
public sealed class SparseAttributes
{
    private readonly List<(string Prefix, string Local, string Ns)> names = [];
    private readonly List<string> values = [];
    private readonly Dictionary<string, int> valueIndex = new(System.StringComparer.Ordinal);
    private readonly List<int> pairs = [];
    private readonly List<int> starts = [0];

    public int Count => starts.Count - 1;

    public bool Any => pairs.Count > 0;

    /// <summary>出现过的属性名（前缀、本地名、命名空间），按首次出现的顺序，不重复。</summary>
    internal IReadOnlyList<(string Prefix, string Local, string Ns)> Names => names;

    /// <summary>为下一个元素追加属性（可以为空）。</summary>
    public void Add(List<XAttr>? extras)
    {
        if (extras is not null)
        {
            foreach (XAttr a in extras)
            {
                int ni = names.IndexOf((a.Prefix, a.LocalName, a.Ns));
                if (ni < 0)
                {
                    names.Add((a.Prefix, a.LocalName, a.Ns));
                    ni = names.Count - 1;
                }

                if (!valueIndex.TryGetValue(a.Value, out int vi))
                {
                    vi = values.Count;
                    values.Add(a.Value);
                    valueIndex[a.Value] = vi;
                }

                pairs.Add(ni);
                pairs.Add(vi);
            }
        }

        starts.Add(pairs.Count);
    }

    /// <summary>第 i 个元素的附加属性。</summary>
    public IEnumerable<XAttr> Of(int i)
    {
        for (int p = starts[i]; p < starts[i + 1]; p += 2)
        {
            (string prefix, string local, string ns) = names[pairs[p]];
            yield return new XAttr(prefix, local, ns, values[pairs[p + 1]]);
        }
    }
}

public sealed class XVertices(double[] coordinates, SparseAttributes extras, string vertexPrefix)
{
    public double[] Coordinates { get; } = coordinates;

    public SparseAttributes Extras { get; } = extras;

    public string VertexPrefix { get; } = vertexPrefix;

    /// <summary>通用模式：整块子节点按原样保存；为 null 时为快速路径。</summary>
    public List<object>? Generic { get; init; }
}

public sealed class XTriangles(int[] indices, SparseAttributes known, SparseAttributes extras, string trianglePrefix)
{
    public int[] Indices { get; } = indices;

    /// <summary>p1、p2、p3、pid（存在时按此顺序）。</summary>
    public SparseAttributes Known { get; } = known;

    public SparseAttributes Extras { get; } = extras;

    public string TrianglePrefix { get; } = trianglePrefix;

    /// <summary>通用模式：整块子节点按原样保存；为 null 时为快速路径。</summary>
    public List<object>? Generic { get; init; }
}
