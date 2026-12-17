using System;
using System.Collections.Generic;
using System.IO;
using System.Xml;
using SlicerNet.Core.Mdl.Xml;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Mdl.ThreeMf;

internal sealed record ComponentRef(int ObjectId, AffineRaw Transform, string? Path);

/// <summary>构建项。</summary>
internal sealed record BuildItem(int ObjectId, AffineRaw Transform, string? Path, bool Printable, bool AutoDrop = true)
{
    /// <summary><c>item@printable</c> 原文（没有为 null）；风格 B 照原版 load_3mf 按 C atoi 读。</summary>
    public string? PrintableText { get; init; }
}

/// <summary>模型部件中的对象定义。</summary>
internal sealed class ObjectDef
{
    public required int Id { get; init; }

    public required string IdText { get; init; }

    public required string Type { get; init; }

    public required string Name { get; init; }

    public MeshSource? Mesh { get; set; }

    public List<ComponentRef>? Components { get; set; }

    /// <summary><c>object@pid</c> 照原版按整数前缀读出的值，缺省或读不出为 0（颜色组定耗材用）。</summary>
    public int Pid { get; init; }
}

/// <summary>一个模型部件的解析结果。</summary>
internal sealed class ModelPart
{
    public const string CoreNs = "http://schemas.microsoft.com/3dmanufacturing/core/2015/02";
    public const string ProductionNs = "http://schemas.microsoft.com/3dmanufacturing/production/2015/06";
    public const string MaterialNs = "http://schemas.microsoft.com/3dmanufacturing/material/2015/02";
    public const string LaNs = "http://schemas.bambulab.com/package/2021";
    public const string LbNs = "http://schemas.slic3r.org/3mf/2017/06";

    public required string Path { get; init; }

    public long NmPerUnit { get; set; } = 1_000_000;

    public List<ObjectDef> Objects { get; } = [];

    private readonly Dictionary<int, ObjectDef> byId = [];

    public void AddObject(ObjectDef o)
    {
        Objects.Add(o);
        byId[o.Id] = o;
    }

    public List<BuildItem> Items { get; } = [];

    public bool HasLa1 { get; set; }

    /// <summary>根元素下 <c>metadata name="Application"</c> 与 <c>name="OrcaSlicer"</c> 的文本（各取最后一个；没有为
    /// null）。原版据此判定是否本家工程与工程文件版本〔Snapmaker Orca 2.4.1 bbs_3mf.cpp 3827–3837；OrcaSlicer 2.5.2 bbs_3mf.cpp 4172–4188〕。</summary>
    public string? Application { get; set; }

    /// <summary>见 <see cref="Application"/>。</summary>
    public string? OrcaSlicerTag { get; set; }

    /// <summary>根元素下 <c>metadata name="orca_published"</c> 的文本（取最后一个；没有为 null）。为 "1" 时原版按本家工程对待物体〔OrcaSlicer 2.5.2 bbs_3mf.cpp 724–727、1287–1290、2141〕。</summary>
    public string? OrcaPublished { get; set; }

    public SlicerNet.Core.Mdl.Xml.XElem? Root { get; set; }

    public bool DeclaresLbNs { get; set; }

    /// <summary>根元素下 PrusaSlicer 版本元数据（<c>slic3rpe:Version3mf</c> 与三种涂色版本）（名，文本），按文档次序全部记下；风格 B 照原版 load_3mf 读〔Lix Format/3mf.cpp〕。</summary>
    public List<KeyValuePair<string, string>> Slic3rPeVersions { get; } = [];

    /// <summary>
    /// 颜色组：组 id → 组内最后一个 <c>m:color@color</c>（没有 color 的组不登记）。照原版按限定名 <c>m:colorgroup</c> / <c>m:color</c>
    /// 逐字识别、id 按整数前缀读〔Lix：bbs_3mf.cpp〕。
    /// </summary>
    public SortedDictionary<int, string> ColorGroups { get; } = [];

    public ObjectDef? Find(int id) => byId.TryGetValue(id, out ObjectDef? o) ? o : null;
}

/// <summary>读取模型部件：一遍读入轻量树（网格为扁平块），再在树上做语义检查。注释与处理指令不保留；元素间只含空白的文本不保留，无子元素的元素中的文本与混合内容按原文保留。</summary>
internal static class ModelPartReader
{
    internal sealed class Counter
    {
        public long Value { get; set; }

        public long Limit { get; set; } = 100_000;
    }

    public static ModelPart Read(Stream guarded, string path, bool isRoot, long maxChars, ImportReport report, ref long fileTriangles, ref long fileVertices, ref long fileComponents, Counter objects)
    {
        var nt = new NameTable();
        var part = new ModelPart { Path = path };
        using XmlReader r = XmlReaderFactory.Create(guarded, maxChars, nt);
        XElem root;
        var builder = new TreeBuilder(path, fileTriangles, fileVertices);
        try
        {
            r.MoveToContent();
            root = builder.Element(r);
        }
        catch (XmlException e)
        {
            throw XmlReaderFactory.Malformed(e, path);
        }

        fileTriangles = builder.Triangles;
        fileVertices = builder.Vertices;
        part.Root = root;
        Extract(root, part, isRoot, report, ref fileComponents, objects);
        return part;
    }

    private static ImportException Err(string code, string msg, string path) => new(code, msg, path);

    // —— 一遍建树 ——
    private sealed class TreeBuilder(string path, long triangles, long vertices)
    {
        public long Triangles { get; private set; } = triangles;

        public long Vertices { get; private set; } = vertices;

        public XElem Element(XmlReader r)
        {
            var e = new XElem(r.Prefix, r.LocalName, r.NamespaceURI, Attributes(r));
            if (r.IsEmptyElement)
            {
                return e;
            }

            bool isMeshBlock = e.Ns == ModelPart.CoreNs && (e.LocalName == "vertices" || e.LocalName == "triangles");
            if (isMeshBlock)
            {
                ReadMeshBlock(r, e);
                return e;
            }

            int depth = r.Depth;
            bool anyElement = false;
            bool anyNonWhite = false;
            while (r.Read() && r.Depth > depth)
            {
                switch (r.NodeType)
                {
                    case XmlNodeType.Element:
                        anyElement = true;
                        e.Children.Add(Element(r));
                        break;
                    case XmlNodeType.Text:
                    case XmlNodeType.CDATA:
                        anyNonWhite = true;
                        e.Children.Add(r.Value);
                        break;
                    case XmlNodeType.Whitespace:
                    case XmlNodeType.SignificantWhitespace:
                        e.Children.Add(r.Value);
                        break;
                }
            }

            if (anyElement && !anyNonWhite)
            {
                e.Children.RemoveAll(static c => c is string);
            }

            return e;
        }

        private static List<XAttr> Attributes(XmlReader r)
        {
            var list = new List<XAttr>(r.AttributeCount);
            if (r.MoveToFirstAttribute())
            {
                do
                {
                    list.Add(new XAttr(r.Prefix, r.LocalName, r.NamespaceURI, r.Value));
                }
                while (r.MoveToNextAttribute());
                r.MoveToElement();
            }

            return list;
        }

        // <vertices>/<triangles>：快速路径只存扁平数组与稀疏附加属性；遇到未识别元素、非空白文本、带子节点的
        // vertex/triangle 或前缀不一致时转入通用模式，把整块子节点按原样保存，数组照常填充。
        private void ReadMeshBlock(XmlReader r, XElem e)
        {
            bool vertices = e.LocalName == "vertices";
            string item = vertices ? "vertex" : "triangle";
            var coords = new GrowList<double>(1024);
            var idx = new GrowList<int>(1024);
            var known = new SparseAttributes();
            var extras = new SparseAttributes();
            string? childPrefix = null;
            List<object>? generic = null;
            // 通用模式回填用：快速路径下各元素的非数值属性按原次序。只有已知属性（p1 p2 p3 pid）的三角形另记于此；其余元素的非数值属性
            // 即附加属性（同序），回填时从 extras 取，不逐元素留表（大网格逐元素留表会把上千万个小对象留到块末，GC 很重）。
            var mixed = new SparseAttributes();
            int depth = r.Depth;
            while (r.Read() && r.Depth > depth)
            {
                if (r.NodeType is XmlNodeType.Text or XmlNodeType.CDATA)
                {
                    generic ??= Backfill(mixed, extras, item, childPrefix ?? e.Prefix);
                    generic.Add(r.Value);
                    continue;
                }

                if (r.NodeType != XmlNodeType.Element || r.Depth != depth + 1)
                {
                    continue;
                }

                bool isItem = r.NamespaceURI == ModelPart.CoreNs && r.LocalName == item;
                bool prefixDiffers = childPrefix is not null && r.Prefix != childPrefix;
                if (!isItem || !r.IsEmptyElement || prefixDiffers)
                {
                    generic ??= Backfill(mixed, extras, item, childPrefix ?? e.Prefix);
                    XElem g = Element(r);
                    generic.Add(g);
                    if (isItem)
                    {
                        Record(g.Attributes, vertices, coords, idx, known, extras);
                    }

                    continue;
                }

                childPrefix ??= r.Prefix;
                List<XAttr> attrs = AttributesOf(r);
                List<XAttr>? rest = Record(attrs, vertices, coords, idx, known, extras);
                if (generic is not null)
                {
                    generic.Add(new XElem(r.Prefix, r.LocalName, r.NamespaceURI, attrs));
                }
                else
                {
                    mixed.Add(rest);
                }
            }

            if (generic is not null && generic.TrueForAll(static c => c is not string s || string.IsNullOrWhiteSpace(s)))
            {
                generic.RemoveAll(static c => c is string);
            }

            if (vertices)
            {
                e.Children.Add(new XVertices(coords.ToArray(), extras, childPrefix ?? e.Prefix) { Generic = generic });
            }
            else
            {
                e.Children.Add(new XTriangles(idx.ToArray(), known, extras, childPrefix ?? e.Prefix) { Generic = generic });
            }
        }

        // 把快速路径已读的元素（前 mixed.Count 个）补成通用节点（数值属性在写出时由数组给出，此处只保留其余属性，按原次序）：
        // 带已知属性的三角形取 mixed 记下的表，其余取附加属性（与其余属性同序）。
        private static List<object> Backfill(SparseAttributes mixed, SparseAttributes extras, string item, string prefix)
        {
            var g = new List<object>(mixed.Count + 16);
            for (int i = 0; i < mixed.Count; i++)
            {
                var rest = new List<XAttr>(mixed.Of(i));
                if (rest.Count == 0)
                {
                    rest.AddRange(extras.Of(i));
                }

                g.Add(new XElem(prefix, item, ModelPart.CoreNs, rest) { NumericFromArrays = true });
            }

            return g;
        }

        private static List<XAttr> AttributesOf(XmlReader r)
        {
            var list = new List<XAttr>(r.AttributeCount);
            if (r.MoveToFirstAttribute())
            {
                do
                {
                    list.Add(new XAttr(r.Prefix, r.LocalName, r.NamespaceURI, r.Value));
                }
                while (r.MoveToNextAttribute());
                r.MoveToElement();
            }

            return list;
        }

        // 从一个 vertex / triangle 的属性取数值并登记已知与附加属性；带已知属性时返回非数值属性（原次序，通用模式回填用），否则 null
        // （此时非数值属性即附加属性）。
        private List<XAttr>? Record(List<XAttr> attrs, bool vertices, GrowList<double> coords, GrowList<int> idx, SparseAttributes known, SparseAttributes extras)
        {
            string? a = null, b = null, c = null;
            List<XAttr>? kn = null;
            List<XAttr>? extra = null;
            foreach (XAttr x in attrs)
            {
                bool core = x.Ns.Length == 0;
                string ln = x.LocalName;
                if (core && ln == (vertices ? "x" : "v1"))
                {
                    a = x.Value;
                }
                else if (core && ln == (vertices ? "y" : "v2"))
                {
                    b = x.Value;
                }
                else if (core && ln == (vertices ? "z" : "v3"))
                {
                    c = x.Value;
                }
                else if (!vertices && core && (ln == "p1" || ln == "p2" || ln == "p3" || ln == "pid"))
                {
                    (kn ??= []).Add(x);
                }
                else
                {
                    (extra ??= []).Add(x);
                }
            }

            if (vertices)
            {
                if (++Vertices >= int.MaxValue)
                {
                    throw Err(MdlCodes.LimitCount, "vertex count limit reached", path);
                }

                coords.Add(StNumber.Parse(a ?? throw Err(MdlCodes.NumSyntax, "missing attribute x", path), path, "vertex x"));
                coords.Add(StNumber.Parse(b ?? throw Err(MdlCodes.NumSyntax, "missing attribute y", path), path, "vertex y"));
                coords.Add(StNumber.Parse(c ?? throw Err(MdlCodes.NumSyntax, "missing attribute z", path), path, "vertex z"));
            }
            else
            {
                if (++Triangles >= int.MaxValue)
                {
                    throw Err(MdlCodes.LimitCount, "triangle count limit reached", path);
                }

                idx.Add(Index(a, "v1"));
                idx.Add(Index(b, "v2"));
                idx.Add(Index(c, "v3"));
                if (kn is not null)
                {
                    SlicerNet.Core.Collections.StableSort.Sort(kn, System.Collections.Generic.Comparer<XAttr>.Create(static (x, y) => KnownOrder(x.LocalName).CompareTo(KnownOrder(y.LocalName))));
                }

                known.Add(kn);
            }

            extras.Add(extra);
            if (kn is null)
            {
                return null;
            }

            var rest = new List<XAttr>(attrs.Count);
            foreach (XAttr x in attrs)
            {
                if (kn.Contains(x) || (extra is not null && extra.Contains(x)))
                {
                    rest.Add(x);
                }
            }

            return rest;
        }

        private static int KnownOrder(string n) => n switch { "p1" => 0, "p2" => 1, "p3" => 2, _ => 3 };

        private int Index(string? s, string name)
        {
            if (s is null)
            {
                throw Err(MdlCodes.Index, $"missing attribute {name}", path);
            }

            if (!StNumber.TryParseIndex(s, out int v, out bool overflow))
            {
                throw Err(overflow ? MdlCodes.Index : MdlCodes.NumSyntax, $"{name} is not a valid index", path);
            }

            return v;
        }
    }

    // —— 树上的语义检查与抽取 ——
    private static void Extract(XElem root, ModelPart part, bool isRoot, ImportReport report, ref long fileComponents, Counter objects)
    {
        if (root.LocalName != "model" || root.Ns != ModelPart.CoreNs)
        {
            throw Err(MdlCodes.ObjectStructure, "root element is not a 3MF core model", part.Path);
        }

        // 认不得的单位照原版按毫米〔Lix：bbs_3mf.cpp bbs_get_unit_factor〕。
        part.NmPerUnit = root.Attr("unit") switch
        {
            "micron" => 1_000,
            "centimeter" => 10_000_000,
            "inch" => 25_400_000,
            "foot" => 304_800_000,
            "meter" => 1_000_000_000,
            _ => 1_000_000,
        };

        var prefixes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (XAttr a in root.Attributes)
        {
            if (a.IsNamespaceDeclaration)
            {
                prefixes[a.Prefix.Length == 0 ? string.Empty : a.LocalName] = a.Value;
                if (a.Value == ModelPart.LbNs)
                {
                    part.DeclaresLbNs = true;
                }
            }
        }

        // requiredextensions 照原版不查；不认得的扩展元素原样保留、不参与切片。

        foreach (XElem c in root.Elements())
        {
            if (c.Ns != ModelPart.CoreNs)
            {
                continue;
            }

            switch (c.LocalName)
            {
                case "metadata":
                    CheckLa1(c, prefixes, part);
                    switch (c.Attr("name"))
                    {
                        case "Application":
                            part.Application = TextOf(c);
                            break;
                        case "OrcaSlicer":
                            part.OrcaSlicerTag = TextOf(c);
                            break;
                        case "orca_published":
                            part.OrcaPublished = TextOf(c);
                            break;
                        case "slic3rpe:Version3mf":
                        case "slic3rpe:FdmSupportsPaintingVersion":
                        case "slic3rpe:SeamPaintingVersion":
                        case "slic3rpe:MmPaintingVersion":
                            part.Slic3rPeVersions.Add(new(c.Attr("name")!, TextOf(c)));
                            break;
                    }

                    break;
                case "resources":
                    foreach (XElem o in c.Elements())
                    {
                        if (o.QualifiedName == "m:colorgroup")
                        {
                            int group = LixInt(o.Attr("id"));
                            foreach (XElem k in o.Elements())
                            {
                                if (k.QualifiedName == "m:color")
                                {
                                    part.ColorGroups[group] = k.Attr("color") ?? string.Empty;
                                }
                            }
                        }
                        else if (o.Ns == ModelPart.CoreNs && o.LocalName == "object")
                        {
                            if (++objects.Value > objects.Limit)
                            {
                                throw Err(MdlCodes.LimitObjects, $"object count exceeds {objects.Limit}", part.Path);
                            }

                            part.AddObject(ReadObject(o, part, isRoot, report, ref fileComponents));
                        }
                    }

                    break;
                case "build":
                    if (isRoot)
                    {
                        foreach (XElem it in c.Elements())
                        {
                            if (it.Ns == ModelPart.CoreNs && it.LocalName == "item")
                            {
                                if (part.Items.Count >= 100_000)
                                {
                                    throw Err(MdlCodes.LimitItems, "build item count exceeds 100000", part.Path);
                                }

                                string? printable = it.Attr("printable");
                                part.Items.Add(new BuildItem(ObjectRef(it, part.Path), Transform(it, part.Path), it.Attr("path", ModelPart.ProductionNs), printable is null || printable == "1" || printable == "true", AutoDropOf(it.Attr("auto_drop")))
                                {
                                    PrintableText = printable,
                                });
                            }
                        }
                    }

                    break;
            }
        }
    }

    private static string TextOf(XElem e)
    {
        var sb = new System.Text.StringBuilder();
        foreach (object c in e.Children)
        {
            if (c is string s)
            {
                sb.Append(s);
            }
        }

        return sb.ToString();
    }

    // LA-1：metadata@name 形如"前缀:本地名"时按根元素声明解析前缀；前缀未声明时按字面串比较。
    private static void CheckLa1(XElem m, Dictionary<string, string> prefixes, ModelPart part)
    {
        string? name = m.Attr("name");
        if (name is null)
        {
            return;
        }

        int colon = name.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0 || !name.AsSpan(colon + 1).SequenceEqual("3mfVersion"))
        {
            return;
        }

        string prefix = name[..colon];
        if (prefixes.TryGetValue(prefix, out string? uri))
        {
            if (uri == ModelPart.LaNs)
            {
                part.HasLa1 = true;
            }
        }
        else if (name == "BambuStudio:3mfVersion")
        {
            part.HasLa1 = true;
        }
    }

    /// <summary>原版的整数属性读法：可选正负号加十进制数字前缀，缺省、读不出或越界为 0〔Lix：bbs_3mf.cpp，qi::int_〕。</summary>
    internal static int LixInt(string? text)
    {
        if (text is null)
        {
            return 0;
        }

        int i = 0;
        bool negative = false;
        if (i < text.Length && text[i] is '+' or '-')
        {
            negative = text[i] == '-';
            i++;
        }

        long v = 0;
        int start = i;
        for (; i < text.Length && text[i] is >= '0' and <= '9'; i++)
        {
            v = v * 10 + (text[i] - '0');
            if (v > (long)int.MaxValue + 1)
            {
                return 0;
            }
        }

        if (i == start)
        {
            return 0;
        }

        v = negative ? -v : v;
        return v is < int.MinValue or > int.MaxValue ? 0 : (int)v;
    }

    private static ObjectDef ReadObject(XElem o, ModelPart part, bool isRoot, ImportReport report, ref long fileComponents)
    {
        string idText = o.Attr("id") ?? throw Err(MdlCodes.ObjectStructure, "object without id", part.Path);
        if (!StNumber.TryParseIndex(idText, out int id, out _) || id == 0)
        {
            throw Err(MdlCodes.ObjectStructure, "object id is not a positive integer", part.Path);
        }

        if (part.Find(id) is not null)
        {
            throw Err(MdlCodes.ObjectStructure, "duplicate object id", part.Path);
        }

        // 对象类型照原版只认空、model、other，其余（support、solidsupport、surface 等）读入失败〔Lix：bbs_3mf.cpp "Found invalid object"，子模型同〕。
        string type = o.Attr("type") ?? "model";
        if (type is not ("" or "model" or "other"))
        {
            throw Err(MdlCodes.ObjectStructure, "object type is not model or other", part.Path);
        }

        var obj = new ObjectDef { Id = id, IdText = idText, Type = type, Name = o.Attr("name") ?? string.Empty, Pid = LixInt(o.Attr("pid")) };
        foreach (XElem c in o.Elements())
        {
            if (c.Ns != ModelPart.CoreNs || (c.LocalName != "mesh" && c.LocalName != "components"))
            {
                continue;
            }

            if (obj.Mesh is not null || obj.Components is not null)
            {
                throw Err(MdlCodes.ObjectStructure, "object has both mesh and components, or two of them", part.Path);
            }

            if (c.LocalName == "mesh")
            {
                obj.Mesh = MeshOf(c, part, idText, report);
            }
            else
            {
                obj.Components = [];
                foreach (XElem k in c.Elements())
                {
                    if (k.Ns != ModelPart.CoreNs || k.LocalName != "component")
                    {
                        continue;
                    }

                    if (++fileComponents >= int.MaxValue)
                    {
                        throw Err(MdlCodes.LimitCount, "component count limit reached", part.Path);
                    }

                    string? ppath = k.Attr("path", ModelPart.ProductionNs);
                    if (ppath is not null && !isRoot)
                    {
                        throw Err(MdlCodes.PPath, "p:path on a component outside the root model", part.Path);
                    }

                    obj.Components.Add(new ComponentRef(ObjectRef(k, part.Path), Transform(k, part.Path), ppath));
                }
            }
        }

        if (obj.Mesh is null && obj.Components is null)
        {
            throw Err(MdlCodes.ObjectStructure, "object has neither mesh nor components", part.Path);
        }

        return obj;
    }

    private static MeshSource MeshOf(XElem mesh, ModelPart part, string idText, ImportReport report)
    {
        double[] c = [];
        int[] t = [];
        XTriangles? triangles = null;
        foreach (XElem b in mesh.Elements())
        {
            foreach (object x in b.Children)
            {
                if (x is XVertices v)
                {
                    c = v.Coordinates;
                }
                else if (x is XTriangles tr)
                {
                    t = tr.Indices;
                    triangles = tr;
                }
            }
        }

        int vc = c.Length / 3;
        for (int i = 0; i < t.Length; i += 3)
        {
            if (t[i] >= vc || t[i + 1] >= vc || t[i + 2] >= vc)
            {
                throw Err(MdlCodes.Index, "triangle vertex index out of range", part.Path);
            }

            if (t[i] == t[i + 1] || t[i + 1] == t[i + 2] || t[i] == t[i + 2])
            {
                report.Warn(MdlCodes.Warn3mfDegenerate, part.Path);
            }
        }

        return new MeshSource(c, t, part.NmPerUnit, part.Path, idText) { TranslationInMm = true, PaintColor = PaintColorOf(triangles, part.Path, report), OtherPaint = OtherPaintOf(triangles), PrusaPaint = PrusaPaintOf(triangles) };
    }

    /// <summary>三角形的 <c>paint_color</c>（无前缀属性）：空串不算涂色；不能完整解码的串按未涂处理并记 <c>W-3MF-PAINT-MALFORMED</c>（原版丢弃该三角形的涂色〔Model.cpp〕）。</summary>
    private static string?[]? PaintColorOf(XTriangles? triangles, string path, ImportReport report)
    {
        if (triangles is null || !triangles.Extras.Any)
        {
            return null;
        }

        bool named = false;
        foreach ((string p, string l, string ns) in triangles.Extras.Names)
        {
            named |= p.Length == 0 && ns.Length == 0 && l == "paint_color";
        }

        if (!named)
        {
            return null;
        }

        var paint = new string?[triangles.Indices.Length / 3];
        int malformed = 0;
        bool any = false;
        for (int i = 0; i < paint.Length && i < triangles.Extras.Count; i++)
        {
            foreach (XAttr a in triangles.Extras.Of(i))
            {
                if (a.Prefix.Length == 0 && a.Ns.Length == 0 && a.LocalName == "paint_color" && a.Value.Length > 0)
                {
                    if (PaintTree.IsValid(a.Value))
                    {
                        paint[i] = a.Value;
                        any = true;
                    }
                    else
                    {
                        malformed++;
                    }
                }
            }
        }

        report.Warn(MdlCodes.Warn3mfPaintMalformed, path, malformed);
        return any ? paint : null;
    }

    /// <summary>
    /// 支撑、接缝、绒毛涂色串〔Lix bbs_3mf.cpp 的属性名；读入时 paint_fuzzy_skin 优先于旧名 paint_fuzzy〕：原样保留可解码的非空串，坏串按未涂处理。
    /// PrusaSlicer 格式的 <c>slic3rpe:custom_supports</c> / <c>slic3rpe:custom_seam</c> / <c>slic3rpe:mmu_segmentation</c>（原版 load_3mf 读作支撑、接缝、多色涂色
    /// 〔Lix 3mf.cpp〕）记作 <c>paint_supports</c> / <c>paint_seam</c> / <c>mmu_segmentation</c>，同一三角形上 bbs 名优先。
    /// </summary>
    private static SortedDictionary<string, string?[]>? OtherPaintOf(XTriangles? triangles)
    {
        return PaintOf(triangles, prusaOnly: false);
    }

    /// <summary>
    /// 风格 B 用的涂色：原版 load_3mf 只认 <c>slic3rpe:</c> 前缀的 <c>custom_supports</c>、<c>custom_seam</c>、<c>mmu_segmentation</c>、<c>fuzzy_skin</c>
    /// 〔Lix 3mf.cpp〕，记作 <c>paint_supports</c>、<c>paint_seam</c>、<c>mmu_segmentation</c>、<c>paint_fuzzy_skin</c>；无前缀名不读。
    /// </summary>
    private static SortedDictionary<string, string?[]>? PrusaPaintOf(XTriangles? triangles)
    {
        return PaintOf(triangles, prusaOnly: true);
    }

    private static SortedDictionary<string, string?[]>? PaintOf(XTriangles? triangles, bool prusaOnly)
    {
        if (triangles is null || !triangles.Extras.Any)
        {
            return null;
        }

        SortedDictionary<string, string?[]>? result = null;
        int count = triangles.Indices.Length / 3;
        for (int i = 0; i < count && i < triangles.Extras.Count; i++)
        {
            foreach (XAttr a in triangles.Extras.Of(i))
            {
                bool plain = a.Prefix.Length == 0 && a.Ns.Length == 0;
                bool prusa = a.Prefix == "slic3rpe" || a.Ns == ModelPart.LbNs;
                if ((!plain && !prusa) || (prusaOnly && a.Prefix != "slic3rpe") || a.Value.Length == 0 || !PaintTree.IsValid(a.Value))
                {
                    continue;
                }

                string? key = (plain, a.LocalName) switch
                {
                    (true, "paint_supports") or (false, "custom_supports") => "paint_supports",
                    (true, "paint_seam") or (false, "custom_seam") => "paint_seam",
                    (true, "paint_fuzzy_skin" or "paint_fuzzy") => "paint_fuzzy_skin",
                    (false, "mmu_segmentation") => "mmu_segmentation",
                    (false, "fuzzy_skin") when prusaOnly => "paint_fuzzy_skin",
                    _ => null,
                };
                if (key is null)
                {
                    continue;
                }

                result ??= new SortedDictionary<string, string?[]>(StringComparer.Ordinal);
                if (!result.TryGetValue(key, out string?[]? arr))
                {
                    arr = new string?[count];
                    result[key] = arr;
                }

                // 同一三角形上：paint_fuzzy_skin 胜旧名 paint_fuzzy，bbs 名胜 slic3rpe 名。
                if (arr[i] is null || (plain && a.LocalName != "paint_fuzzy"))
                {
                    arr[i] = a.Value;
                }
            }
        }

        return result;
    }

    private static bool AutoDropOf(string? text)
    {
        if (text is null)
        {
            return true;
        }

        ReadOnlySpan<char> s = text.AsSpan().TrimStart(" \t\n\r\f\v");
        int i = 0;
        if (i < s.Length && (s[i] == '+' || s[i] == '-'))
        {
            i++;
        }

        for (; i < s.Length && s[i] is >= '0' and <= '9'; i++)
        {
            if (s[i] != '0')
            {
                return true;
            }
        }

        return false;
    }

    private static int ObjectRef(XElem e, string path)
    {
        string s = e.Attr("objectid") ?? throw Err(MdlCodes.Ref, "missing objectid", path);
        if (!StNumber.TryParseIndex(s, out int id, out _) || id == 0)
        {
            throw Err(MdlCodes.Ref, "objectid is not a positive integer", path);
        }

        return id;
    }

    internal static AffineRaw Transform(XElem e, string path)
    {
        string? t = e.Attr("transform");
        if (t is null)
        {
            return AffineRaw.Identity;
        }

        Span<double> m = stackalloc double[12];
        int n = 0;
        foreach (Range rg in t.AsSpan().SplitAny(" \t\r\n"))
        {
            ReadOnlySpan<char> tok = t.AsSpan()[rg];
            if (tok.Length == 0)
            {
                continue;
            }

            if (n == 12)
            {
                throw Err(MdlCodes.Matrix, "transform does not have 12 numbers", path);
            }

            m[n++] = StNumber.Parse(tok, path, "transform");
        }

        if (n != 12)
        {
            throw Err(MdlCodes.Matrix, "transform does not have 12 numbers", path);
        }

        return AffineRaw.FromSpan(m);
    }

    /// <summary>增长数组（容量翻倍）。</summary>
    private sealed class GrowList<T>(int capacity)
    {
        private T[] items = new T[capacity];
        private int count;

        public void Add(T v)
        {
            if (count == items.Length)
            {
                Array.Resize(ref items, items.Length * 2);
            }

            items[count++] = v;
        }

        public T[] ToArray() => items.AsSpan(0, count).ToArray();
    }
}
