using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Mdl.ThreeMf;

/// <summary>组件展开：不用递归（显式栈）；先按对象自底向上算出展开后的零件数与三角形数，只进入会产生零件的子树，所以空 components 构成的指数 DAG 不会被遍历；边展开边计数，越过上限的零件处立即报错。</summary>
internal sealed class Expander
{
    private readonly ModelPart root;
    private readonly List<ModelPart> parts;
    private readonly StyleAConfig? styleA;
    private readonly ImportOptions opt;
    private readonly ImportReport report;
    private readonly ProjectStyle style;
    private readonly List<ObjectDef> nodes = [];
    private readonly List<ModelPart> nodePart = [];
    private int[][] children = [];
    private AffineRaw[][] childTransforms = [];
    private long[] subParts = [];
    private long[] subTris = [];
    private long partCount;
    private long triCount;
    private long linkCount;
    private readonly Dictionary<(ModelPart, int), int> nodeIndex = [];
    private Dictionary<string, ModelPart> partIndex = [];

    /// <summary>展开创建的组件链节点总数上限：节点数等于展开树的边数，可达零件数 × 链深。取零件上限的 16 倍（默认 1.6×10^6），越过即 E-LIMIT-EXPAND-PARTS。</summary>
    private long MaxLinks => 16L * opt.MaxParts;

    public Expander(ModelPart root, List<ModelPart> parts, StyleAConfig? styleA, ImportOptions opt, ImportReport report, ProjectStyle style, string rootPath)
    {
        this.root = root;
        this.parts = parts;
        this.styleA = styleA;
        this.opt = opt;
        this.report = report;
        this.style = style;
        _ = rootPath;
    }

    /// <summary>展开结果（导入边界再组装为 <see cref="Scene"/>）。</summary>
    /// <param name="ObjectKeys">各物体首个构建项的（<c>p:path</c>，没有为空串；对象 id），即原版物体表的键（按此次序拆分实例）。</param>
    /// <param name="Bare">第 i 个物体不带风格 A 条目与颜色组耗材时的样子（零件照组件展开、无逐物体 / 逐零件设置；名称、实例由调用方定），供拆出的新物体用。</param>
    internal sealed record Result(List<ModelObject> Objects, List<Plate> Plates, IReadOnlyDictionary<int, IReadOnlyList<KeyValuePair<string, string>>> PlateSettings, List<(string Path, int Id)> ObjectKeys,
        Func<int, ModelObject> Bare);

    // 颜色组 id → 耗材号（ColorExtruders）。
    private Dictionary<int, int> colorExtruder = [];

    public Result Build()
    {
        partIndex = ThreeMfImporter.PartIndex(parts);
        colorExtruder = ColorExtruders();
        IndexNodes();
        ComputeCounts();

        var objectNodes = new List<int>();
        var objectOf = new Dictionary<int, int>();
        var instances = new List<List<Instance>>();
        var objectKeys = new List<(string Path, int Id)>();
        foreach (BuildItem it in root.Items)
        {
            ModelPart p = it.Path is null ? root : PartOf(it.Path, root.Path);
            int n = NodeOf(p, it.ObjectId, p.Path);
            if (!objectOf.TryGetValue(n, out int k))
            {
                objectNodes.Add(n);
                instances.Add([]);
                objectKeys.Add((it.Path ?? string.Empty, it.ObjectId));
                k = objectNodes.Count - 1;
                objectOf[n] = k;
            }

            instances[k].Add(new Instance(instances[k].Count, it.Transform, it.Printable) { AutoDrop = it.AutoDrop });
        }

        if (styleA is not null)
        {
            // 同一 object@id 出现两次照原版是导入错误；指向根模型中不存在或未构建的对象的条目照原版不用〔Lix：bbs_3mf.cpp 重复 id 报错中止；按构建物体的 id 查条目，多余条目不用〕。
            var ids = new HashSet<int>();
            foreach (StyleAObject so in styleA.Objects)
            {
                if (!ids.Add(so.Id))
                {
                    throw new ImportException(MdlCodes.PrjObject, "duplicate model_settings object id", "Metadata/model_settings.config");
                }
            }
        }

        var objects = new List<ModelObject>();
        for (int i = 0; i < objectNodes.Count; i++)
        {
            objects.Add(BuildObject(objectNodes[i], instances[i]));
        }

        var plateSettings = new SortedDictionary<int, IReadOnlyList<KeyValuePair<string, string>>>();
        List<Plate> plates = BuildPlates(objects, plateSettings);
        return new Result(objects, plates, new System.Collections.ObjectModel.ReadOnlyDictionary<int, IReadOnlyList<KeyValuePair<string, string>>>(plateSettings), objectKeys,
            i => BuildObject(objectNodes[i], instances[i], bare: true));
    }

    private void IndexNodes()
    {
        foreach (ModelPart p in parts)
        {
            foreach (ObjectDef o in p.Objects)
            {
                nodeIndex[(p, o.Id)] = nodes.Count;
                nodes.Add(o);
                nodePart.Add(p);
            }
        }

        children = new int[nodes.Count][];
        childTransforms = new AffineRaw[nodes.Count][];
        for (int i = 0; i < nodes.Count; i++)
        {
            List<ComponentRef>? comps = nodes[i].Components;
            if (comps is null)
            {
                children[i] = [];
                childTransforms[i] = [];
                continue;
            }

            children[i] = new int[comps.Count];
            childTransforms[i] = new AffineRaw[comps.Count];
            for (int c = 0; c < comps.Count; c++)
            {
                ModelPart target = comps[c].Path is null ? nodePart[i] : PartOf(comps[c].Path!, nodePart[i].Path);
                children[i][c] = NodeOf(target, comps[c].ObjectId, nodePart[i].Path);
                childTransforms[i][c] = comps[c].Transform;
            }
        }
    }

    private ModelPart PartOf(string ppath, string from)
    {
        string? t = Opc.Resolve(root.Path, ppath);
        ModelPart? p = t is not null && partIndex.TryGetValue(SlicerNet.Core.Mdl.Zip.PartNames.FoldAscii(t), out ModelPart? found) ? found : null;
        return p ?? throw new ImportException(MdlCodes.OpcMissing, "p:path does not resolve to a model part", from);
    }

    private int NodeOf(ModelPart p, int id, string from) =>
        nodeIndex.TryGetValue((p, id), out int i) ? i : throw new ImportException(MdlCodes.Ref, "objectid not found in the target model part", from);

    // 自底向上的饱和计数（上限 + 1 即饱和），显式栈，白/灰/黑判环。
    private void ComputeCounts()
    {
        int n = nodes.Count;
        subParts = new long[n];
        subTris = new long[n];

        var color = new byte[n];
        long capP = opt.MaxParts + 1L, capT = opt.MaxTriangles + 1L;
        var stack = new Stack<(int Node, int Next)>();
        for (int s = 0; s < n; s++)
        {
            if (color[s] != 0)
            {
                continue;
            }

            stack.Push((s, 0));
            color[s] = 1;
            while (stack.Count > 0)
            {
                (int v, int next) = stack.Pop();
                if (next < children[v].Length)
                {
                    stack.Push((v, next + 1));
                    int c = children[v][next];
                    if (color[c] == 1)
                    {
                        throw new ImportException(MdlCodes.Cycle, "component references form a cycle", nodePart[v].Path);
                    }

                    if (color[c] == 0)
                    {
                        color[c] = 1;
                        stack.Push((c, 0));
                    }

                    continue;
                }

                color[v] = 2;
                if (nodes[v].Mesh is MeshSource m)
                {
                    subParts[v] = 1;
                    subTris[v] = m.TriangleCount;
                }
                else
                {
                    long sp = 0, st = 0;
                    foreach (int c in children[v])
                    {
                        sp = Math.Min(capP, sp + subParts[c]);
                        st = Math.Min(capT, st + subTris[c]);
                    }

                    subParts[v] = sp;
                    subTris[v] = st;
                }
            }
        }
    }

    private ModelObject BuildObject(int node, List<Instance> inst, bool bare = false)
    {
        ObjectDef o = nodes[node];

        StyleAObject? so = null;
        if (!bare && styleA is not null && ReferenceEquals(nodePart[node], root))
        {
            for (int i = 0; i < styleA.Objects.Count; i++)
            {
                if (styleA.Objects[i].Id == o.Id)
                {
                    so = styleA.Objects[i];
                    break;
                }
            }
        }

        // 零件照原版按广度优先展开组件树（只有网格的节点成为零件），第 i 个零件先配风格 A 第 i 个零件条目（编号相同时），否则配编号相同的第一个条目；
        // 配不上的零件没有零件设置，多余的条目不用，都不报错〔Lix 3bd21e04 bbs_3mf.cpp〕。
        var result = new List<Part>();
        Emit(node, so, result);

        string name = so?.Name ?? o.Name;
        IReadOnlyList<KeyValuePair<string, string>> settings = so?.Settings ?? [];
        if (so is null && !bare && colorExtruder.TryGetValue(o.Pid, out int e))
        {
            // 没有风格 A 物体条目的物体照原版按 pid 所指颜色组定耗材（越界由 P2 照原版收回 1 号）〔Lix：bbs_3mf.cpp〕
            settings = [new("extruder", e.ToString(System.Globalization.CultureInfo.InvariantCulture))];
        }

        return new ModelObject(o.IdText, name, result, inst, settings);
    }

    /// <summary>颜色组定耗材：各模型部件的颜色组合并（子模型先、同 id 不覆盖，根模型后、同 id 覆盖），按组 id 升序，颜色串第一次出现时编下一个耗材号（从 1 起），同色的组共用一个号〔Lix：bbs_3mf.cpp〕。</summary>
    private Dictionary<int, int> ColorExtruders()
    {
        var groups = new SortedDictionary<int, string>();
        foreach (ModelPart p in parts)
        {
            if (!ReferenceEquals(p, root))
            {
                foreach ((int id, string color) in p.ColorGroups)
                {
                    groups.TryAdd(id, color);
                }
            }
        }

        foreach ((int id, string color) in root.ColorGroups)
        {
            groups[id] = color;
        }

        var byColor = new Dictionary<string, int>(StringComparer.Ordinal);
        var result = new Dictionary<int, int>();
        foreach ((int id, string color) in groups)
        {
            if (!byColor.TryGetValue(color, out int e))
            {
                e = byColor.Count + 1;
                byColor[color] = e;
            }

            result[id] = e;
        }

        return result;
    }

    // 从 start 起深度优先产出网格叶子；只进入产生零件的子树。
    private void Emit(int start, StyleAObject? so, List<Part> result)
    {
        var queue = new Queue<(int Node, ChainLink? Chain)>();
        queue.Enqueue((start, null));
        int index = 0;
        while (queue.Count > 0)
        {
            (int v, ChainLink? ch) = queue.Dequeue();
            if (subParts[v] == 0)
            {
                continue;
            }

            if (nodes[v].Mesh is MeshSource m)
            {
                if (++partCount > opt.MaxParts)
                {
                    throw new ImportException(MdlCodes.LimitExpandParts, $"expanded part count exceeds {opt.MaxParts}", nodePart[v].Path);
                }

                triCount += m.TriangleCount;
                MemoryCheck.Reserve(32L * m.TriangleCount); // 展开出的部件网格：下标与坐标约 32 字节一个三角形；内存不够时先报（MemoryCheck）
                if (triCount > opt.MaxTriangles)
                {
                    throw new ImportException(MdlCodes.LimitExpandTriangles, $"expanded triangle count exceeds {opt.MaxTriangles}", nodePart[v].Path);
                }

                StyleAPart? sp = null;
                if (so is not null)
                {
                    int id = nodes[v].Id;
                    sp = index < so.Parts.Count && so.Parts[index].Id == id ? so.Parts[index] : so.Parts.Find(q => q.Id == id);
                    if (sp is null)
                    {
                        report.Warn(MdlCodes.WarnPrjPartMissing, "Metadata/model_settings.config");
                    }
                }

                index++;
                result.Add(MakePart(nodes[v], m, ch, sp));
                continue;
            }

            // 组件按出现次序入队；不产生零件的子树不建链节点。
            for (int c = 0; c < children[v].Length; c++)
            {
                if (subParts[children[v][c]] > 0)
                {
                    queue.Enqueue((children[v][c], NewLink(childTransforms[v][c], ch, v)));
                }
            }
        }
    }

    // 每建一个链节点即计数，越过上限立即中止（与零件、三角形上限同为"边展开边计数"）。
    private ChainLink NewLink(AffineRaw t, ChainLink? parent, int at)
    {
        if (++linkCount > MaxLinks)
        {
            throw new ImportException(MdlCodes.LimitExpandParts, $"expanded component chain nodes exceed {MaxLinks}", nodePart[at].Path);
        }

        return new ChainLink(t, parent);
    }

    /// <summary>
    /// 风格 A <c>part@subtype</c> → 零件类型〔Lix Model.cpp ModelVolume::type_from_string〕。<c>negative_part</c> 照原版为负体积；
    /// 精确接缝六类（强：<c>precise_seam_center</c> / <c>_left</c> / <c>_right</c>；弱：<c>precise_seam_enforced</c> / <c>_blocked</c> /
    /// <c>_neutral</c>）照原版为不打印的辅助体；
    /// 原版不认得的写法（含缺省）照原版按普通零件。
    /// </summary>
    internal static PartKind KindOfSubtype(string? subtype) => subtype switch
    {
        "normal_part" => PartKind.Printable,
        "modifier_part" => PartKind.Modifier,

        // 支撑阻断 / 增强体（原版类型名〔Lix：Model.cpp〕）。不打印；不开支撑时不影响出件。
        "support_blocker" => PartKind.SupportBlocker,
        "support_enforcer" => PartKind.SupportEnforcer,
        "negative_part" => PartKind.NegativeVolume,
        "precise_seam_center" => PartKind.PreciseSeamCenter,
        "precise_seam_left" => PartKind.PreciseSeamLeft,
        "precise_seam_right" => PartKind.PreciseSeamRight,
        "precise_seam_enforced" => PartKind.PreciseSeamEnforced,
        "precise_seam_blocked" => PartKind.PreciseSeamBlocked,
        "precise_seam_neutral" => PartKind.PreciseSeamNeutral,
        _ => PartKind.Printable,
    };

    private static bool IsListedSubtype(string? subtype) => subtype is "normal_part" or "modifier_part" or "support_blocker" or "support_enforcer" or "negative_part"
        || IsPreciseSeam(subtype);

    private static bool IsPreciseSeam(string? subtype) => subtype is "precise_seam_center" or "precise_seam_left" or "precise_seam_right"
        or "precise_seam_enforced" or "precise_seam_blocked" or "precise_seam_neutral";

    private Part MakePart(ObjectDef o, MeshSource m, ChainLink? chain, StyleAPart? sp)
    {
        PartKind kind;
        string kindText;
        if (sp is not null)
        {
            // 零件类型照原版：subtype 之后，metadata 中的 volume_type / part_type（旧格式）按文档顺序覆盖；
            // 最终为修饰体且 precise_seam_type 是精确接缝类型时改为该类型〔Lix：bbs_3mf.cpp〕。
            string? subtype = sp.Subtype;
            string? seam = null;
            foreach (KeyValuePair<string, string> kv in sp.Settings)
            {
                if (kv.Key is "volume_type" or "part_type")
                {
                    subtype = kv.Value;
                }
                else if (kv.Key == "precise_seam_type")
                {
                    seam = kv.Value;
                }
            }

            if (KindOfSubtype(subtype) == PartKind.Modifier && IsPreciseSeam(seam))
            {
                subtype = seam;
            }

            kindText = subtype ?? string.Empty;
            kind = KindOfSubtype(subtype);
            if (kind == PartKind.Unknown || !IsListedSubtype(subtype))
            {
                report.Warn(MdlCodes.WarnPrjSubtype, "Metadata/model_settings.config");
            }
        }
        else
        {
            // 没有风格 A 零件条目时照原版一律为可打印零件，核心类型 other 也不例外〔Lix：bbs_3mf.cpp VolumeMetadata 缺省 MODEL_PART；读入不看对象类型〕。
            kindText = o.Type;
            kind = PartKind.Printable;
        }

        string name = o.Name;
        var settings = new List<KeyValuePair<string, string>>();
        if (sp is not null)
        {
            foreach (KeyValuePair<string, string> kv in sp.Settings)
            {
                if (kv.Key == "name")
                {
                    name = kv.Value;
                }
                else if (kv.Key is "volume_type" or "part_type" or "precise_seam_type" || kv.Key.StartsWith("precise_seam_config:", StringComparison.Ordinal))
                {
                    // 类型键不入配置；精确接缝的休眠设置原版只在零件确为精确接缝时启用，而辅助体不是区域、设置不参与出件，一律不收
                    continue;
                }
                else
                {
                    settings.Add(kv);
                }
            }
        }

        return new Part(o.IdText, name, kind, kindText, m, TriangleSubset.All, chain, settings) { SurfaceEmboss = sp?.SurfaceEmboss ?? false, SurfaceEmbossDepthMm = sp?.SurfaceEmbossDepthMm ?? 0, Emboss = sp?.Emboss };
    }

    private List<Plate> BuildPlates(List<ModelObject> objects, SortedDictionary<int, IReadOnlyList<KeyValuePair<string, string>>> settings)
    {
        var plates = new List<Plate>();
        if (styleA is null || styleA.Plates.Count == 0)
        {
            var all = new List<(int, int)>();
            for (int i = 0; i < objects.Count; i++)
            {
                for (int k = 0; k < objects[i].Instances.Count; k++)
                {
                    all.Add((i, k));
                }
            }

            plates.Add(new Plate(1, all) { Synthesized = true });
            settings[1] = [];
            return plates;
        }

        const string Path = "Metadata/model_settings.config";
        var plateNumbers = new HashSet<int>();
        var seen = new HashSet<(int, int)>();
        var objIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < objects.Count; i++)
        {
            objIndex.TryAdd(objects[i].Id, i);
        }

        foreach (StyleAPlate sp in styleA.Plates)
        {
            if (sp.PlaterId is null || !StNumber.TryParseIndex(sp.PlaterId, out int number, out _))
            {
                throw new ImportException(MdlCodes.PrjPlate, "plater_id missing or not a decimal integer", Path);
            }

            if (!plateNumbers.Add(number))
            {
                throw new ImportException(MdlCodes.PrjPlate, "duplicate plater_id", Path);
            }

            var members = new List<(int, int)>();
            foreach ((string? oid, string? iid) in sp.Members)
            {
                int oi = oid is not null && objIndex.TryGetValue(oid, out int found) ? found : -1;

                if (oi < 0 || iid is null || !StNumber.TryParseIndex(iid, out int ii, out _) || ii >= objects[oi].Instances.Count)
                {
                    throw new ImportException(MdlCodes.PrjPlate, "plate member references a missing object or instance", Path);
                }

                if (!seen.Add((oi, ii)))
                {
                    throw new ImportException(MdlCodes.PrjPlateDup, "instance appears on more than one plate", Path);
                }

                members.Add((oi, ii));
            }

            plates.Add(new Plate(number, members));
            settings[number] = sp.Settings.ToArray();
        }

        // 盘号须恰为 1..N（N = 盘记录数），否则原版整份读入失败〔Lix 3bd21e04：bbs_3mf.cpp "invalid plate index"〕。
        foreach (int number in plateNumbers)
        {
            if (number < 1 || number > plateNumbers.Count)
            {
                throw new ImportException(MdlCodes.PrjPlate, "plater_id values are not 1.." + plateNumbers.Count.ToString(CultureInfo.InvariantCulture), Path);
            }
        }

        return plates;
    }
}
