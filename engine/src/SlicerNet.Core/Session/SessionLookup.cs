using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SlicerNet.Core.Mdl;

namespace SlicerNet.Core.Session;

/// <summary>
/// 会话状态上的只读查询（scene-validation、wipe-tower-estimate 共用）：按"部件 → 对象 → 会话配置"取生效值，取对象用到的耗材。值为原版序列化文本；
/// 会话配置取原值（<see cref="SessionConfig.TryGetExact"/>），数值按原文读、不按 %g 舍入。调用方传对象 / 部件的 <c>ExactConfig</c>。
/// </summary>
internal static class SessionLookup
{
    /// <summary>键的生效文本：依次查 <paramref name="scopes"/>（部件、对象设置），都没有时取会话配置；都没有为 null。</summary>
    public static string? Text(SessionConfig cfg, string key, params ImmutableSortedDictionary<string, string>?[] scopes)
    {
        foreach (ImmutableSortedDictionary<string, string>? s in scopes)
        {
            if (s is not null && s.TryGetValue(key, out string? v))
            {
                return v;
            }
        }

        return cfg.TryGetExact(key, out string g) ? g : null;
    }

    /// <summary>布尔键（原版序列化为 1 / 0）；读不到为 false。</summary>
    public static bool Bool(SessionConfig cfg, string key, params ImmutableSortedDictionary<string, string>?[] scopes) =>
        Text(cfg, key, scopes) is string t && NativeOptionCodec.TrimC(t) is "1" or "true";

    /// <summary>数值键（标量，或向量的首元素；百分比取数值本身）；读不到为 <paramref name="fallback"/>。</summary>
    public static double Number(SessionConfig cfg, string key, double fallback, params ImmutableSortedDictionary<string, string>?[] scopes)
    {
        if (Text(cfg, key, scopes) is not string t)
        {
            return fallback;
        }

        if (NativeOptionCodec.TryGetSpec(key, out NativeOptionSpec spec) && spec.IsVector)
        {
            return NativeOptionCodec.TryGetExactItems(key, t, out string[] items) && items.Length > 0 && NativeOptionCodec.TryNumber(items[0], true, out double first, out _) ? first : fallback;
        }

        return NativeOptionCodec.TryNumber(NativeOptionCodec.TrimC(t), true, out double v, out _) ? v : fallback;
    }

    /// <summary>数值向量键的各元素（布尔元素按 1 / 0）；读不到为空表。</summary>
    public static List<double> Numbers(SessionConfig cfg, string key)
    {
        var list = new List<double>();
        if (cfg.TryGetExact(key, out string t) && NativeOptionCodec.TryGetExactItems(key, t, out string[] items))
        {
            foreach (string item in items)
            {
                string s = NativeOptionCodec.TrimC(item);
                list.Add(s == "true" ? 1 : NativeOptionCodec.TryNumber(s, true, out double d, out _) ? d : 0);
            }
        }

        return list;
    }

    /// <summary>向量键的元素个数；读不到为 0。</summary>
    public static int Count(SessionConfig cfg, string key) =>
        cfg.TryGetExact(key, out string t) && NativeOptionCodec.TryGetExactItems(key, t, out string[] items) ? items.Length : 0;

    /// <summary>整数设置（对象或部件自身的 <c>extruder</c> 等）；没有或读不成为 0。</summary>
    public static int OwnInt(ImmutableSortedDictionary<string, string> settings, string key) =>
        settings.TryGetValue(key, out string? t) && NativeOptionCodec.TryNumber(NativeOptionCodec.TrimC(t), false, out double v, out _) ? (int)v : 0;

    public static bool IsRegionVolume(DocumentVolume v) => v.Type is DocumentVolumeType.ModelPart or DocumentVolumeType.ParameterModifier;

    public static bool HasPrintableInstance(DocumentObject o)
    {
        foreach (DocumentInstance i in o.Instances)
        {
            if (i.Printable)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>部件的生效耗材（1 起）：部件自身 <c>extruder</c> &gt; 0 取之，否则对象的，都没有为 1（照 Lix ModelVolume::extruder_id）。</summary>
    public static int VolumeExtruder(DocumentObject o, DocumentVolume v)
    {
        int own = OwnInt(v.Config, "extruder");
        if (own > 0)
        {
            return own;
        }

        int obj = OwnInt(o.Config, "extruder");
        return obj > 0 ? obj : 1;
    }

    /// <summary>部件涂色用到的状态（1 起，≤ <paramref name="filamentCount"/>）并入 <paramref name="set"/>；坏串略过（同导入时丢弃）。</summary>
    public static void AddPaintStates(DocumentVolume v, int filamentCount, ISet<int> set)
    {
        if (v.PaintColor.IsDefaultOrEmpty)
        {
            return;
        }

        foreach (int state in PaintStates(v.PaintColor))
        {
            if (state >= 1 && state <= filamentCount)
            {
                set.Add(state);
            }
        }
    }

    // 涂色用到的状态按涂色数组缓存（升序去重，含 0）：涂色串不可变，同一数组只解码一次（原版 TriangleSplittingData::used_states 在设定 / 读入涂色时算好，get_extruders 只读它）。
    // 性能：移塔、改参数后的擦料塔估算与场景检查不再逐次重解整个模型的涂色（90 万面的涂色模型每次约 1–2 s）。
    private static readonly ConditionalWeakTable<string?[], int[]> PaintStateCache = new();

    /// <summary>涂色串解出的全部叶状态（升序去重）；坏串的三角形不计，同逐次解码。</summary>
    internal static int[] PaintStates(ImmutableArray<string?> paint)
    {
        if (paint.IsDefaultOrEmpty)
        {
            return [];
        }

        return PaintStateCache.GetValue(ImmutableCollectionsMarshal.AsArray(paint)!, static texts =>
        {
            var states = new SortedSet<int>();
            var leaves = new List<PaintFacet>();
            foreach (string? text in texts)
            {
                if (string.IsNullOrEmpty(text))
                {
                    continue;
                }

                leaves.Clear();
                if (!PaintTree.TryDecode(text, default, default, default, leaves))
                {
                    continue;
                }

                foreach (PaintFacet f in leaves)
                {
                    states.Add(f.State);
                }
            }

            return [.. states];
        });
    }

    /// <summary>对象用到的耗材（1 起）并入 <paramref name="set"/>（照 Lix <c>append_model_object_filaments</c>；与管线的
    /// <c>TowerClampPlanner.PlateFilaments</c> 同一口径）：模型部件与修改器的 extruder、涂色状态；<paramref name="roles"/> 时另计按用途耗材与支撑耗材。支撑耗材为 0
    /// 而按材料或喷嘴挑选的，原版按限制挑一个耗材，此处不计（已知差异）。</summary>
    public static void AddObjectFilaments(DocumentObject o, SessionConfig cfg, ISet<int> set, bool roles)
    {
        int filamentCount = cfg.FilamentCount;
        foreach (DocumentVolume v in o.Volumes)
        {
            if (!IsRegionVolume(v))
            {
                continue;
            }

            set.Add(VolumeExtruder(o, v));
            AddPaintStates(v, filamentCount, set);
            if (roles)
            {
                AddRoles(set, cfg, v.Config, o.Config);
            }
        }

        // 高度范围的 extruder（官方 2.4.1 PartPlate::get_extruders 1879–1885 layer_config_ranges；管线 TowerClampPlanner.PlateFilaments 同计，连同按用途耗材）。
        if (o.LayerRanges is { } ranges)
        {
            foreach (DocumentLayerRange r in ranges)
            {
                int id = OwnInt(r.Config, "extruder");
                if (id > 0)
                {
                    set.Add(id);
                }

                if (roles)
                {
                    AddRoles(set, cfg, r.Config, o.Config);
                }
            }
        }

        if (!roles)
        {
            return;
        }

        bool support = Bool(cfg, "enable_support", o.Config) || Number(cfg, "enforce_support_layers", 0, o.Config) > 0 || Number(cfg, "raft_layers", 0, o.Config) > 0;
        if (support)
        {
            foreach (string key in (ReadOnlySpan<string>)["support_filament", "support_interface_filament"])
            {
                int id = (int)Number(cfg, key, 0, o.Config);
                if (id > 0)
                {
                    set.Add(id);
                }
            }
        }
    }

    /// <summary>按用途耗材的生效条件（照 Lix append_role_filaments）；取值次序：区域、对象、会话配置。</summary>
    private static void AddRoles(ISet<int> set, SessionConfig cfg, ImmutableSortedDictionary<string, string> region, ImmutableSortedDictionary<string, string> obj)
    {
        double Get(string key) => Number(cfg, key, 0, region, obj);
        void Add(string key)
        {
            int id = (int)Get(key);
            if (id > 0)
            {
                set.Add(id);
            }
        }

        double wallLoops = Get("wall_loops");
        double top = Get("top_shell_layers");
        double bottom = Get("bottom_shell_layers");
        bool sparse = Get("sparse_infill_density") >= 0.00011;
        if (wallLoops > 0 || Text(cfg, "brim_type", region, obj) is string bt && NativeOptionCodec.TrimC(bt) != "no_brim")
        {
            Add("outer_wall_filament_id");
        }

        if (wallLoops > 1)
        {
            Add("inner_wall_filament_id");
        }

        if (sparse)
        {
            Add("sparse_infill_filament_id");
        }

        if (sparse || top > 0 || bottom > 0)
        {
            Add("internal_solid_filament_id");
        }

        if (top > 0)
        {
            Add("top_surface_filament_id");
        }

        if (bottom > 0)
        {
            Add("bottom_surface_filament_id");
        }
    }
}
