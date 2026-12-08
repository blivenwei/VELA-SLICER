using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline.Stages;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Pipeline;

/// <summary>P1 适配器为 P2 求出的耗材集合与塔高界。全部是静态量：只读配置与 P0 的放置结果，不切片。</summary>
internal static class SupportFilamentSets
{
    internal static readonly string[] FeatureKeys =
        ["outer_wall_filament_id", "inner_wall_filament_id", "sparse_infill_filament_id", "internal_solid_filament_id", "top_surface_filament_id", "bottom_surface_filament_id"];

    // 旧键名读入时已照原版改写为六键，这里不再另计。

    /// <summary>
    /// U_all：全任务与按物体两份，逻辑耗材号（0 起）升序，"宁多不少"：零件与物体的 <c>extruder</c>、各层级的六键与高度范围（非 0）、有支撑材料时的两个支撑耗材键
    /// （为 0 而支撑限定生效时为限定解析出的耗材，<paramref name="filamentHeads"/> 为各耗材的生效头）、多色涂色零件涂到的耗材。
    /// 不能解析的取值不计（由各自的判定行拒绝）；大于 N 的计耗材 1，零件与物体的 <c>extruder</c> ≤ 0 为继承（照原版）。
    /// </summary>
    /// <param name="mixed">混色：取值与涂色状态按 N + 启用行数收（原版按总耗材数夹取），结果中的虚拟号换成它可能解析到的全部物理耗材；为 null 时按 N。</param>
    internal static (int[] All, int[][] PerObject) UsedAll(Scene scene, EffectiveConfig effective, int filamentCount, IReadOnlyList<int> filamentHeads, Mixed.MixedSlicing? mixed = null)
    {
        filamentCount = mixed?.Total ?? filamentCount;
        var global = new SortedSet<int>();
        foreach (string k in (string[])[.. FeatureKeys, "extruder"])
        {
            AddValue(global, Scalar(effective, k), filamentCount);
        }

        var perObject = new int[scene.Objects.Count][];
        var all = new SortedSet<int>(global);
        for (int o = 0; o < scene.Objects.Count; o++)
        {
            ModelObject obj = scene.Objects[o];
            var set = new SortedSet<int>(global);
            AddSettings(set, obj.Settings, filamentCount, includeExtruder: false);

            // 支撑耗材按物体计：本物体有支撑材料（开支撑、强制支撑层或筏层）时计本物体的两个支撑耗材键，物体上没写的取工艺层〔Lix：Print.cpp support_material_extruders〕。
            AddSupport(set, obj, effective, filamentCount, filamentHeads);

            string? objectExtruder = Setting(obj.Settings, "extruder");
            foreach (Part part in obj.Parts)
            {
                if (part.Kind is not (PartKind.Printable or PartKind.Modifier))
                {
                    continue;
                }

                // 零件的生效 extruder：0 = 继承（零件 → 物体 → 1），与 M4Inputs.PartFilaments 同一口径〔Lix：Model.cpp〕。修饰体未写时不改耗材。
                string? partExtruder = Inherit(Setting(part.Settings, "extruder"));
                string? text = partExtruder ?? (part.Kind == PartKind.Printable ? Inherit(objectExtruder) ?? "1" : null);
                AddValue(set, text, filamentCount);
                AddSettings(set, part.Settings, filamentCount, includeExtruder: false);
                AddPainted(set, part, filamentCount);
            }

            foreach (HeightRange range in obj.HeightRanges)
            {
                AddSettings(set, range.Settings, filamentCount, includeExtruder: true); // extruder 0 = 不覆盖，AddValue 不计
            }

            perObject[o] = mixed is null ? [.. set] : mixed.Expand([.. set]);
            all.UnionWith(perObject[o]);
        }

        // 所选盘逐层自定义 G-code 的换料条目照原版计入 U_all（不论模式；耗材号 1 ≤ e ≤ 总耗材数）〔Lix Print.cpp extruders(true)〕，
        // 用到耗材、关塔归一与塔都按它。耗材号 ≤ 0 的不计（PrintFilaments 已按"不止一个"处理）。
        foreach (CustomGcodeItem item in scene.SelectedCustomGcodes?.Items ?? [])
        {
            if (item.Type == CustomGcodeItem.ToolChange && item.Extruder >= 1 && item.Extruder <= filamentCount)
            {
                all.Add(item.Extruder - 1);
            }
        }

        return (mixed is null ? [.. all] : mixed.Expand([.. all]), perObject);
    }

    /// <summary>
    /// <see cref="UsedAll"/> 按来源分开（同一遍历、同一取值规则）：物体的"自身用途"（全局种子、物体六键、零件 extruder 与六键）、"其他用途"（支撑与界面、修饰体、涂色、高度范围）、盘级（逐层自定义 G-code 换料）。
    /// 每份照 <see cref="UsedAll"/> 做混色展开，故每个物体两份之并等于它的按物体集合，盘级加各物体之并等于全任务集合。
    /// </summary>
    internal static (int[][] Own, int[][] Other, int[] Plate) UsedBySource(Scene scene, EffectiveConfig effective, int filamentCount, IReadOnlyList<int> filamentHeads, Mixed.MixedSlicing? mixed = null)
    {
        filamentCount = mixed?.Total ?? filamentCount;
        var global = new SortedSet<int>();
        foreach (string k in (string[])[.. FeatureKeys, "extruder"])
        {
            AddValue(global, Scalar(effective, k), filamentCount);
        }

        int[] Done(SortedSet<int> set) => mixed is null ? [.. set] : mixed.Expand([.. set]);
        var own = new int[scene.Objects.Count][];
        var other = new int[scene.Objects.Count][];
        for (int o = 0; o < scene.Objects.Count; o++)
        {
            ModelObject obj = scene.Objects[o];
            var mine = new SortedSet<int>(global);
            var rest = new SortedSet<int>();
            AddSettings(mine, obj.Settings, filamentCount, includeExtruder: false);
            AddSupport(rest, obj, effective, filamentCount, filamentHeads);
            string? objectExtruder = Setting(obj.Settings, "extruder");
            foreach (Part part in obj.Parts)
            {
                if (part.Kind is not (PartKind.Printable or PartKind.Modifier))
                {
                    continue;
                }

                SortedSet<int> target = part.Kind == PartKind.Printable ? mine : rest;
                string? partExtruder = Inherit(Setting(part.Settings, "extruder"));
                string? text = partExtruder ?? (part.Kind == PartKind.Printable ? Inherit(objectExtruder) ?? "1" : null);
                AddValue(target, text, filamentCount);
                AddSettings(target, part.Settings, filamentCount, includeExtruder: false);
                AddPainted(rest, part, filamentCount);
            }

            foreach (HeightRange range in obj.HeightRanges)
            {
                AddSettings(rest, range.Settings, filamentCount, includeExtruder: true);
            }

            own[o] = Done(mine);
            other[o] = Done(rest);
        }

        var plate = new SortedSet<int>();
        foreach (CustomGcodeItem item in scene.SelectedCustomGcodes?.Items ?? [])
        {
            if (item.Type == CustomGcodeItem.ToolChange && item.Extruder >= 1 && item.Extruder <= filamentCount)
            {
                plate.Add(item.Extruder - 1);
            }
        }

        return (own, other, Done(plate));
    }

    /// <summary>零件涂到的状态 1 ~ N 按耗材号计；大于 N 的照原版丢弃（分割不用，不同于 <see cref="AddValue"/> 的收回 1 号）。没有涂色数据时不计。</summary>
    private static void AddPainted(SortedSet<int> set, Part part, int filamentCount)
    {
        IReadOnlyList<bool> used = PaintTree.UsedStates(part);
        for (int s = 1; s < used.Count && s <= filamentCount; s++)
        {
            if (used[s])
            {
                set.Add(s - 1);
            }
        }
    }

    /// <summary>
    /// 本物体有支撑材料（开支撑、强制支撑层或筏层，按物体取值，物体上没写的取工艺层）时计它的两个支撑耗材键（非 0）；为 0 而支撑限定生效时计限定解析出的耗材
    /// 〔Lix：Print.cpp support_material_extruders、has_support_material〕。
    /// </summary>
    private static void AddSupport(SortedSet<int> set, ModelObject obj, EffectiveConfig effective, int filamentCount, IReadOnlyList<int> filamentHeads)
    {
        string? Own(string key) => Setting(obj.Settings, key) ?? Scalar(effective, key);
        if (!(IsTrue(Own("enable_support")) || NonZero(Own("enforce_support_layers")) || NonZero(Own("raft_layers"))))
        {
            return;
        }

        AddValue(set, Own("support_filament"), filamentCount);
        AddValue(set, Own("support_interface_filament"), filamentCount);
        Support.SupportRestriction? restriction = Support.SupportRestriction.FromText(
            Own("support_nozzle_diameter"), Own("support_base_material"), Own("support_interface_material"),
            Line(effective, "nozzle_diameter"), Line(effective, "filament_type"), Line(effective, "filament_soluble"), filamentHeads);
        foreach ((string key, bool interfaceRole) in (ReadOnlySpan<(string, bool)>)[("support_filament", false), ("support_interface_filament", true)])
        {
            if (restriction is not null && Own(key) is string t && TryWhole(t, out long v) && v == 0 && restriction.Resolve(interfaceRole) is int r and > 0)
            {
                set.Add(r - 1);
            }
        }
    }

    /// <summary>
    /// 关塔归一（<c>normalize_fdm_2</c>）所用耗材，对应原版 <c>Print::extruders(true)</c>〔Lix：PrintApply.cpp、Print.cpp〕，逻辑耗材号（0 起）升序：
    /// 各零件与修饰体的耗材、物体高度范围的 <c>extruder</c>、支撑耗材、涂色零件涂到的耗材、所选盘逐层自定义 G-code 的换料条目。用途耗材不计：
    /// 原版命令行只 apply 一次，两次求数时区域都未建，只靠用途键成为多色的件照原版关塔、按无塔出件（U_all 仍含用途耗材）。
    /// 零件自身耗材一律计入：原版在全部面已涂时不计，但宽度裁切等会让内部仍是自身耗材，宁多勿少。耗材号 ≤ 0 的换料条目返回 null（调用方按"不止一个"处理）。
    /// </summary>
    /// <param name="mixed">混色：取值与涂色状态按 N + 启用行数收，虚拟号照原版 <c>extruders(true)</c> 各计一个、不展开。</param>
    internal static int[]? PrintFilaments(Scene scene, EffectiveConfig effective, int filamentCount, IReadOnlyList<int> filamentHeads, Mixed.MixedSlicing? mixed = null)
    {
        filamentCount = mixed?.Total ?? filamentCount;
        ArgumentNullException.ThrowIfNull(scene);
        var all = new SortedSet<int>();
        // 所选盘逐层自定义 G-code 的换料条目照原版计入（耗材号 ≤ 耗材数，不论模式）。耗材号 ≤ 0 时原版以无符号
        // 下标 extruder − 1 计入一个越界的号（集合多出一个元素）：按"不止一个"返回 null。
        foreach (CustomGcodeItem item in scene.SelectedCustomGcodes?.Items ?? [])
        {
            if (item.Type != CustomGcodeItem.ToolChange || item.Extruder > filamentCount)
            {
                continue;
            }

            if (item.Extruder <= 0)
            {
                return null;
            }

            all.Add(item.Extruder - 1);
        }

        for (int o = 0; o < scene.Objects.Count; o++)
        {
            ModelObject obj = scene.Objects[o];
            string objectExtruder = Inherit(Setting(obj.Settings, "extruder")) ?? "1";
            foreach (Part part in obj.Parts)
            {
                if (part.Kind is PartKind.Printable or PartKind.Modifier)
                {
                    AddValue(all, Inherit(Setting(part.Settings, "extruder")) ?? objectExtruder, filamentCount);
                    AddPainted(all, part, filamentCount);
                }
            }

            foreach (HeightRange range in obj.HeightRanges)
            {
                AddValue(all, Setting(range.Settings, "extruder"), filamentCount);
            }

            AddSupport(all, obj, effective, filamentCount, filamentHeads);
        }

        return [.. all];
    }

    /// <summary>
    /// H_up（全部实例末层层顶的最大值）与 H_lo（"确定有换刀"的最高层层顶）。层高读不出或不为正时两者都为 null（P2 另报 <c>CONFIG_UNREADABLE</c> / 层高错误）。
    /// </summary>
    /// <param name="filamentOf">零件的生效逻辑耗材（P1 的 PartFilaments，与 P3 同一函数）；无效时为 null。</param>
    internal static (long? Upper, long? Lower) TowerHeights(PreparedScene prepared, Scene scene, EffectiveConfig effective, long? firstLayerNm, long? layerNm, Func<int, int, FilamentId?> filamentOf)
    {
        if (firstLayerNm is not long h0 || layerNm is not long h || h0 <= 0 || h <= 0)
        {
            return (null, null);
        }

        long? upper = null;
        foreach (ObjectInfo obj in prepared.Objects.Objects)
        {
            foreach (ObjectInstanceInfo inst in obj.Instances)
            {
                if (inst.PlanHeightNm is long zTop && SupportAndPreSliceStage.LastLayerTop(zTop, h0, h) is long t && (upper is null || t > upper.Value))
                {
                    upper = t;
                }
            }
        }

        if (upper is not long top)
        {
            return (null, null);
        }

        return (top, LowerHeight(prepared, scene, effective, h0, h, top, filamentOf));
    }

    /// <summary>
    /// H_lo：只看"简单零件"——可打印、包围盒与同实例的修饰体 / 负体积 / 未知零件的包围盒都不相交（相交即不算，宁可偏低）、
    /// 六键在工艺 / 物体 / 零件层级都为 0 或等于零件耗材、任务没有高度范围与涂色。第 k 层"确定有换刀"当且仅当至少两个不同耗材的
    /// 简单零件满足 z_min &lt; p_k &lt; z_max（打印坐标，严格不等；全部实例一起计）。没有这样的层时为 0。
    /// </summary>
    private static long LowerHeight(PreparedScene prepared, Scene scene, EffectiveConfig effective, long h0, long h, long top, Func<int, int, FilamentId?> filamentOf)
    {
        if (scene.Features.HasLayerConfigRanges || scene.Features.HasColorPainting || HasFeatureKeys(effective) || ZaaAnywhere(scene, effective))
        {
            return 0;
        }

        var simple = new List<(int Filament, long Lo, long Hi)>();
        var byInstance = new SortedDictionary<(int, int), List<PreparedPart>>(); // 按（物体，实例）有序，结果与枚举次序无关
        foreach (PreparedPart p in prepared.Parts)
        {
            (int, int) key = (p.ObjectIndex.Value, p.InstanceIndex.Value);
            if (!byInstance.TryGetValue(key, out List<PreparedPart>? list))
            {
                byInstance[key] = list = [];
            }

            list.Add(p);
        }

        foreach (List<PreparedPart> parts in byInstance.Values)
        {
            long zb = long.MaxValue;
            foreach (PreparedPart p in parts)
            {
                if (p.Kind == ScenePartKind.Printable)
                {
                    zb = Math.Min(zb, p.Mesh.Bounds().Min.Z);
                }
            }

            zb = Math.Max(zb, prepared.TaskOffset.Z);

            foreach (PreparedPart p in parts)
            {
                if (p.Kind != ScenePartKind.Printable || !p.InstancePrintable || (p.Filament ?? filamentOf(p.ObjectIndex.Value, p.PartIndex.Value)) is not FilamentId f || !IsSimple(p, parts, scene))
                {
                    continue;
                }

                BoundingBox3 b = p.Mesh.Bounds();
                simple.Add((f.Value, b.Min.Z - zb, b.Max.Z - zb));
            }
        }

        int last = checked((int)((top - h0) / h));
        for (int k = last; k >= 0; k--)
        {
            long bottom = k == 0 ? 0 : h0 + ((k - 1) * h);
            long t = h0 + (k * h);
            long pk = LayerSet.SliceHeight(bottom, t);
            int first = -1;
            foreach ((int fil, long lo, long hi) in simple)
            {
                if (lo < pk && pk < hi)
                {
                    if (first < 0)
                    {
                        first = fil;
                    }
                    else if (fil != first)
                    {
                        return t;
                    }
                }
            }
        }

        return 0;
    }

    private static bool IsSimple(PreparedPart p, List<PreparedPart> instanceParts, Scene scene)
    {
        BoundingBox3 b = p.Mesh.Bounds();
        foreach (PreparedPart q in instanceParts)
        {
            if (q.Kind is ScenePartKind.Modifier or ScenePartKind.NegativeVolume or ScenePartKind.Unknown && Overlaps(b, q.Mesh.Bounds()))
            {
                return false;
            }
        }

        ModelObject obj = scene.Objects[p.ObjectIndex.Value];
        return !HasFeatureKeys(obj.Settings) && !HasFeatureKeys(obj.Parts[p.PartIndex.Value].Settings);
    }

    /// <summary>闭区间相交（含接触）：接触也按"相交"处理，简单零件因此只会更少。</summary>
    private static bool Overlaps(BoundingBox3 a, BoundingBox3 b) =>
        !a.IsEmpty && !b.IsEmpty
        && a.Min.X <= b.Max.X && b.Min.X <= a.Max.X
        && a.Min.Y <= b.Max.Y && b.Min.Y <= a.Max.Y
        && a.Min.Z <= b.Max.Z && b.Min.Z <= a.Max.Z;

    internal static (int[] All, int[][] PerObject) WithRoles(int[] all, int[][] perObject, IReadOnlyList<SortedSet<int>> roles)
    {
        ArgumentNullException.ThrowIfNull(all);
        ArgumentNullException.ThrowIfNull(perObject);
        ArgumentNullException.ThrowIfNull(roles);
        var global = new SortedSet<int>(all);
        var result = new int[perObject.Length][];
        for (int o = 0; o < perObject.Length; o++)
        {
            var set = new SortedSet<int>(perObject[o]);
            if (o < roles.Count)
            {
                set.UnionWith(roles[o]);
            }

            global.UnionWith(set);
            result[o] = [.. set];
        }

        return ([.. global], result);
    }

    /// <summary>Z 抗锯齿在工艺 / 物体 / 零件任一层开着：开着的物体第 1 层起在层底 + <c>zaa_min_z</c> 处切，不在 p_k，H_lo 不按 p_k 估、取 0（宁可偏低）。</summary>
    private static bool ZaaAnywhere(Scene scene, EffectiveConfig effective)
    {
        if (IsTrue(Scalar(effective, "zaa_enabled")))
        {
            return true;
        }

        foreach (ModelObject o in scene.Objects)
        {
            if (IsTrue(Setting(o.Settings, "zaa_enabled")))
            {
                return true;
            }

            foreach (Part part in o.Parts)
            {
                if (IsTrue(Setting(part.Settings, "zaa_enabled")))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasFeatureKeys(EffectiveConfig effective)
    {
        foreach (string k in FeatureKeys)
        {
            if (NonZero(Scalar(effective, k)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasFeatureKeys(IReadOnlyList<KeyValuePair<string, string>> settings)
    {
        foreach (string k in FeatureKeys)
        {
            if (NonZero(Setting(settings, k)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>非 0：能解析为非 0 整数，或者不能解析（不能解析按"可能改耗材"处理）。</summary>
    private static bool NonZero(string? text) => text is not null && (!TryWhole(text, out long v) || v != 0);

    private static void AddSettings(SortedSet<int> set, IReadOnlyList<KeyValuePair<string, string>> settings, int filamentCount, bool includeExtruder)
    {
        foreach (string k in FeatureKeys)
        {
            AddValue(set, Setting(settings, k), filamentCount);
        }

        if (includeExtruder)
        {
            AddValue(set, Setting(settings, "extruder"), filamentCount);
        }
    }

    /// <summary>1…N 的整数加入集合（转为 0 起）；0、空、不能解析或越界不计。</summary>
    private static void AddValue(SortedSet<int> set, string? text, int filamentCount)
    {
        // 大于 N 的取值照原版收回到耗材 1（M4Inputs.PartFilaments、SupportConfig 同一口径），否则 U_all 漏耗材 1。
        if (text is not null && TryWhole(text, out long v) && v >= 1)
        {
            set.Add(v <= filamentCount ? (int)v - 1 : 0);
        }
    }

    private static bool TryWhole(string text, out long value) =>
        long.TryParse(text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);

    internal static bool IsTrue(string? text) => text is not null && (text.Trim() == "1" || string.Equals(text.Trim(), "true", StringComparison.OrdinalIgnoreCase));

    private static string? Line(EffectiveConfig effective, string key) => effective.Get(key)?.LineText();

    internal static string? Scalar(EffectiveConfig effective, string key)
    {
        EffectiveValue? v = effective.Get(key);
        return v is null || v.IsUnparsed || v.Count == 0 ? (v is null ? effective.GetUnrecognizedText(key) : null) : v.Texts[0];
    }

    private static string? Inherit(string? extruder) => extruder is not null && TryWhole(extruder, out long v) && v <= 0 ? null : extruder;

    internal static string? Setting(IReadOnlyList<KeyValuePair<string, string>> settings, string key)
    {
        string? v = null;
        foreach (KeyValuePair<string, string> kv in settings)
        {
            if (kv.Key == key)
            {
                v = kv.Value;
            }
        }

        return v;
    }
}
