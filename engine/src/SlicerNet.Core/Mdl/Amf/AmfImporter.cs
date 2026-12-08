using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Mdl.Wavefront;
using SlicerNet.Core.Mdl.ThreeMf;
using SlicerNet.Core.Mdl.Xml;
using SlicerNet.Core.Mdl.Zip;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Mdl.Amf;

/// <summary>
/// AMF 读取与场景组装，照原版行为〔Lix：AMF.cpp〕自写：每个 <c>volume</c> 一个可打印零件，网格只含被引用的顶点、有向体积为负时翻转；
/// constellation 中同一物体第 2 个起的实例复制为新物体（每物体至多 1 个实例）。与原版的偏离：严格数值文法、换算单位、重复 id / 空物体 / 非正缩放报错。导入要么完整成功，要么失败。
/// </summary>
internal static class AmfImporter
{
    private const int MaxInstances = 100_000;

    public static Scene ImportPlain(IPackageSource source, ImportOptions options)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(options);
        if (source.Length > options.Zip.ModelPartBytes)
        {
            throw new ImportException(MdlCodes.LimitModelSize, string.Create(CultureInfo.InvariantCulture, $"AMF document size limit {options.Zip.ModelPartBytes} bytes exceeded: the file has {source.Length} bytes"));
        }

        var report = new ImportReport();
        using var guarded = new XmlGuardStream(new SourceStream(source), string.Empty, options.Xml);
        return new Parser(options, report, string.Empty).Run(guarded, Math.Max(1, options.Zip.ModelPartBytes), SourceFormat.Amf);
    }

    /// <summary>压缩 AMF：中央目录序第一个名字以 <c>.amf</c> 结尾的条目〔Lix：AMF.cpp〕。条目先完整解压校验一次（CRC、上限、压缩比），再以同样的上限流式解析。</summary>
    public static Scene ImportZip(IPackageSource source, ZipDirectory directory, ZipEntry entry, ImportOptions options)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(options);
        var report = new ImportReport();
        foreach (string w in directory.Warnings)
        {
            report.Warn(w, string.Empty);
        }

        ZipEntryStream.Verify(source, entry, options.Zip, 0, isModelPart: true);
        using var guarded = new XmlGuardStream(new ZipEntryStream(source, entry, options.Zip, 0, isModelPart: true), entry.Name, options.Xml);
        return new Parser(options, report, entry.Name).Run(guarded, Math.Max(1, options.Zip.ModelPartBytes), SourceFormat.AmfZip);
    }

    /// <summary>按 AMF 单位列表求 K（偏离原版：原版 CLI 不换算）。缺省 millimeter；其他值 → <c>E-AMF-UNIT</c>。</summary>
    internal static long UnitNm(string? unit, string partPath) => unit switch
    {
        null or "millimeter" => 1_000_000,
        "inch" => 25_400_000,
        "feet" => 304_800_000,
        "meter" => 1_000_000_000,
        "micrometer" => 1_000,
        _ => throw new ImportException(MdlCodes.AmfUnit, "unsupported AMF unit", partPath),
    };

    /// <summary>实例矩阵（〔Lix〕Geometry.cpp、AMF.cpp）：A = T(delta) · Rz · Ry · Rx · diag(s ⊙ sign(m))，角度为弧度，binary64；转为 ST_Matrix3D
    /// 行向量约定（m_ij = a_ji，平移在第 4 行，文件单位）。</summary>
    internal static AffineRaw InstanceMatrix(double tx, double ty, double tz, double rx, double ry, double rz, double sx, double sy, double sz)
    {
        double ca = Math.Cos(rx), sa = Math.Sin(rx);
        double cb = Math.Cos(ry), sb = Math.Sin(ry);
        double cc = Math.Cos(rz), sc = Math.Sin(rz);

        // R = Rz · Ry · Rx（列向量约定，先绕 x、再 y、再 z）。
        double r00 = cc * cb, r01 = (cc * sb * sa) - (sc * ca), r02 = (cc * sb * ca) + (sc * sa);
        double r10 = sc * cb, r11 = (sc * sb * sa) + (cc * ca), r12 = (sc * sb * ca) - (cc * sa);
        double r20 = -sb, r21 = cb * sa, r22 = cb * ca;

        // L = R · diag(sx, sy, sz)：第 j 列乘 s_j。M = Lᵀ。
        return new AffineRaw(
            r00 * sx, r10 * sx, r20 * sx,
            r01 * sy, r11 * sy, r21 * sy,
            r02 * sz, r12 * sz, r22 * sz,
            tx, ty, tz);
    }

    private enum Node
    {
        Unknown,
        Amf,
        Material,
        Object,
        Mesh,
        Vertices,
        Vertex,
        Coordinates,
        CoordX,
        CoordY,
        CoordZ,
        Volume,
        Triangle,
        V1,
        V2,
        V3,
        Constellation,
        Instance,
        DeltaX,
        DeltaY,
        DeltaZ,
        Rx,
        Ry,
        Rz,
        Scale,
        ScaleX,
        ScaleY,
        ScaleZ,
        MirrorX,
        MirrorY,
        MirrorZ,
        Printable,
        Metadata,
    }

    /// <summary>constellation 的一个实例（〔Lix〕AMF.cpp）：各分量是否设过与取值；只给 printable 不算"设过"。</summary>
    private sealed class InstanceData
    {
        public readonly double[] Value = [0, 0, 0, 0, 0, 0, 1, 1, 1, 1, 1, 1]; // delta x y z, r x y z, scale x y z, mirror x y z
        public bool AnythingSet;
        public bool Printable = true;
    }

    private sealed class ObjectData(string id, string name, List<Part> parts, long triangles)
    {
        public string Id { get; } = id;

        public string Name { get; set; } = name;

        public List<Part> Parts { get; } = parts;

        public long Triangles { get; } = triangles;

        public Instance? Instance { get; set; }
    }

    /// <summary>逐元素状态机（拉取式 XmlReader，流式；内存只随网格规模增长）。</summary>
    private sealed class Parser(ImportOptions options, ImportReport report, string partPath)
    {
        private readonly List<Node> path = [];
        private readonly StringBuilder text = new();
        private readonly char[] chunk = new char[16 * 1024];
        private readonly long maxText = options.Xml.MaxAttributeLength;
        private readonly long maxVertices = Math.Min(int.MaxValue / 3, 3 * options.MaxTriangles);
        private readonly List<ObjectData> objects = [];
        private readonly HashSet<string> objectIds = new(StringComparer.Ordinal);

        /// <summary>物体 id 的长度上限（字符）：id 会进每个零件的配置作用域与诊断，过长时代价按"长度 × 零件数"放大。</summary>
        private const int MaxObjectIdLength = 1024;

        private bool objectHasMesh;

        /// <summary>当前 mesh 是否已有 vertices 块（X-17：一个 mesh 只许一个）。</summary>
        private bool meshHasVertices;
        private readonly Dictionary<string, List<InstanceData>> constellation = new(StringComparer.Ordinal);
        private readonly List<string> constellationOrder = [];
        private long nmPerUnit = 1_000_000;
        private IXmlLineInfo? lineInfo;

        // 当前物体。
        private string? objectId;
        private string objectName = string.Empty;
        private List<double> vertices = [];
        private List<Part> parts = [];
        private long objectTriangles;

        // 当前体积。
        private List<int> volumeTriangles = [];
        private string volumeName = string.Empty;

        // 当前顶点 / 三角形 / 实例 / metadata。
        private readonly double[] vertex = new double[3];
        private int vertexSet;
        private readonly int[] triangle = new int[3];
        private int triangleSet;
        private InstanceData? instance;
        private string? metadataType;

        private long fileVertices;
        private long fileTriangles;
        private long totalParts;
        private int instanceCount;
        private long ignored;
        private long dangling;

        public Scene Run(Stream guarded, long maxChars, SourceFormat format)
        {
            using XmlReader r = XmlReaderFactory.Create(guarded, maxChars, new NameTable());
            lineInfo = r as IXmlLineInfo;
            try
            {
                while (r.Read())
                {
                    switch (r.NodeType)
                    {
                        case XmlNodeType.Element:
                            bool empty = r.IsEmptyElement;
                            Start(r);
                            if (empty)
                            {
                                End();
                            }

                            break;
                        case XmlNodeType.EndElement:
                            End();
                            break;
                        case XmlNodeType.Text:
                        case XmlNodeType.CDATA:
                        case XmlNodeType.Whitespace:
                        case XmlNodeType.SignificantWhitespace:
                            if (path.Count > 0 && IsValue(path[^1]))
                            {
                                AppendText(r);
                            }

                            break;
                        default:
                            break;
                    }
                }
            }
            catch (XmlException e)
            {
                throw XmlReaderFactory.Malformed(e, partPath);
            }

            return Build(format);
        }

        private static bool IsValue(Node n) => n is Node.CoordX or Node.CoordY or Node.CoordZ or Node.V1 or Node.V2 or Node.V3 or Node.Metadata
            or (>= Node.DeltaX and <= Node.Printable);

        private void AppendText(XmlReader r)
        {
            if (r.CanReadValueChunk)
            {
                int n;
                while ((n = r.ReadValueChunk(chunk, 0, chunk.Length)) > 0)
                {
                    Append(chunk.AsSpan(0, n));
                }
            }
            else
            {
                Append(r.Value);
            }
        }

        private void Append(ReadOnlySpan<char> s)
        {
            if (text.Length + (long)s.Length > maxText)
            {
                throw new ImportException(MdlCodes.LimitAttrLen, string.Create(CultureInfo.InvariantCulture, $"AMF element text exceeds {maxText} characters{Where()}"), partPath);
            }

            text.Append(s);
        }

        // ---- 开始元素：照原版按深度判定节点种类（〔Lix〕AMF.cpp）----
        private void Start(XmlReader r)
        {
            int depth = path.Count;
            string name = r.LocalName;

            // 数值元素（坐标、三角形下标、实例变换）里不允许子元素：原版忽略子元素并拼接外层文本，结果会静默变成另一个数。
            if (depth > 0 && IsValue(path[^1]) && path[^1] != Node.Metadata)
            {
                throw Struct("element <" + name + "> inside a value element");
            }

            if (name is "material" or "color" or "texture" or "texmap" or "composite" or "normal")
            {
                ignored++; // 材料、颜色、贴图、法向：W-AMF-IGNORED
            }

            Node node = Node.Unknown;
            switch (depth)
            {
                case 0:
                    if (name != "amf")
                    {
                        throw new ImportException(MdlCodes.FmtUnknown, "XML root element is not amf (S-MDL-001 3.1.1 step 2)", partPath);
                    }

                    nmPerUnit = UnitNm(r.GetAttribute("unit"), partPath);
                    node = Node.Amf;
                    break;
                case 1:
                    if (name == "material")
                    {
                        node = Node.Material;
                    }
                    else if (name == "object")
                    {
                        string id = r.GetAttribute("id") ?? throw Struct("object without id");
                        if (id.Length > MaxObjectIdLength)
                        {
                            throw Struct("object id longer than " + MaxObjectIdLength.ToString(CultureInfo.InvariantCulture) + " characters"); // X-16
                        }

                        if (!objectIds.Add(id))
                        {
                            throw Struct("duplicate object id");
                        }

                        if (objects.Count >= options.MaxObjects)
                        {
                            throw new ImportException(MdlCodes.LimitObjects, string.Create(CultureInfo.InvariantCulture, $"object count limit {options.MaxObjects} exceeded"), partPath);
                        }

                        objectId = id;
                        objectName = string.Empty;
                        vertices = [];
                        parts = [];
                        objectTriangles = 0;
                        objectHasMesh = false;
                        node = Node.Object;
                    }
                    else if (name == "constellation")
                    {
                        node = Node.Constellation;
                    }

                    break;
                case 2:
                    if (name == "metadata" && path[1] == Node.Object)
                    {
                        metadataType = r.GetAttribute("type") ?? throw Struct("object metadata without type");
                        node = Node.Metadata;
                    }
                    else if (name == "mesh" && path[1] == Node.Object)
                    {
                        // 原版第二个 mesh 的顶点续接在物体顶点表之后，三角形下标却仍从 0 数，几何静默错位（AMF 标准每物体一个 mesh）：报错。
                        if (objectHasMesh)
                        {
                            throw Struct("second mesh in one object");
                        }

                        objectHasMesh = true;
                        meshHasVertices = false;
                        node = Node.Mesh;
                    }
                    else if (name == "instance")
                    {
                        if (path[1] != Node.Constellation)
                        {
                            throw Struct("instance outside constellation");
                        }

                        string id = r.GetAttribute("objectid") ?? throw Struct("instance without objectid");
                        if (++instanceCount > MaxInstances)
                        {
                            throw new ImportException(MdlCodes.LimitItems, string.Create(CultureInfo.InvariantCulture, $"constellation instance count exceeds {MaxInstances}"), partPath);
                        }

                        if (!constellation.TryGetValue(id, out List<InstanceData>? list))
                        {
                            list = [];
                            constellation.Add(id, list);
                            constellationOrder.Add(id);
                        }

                        instance = new InstanceData();
                        list.Add(instance);
                        node = Node.Instance;
                    }

                    break;
                case 3:
                    if (path[2] == Node.Mesh)
                    {
                        if (name == "vertices")
                        {
                            // 同一 mesh 第二个 vertices 块：顶点续接、下标仍从 0 数，几何静默错位（X-17 同理）。
                            if (meshHasVertices)
                            {
                                throw Struct("second vertices block in one mesh");
                            }

                            meshHasVertices = true;
                            node = Node.Vertices;
                        }
                        else if (name == "volume")
                        {
                            if (r.GetAttribute("materialid") is not null)
                            {
                                ignored++;
                            }

                            volumeTriangles = [];
                            volumeName = string.Empty;
                            node = Node.Volume;
                        }
                    }
                    else if (path[2] == Node.Instance)
                    {
                        node = name switch
                        {
                            "deltax" => Node.DeltaX,
                            "deltay" => Node.DeltaY,
                            "deltaz" => Node.DeltaZ,
                            "rx" => Node.Rx,
                            "ry" => Node.Ry,
                            "rz" => Node.Rz,
                            "scale" => Node.Scale,
                            "scalex" => Node.ScaleX,
                            "scaley" => Node.ScaleY,
                            "scalez" => Node.ScaleZ,
                            "mirrorx" => Node.MirrorX,
                            "mirrory" => Node.MirrorY,
                            "mirrorz" => Node.MirrorZ,
                            "printable" => Node.Printable,
                            _ => Node.Unknown,
                        };
                    }

                    break;
                case 4:
                    if (path[3] == Node.Vertices && name == "vertex")
                    {
                        vertexSet = 0;
                        node = Node.Vertex;
                    }
                    else if (path[3] == Node.Volume && name == "metadata")
                    {
                        metadataType = r.GetAttribute("type") ?? throw Struct("volume metadata without type");
                        node = Node.Metadata;
                    }
                    else if (path[3] == Node.Volume && name == "triangle")
                    {
                        triangleSet = 0;
                        node = Node.Triangle;
                    }

                    break;
                case 5:
                    if (name == "coordinates")
                    {
                        node = path[4] == Node.Vertex ? Node.Coordinates : throw Struct("coordinates outside vertex");
                    }
                    else if (name is "v1" or "v2" or "v3")
                    {
                        // 原版在此失败，所以带 <edge><v1>… 的曲面边读不进（〔Lix〕AMF.cpp）。
                        node = path[4] == Node.Triangle ? Node.V1 + (name[1] - '1') : throw Struct("v1/v2/v3 outside triangle (curved edges are not supported)");
                    }

                    break;
                case 6:
                    if (name is "x" or "y" or "z")
                    {
                        node = path[5] == Node.Coordinates ? Node.CoordX + (name[0] - 'x') : throw Struct("x/y/z outside coordinates");
                    }

                    break;
                default:
                    break;
            }

            text.Clear();
            path.Add(node);
        }

        private void End()
        {
            Node node = path[^1];
            path.RemoveAt(path.Count - 1);
            switch (node)
            {
                case Node.CoordX:
                case Node.CoordY:
                case Node.CoordZ:
                    {
                        int k = node - Node.CoordX;
                        if ((vertexSet & (1 << k)) != 0)
                        {
                            throw Struct("vertex coordinate given twice");
                        }

                        vertex[k] = Number("vertex coordinate");
                        vertexSet |= 1 << k;
                        break;
                    }

                case Node.Vertex:
                    if (vertexSet != 7)
                    {
                        throw Struct("vertex without x, y and z");
                    }

                    if (++fileVertices > maxVertices)
                    {
                        throw new ImportException(MdlCodes.LimitCount, string.Create(CultureInfo.InvariantCulture, $"AMF vertex count limit {maxVertices} exceeded"), partPath);
                    }

                    vertices.Add(vertex[0]);
                    vertices.Add(vertex[1]);
                    vertices.Add(vertex[2]);
                    break;
                case Node.V1:
                case Node.V2:
                case Node.V3:
                    {
                        int k = node - Node.V1;
                        if ((triangleSet & (1 << k)) != 0)
                        {
                            throw Struct("triangle vertex given twice");
                        }

                        triangle[k] = Index();
                        triangleSet |= 1 << k;
                        break;
                    }

                case Node.Triangle:
                    if (triangleSet != 7)
                    {
                        throw Struct("triangle without v1, v2 and v3");
                    }

                    if (++fileTriangles > options.MaxTriangles)
                    {
                        throw TriangleLimit();
                    }

                    volumeTriangles.Add(triangle[0]);
                    volumeTriangles.Add(triangle[1]);
                    volumeTriangles.Add(triangle[2]);
                    break;
                case Node.Volume:
                    EndVolume();
                    break;
                case Node.Object:
                    if (parts.Count == 0)
                    {
                        throw Struct("object without volume");
                    }

                    objects.Add(new ObjectData(objectId!, objectName, parts, objectTriangles));
                    objectId = null;
                    vertices = [];
                    break;
                case Node.Metadata:
                    if (metadataType == "name")
                    {
                        if (path[^1] == Node.Object)
                        {
                            objectName = text.ToString();
                        }
                        else if (path[^1] == Node.Volume)
                        {
                            volumeName = text.ToString();
                        }
                    }

                    metadataType = null;
                    break;
                case Node.Printable:
                    instance!.Printable = Integer("printable") != 0;
                    break;
                case Node.Scale:
                    {
                        double s = Number("instance scale");
                        instance!.Value[6] = s;
                        instance.Value[7] = s;
                        instance.Value[8] = s;
                        instance.AnythingSet = true;
                        break;
                    }

                case >= Node.DeltaX and <= Node.MirrorZ:
                    {
                        // 次序 delta x y z、r x y z、（scale）、scale x y z、mirror x y z；重复时以最后一次为准〔Lix〕。
                        int slot = node switch
                        {
                            >= Node.DeltaX and <= Node.Rz => node - Node.DeltaX,
                            >= Node.ScaleX and <= Node.ScaleZ => 6 + (node - Node.ScaleX),
                            _ => 9 + (node - Node.MirrorX),
                        };
                        instance!.Value[slot] = Number("instance transform value");
                        instance.AnythingSet = true;
                        break;
                    }

                case Node.Instance:
                    instance = null;
                    break;
                default:
                    break;
            }

            text.Clear();
        }

        // 体积 → 可打印零件（〔Lix〕AMF.cpp）：空体积失败；下标须在本物体当前已读顶点内；网格只含被引用顶点（原序）；有向体积为负时翻转。
        private void EndVolume()
        {
            if (volumeTriangles.Count == 0)
            {
                throw Struct("volume without triangle");
            }

            if (++totalParts > options.MaxParts)
            {
                throw new ImportException(MdlCodes.LimitExpandParts, string.Create(CultureInfo.InvariantCulture, $"part count limit {options.MaxParts} exceeded"), partPath);
            }

            int vertexCount = vertices.Count / 3;
            var used = new int[volumeTriangles.Count];
            for (int i = 0; i < used.Length; i++)
            {
                int v = volumeTriangles[i];
                if (v >= vertexCount)
                {
                    throw new ImportException(MdlCodes.AmfIndex, string.Create(CultureInfo.InvariantCulture, $"AMF triangle vertex {v} is beyond the {vertexCount} vertices of object '{objectId}'"), partPath);
                }

                used[i] = v;
            }

            // 被引用顶点按原序号排序去重（内存与时间随该体积三角形数，不随物体顶点数）。
            StableSort.Sort(used);
            int unique = 0;
            for (int i = 0; i < used.Length; i++)
            {
                if (unique == 0 || used[unique - 1] != used[i])
                {
                    used[unique++] = used[i];
                }
            }

            var coords = new double[3 * unique];
            for (int i = 0; i < unique; i++)
            {
                coords[3 * i] = vertices[3 * used[i]];
                coords[(3 * i) + 1] = vertices[(3 * used[i]) + 1];
                coords[(3 * i) + 2] = vertices[(3 * used[i]) + 2];
            }

            var tris = new int[volumeTriangles.Count];
            for (int i = 0; i < tris.Length; i++)
            {
                tris[i] = Array.BinarySearch(used, 0, unique, volumeTriangles[i]);
            }

            ObjImporter.OrientPositive(coords, tris);
            var mesh = new MeshSource(coords, tris, nmPerUnit, partPath, objectId!);
            string id = (parts.Count + 1).ToString(CultureInfo.InvariantCulture);
            parts.Add(new Part(id, volumeName, PartKind.Printable, string.Empty, mesh, TriangleSubset.All, null, []));
            objectTriangles += tris.Length / 3;
            volumeTriangles = [];
        }

        // ---- 文档结束：constellation 展开，组装场景 ----
        private Scene Build(SourceFormat format)
        {
            if (objects.Count == 0)
            {
                throw new ImportException(MdlCodes.FmtEmpty, "AMF has no object", partPath);
            }

            var byId = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < objects.Count; i++)
            {
                byId[objects[i].Id] = i;
            }

            // 分组键按码点序（与原版 std::map<std::string> 的 UTF-8 字节序相同）。
            StableSort.Sort(constellationOrder, Comparer<string>.Create(CompareCodePoints));
            long triangles = fileTriangles;
            foreach (string id in constellationOrder)
            {
                if (!byId.TryGetValue(id, out int index))
                {
                    dangling++; // 引用不存在的物体：跳过（〔Lix〕AMF.cpp；W-AMF-DANGLING）
                    continue;
                }

                ObjectData original = objects[index];
                List<InstanceData> list = constellation[id];
                int suffix = 2; // 本物体副本 id 的后缀游标：只增不回退，撞名顺延的总尝试次数与副本数加撞名数同阶（避免平方级）
                for (int k = 0; k < list.Count; k++)
                {
                    ObjectData target = original;
                    if (k > 0)
                    {
                        // 第 2 个起的实例复制为新物体（同名、共用零件），追加在物体表末尾；id 加 "#k" 保证唯一。
                        if (objects.Count >= options.MaxObjects)
                        {
                            throw new ImportException(MdlCodes.LimitObjects, string.Create(CultureInfo.InvariantCulture, $"object count limit {options.MaxObjects} exceeded by constellation copies"), partPath);
                        }

                        totalParts += original.Parts.Count;
                        if (totalParts > options.MaxParts)
                        {
                            throw new ImportException(MdlCodes.LimitExpandParts, string.Create(CultureInfo.InvariantCulture, $"part count limit {options.MaxParts} exceeded by constellation copies"), partPath);
                        }

                        triangles += original.Triangles;
                        if (triangles > options.MaxTriangles)
                        {
                            throw TriangleLimit();
                        }

                        string copyId;
                        do
                        {
                            copyId = id + "#" + suffix.ToString(CultureInfo.InvariantCulture);
                            suffix++;
                        }
                        while (!objectIds.Add(copyId));

                        target = new ObjectData(copyId, original.Name, original.Parts, original.Triangles);
                        objects.Add(target);
                    }

                    InstanceData d = list[k];
                    if (d.AnythingSet)
                    {
                        target.Instance = new Instance(0, Matrix(d), d.Printable);
                    }
                }
            }

            var result = new List<ModelObject>(objects.Count);
            var members = new List<(int ObjectIndex, int InstanceIndex)>(objects.Count);
            for (int i = 0; i < objects.Count; i++)
            {
                ObjectData o = objects[i];
                Instance inst = o.Instance ?? new Instance(0, AffineRaw.Identity, true);
                result.Add(new ModelObject(o.Id, o.Name, o.Parts, [inst], []));
                members.Add((i, 0));
            }

            report.Warn(MdlCodes.WarnAmfIgnored, partPath, checked((int)Math.Min(ignored, int.MaxValue)));
            report.Warn(MdlCodes.WarnAmfDangling, partPath, checked((int)Math.Min(dangling, int.MaxValue)));
            var plateSettings = new Dictionary<int, IReadOnlyList<KeyValuePair<string, string>>> { [1] = [] };
            var features = new ModelFeatures(false, false, false, false, false, false, false, false, false, false, [], meshFileInput: true);
            return new Scene(ProjectStyle.Core, result, [new Plate(1, members) { Synthesized = true }], report, features, plateSettings, sourceFormat: format);
        }

        // 缩放须为正有限值（原版断言）；mirror 取符号，0 视为 1（〔Lix〕Geometry.cpp）。
        private AffineRaw Matrix(InstanceData d)
        {
            double[] v = d.Value;
            Span<double> s = stackalloc double[3];
            for (int i = 0; i < 3; i++)
            {
                if (!(v[6 + i] > 0))
                {
                    throw Struct("instance scale must be positive");
                }

                s[i] = v[9 + i] < 0 ? -v[6 + i] : v[6 + i];
            }

            return InstanceMatrix(v[0], v[1], v[2], v[3], v[4], v[5], s[0], s[1], s[2]);
        }

        private static int CompareCodePoints(string a, string b)
        {
            int i = 0, j = 0;
            while (i < a.Length && j < b.Length)
            {
                Rune.DecodeFromUtf16(a.AsSpan(i), out Rune ra, out int na);
                Rune.DecodeFromUtf16(b.AsSpan(j), out Rune rb, out int nb);
                int c = ra.Value.CompareTo(rb.Value);
                if (c != 0)
                {
                    return c;
                }

                i += na;
                j += nb;
            }

            return (a.Length - i).CompareTo(b.Length - j);
        }

        private double Number(string what)
        {
            DecimalStatus status = DecimalText.TryParse(Trimmed(), out double value);
            return status switch
            {
                DecimalStatus.Ok => value,
                DecimalStatus.Syntax => throw new ImportException(MdlCodes.NumSyntax, $"AMF {what} is not a number{Where()}", partPath),
                _ => throw new ImportException(MdlCodes.NumNonFinite, $"AMF {what} is not finite{Where()}", partPath),
            };
        }

        private int Integer(string what)
        {
            if (!DecimalText.TryParseInt(Trimmed(), out int value, out _))
            {
                throw new ImportException(MdlCodes.NumSyntax, $"AMF {what} is not an integer{Where()}", partPath);
            }

            return value;
        }

        // 三角形顶点下标：非负整数；负数或超出 int → E-AMF-INDEX（〔Lix〕AMF.cpp）。
        private int Index()
        {
            if (!DecimalText.TryParseInt(Trimmed(), out int value, out bool overflow))
            {
                throw overflow
                    ? new ImportException(MdlCodes.AmfIndex, $"AMF triangle vertex index is out of range{Where()}", partPath)
                    : new ImportException(MdlCodes.NumSyntax, $"AMF triangle vertex index is not an integer{Where()}", partPath);
            }

            return value >= 0 ? value : throw new ImportException(MdlCodes.AmfIndex, $"AMF triangle vertex index is negative{Where()}", partPath);
        }

        private ReadOnlySpan<char> Trimmed()
        {
            // 先取连续字符串再裁剪：分块 StringBuilder 的索引器逐次遍历块，长空白文本会退化为超线性。
            ReadOnlySpan<char> s = text.ToString().AsSpan();
            int a = 0, b = s.Length;
            while (a < b && IsXmlSpace(s[a]))
            {
                a++;
            }

            while (b > a && IsXmlSpace(s[b - 1]))
            {
                b--;
            }

            return s[a..b];
        }

        private static bool IsXmlSpace(char c) => c is ' ' or '\t' or '\r' or '\n';

        private ImportException Struct(string what) => new(MdlCodes.AmfStruct, "AMF structure: " + what + Where(), partPath);

        private ImportException TriangleLimit() =>
            new(MdlCodes.LimitExpandTriangles, string.Create(CultureInfo.InvariantCulture, $"triangle count limit {options.MaxTriangles} exceeded"), partPath);

        private string Where() => lineInfo is { } li && li.HasLineInfo()
            ? string.Create(CultureInfo.InvariantCulture, $" at line {li.LineNumber}, column {li.LinePosition}")
            : string.Empty;
    }

    private sealed class SourceStream(IPackageSource source) : Stream
    {
        private long position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int n = (int)Math.Min(buffer.Length, source.Length - position);
            if (n <= 0)
            {
                return 0;
            }

            source.ReadExactly(position, buffer[..n]);
            position += n;
            return n;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
