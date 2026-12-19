using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Xml;
using SlicerNet.Core.Mdl.Xml;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Mdl.ThreeMf;

/// <summary>
/// 风格 B（PrusaSlicer 工程）导入：照原版应用打开工程的路径〔Lix Model.cpp read_from_archive → check_3mf_from_prusa → Format/3mf.cpp load_3mf〕。
/// 原版命令行（Snapmaker_Orca.cpp read_from_file）对这类包走 load_bbs_3mf、不读 LB-2，按纯核心 3MF 读；本库照应用路径。
/// 只读 LB-2（<c>Metadata/Slic3r_PE_model.config</c>）：Slic3r_PE.config、高度范围、层高曲线、逐层 G-code 等条目原版不读，只原样保留。
/// </summary>
internal static class StyleB
{
    internal const string ModelConfigEntry = "Metadata/Slic3r_PE_model.config";

    private const int Version3mfCompatible = 2;
    private const int PaintingVersion = 1;

    /// <summary>LB-2 中一个体积：三角形闭区间（原版按 unsigned 读）与按文档次序的 metadata。</summary>
    internal sealed record VolumeMeta(long First, long Last, List<KeyValuePair<string, string>> Metadata);

    /// <summary>LB-2 中一个物体条目。</summary>
    internal sealed class ObjectMeta
    {
        public List<KeyValuePair<string, string>> Metadata { get; } = [];

        public List<VolumeMeta> Volumes { get; } = [];
    }

    // 〔3mf.cpp〕原版收下的 metadata 键；另收体积上以 precise_seam_config: 开头的键。
    private static readonly HashSet<string> ValidKeys = new(StringComparer.Ordinal)
    {
        "name", "volume_type", "precise_seam_type", "matrix", "source_file", "source_object_id", "source_volume_id",
        "source_offset_x", "source_offset_y", "source_offset_z", "extruder", "modifier",
    };

    /// <summary>
    /// 原版判定"PrusaSlicer 的 3MF"〔3mf.cpp check_3mf_from_prusa〕：没有 <c>3D/_rels/3dmodel.model.rels</c>，根模型为 <c>3D/3dmodel.model</c>，
    /// 且其 <c>Application</c> 元数据含 <c>PrusaSlicer</c>（条目名不分大小写，同 miniz 缺省查找）。
    /// 原版的判定标志一旦遇到名字含 <c>Application</c> 的 metadata 就不再复位，之后任何文本含 <c>PrusaSlicer</c> 都算；本库只看 <c>Application</c> 元数据的文本（已知差异）。
    /// </summary>
    internal static bool IsPrusa(ModelPart root, Func<string, bool> hasEntry)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(hasEntry);
        return !hasEntry("3D/_rels/3dmodel.model.rels")
            && string.Equals(root.Path, "3D/3dmodel.model", StringComparison.OrdinalIgnoreCase)
            && root.Application is { } app && app.Contains("PrusaSlicer", StringComparison.Ordinal);
    }

    /// <summary>
    /// 读 LB-2〔3mf.cpp〕：元素按原名分派、不看嵌套（<c>object</c>、<c>volume</c>、<c>mesh</c>、<c>metadata</c>），整数照 qi::int_ 读前缀。
    /// 原版报错中止的情形照报 <c>E-PRJ-OBJECT</c> / <c>E-PRJ-PART</c>：重复物体 id、物体之前出现体积或 metadata、体积之前出现 mesh、metadata 类型不是 object / volume（只对收下的键）。
    /// </summary>
    internal static Dictionary<int, ObjectMeta> ReadConfig(Stream guarded, string path, long maxChars)
    {
        var objects = new Dictionary<int, ObjectMeta>();
        ObjectMeta? current = null;
        int volumeId = -1; // 原版 m_curr_config.volume_id：换物体时不复位，用时按当前物体的体积数判界
        using XmlReader r = XmlReaderFactory.Create(guarded, maxChars, new NameTable());
        try
        {
            while (r.Read())
            {
                if (r.NodeType != XmlNodeType.Element)
                {
                    continue;
                }

                switch (r.Name)
                {
                    case "object":
                        {
                            int id = QiInt(r.GetAttribute("id"));
                            if (objects.ContainsKey(id))
                            {
                                throw new ImportException(MdlCodes.PrjObject, "Found duplicated object id", path);
                            }

                            current = new ObjectMeta();
                            objects[id] = current;
                            break;
                        }

                    case "volume":
                        if (current is null)
                        {
                            throw new ImportException(MdlCodes.PrjPart, "Cannot assign volume to a valid object", path);
                        }

                        volumeId = current.Volumes.Count;
                        current.Volumes.Add(new VolumeMeta((uint)QiInt(r.GetAttribute("firstid")), (uint)QiInt(r.GetAttribute("lastid")), []));
                        break;
                    case "mesh":
                        if (current is null || current.Volumes.Count == 0)
                        {
                            throw new ImportException(MdlCodes.PrjPart, "Cannot assign volume mesh to a valid object", path);
                        }

                        break;
                    case "metadata":
                        {
                            if (current is null)
                            {
                                throw new ImportException(MdlCodes.PrjObject, "Cannot assign metadata to valid object id", path);
                            }

                            string type = r.GetAttribute("type") ?? string.Empty, key = r.GetAttribute("key") ?? string.Empty, value = r.GetAttribute("value") ?? string.Empty;
                            if (!ValidKeys.Contains(key) && !(type == "volume" && key.StartsWith("precise_seam_config:", StringComparison.Ordinal)))
                            {
                                break;
                            }

                            if (type == "object")
                            {
                                current.Metadata.Add(new(key, value));
                            }
                            else if (type == "volume")
                            {
                                if (volumeId >= 0 && volumeId < current.Volumes.Count)
                                {
                                    current.Volumes[volumeId].Metadata.Add(new(key, value));
                                }
                            }
                            else
                            {
                                throw new ImportException(MdlCodes.PrjObject, "Found invalid metadata type", path);
                            }

                            break;
                        }
                }
            }
        }
        catch (XmlException e)
        {
            throw XmlReaderFactory.Malformed(e, path);
        }

        return objects;
    }

    /// <summary>
    /// 按原版 load_3mf 组装物体与盘〔3mf.cpp〕。<paramref name="config"/> 为 LB-2（没有条目为 null），
    /// <paramref name="displayName"/> 为输入文件名（取主干名作原版 m_name；null 时为空串）。
    /// 组件与子模型不在本实现内（PrusaSlicer 写出的工程都没有），遇到时报不支持（已知差异）。
    /// </summary>
    internal static (List<ModelObject> Objects, List<Plate> Plates) Build(ModelPart root, List<ModelPart> parts, Dictionary<int, ObjectMeta>? config, string? displayName, ImportReport report, ImportOptions opt)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(opt);
        var budget = new ExpandBudget(opt);
        ArgumentNullException.ThrowIfNull(parts);
        if (parts.Count != 1)
        {
            throw new ImportNotSupportedException("project style B with sub-model parts is not implemented");
        }

        foreach (ObjectDef o in root.Objects)
        {
            if (o.Components is not null)
            {
                throw new ImportNotSupportedException("project style B with components is not implemented");
            }
        }

        // 版本〔3mf.cpp〕：每次出现都按 atoi 读、按 unsigned 比，任一次高于兼容版本或涂色版本高于本版原版即拒读；m_version 取最后一次。
        uint version = 0;
        foreach ((string k, string v) in root.Slic3rPeVersions)
        {
            uint n = (uint)Atoi(v);
            if (k == "slic3rpe:Version3mf")
            {
                if (n > Version3mfCompatible)
                {
                    throw new ImportException(MdlCodes.PrjObject, "The selected 3mf file has been saved with a newer version and is not compatible", root.Path);
                }

                version = n;
            }
            else if (n > PaintingVersion)
            {
                throw new ImportException(MdlCodes.PrjObject, "The selected 3MF contains painted objects saved by a newer version of PrusaSlicer and is not compatible", root.Path);
            }
        }

        bool compactify = PrusaAlphaBug(root.Application);
        string stem = displayName is null ? string.Empty : Path.GetFileNameWithoutExtension(displayName);

        // 物体：资源次序，只建 type 为空或 model 的；名字缺省为 m_name + "_" + 当时的物体数。
        // 没有顶点或三角形的对象原版在对象结束时删去、构建项引用它报错。
        var defs = new List<ObjectDef>();
        var names = new List<string>();
        var byId = new Dictionary<int, int>();
        foreach (ObjectDef o in root.Objects)
        {
            if ((o.Type.Length != 0 && o.Type != "model") || o.Mesh is not { VertexCount: > 0, TriangleCount: > 0 })
            {
                continue;
            }

            defs.Add(o);
            names.Add(o.Name.Length != 0 ? o.Name : stem + "_" + defs.Count.ToString(CultureInfo.InvariantCulture));
            byId[o.Id] = defs.Count - 1;
        }

        // 实例：构建项次序；指向未建物体的构建项原版报错中止。缩放为零的变换原版不施加（实例保持单位阵）。
        var instances = new List<List<Instance>>();
        foreach (ObjectDef _ in defs)
        {
            instances.Add([]);
        }

        foreach (BuildItem it in root.Items)
        {
            if (it.Path is not null || !byId.TryGetValue(it.ObjectId, out int k))
            {
                throw new ImportException(MdlCodes.Ref, "Found item with invalid object id", root.Path);
            }

            bool printable = it.PrintableText is null || Atoi(it.PrintableText) != 0;
            AffineRaw t = ZeroScale(it.Transform) ? AffineRaw.Identity : it.Transform;
            instances[k].Add(new Instance(instances[k].Count, t, printable));
        }

        // 没有实例的物体原版在 end_model 删去，但对象 id → 物体序号表不改，之后按表取物体越界报错中止（"Unable to find object"）；
        // 版本 0 时拆出的副本补上空位，改在体积数检查处中止。两种情形都整个读入失败。版本 0 且只有一个物体时改名为 m_name。
        var live = new List<int>();
        for (int i = 0; i < defs.Count; i++)
        {
            if (instances[i].Count == 0)
            {
                throw new ImportException(MdlCodes.PrjObject, "Unable to find object", root.Path);
            }

            live.Add(i);
        }

        if (version == 0 && live.Count == 1)
        {
            names[live[0]] = stem;
        }

        var objects = new List<ModelObject>();
        var objectInstances = new List<List<Instance>>();
        foreach (int i in live)
        {
            objects.Add(null!);
            objectInstances.Add(instances[i]);
        }

        // 版本 0（非 PrusaSlicer 写出）多实例物体先按实例拆：每次把最后一个实例移到新物体（整网格一个体积、无 LB-2 数据），追加在末尾。
        var extra = new List<(int Def, Instance Instance)>();
        if (version == 0)
        {
            for (int j = 0; j < live.Count; j++)
            {
                List<Instance> inst = objectInstances[j];
                while (inst.Count > 1)
                {
                    extra.Add((live[j], inst[^1] with { Index = 0 }));
                    inst.RemoveAt(inst.Count - 1);
                }
            }
        }

        // LB-2 数据：有本物体条目时取其名字、设置与体积，否则整网格一个体积。
        for (int j = 0; j < live.Count; j++)
        {
            ObjectDef o = defs[live[j]];
            string name = names[live[j]];
            var settings = new List<KeyValuePair<string, string>>();
            List<VolumeMeta> volumes;
            if (config is not null && config.TryGetValue(o.Id, out ObjectMeta? meta))
            {
                foreach (KeyValuePair<string, string> kv in meta.Metadata)
                {
                    if (kv.Key == "name")
                    {
                        name = kv.Value;
                    }
                    else if (kv.Key == "extruder")
                    {
                        // 其余收下的键不是配置项，原版 set_deserialize 经 handle_legacy 丢弃（PrintConfig.cpp）。
                        settings.Add(kv);
                    }
                }

                volumes = meta.Volumes;
                if (volumes.Count == 0)
                {
                    // 原版留下没有体积的物体；本库不让空物体进切片，整个读入失败（已知差异）。
                    throw new ImportException(MdlCodes.PrjPart, "Object has no volumes", ModelConfigEntry);
                }
            }
            else
            {
                volumes = [new VolumeMeta(0, o.Mesh!.TriangleCount - 1, [])];
            }

            objects[j] = new ModelObject(o.IdText, name, Volumes(o, volumes, name, compactify, report, budget), [.. objectInstances[j]], settings);
        }

        foreach ((int def, Instance inst) in extra)
        {
            ObjectDef o = defs[def];
            objects.Add(new ModelObject(o.IdText, names[def], Volumes(o, [new VolumeMeta(0, o.Mesh!.TriangleCount - 1, [])], names[def], compactify, report, budget), [inst], []));
        }

        // 照原版（BBS）把其余实例拆成物体的整份副本（名字、设置、体积都在），按物体次序、每次取最后一个实例，追加在末尾。
        int count = objects.Count;
        for (int j = 0; j < count; j++)
        {
            ModelObject obj = objects[j];
            if (obj.Instances.Count < 2)
            {
                continue;
            }

            for (int i = obj.Instances.Count - 1; i >= 1; i--)
            {
                objects.Add(new ModelObject(obj.Id, obj.Name, obj.Parts, [obj.Instances[i] with { Index = 0 }], obj.Settings));
            }

            objects[j] = new ModelObject(obj.Id, obj.Name, obj.Parts, [obj.Instances[0]], obj.Settings);
        }

        var members = new List<(int, int)>();
        long expanded = 0;
        for (int j = 0; j < objects.Count; j++)
        {
            members.Add((j, 0));
            expanded += objects[j].Parts.Count;
        }

        // 按实例拆出的副本共用零件网格，只按零件数计入上限（与风格 A 展开按实例计数同）。
        if (expanded > opt.MaxParts)
        {
            throw new ImportException(MdlCodes.LimitExpandParts, string.Create(CultureInfo.InvariantCulture, $"expanded part count exceeds {opt.MaxParts}"), root.Path);
        }

        return (objects, [new Plate(1, members) { Synthesized = true }]);
    }

    /// <summary>
    /// 体积 → 零件〔2097–2265 _generate_volumes〕：三角形区间越界或倒置原版报错中止；网格取区间内三角形引用的顶点序号最小到最大的一段（含其间未引用的顶点）并改基，
    /// PrusaSlicer 2.4.0-alpha1/alpha2 写出的去掉未引用顶点；有向体积为负时翻转；<c>matrix</c> 原版只记作来源变换，零件到物体仍为单位阵。
    /// </summary>
    private static List<Part> Volumes(ObjectDef o, List<VolumeMeta> volumes, string objectName, bool compactify, ImportReport report, ExpandBudget budget)
    {
        MeshSource m = o.Mesh!;
        long triCount = m.TriangleCount;
        string?[]? mmu = m.PrusaPaint is { } prusa && prusa.TryGetValue("mmu_segmentation", out string?[]? seg) ? seg : null;
        var parts = new List<Part>(volumes.Count);
        int renamed = 0;
        foreach (VolumeMeta v in volumes)
        {
            if (triCount <= v.First || triCount <= v.Last || v.Last < v.First)
            {
                throw new ImportException(MdlCodes.PrjPart, "Found invalid triangle id", ModelConfigEntry);
            }

            int first = (int)v.First, n = (int)(v.Last - v.First + 1);
            budget.Take(n, m.PartPath); // 分配网格副本之前（重叠或重复的体积区间各占一份）
            int min = int.MaxValue, max = int.MinValue;
            for (int i = 3 * first; i < 3 * (first + n); i++)
            {
                min = Math.Min(min, m.Triangles[i]);
                max = Math.Max(max, m.Triangles[i]);
            }

            var tris = new int[3 * n];
            for (int i = 0; i < tris.Length; i++)
            {
                tris[i] = m.Triangles[(3 * first) + i] - min;
            }

            double[] coords = m.Coordinates.AsSpan(3 * min, 3 * (max - min + 1)).ToArray();
            if (compactify)
            {
                (coords, tris) = Compactify(coords, tris);
            }

            Wavefront.ObjImporter.OrientPositive(coords, tris);
            var mesh = new MeshSource(coords, tris, m.NmPerUnit, m.PartPath, m.ObjectId)
            {
                TranslationInMm = m.TranslationInMm,
                PaintColor = Slice(mmu, first, n),
                OtherPaint = SliceAll(m.PrusaPaint, first, n),
            };

            (string? name, PartKind kind, string kindText, List<KeyValuePair<string, string>> settings) = Metadata(v.Metadata);
            if (string.IsNullOrEmpty(name))
            {
                // 第三方软件写出的体积没有名字：取物体名，第二个起加 _序号。
                name = objectName + (renamed > 0 ? "_" + (renamed + 1).ToString(CultureInfo.InvariantCulture) : string.Empty);
                renamed++;
            }

            parts.Add(new Part((parts.Count + 1).ToString(CultureInfo.InvariantCulture), name, kind, kindText, mesh, TriangleSubset.All, null, settings));
        }

        _ = report;
        return parts;
    }

    /// <summary>
    /// 体积 metadata：按文档次序，<c>name</c> 定名，<c>modifier</c> = 1 为修饰体，<c>volume_type</c> 照 load_3mf 的取值表定类型（后者覆盖前者）；
    /// 最终为修饰体且 <c>precise_seam_type</c> 为精确接缝类型时改为该类型。只有 <c>extruder</c> 是配置项、进零件设置（其余经 handle_legacy 丢弃）；
    /// 精确接缝的休眠设置照风格 A 不收。
    /// </summary>
    private static (string? Name, PartKind Kind, string KindText, List<KeyValuePair<string, string>> Settings) Metadata(List<KeyValuePair<string, string>> metadata)
    {
        string? name = null, seam = null;
        PartKind kind = PartKind.Printable;
        string kindText = string.Empty;
        var settings = new List<KeyValuePair<string, string>>();
        foreach (KeyValuePair<string, string> kv in metadata)
        {
            switch (kv.Key)
            {
                case "name":
                    name = kv.Value;
                    break;
                case "modifier" when kv.Value == "1":
                    kind = PartKind.Modifier;
                    kindText = "modifier";
                    break;
                case "volume_type":
                    kind = KindOf(kv.Value);
                    kindText = kv.Value;
                    break;
                case "precise_seam_type":
                    seam = kv.Value;
                    break;
                case "extruder":
                    settings.Add(kv);
                    break;
            }
        }

        if (kind == PartKind.Modifier && Expander.KindOfSubtype(seam) is PartKind s && IsSeam(s))
        {
            kind = s;
            kindText = seam!;
        }

        return (name, kind, kindText, settings);
    }

    /// <summary>load_3mf 的 <c>volume_type</c> 取值表〔3mf.cpp〕：旧值 "1" 为修饰体，<c>ModelPart</c> 等五个 PrusaSlicer 名与六个精确接缝名，其余为可打印零件。</summary>
    internal static PartKind KindOf(string s) => s switch
    {
        "1" or "ParameterModifier" => PartKind.Modifier,
        "ModelPart" => PartKind.Printable,
        "NegativeVolume" => PartKind.NegativeVolume,
        "SupportEnforcer" => PartKind.SupportEnforcer,
        "SupportBlocker" => PartKind.SupportBlocker,
        "precise_seam_center" or "precise_seam_left" or "precise_seam_right" or "precise_seam_enforced" or "precise_seam_blocked" or "precise_seam_neutral" => Expander.KindOfSubtype(s),
        _ => PartKind.Printable,
    };

    private static bool IsSeam(PartKind k) => k is PartKind.PreciseSeamCenter or PartKind.PreciseSeamLeft or PartKind.PreciseSeamRight
        or PartKind.PreciseSeamEnforced or PartKind.PreciseSeamBlocked or PartKind.PreciseSeamNeutral;

    /// <summary>
    /// 风格 B 绕过 <see cref="Expander"/>，零件数与三角形数上限在此累计：体积区间可重叠或重复，每个体积都复制一份网格，
    /// 超出 <see cref="ImportOptions.MaxParts"/> / <see cref="ImportOptions.MaxTriangles"/> 时在分配前报 <c>LimitExpandParts</c> / <c>LimitExpandTriangles</c>。原版没有此上限（本库的资源防护）。
    /// </summary>
    private sealed class ExpandBudget(ImportOptions opt)
    {
        private long _parts;
        private long _triangles;

        internal void Take(long triangles, string path)
        {
            if (++_parts > opt.MaxParts)
            {
                throw new ImportException(MdlCodes.LimitExpandParts, string.Create(CultureInfo.InvariantCulture, $"expanded part count exceeds {opt.MaxParts}"), path);
            }

            _triangles += triangles;
            MemoryCheck.Reserve(32L * triangles); // 同 Expander：内存不够时先报（MemoryCheck）
            if (_triangles > opt.MaxTriangles)
            {
                throw new ImportException(MdlCodes.LimitExpandTriangles, string.Create(CultureInfo.InvariantCulture, $"expanded triangle count exceeds {opt.MaxTriangles}"), path);
            }
        }
    }

    private static string?[]? Slice(string?[]? a, int first, int n)
    {
        if (a is null)
        {
            return null;
        }

        var r = new string?[n];
        bool any = false;
        for (int i = 0; i < n && first + i < a.Length; i++)
        {
            r[i] = a[first + i];
            any |= r[i] is not null;
        }

        return any ? r : null;
    }

    private static SortedDictionary<string, string?[]>? SliceAll(SortedDictionary<string, string?[]>? all, int first, int n)
    {
        if (all is null)
        {
            return null;
        }

        SortedDictionary<string, string?[]>? r = null;
        foreach ((string k, string?[] a) in all)
        {
            if (Slice(a, first, n) is { } s)
            {
                r ??= new SortedDictionary<string, string?[]>(StringComparer.Ordinal);
                r[k] = s;
            }
        }

        return r;
    }

    // its_compactify_vertices：只留被引用的顶点，保持原序。
    private static (double[] Coords, int[] Tris) Compactify(double[] coords, int[] tris)
    {
        int vc = coords.Length / 3;
        var map = new int[vc];
        Array.Fill(map, -1);
        foreach (int t in tris)
        {
            map[t] = 0;
        }

        int next = 0;
        for (int i = 0; i < vc; i++)
        {
            if (map[i] == 0)
            {
                map[i] = next++;
            }
        }

        var c = new double[3 * next];
        for (int i = 0; i < vc; i++)
        {
            if (map[i] >= 0)
            {
                c[3 * map[i]] = coords[3 * i];
                c[(3 * map[i]) + 1] = coords[(3 * i) + 1];
                c[(3 * map[i]) + 2] = coords[(3 * i) + 2];
            }
        }

        var t2 = new int[tris.Length];
        for (int i = 0; i < tris.Length; i++)
        {
            t2[i] = map[tris[i]];
        }

        return (c, t2);
    }

    /// <summary><c>Application</c> 为 <c>PrusaSlicer-</c> 后接 Semver 且在 [2.4.0-alpha1, 2.4.0-alpha3) 内：主版本 2.4.0、预发布串按 ASCII
    /// 序在该区间（Semver 字母数字标识按字典序）。</summary>
    private static bool PrusaAlphaBug(string? application)
    {
        if (application is null || !application.StartsWith("PrusaSlicer-", StringComparison.Ordinal))
        {
            return false;
        }

        string v = application[12..];
        int plus = v.IndexOf('+', StringComparison.Ordinal);
        if (plus >= 0)
        {
            v = v[..plus];
        }

        if (!v.StartsWith("2.4.0-", StringComparison.Ordinal))
        {
            return false;
        }

        string pre = v[6..];
        return string.CompareOrdinal(pre, "alpha1") >= 0 && string.CompareOrdinal(pre, "alpha3") < 0;
    }

    private static bool ZeroScale(AffineRaw t)
    {
        static bool Zero(double a, double b, double c) => a == 0 && b == 0 && c == 0;
        return Zero(t.M00, t.M01, t.M02) || Zero(t.M10, t.M11, t.M12) || Zero(t.M20, t.M21, t.M22);
    }

    internal static int QiInt(string? s)
    {
        if (string.IsNullOrEmpty(s))
        {
            return 0;
        }

        int i = 0;
        bool neg = false;
        if (s[0] is '+' or '-')
        {
            neg = s[0] == '-';
            i = 1;
        }

        long v = 0;
        int start = i;
        for (; i < s.Length && s[i] is >= '0' and <= '9'; i++)
        {
            v = (v * 10) + (s[i] - '0');
            if (v > (long)int.MaxValue + 1)
            {
                return 0;
            }
        }

        if (i == start)
        {
            return 0;
        }

        v = neg ? -v : v;
        return v is < int.MinValue or > int.MaxValue ? 0 : (int)v;
    }

    internal static int Atoi(string? s)
    {
        if (s is null)
        {
            return 0;
        }

        ReadOnlySpan<char> t = s.AsSpan().TrimStart(" \t\n\r\f\v");
        int i = 0;
        bool neg = false;
        if (i < t.Length && t[i] is '+' or '-')
        {
            neg = t[i] == '-';
            i++;
        }

        long v = 0;
        for (; i < t.Length && t[i] is >= '0' and <= '9'; i++)
        {
            v = Math.Min((v * 10) + (t[i] - '0'), (long)int.MaxValue + 1);
        }

        v = neg ? -v : v;
        return (int)Math.Clamp(v, int.MinValue, int.MaxValue);
    }
}
