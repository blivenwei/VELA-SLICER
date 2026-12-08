using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;
using SlicerNet.Core.Mdl.Xml;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Session;

namespace SlicerNet.Core.Mdl.ThreeMf.Write;

/// <summary>
/// 几何部件策略：bbs / Orca 拆分布局〔Lix bbs_3mf.cpp〕。
/// 根模型 <c>3D/3dmodel.model</c> 只有元数据、每个对象一个只含组件的 object（组件 = 部件，p:path 指向子模型，transform = 部件矩阵）
/// 与 build 项（每个实例一项，transform = 实例矩阵，printable、auto_drop）；
/// 每个对象一个子模型 <c>3D/Objects/object_N.model</c>，每个部件一个网格 object（部件本地坐标，不乘部件矩阵）。
/// 三角形带 <c>paint_color</c>（多色涂色）。源包中的一切 .model 条目都归本策略（不拷贝旧几何）。
/// </summary>
public sealed class GeometryParts : IPartPolicy
{
    public const string RootModel = "3D/3dmodel.model";

    private const string CoreNs = "http://schemas.microsoft.com/3dmanufacturing/core/2015/02";
    private const string ProductionNs = "http://schemas.microsoft.com/3dmanufacturing/production/2015/06";
    private const string VendorNs = "http://schemas.snapmaker.com/package/2026";
    private const string ModelRelType = "http://schemas.microsoft.com/3dmanufacturing/2013/01/3dmodel";

    private const string VersionKey = "Snapmaker_Orca:3mfVersion";
    private const string VersionValue = "1";

    private const string ObjectUuidSuffix = "-61cb-4c03-9d28-80fed5dfa1dc";
    private const string SubObjectUuidSuffix = "-81cb-4c03-9d28-80fed5dfa1dc";
    private const string ComponentUuidSuffix = "-b206-40ff-9872-83e8017abed1";
    private const string BuildUuid = "2c7c17d8-22b5-4d84-8835-1976022ea369";
    private const string BuildUuidSuffix = "-b1ec-4553-aec9-835e5b724bb4";

    /// <summary>原版每次写出都有的模型元数据键（值缺省为空；隐私键恒为空）〔Lix bbs_3mf.cpp〕。其余随源包根模型沿用。</summary>
    private static readonly string[] StandardKeys = ["Copyright", "CreationDate", "Description", "Designer", "DesignerCover", "DesignerUserId", "License", "ModificationDate", "Origin", "Title"];

    private static readonly HashSet<string> BlankedKeys = new(StringComparer.Ordinal) { "CreationDate", "ModificationDate", "DesignerUserId" };

    public string Name => "geometry";

    public bool Claims(string entryName) => ThreeMfImporter.IsModel(entryName);

    public void Write(PackageWriteContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        DocumentState state = context.State;
        ObjectNumbering ids = context.Numbering;
        foreach (DocumentObject o in state.Objects)
        {
            foreach (DocumentVolume v in o.Volumes)
            {
                if (v.Mesh.TriangleCount == 0 || v.Mesh.VertexCount == 0)
                {
                    // 原版写出空网格报错、读入无三角形的部件报错〔Lix bbs_3mf.cpp〕：不写出读不回的包。
                    throw new ThreeMfWriteException("object '" + o.Name + "' has a part without triangles");
                }
            }
        }

        context.AddEntry(RootModel, Encoding.UTF8.GetBytes(RootModelText(context)));
        context.AddRelationship(null, RootModel, ModelRelType, "rel-1");
        for (int i = 0; i < state.Objects.Length; i++)
        {
            DocumentObject o = state.Objects[i];
            int[] volumeIds = ids.VolumeIds[i];
            int ordinal = i + 1;
            System.Threading.CancellationToken cancel = context.Cancel;
            context.AddEntry(ids.SubModelPaths[i], s => WriteCachedSubModel(s, o, volumeIds, ordinal, cancel));
            context.AddRelationship(RootModel, ids.SubModelPaths[i], ModelRelType);
        }
    }

    private static string Header() =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<model unit=\"millimeter\" xml:lang=\"en-US\" xmlns=\"" + CoreNs + "\" xmlns:Snapmaker_Orca=\"" + VendorNs
        + "\" xmlns:p=\"" + ProductionNs + "\" requiredextensions=\"p\">\n";

    private static string Uuid(uint id, string suffix) => id.ToString("x8", CultureInfo.InvariantCulture) + suffix;

    private static string RootModelText(PackageWriteContext context)
    {
        DocumentState state = context.State;
        ObjectNumbering ids = context.Numbering;
        var sb = new StringBuilder(4096);
        sb.Append(Header());

        // 元数据按键名序（原版 std::map），Application 之后紧跟 OrcaSlicer〔Lix bbs_3mf.cpp〕。
        var meta = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> kv in SourceRootMetadata(context))
        {
            meta[kv.Key] = kv.Value;
        }

        foreach (string k in StandardKeys)
        {
            if (BlankedKeys.Contains(k) || !meta.ContainsKey(k))
            {
                meta[k] = string.Empty;
            }
        }

        meta["Application"] = context.Generator.ApplicationTag;
        meta[VersionKey] = VersionValue;
        foreach (KeyValuePair<string, string> kv in meta)
        {
            sb.Append(" <metadata name=\"").Append(XmlText.Escape(kv.Key)).Append("\">").Append(XmlText.Escape(kv.Value)).Append("</metadata>\n");
            if (kv.Key == "Application")
            {
                sb.Append(" <metadata name=\"OrcaSlicer\">").Append(XmlText.Escape(context.Generator.OrcaFormatVersion)).Append("</metadata>\n");
            }
        }

        sb.Append(" <resources>\n");
        for (int i = 0; i < state.Objects.Length; i++)
        {
            DocumentObject o = state.Objects[i];
            uint ordinal = (uint)(i + 1);
            sb.Append("  <object id=\"").Append(XmlText.Number(ids.ObjectIds[i])).Append("\" p:UUID=\"").Append(Uuid(ordinal, ObjectUuidSuffix)).Append("\" type=\"model\">\n");
            sb.Append("   <components>\n");
            for (int k = 0; k < o.Volumes.Length; k++)
            {
                sb.Append("    <component p:path=\"/").Append(XmlText.Escape(ids.SubModelPaths[i])).Append("\" objectid=\"").Append(XmlText.Number(ids.VolumeIds[i][k]))
                    .Append("\" p:UUID=\"").Append(Uuid((uint)k + (ordinal << 16), ComponentUuidSuffix))
                    .Append("\" transform=\"").Append(Transform(o.Volumes[k].Transform)).Append("\"/>\n");
            }

            sb.Append("   </components>\n");
            sb.Append("  </object>\n");
        }

        sb.Append(" </resources>\n");
        bool any = false;
        for (int i = 0; i < state.Objects.Length && !any; i++)
        {
            any = !state.Objects[i].Instances.IsEmpty;
        }

        if (!any)
        {
            sb.Append(" <build/>\n");
        }
        else
        {
            sb.Append(" <build p:UUID=\"").Append(BuildUuid).Append("\">\n");
            for (int i = 0; i < state.Objects.Length; i++)
            {
                int oid = ids.ObjectIds[i];
                for (int k = 0; k < state.Objects[i].Instances.Length; k++)
                {
                    // 构建项 UUID 须各不相同（Production 扩展）：首个实例同原版（编号的十六进制），其余在高 16 位加实例序号。
                    DocumentInstance inst = state.Objects[i].Instances[k];
                    sb.Append("  <item objectid=\"").Append(XmlText.Number(oid)).Append("\" p:UUID=\"").Append(Uuid((uint)oid + ((uint)k << 16), BuildUuidSuffix))
                        .Append("\" transform=\"").Append(Transform(inst.Transform))
                        .Append("\" printable=\"").Append(inst.Printable ? '1' : '0')
                        .Append("\" auto_drop=\"").Append(inst.AutoDrop ? '1' : '0').Append("\"/>\n");
                }
            }

            sb.Append(" </build>\n");
        }

        sb.Append("</model>\n");
        return sb.ToString();
    }

    internal static string Transform(Affine34 a) => string.Join(' ',
        XmlText.Number(a.A00), XmlText.Number(a.A10), XmlText.Number(a.A20),
        XmlText.Number(a.A01), XmlText.Number(a.A11), XmlText.Number(a.A21),
        XmlText.Number(a.A02), XmlText.Number(a.A12), XmlText.Number(a.A22),
        XmlText.Number(a.A03), XmlText.Number(a.A13), XmlText.Number(a.A23));

    /// <summary>
    /// 子模型经字节缓存写出（<see cref="SubModelCache"/>）：命中时写缓存的字节，否则生成后记下；两者逐字节相同。缓存键按部件网格与涂色的引用
    /// （贴花派生零件改了即是新网格实例，不会命中旧零件；按贴花缓存命中时沿用同一网格实例，内容也相同）。取消：命中时按 1 MiB 分块写出、
    /// 每块之前查；未命中时生成过程同 <see cref="WriteSubModel"/> 的检查点，取消时不记入缓存。
    /// </summary>
    private static void WriteCachedSubModel(Stream s, DocumentObject o, int[] volumeIds, int ordinal, System.Threading.CancellationToken cancel)
    {
        // 估计超过缓存单条上限的大子模型照旧直接流式写出，不进内存（大模型整段缓冲会耗尽内存）。
        long estimate = 512;
        foreach (DocumentVolume v in o.Volumes)
        {
            estimate += (v.Mesh.VertexCount * 96L) + (v.Mesh.TriangleCount * 96L);
        }

        if (estimate > SubModelCache.Budget / 2)
        {
            WriteSubModel(s, o, volumeIds, ordinal, cancel);
            return;
        }

        SubModelCache.Key key = SubModelCache.KeyOf(o, volumeIds, ordinal);
        if (!SubModelCache.TryGet(key, out byte[] bytes))
        {
            using var buffer = new MemoryStream();
            WriteSubModel(buffer, o, volumeIds, ordinal, cancel);
            bytes = buffer.ToArray();
            SubModelCache.Put(key, bytes);
        }

        const int Chunk = 1 << 20;
        for (int at = 0; at < bytes.Length; at += Chunk)
        {
            cancel.ThrowIfCancellationRequested();
            s.Write(bytes, at, Math.Min(Chunk, bytes.Length - at));
        }
    }

    private static void WriteSubModel(Stream s, DocumentObject o, int[] volumeIds, int ordinal, System.Threading.CancellationToken cancel)
    {
        using var w = new StreamWriter(s, new UTF8Encoding(false), 1 << 16, leaveOpen: true);
        w.Write(Header());
        w.Write(" <metadata name=\"" + VersionKey + "\">" + VersionValue + "</metadata>\n");
        w.Write(" <resources>\n");
        for (int k = 0; k < o.Volumes.Length; k++)
        {
            cancel.ThrowIfCancellationRequested(); // 每个部件之前查取消
            DocumentVolume v = o.Volumes[k];
            w.Write("  <object id=\"");
            w.Write(XmlText.Number(volumeIds[k]));
            w.Write("\" p:UUID=\"");
            w.Write(Uuid((uint)k + ((uint)ordinal << 16), SubObjectUuidSuffix));
            w.Write("\" type=\"model\">\n   <mesh>\n    <vertices>\n");
            double[] c = v.Mesh.CoordinatesMm;
            for (int p = 0; p + 2 < c.Length; p += 3)
            {
                if ((p % (3 * 4096)) == 0)
                {
                    cancel.ThrowIfCancellationRequested();
                }

                w.Write("     <vertex x=\"");
                w.Write(XmlText.Number(c[p]));
                w.Write("\" y=\"");
                w.Write(XmlText.Number(c[p + 1]));
                w.Write("\" z=\"");
                w.Write(XmlText.Number(c[p + 2]));
                w.Write("\"/>\n");
            }

            w.Write("    </vertices>\n    <triangles>\n");
            int[] t = v.Mesh.Triangles;
            bool painted = v.PaintColor.Length == v.Mesh.TriangleCount;
            for (int tri = 0; tri < v.Mesh.TriangleCount; tri++)
            {
                if ((tri & 0xFFF) == 0xFFF)
                {
                    cancel.ThrowIfCancellationRequested(); // 每 4096 个三角形（50 万面宿主上约 20 ms 一次）
                }

                w.Write("     <triangle v1=\"");
                w.Write(XmlText.Number(t[tri * 3]));
                w.Write("\" v2=\"");
                w.Write(XmlText.Number(t[(tri * 3) + 1]));
                w.Write("\" v3=\"");
                w.Write(XmlText.Number(t[(tri * 3) + 2]));
                w.Write('"');
                if (painted && v.PaintColor[tri] is { Length: > 0 } paint)
                {
                    w.Write(" paint_color=\"");
                    w.Write(XmlText.Escape(paint));
                    w.Write('"');
                }

                // 支撑、接缝、绒毛涂色原样写回：任何逐三角形涂色都不得在 owned 3MF 里丢失。
                foreach (KeyValuePair<string, ImmutableArray<string?>> kv in v.OtherPaint)
                {
                    if (kv.Value.Length == v.Mesh.TriangleCount && kv.Value[tri] is { Length: > 0 } other)
                    {
                        w.Write(' ');
                        w.Write(kv.Key);
                        w.Write("=\"");
                        w.Write(XmlText.Escape(other));
                        w.Write('"');
                    }
                }

                w.Write("/>\n");
            }

            w.Write("    </triangles>\n   </mesh>\n  </object>\n");
        }

        w.Write(" </resources>\n <build/>\n</model>\n");
    }

    /// <summary>源包根模型的顶层元数据（原版读入后存在 model_info 中、写出时沿用）：去掉生成程序与版本标记、带前缀的键〔Lix bbs_3mf.cpp：BambuStudio: 前缀的键不沿用〕。没有源包或读不出时为空。</summary>
    private static List<KeyValuePair<string, string>> SourceRootMetadata(PackageWriteContext context)
    {
        var list = new List<KeyValuePair<string, string>>();
        if (!context.TryReadSourceEntry(RootModel, out byte[] bytes))
        {
            return list;
        }

        try
        {
            using XmlReader r = XmlReaderFactory.Create(new XmlGuardStream(new MemoryStream(bytes), RootModel), bytes.LongLength + 1, new NameTable());
            r.MoveToContent();
            if (r.NodeType != XmlNodeType.Element || r.IsEmptyElement)
            {
                return list;
            }

            int depth = r.Depth;
            r.Read();
            while (!r.EOF && r.Depth > depth)
            {
                if (r.NodeType == XmlNodeType.Element && r.Depth == depth + 1)
                {
                    if (r.LocalName == "resources" || r.LocalName == "build")
                    {
                        break;
                    }

                    if (r.LocalName == "metadata" && r.GetAttribute("name") is { } name)
                    {
                        string value = r.ReadElementContentAsString();
                        if (name.Length > 0 && !name.Contains(':', StringComparison.Ordinal) && name != "Application" && name != "OrcaSlicer")
                        {
                            list.Add(new(name, value));
                        }

                        continue;
                    }
                }

                r.Read();
            }
        }
        catch (Exception e) when (e is XmlException or ImportException)
        {
            list.Clear(); // 源根模型读不出：只写原版的固定键
        }

        return list;
    }
}
