using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Text;
using System.Xml;
using SlicerNet.Core.Config;
using SlicerNet.Core.Mdl.Xml;

namespace SlicerNet.Core.Mdl.ThreeMf;

/// <summary>风格 A 的 part 条目。</summary>
internal sealed record StyleAPart(int Id, string? Subtype, List<KeyValuePair<string, string>> Settings)
{
    /// <summary>零件带表面浮雕（<c>slic3rpe:shape</c> 或旧式 <c>slic3rpe:text</c> 的 <c>use_surface</c> = 1），见 <see cref="Part.SurfaceEmboss"/>。</summary>
    public bool SurfaceEmboss { get; init; }

    /// <summary>表面浮雕的投影深度（mm，<c>depth</c>）；见 <see cref="Part.SurfaceEmbossDepthMm"/>。</summary>
    public double SurfaceEmbossDepthMm { get; init; }

    /// <summary>透传的浮雕元素原文与 SVG 条目；没有时 null。</summary>
    public Session.EmbossPassthrough? Emboss { get; init; }
}

/// <summary>风格 A 的 object 条目。</summary>
internal sealed record StyleAObject(int Id, string? Name, List<StyleAPart> Parts, List<KeyValuePair<string, string>> Settings);

/// <summary>风格 A 的 plate 条目。</summary>
internal sealed record StyleAPlate(string? PlaterId, List<(string? ObjectId, string? InstanceId)> Members, List<KeyValuePair<string, string>> Settings);

/// <summary>
/// 风格 A 的 <c>assemble_item</c>（装配视图的位置）：<see cref="ObjectId"/> 为 model_settings 的对象 id；
/// <see cref="VolumeId"/> 为 null 时是实例条目（<see cref="InstanceId"/>、<see cref="Offset"/> 有效），否则是零件条目。〔Bambu Studio bbs_3mf.cpp〕
/// </summary>
internal sealed record StyleAAssembleItem(int ObjectId, int InstanceId, int? VolumeId, Mesh.AffineRaw Transform, (double X, double Y, double Z) Offset);

internal sealed class StyleAConfig
{
    public List<StyleAObject> Objects { get; } = [];

    public List<StyleAPlate> Plates { get; } = [];

    public List<StyleAAssembleItem> Assemble { get; } = [];

    /// <summary>读入提示（使用其他前缀、不透传的浮雕元素），给导入报告的 <c>decalNotices</c>。</summary>
    public List<string> Notices { get; } = [];

    /// <summary>旧键读入改写：改名或按值改写 <paramref name="key"/> 与 <paramref name="value"/>；原版丢弃时返回 false（不收）。</summary>
    private static bool Legacy(ref string key, ref string value)
    {
        if (ConfigTables.RewriteLegacy(key, value) is not { } rw)
        {
            return true;
        }

        if (rw.Key.Length == 0)
        {
            return false;
        }

        (key, value) = rw;
        return true;
    }

    // 照原版：未列的元素整棵跳过、未列的属性与文本不看、没有 key 的 metadata 不收；同一容器内重复的键都按文档顺序收下，
    // 下游后出现的胜（原版逐条 set_deserialize）〔Lix：bbs_3mf.cpp 按标签名分派，其余元素与属性不读〕。

    /// <summary>
    /// 原版读工程时 <c>Metadata/slice_info.config</c> 的盘段与 model_settings 的盘段走同一个 metadata 处理器：<c>index</c> 选中同号的盘，
    /// 其后写盘配置的键（板型、打印次序、旋转花瓶、耗材映射、动态映射、换料器）照常写进该盘〔Lix 3bd21e04 bbs_3mf.cpp〕；
    /// 其余键（耗时、重量等）不进配置。这里把这些键接在该盘 model_settings 的键之后（后出现的胜，同原版次序）。读不成 XML 时不收（不新增失败）。
    /// </summary>
    public void MergeSliceInfo(Stream guarded, long maxChars)
    {
        try
        {
            using XmlReader r = XmlReaderFactory.CreateWithSlic3rPrefix(guarded, maxChars, new NameTable());
            r.MoveToContent();
            if (r.IsEmptyElement)
            {
                return;
            }

            int d = r.Depth;
            while (r.Read() && r.Depth > d)
            {
                if (!ChildElement(r, d))
                {
                    continue;
                }

                if (!Is(r, "plate") || r.IsEmptyElement)
                {
                    XmlSkip.Subtree(r);
                    continue;
                }

                StyleAPlate? target = null;
                int pd = r.Depth;
                while (r.Read() && r.Depth > pd)
                {
                    if (!ChildElement(r, pd))
                    {
                        continue;
                    }

                    if (Is(r, "metadata") && r.GetAttribute("key") is { } k)
                    {
                        string v = r.GetAttribute("value") ?? string.Empty;
                        if (k == "index")
                        {
                            target = Plates.Find(p => p.PlaterId == v);
                        }
                        else if (target is not null && SliceInfoPlateKeys.Contains(k))
                        {
                            target.Settings.Add(new(k, v));
                        }

                        SkipChildren(r);
                    }
                    else
                    {
                        XmlSkip.Subtree(r);
                    }
                }
            }
        }
        catch (XmlException)
        {
        }
    }

    private static readonly HashSet<string> SliceInfoPlateKeys = new(StringComparer.Ordinal)
    {
        "bed_type", "print_sequence", "first_layer_print_sequence", "other_layers_print_sequence", "other_layers_print_sequence_nums", "spiral_mode",
        "filament_map_mode", "filament_maps", "filament_volume_maps", "enable_filament_dynamic_map", "has_filament_switcher",
    };

    /// <summary>
    /// 读 <c>model_settings.config</c>。先按 XML 声明的编码把条目解成字符串（无声明或 BOM 时按 UTF-8，同 XmlReader 的判定），
    /// XmlReader 从该字符串读，浮雕元素的原文从同一字符串截取。<paramref name="files"/> 按 <c>filepath3mf</c> 找包内条目（名字、字节），没有时 null。
    /// </summary>
    public static StyleAConfig Read(Stream guarded, string path, long maxChars, Func<string, (string Name, byte[] Bytes)?>? files = null)
    {
        var cfg = new StyleAConfig();
        string text = EmbossRaw.DecodeDocument(guarded, path);
        var raw = new EmbossRaw(text, files, cfg.Notices);
        using XmlReader r = XmlReaderFactory.CreateWithSlic3rPrefix(new StringReader(text), maxChars, new NameTable());
        try
        {
            r.MoveToContent();
            if (r.IsEmptyElement)
            {
                return cfg;
            }

            int d = r.Depth;
            while (r.Read() && r.Depth > d)
            {
                if (!ChildElement(r, d))
                {
                    continue;
                }

                if (Is(r, "object"))
                {
                    cfg.Objects.Add(ReadObject(r, path, raw));
                }
                else if (Is(r, "plate"))
                {
                    if (cfg.Plates.Count >= 1000)
                    {
                        throw new ImportException(MdlCodes.LimitPlates, "plate count exceeds 1000", path);
                    }

                    cfg.Plates.Add(ReadPlate(r));
                }
                else if (Is(r, "assemble"))
                {
                    ReadAssemble(r, cfg.Assemble);
                }
                else
                {
                    XmlSkip.Subtree(r);
                }
            }
        }
        catch (XmlException e)
        {
            throw XmlReaderFactory.Malformed(e, path);
        }

        return cfg;
    }

    private static bool Is(XmlReader r, string name) => r.NamespaceURI.Length == 0 && r.LocalName == name;

    // 预绑定前缀 slic3rpe 的元素（XmlReaderFactory.CreateWithSlic3rPrefix）。
    private static bool IsSlic3r(XmlReader r, string name) => r.Prefix == "slic3rpe" && r.LocalName == name;

    // 深度 d 的元素的直接子元素。
    private static bool ChildElement(XmlReader r, int d) => r.Depth == d + 1 && r.NodeType == XmlNodeType.Element;

    // assemble 段：装配视图的位置，切片不用。照 Bambu 读 object_id、instance_id、可选 volume_id、transform（12 个数，
    // 不是 12 个时按单位阵）、offset（3 个数，不是 3 个时为零）〔Bambu Studio bbs_3mf.cpp〕。
    // 原版对指向不存在物体的条目报错中止，本实现跳过该条（已知差异）。
    private static void ReadAssemble(XmlReader r, List<StyleAAssembleItem> items)
    {
        if (r.IsEmptyElement)
        {
            return;
        }

        int d = r.Depth;
        while (r.Read() && r.Depth > d)
        {
            if (!ChildElement(r, d))
            {
                continue;
            }

            if (Is(r, "assemble_item"))
            {
                string? volume = r.GetAttribute("volume_id");
                items.Add(new StyleAAssembleItem(
                    ModelPartReader.LixInt(r.GetAttribute("object_id")),
                    ModelPartReader.LixInt(r.GetAttribute("instance_id")),
                    volume is null ? null : ModelPartReader.LixInt(volume),
                    AssembleMatrix(r.GetAttribute("transform")),
                    AssembleOffset(r.GetAttribute("offset"))));
            }

            XmlSkip.Subtree(r);
        }
    }

    private static string[] Words(string? text) => (text ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    // bbs_get_transform_from_3mf_specs_string：12 个数为 ST_Matrix3D 次序，否则单位阵；各数按 atof。
    private static Mesh.AffineRaw AssembleMatrix(string? text)
    {
        string[] w = Words(text);
        if (w.Length != 12)
        {
            return Mesh.AffineRaw.Identity;
        }

        var v = new double[12];
        for (int i = 0; i < 12; i++)
        {
            v[i] = Atof(w[i]);
        }

        return Mesh.AffineRaw.FromSpan(v);
    }

    // bbs_get_offset_from_3mf_specs_string：3 个数，否则为零。
    private static (double, double, double) AssembleOffset(string? text)
    {
        string[] w = Words(text);
        return w.Length == 3 ? (Atof(w[0]), Atof(w[1]), Atof(w[2])) : (0, 0, 0);
    }

    // ::atof：能读的前缀，读不出为 0。
    private static double Atof(string s)
    {
        for (int n = s.Length; n > 0; n--)
        {
            if (double.TryParse(s.AsSpan(0, n), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v))
            {
                return double.IsFinite(v) ? v : 0;
            }
        }

        return 0;
    }

    private static StyleAObject ReadObject(XmlReader r, string path, EmbossRaw raw)
    {
        if (!StNumber.TryParseIndex(r.GetAttribute("id") ?? string.Empty, out int id, out _))
        {
            throw new ImportException(MdlCodes.PrjObject, "model_settings object id is not an integer", path);
        }

        string? name = null;
        var settings = new List<KeyValuePair<string, string>>();
        var parts = new List<StyleAPart>();
        if (!r.IsEmptyElement)
        {
            int d = r.Depth;
            while (r.Read() && r.Depth > d)
            {
                if (!ChildElement(r, d))
                {
                    continue;
                }

                if (Is(r, "metadata"))
                {
                    string? k = r.GetAttribute("key");
                    string v = r.GetAttribute("value") ?? string.Empty;
                    if (k == "name")
                    {
                        name = v;
                    }
                    else if (k is not null && Legacy(ref k, ref v))
                    {
                        settings.Add(new(k, v));
                    }

                    SkipChildren(r);
                }
                else if (Is(r, "part") || Is(r, "volume"))
                {
                    // 旧标签 volume 与 part 同一处理〔Lix：bbs_3mf.cpp〕。lastid 非 0 是旧式按三角形区段分零件，本实现不支持，
                    // 读入失败，不得把区段内的辅助体当实体打印〔Lix：unsigned 比较，负值同样算区段〕。
                    if (ModelPartReader.LixInt(r.GetAttribute("lastid")) != 0)
                    {
                        throw new ImportException(MdlCodes.PrjPart, "model_settings volume with a triangle range (firstid / lastid) is not supported", path);
                    }

                    if (!StNumber.TryParseIndex(r.GetAttribute("id") ?? string.Empty, out int pid, out _))
                    {
                        throw new ImportException(MdlCodes.PrjPart, "model_settings part id is not an integer", path);
                    }

                    string? subtype = r.GetAttribute("subtype");
                    var ps = new List<KeyValuePair<string, string>>();
                    // 零件 GUID 属性：原版把非空的 uuid 属性记成零件的第一条 metadata，之后同名 metadata 按文档顺序覆盖〔Bambu Studio bbs_3mf.cpp〕。
                    if (r.GetAttribute("uuid") is { Length: > 0 } partGuid)
                    {
                        ps.Add(new("uuid", partGuid));
                    }
                    bool? surfaceShape = null; // 最后一个 slic3rpe:shape 的 use_surface（原版每个 shape 覆盖前值）
                    bool? surfaceText = null;  // 尚无 shape 时第一个 slic3rpe:text 的 use_surface（原版已有形状时 text 不改）
                    double depthShape = 0, depthText = 0; // 对应的 depth
                    var elements = new List<string>(); // 浮雕元素原文，按文件次序
                    var svgPaths = new List<string>(); // 透传的 shape 的 filepath3mf
                    if (!r.IsEmptyElement)
                    {
                        int pd = r.Depth;
                        while (r.Read() && r.Depth > pd)
                        {
                            if (!ChildElement(r, pd))
                            {
                                continue;
                            }

                            if (Is(r, "metadata"))
                            {
                                string? k = r.GetAttribute("key");
                                string pv = r.GetAttribute("value") ?? string.Empty;
                                if (k is not null && Legacy(ref k, ref pv))
                                {
                                    ps.Add(new(k, pv));
                                }

                                SkipChildren(r);
                            }
                            else if (IsSlic3r(r, "shape"))
                            {
                                // 混色的表面浮雕判定只要 use_surface〔Lix bbs_3mf.cpp read_emboss_shape；旧式只有 text 时取 text 上的 use_surface，read_old〕。其余属性不读。
                                surfaceShape = ModelPartReader.LixInt(r.GetAttribute("use_surface")) == 1;
                                float depth = Mixed.CText.FromCharsOrZero(r.GetAttribute("depth"));
                                depthShape = Math.Abs(depth) < 1e-4 ? 10.0 : depth; // is_approx 缺省精度 EPSILON = 1e-4
                                string? svg = r.GetAttribute("filepath3mf");
                                if (raw.Capture(r, id, pid) is { } element)
                                {
                                    elements.Add(element);
                                    if (!string.IsNullOrEmpty(svg))
                                    {
                                        svgPaths.Add(svg);
                                    }
                                }
                            }
                            else if (Is(r, "text_info"))
                            {
                                // Bambu 文字信息〔Bambu 2.9.2.62 bbs_3mf.cpp:5486–5577〕：原文透传，文字工具（D-TXT-002）读写它；不影响切片。
                                if (raw.Capture(r, id, pid) is { } element)
                                {
                                    elements.Add(element);
                                }
                            }
                            else if (IsSlic3r(r, "text"))
                            {
                                if (surfaceShape is null)
                                {
                                    if (surfaceText is null)
                                    {
                                        surfaceText = ModelPartReader.LixInt(r.GetAttribute("use_surface")) == 1;
                                        depthText = Mixed.CText.FromCharsOrZero(r.GetAttribute("depth")); // read_old 9845：不补 10
                                    }
                                }

                                if (raw.Capture(r, id, pid) is { } element)
                                {
                                    elements.Add(element);
                                }
                            }
                            else
                            {
                                XmlSkip.Subtree(r);
                            }
                        }
                    }

                    parts.Add(new StyleAPart(pid, subtype, ps)
                    {
                        SurfaceEmboss = surfaceShape ?? surfaceText ?? false,
                        SurfaceEmbossDepthMm = surfaceShape is not null ? depthShape : depthText,
                        Emboss = raw.Passthrough(elements, svgPaths),
                    });
                }
                else
                {
                    XmlSkip.Subtree(r);
                }
            }
        }

        return new StyleAObject(id, name, parts, settings);
    }

    private static void SkipChildren(XmlReader r)
    {
        if (!r.IsEmptyElement)
        {
            XmlSkip.Subtree(r);
        }
    }

    private static StyleAPlate ReadPlate(XmlReader r)
    {
        string? plater = null;
        var members = new List<(string?, string?)>();
        var settings = new List<KeyValuePair<string, string>>();
        if (r.IsEmptyElement)
        {
            return new StyleAPlate(null, members, settings);
        }

        int d = r.Depth;
        while (r.Read() && r.Depth > d)
        {
            if (!ChildElement(r, d))
            {
                continue;
            }

            if (Is(r, "metadata"))
            {
                string? k = r.GetAttribute("key");
                if (k is not null)
                {
                    string v = r.GetAttribute("value") ?? string.Empty;
                    if (k == "plater_id")
                    {
                        plater = r.GetAttribute("value");
                    }

                    settings.Add(new(k, v));
                }

                SkipChildren(r);
            }
            else if (Is(r, "model_instance"))
            {
                string? oid = null, iid = null;
                if (!r.IsEmptyElement)
                {
                    int md = r.Depth;
                    while (r.Read() && r.Depth > md)
                    {
                        if (!ChildElement(r, md))
                        {
                            continue;
                        }

                        if (!Is(r, "metadata"))
                        {
                            XmlSkip.Subtree(r);
                            continue;
                        }

                        string? k = r.GetAttribute("key");
                        if (k == "object_id")
                        {
                            oid = r.GetAttribute("value");
                        }
                        else if (k == "instance_id")
                        {
                            iid = r.GetAttribute("value");
                        }
                        SkipChildren(r);
                    }
                }

                members.Add((oid, iid));
            }
            else
            {
                XmlSkip.Subtree(r);
            }
        }

        return new StyleAPlate(plater, members, settings);
    }
}
