using System;
using System.Collections.Generic;
using System.Text;
using SlicerNet.Core.Config;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Model;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.ToolChange;

/// <summary>一次塔位夹取的结果。原版无论坐标是否改变都把 float 值写回，因此不移动时本记录同样给出，<see cref="Moved"/> 为假。</summary>
internal sealed record TowerClamp(int PlateIndex, double FromX, double FromY, float ToX, float ToY, TowerFootprintEstimate Footprint)
{
    /// <summary>坐标是否被挪动（按原版 float 比较）；只在挪动时发 W-TC-016。</summary>
    public bool Moved => ToX != (float)FromX || ToY != (float)FromY;

    /// <summary>
    /// 写回盘向量的文本：float 的精确值取 9 位小数（去尾零）。读回换成 nm 与直接换算相同；原版写回 <c>ConfigOptionFloats</c>，后续按该值放塔。
    /// </summary>
    internal static string ElementText(float v)
    {
        Span<byte> buf = stackalloc byte[NumberFormatter.MaxExactLength];
        return Encoding.ASCII.GetString(buf[..NumberFormatter.FormatDoubleExact(v, 9, buf)]);
    }

    internal static string ElementText(double v)
    {
        Span<byte> buf = stackalloc byte[NumberFormatter.MaxExactLength];
        return Encoding.ASCII.GetString(buf[..NumberFormatter.FormatDoubleExact(v, 9, buf)]);
    }

    /// <summary>把盘向量文本的第 <see cref="PlateIndex"/> 个元素换成 <paramref name="v"/>〔Lix <c>set_at</c>：向量短于下标时先用首元素的副本补到该长度〕。</summary>
    internal string Replace(string vectorText, float v) => ReplaceAt(vectorText, PlateIndex, v);

    internal static string ReplaceAt(string vectorText, int plateIndex, float v)
    {
        var parts = new List<string>(PlateVector.Elements(vectorText));
        if (parts.Count == 0)
        {
            throw new InvalidOperationException("internal error: tower position vector has no element although it was read (D-TWC-001 3.2)");
        }

        while (parts.Count <= plateIndex)
        {
            parts.Add(parts[0]);
        }

        parts[plateIndex] = ElementText(v);
        return string.Join(',', parts);
    }

    internal Messages.MessageText Message() => Messages.MessageTable.Text(
        "W-TC-016",
        ("from_x", FormattableString.Invariant($"{FromX:0.###}")),
        ("from_y", FormattableString.Invariant($"{FromY:0.###}")),
        ("to_x", FormattableString.Invariant($"{(double)ToX:0.###}")),
        ("to_y", FormattableString.Invariant($"{(double)ToY:0.###}")),
        ("width", FormattableString.Invariant($"{Footprint.Width:0.###}")),
        ("depth", FormattableString.Invariant($"{Footprint.Depth:0.###}")),
        ("brim", FormattableString.Invariant($"{Footprint.BrimWidth:0.###}")));
}

/// <summary>
/// 一次擦拭塔自动避让：原塔位与新塔位（mm）。P2 选出后调用方以塔位覆盖重准备一次，第二次的 P2 据此发 W-TC-021。
/// <para><see cref="Reason"/> 为 <see cref="TowerRelocationReason.Bed"/> 时是 P7t 按实际塔（含 brim）出可打印区挪的，新塔位不限整毫米，第二次的 P2 发 W-TC-022。</para>
/// </summary>
public sealed record TowerRelocation(int PlateIndex, double FromX, double FromY, float ToX, float ToY, TowerRelocationReason Reason = TowerRelocationReason.Objects)
{
    /// <summary>这次挪塔之前已做过的那次挪塔（P2 避让物体之后，P7t 又判出可打印区时为第二次，<see cref="FromX"/> / <see cref="FromY"/> 为避让后的塔位）；其余为 null。</summary>
    public TowerRelocation? Previous { get; init; }

    /// <summary>用户配置的原塔位 x（mm）：挪过两次时取第一次的原塔位。</summary>
    public double OriginX => Previous?.OriginX ?? FromX;

    /// <summary>用户配置的原塔位 y（mm）：挪过两次时取第一次的原塔位。</summary>
    public double OriginY => Previous?.OriginY ?? FromY;

    /// <summary>P7t 是否还可以按实际塔出可打印区再移一次：只有 P2 避让物体的那一次（实际塔可比 P2 上界大，例如 Local-Z 子层换刀）。</summary>
    public bool AllowsFitFollowUp => Reason is TowerRelocationReason.Objects or TowerRelocationReason.Head && Previous is null;

    /// <summary>挪塔原因对应的警告码：避让物体 W-TC-021，移回可打印区 W-TC-022，避免机头碰撞物体 W-TC-025。</summary>
    internal string Code => Reason switch { TowerRelocationReason.Bed => TcCodes.WTc022, TowerRelocationReason.Head => TcCodes.WTc025, _ => TcCodes.WTc021 };

    /// <summary>挪塔原因对应的警告（P2 发出）。</summary>
    internal Pipeline.Warnings.WarningCode Warning => Reason switch { TowerRelocationReason.Bed => TcWarnings.WTc022, TowerRelocationReason.Head => TcWarnings.WTc025, _ => TcWarnings.WTc021 };

    /// <summary>W-TC-021 / W-TC-022 的消息。</summary>
    internal Messages.MessageText Message() => Messages.MessageTable.Text(
        Code,
        ("from_x", FormattableString.Invariant($"{FromX:0.###}")),
        ("from_y", FormattableString.Invariant($"{FromY:0.###}")),
        ("to_x", FormattableString.Invariant($"{(double)ToX:0.###}")),
        ("to_y", FormattableString.Invariant($"{(double)ToY:0.###}")));
}

public enum TowerRelocationReason
{
    /// <summary>P2 按上界判塔与物体 / 支撑估计重叠。</summary>
    Objects = 0,

    /// <summary>P7t 按实际塔（含 brim）判出可打印区。</summary>
    Bed = 1,

    /// <summary>跳过稀疏层时 P2 按真实机头外形判：落到压缩塔上时机头会碰物体（D-TCO-005 0.4）。</summary>
    Head = 2,
}

/// <summary>塔位夹取的规划：照原版命令行在切片前把所选盘的塔位夹回可打印区〔Lix Snapmaker_Orca.cpp〕。塔不启用、逐对象打印且多于一个可打印实例、原始坐标写坏、估算为空时返回 null（不写回）。</summary>
internal static class TowerClampPlanner
{
    public static TowerClamp? Plan(EffectiveConfig cfg, PlateContext plate, Scene scene, ObjectTable objects, IReadOnlyDictionary<int, long> objectLayers, int filamentCount, Mixed.MixedSlicing? mixed = null)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentNullException.ThrowIfNull(plate);
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(objectLayers);
        if (WipeTowerPosition.ParseEnable(cfg.Get(WipeTowerPosition.EnableKey)?.LineText()) != true)
        {
            return null;
        }


        // 逐对象打印时原版只在多于一个可打印实例时关塔，此时不夹取（本引擎逐对象另由 P2 判不支持）。
        if (Text(cfg, "print_sequence") == "by object" && PrintableInstances(scene) > 1)
        {
            return null;
        }

        WipeTowerPosition.Reading r = WipeTowerPosition.Read(cfg, plate);
        if (!r.Valid || r.X.Element.Text is not string xt || r.Y.Element.Text is not string yt)
        {
            return null; // 写坏照现行判 E-TC-006
        }

        var plateObjects = new List<PlateObject>();
        foreach (ObjectInfo o in objects.Objects)
        {
            double h = 0;
            foreach (ObjectInstanceInfo inst in o.Instances)
            {
                h = Math.Max(h, ((inst.HeightNm ?? 0) + inst.BelowBedNm) / 1e6); // 实例全高，含床面以下（原版凸包 z 尺寸）
            }

            plateObjects.Add(new PlateObject(o.Index, o.Name, h, objectLayers.TryGetValue(o.Index.Value, out long ho) ? ho : null));
        }

        if (Footprint(cfg, scene, plateObjects, filamentCount, mixed, out _, lixEstimate: true) is not ({ } f, { } inputs))
        {
            return null;
        }

        if (f.Width < 1e-4 || f.Depth < 1e-4)
        {
            return null; // 估算为空：本盘不打塔，原版不写回
        }

        // 官方 2.4.1 切片前不夹回塔位（命令行只在排版时夹）；本库照 Lix 在切片前夹回，开关打开时同样夹、同样按 Lix 的估算尺寸（已知差异，保留）。预览与排版的估算仍照开关。

        if (PlateSize(cfg) is not (int w, int d))
        {
            return null;
        }

        // 原版读的是所选盘的元素，越界取第 0 个（get_at），写回所选盘下标（set_at）。
        float x = ParseFloat(xt), y = ParseFloat(yt);
        (float cx, float cy) = TowerEstimate.Clamp(x, y, f, w, d, inputs.OutlineWall, inputs.ConeAngle);
        return new TowerClamp(plate.Index, r.X.Mm ?? x, r.Y.Mm ?? y, cx, cy, f);
    }

    internal readonly record struct PlateObject(ObjectIndex Index, string Name, double MaxHeightMm, long? LayerNm);

    /// <summary>
    /// 本盘塔的估算〔Lix PartPlate.cpp <c>estimate_wipe_tower_footprint</c>〕：本盘耗材、塔耗材补位、最薄层高与最高物体。
    /// 塔夹取与换床平移共用。本盘耗材读不出时为 null。
    /// </summary>
    /// <param name="lixEstimate">按 Lix 的估算（不看内部开关；切片前夹回用）。</param>
    internal static (TowerFootprintEstimate Footprint, TowerEstimateInputs Inputs)? Footprint(EffectiveConfig cfg, Scene scene, IReadOnlyList<PlateObject> objects, int filamentCount, Mixed.MixedSlicing? mixed, out int plateFilamentCount, bool lixEstimate = false)
    {
        plateFilamentCount = 0;
        if (PlateFilaments(scene, cfg, mixed?.Total ?? filamentCount) is not { } plateFilaments)
        {
            return null;
        }

        plateFilamentCount = plateFilaments.Count;

        if (mixed is not null)
        {
            // 估算只取物理耗材：虚拟号展开为 A、B 与渐变分量，没有物理槽位的号丢弃。
            var ids1 = new List<int>(plateFilaments);
            mixed.Setup.Manager.ExpandVirtualExtruderIds(ids1, mixed.Physical);
            plateFilaments = [];
            foreach (int id in ids1)
            {
                if (id >= 1 && id <= mixed.Physical)
                {
                    plateFilaments.Add(id);
                }
            }
        }

        var ids = new List<int>();
        foreach (int id in plateFilaments)
        {
            ids.Add(id - 1);
        }

        int towerFilament = (int)Scalar(cfg, "wipe_tower_filament", 0);
        if (WipeTowerPosition.ParseEnable(cfg.Get(WipeTowerPosition.EnableKey)?.LineText()) == true && ids.Count > 1 && towerFilament > 0 && !plateFilaments.Contains(towerFilament))
        {
            ids.Add(towerFilament - 1);
        }

        // 按头层高有显式值时按规划网格估算：全局取规划网格，有覆盖的物体取调匀后的物体层高〔Lix PartPlate.cpp、Slicing.cpp〕。
        Slicing.MultiHead.GridPlan? planned = PlannedLayers(cfg, objects);
        double globalLayer = planned is { Mode: not Slicing.MultiHead.GridPlanMode.Disabled } ? planned.GridNm / 1e6 : Scalar(cfg, "layer_height", 0.08);
        double layer = double.MaxValue;
        double maxHeight = 0;
        foreach (PlateObject o in objects)
        {
            maxHeight = Math.Max(maxHeight, o.MaxHeightMm);
            double own = o.LayerNm is long ho ? ho / 1e6 : globalLayer;
            if (planned is { Mode: not Slicing.MultiHead.GridPlanMode.Disabled } && o.LayerNm is not null)
            {
                foreach (Slicing.MultiHead.ObjectGridPlan op in planned.Objects)
                {
                    own = op.Index == o.Index ? op.GridNm / 1e6 : own;
                }
            }

            layer = Math.Min(layer, own);
        }

        if (layer == double.MaxValue)
        {
            layer = globalLayer;
        }

        var inputs = new TowerEstimateInputs
        {
            FilamentIds = ids,
            LayerHeight = layer,
            ConfigLayerHeight = Scalar(cfg, "layer_height", 0.08),
            MaxObjectHeight = maxHeight,
            PrimeTowerWidth = Scalar(cfg, "prime_tower_width", 35),
            PrimeVolume = Scalar(cfg, "prime_volume", 45),
            ExtraSpacingPercent = Scalar(cfg, "wipe_tower_extra_spacing", 100),
            ExtraFlowPercent = Scalar(cfg, "wipe_tower_extra_flow", 100),
            RibWidth = Scalar(cfg, "wipe_tower_rib_width", 8),
            ExtraRibLength = Scalar(cfg, "wipe_tower_extra_rib_length", 0),
            NozzleDiameters = Floats(cfg, "nozzle_diameter"),
            WallKind = Text(cfg, "wipe_tower_wall_type") switch
            {
                "cone" => TowerWallKind.Cone,
                "rib" => TowerWallKind.Rib,
                _ => TowerWallKind.Rectangle,
            },
            ConeAngle = Scalar(cfg, "wipe_tower_cone_angle", 0),
            SmoothTimelapse = Text(cfg, "timelapse_type") is "1" or "smooth",
            WrappingDetection = Bool(cfg, "enable_wrapping_detection"),
            FirstLayerHeight = Scalar(cfg, "initial_layer_print_height", 0),
            SkipPoints = Bool(cfg, "prime_tower_skip_points"),
            WallGap = Bool(cfg, "wipe_tower_wall_gap"),
            RammingLineWidthRatio = Scalar(cfg, "ramming_line_width_ratio", 1),
            WideTowerLine = Bool(cfg, Config.U1tcoSwitches.TowerWideFastPurgeKey),
            Generator = TowerGeneratorSwitch.FromText(Text(cfg, Config.U1tcoSwitches.TowerOfficial241Key)),
            PrimeTowerBrimWidth = Scalar(cfg, "prime_tower_brim_width", 3),
            FilamentMap = Ints(cfg, "filament_map"),
            FilamentSelfIndex = Ints(cfg, "filament_self_index"),
            MultitoolRamming = Floats(cfg, "filament_multitool_ramming").ConvertAll(v => v != 0),
            MultitoolRammingVolume = Floats(cfg, "filament_multitool_ramming_volume"),
            MultitoolRammingFlow = Floats(cfg, "filament_multitool_ramming_flow"),
            MinimalPurgeOnWipeTower = Floats(cfg, "filament_minimal_purge_on_wipe_tower"),
            // type1：printer_model 以 "Bambu Lab" 开头恒 type1〔Lix WipeTowerEstimate.cpp resolve_wipe_tower_type〕。
            Type1 = (Text(cfg, "printer_model") ?? string.Empty).Trim('"').StartsWith("Bambu Lab", StringComparison.Ordinal) || Text(cfg, "wipe_tower_type") == "type1",
            PrimeTowerInfillGapPercent = Scalar(cfg, "prime_tower_infill_gap", 150),
            PrimeVolumeSaving = Text(cfg, "prime_volume_mode") == "Saving",
            FilamentPrimeVolume = OrDefault(Floats(cfg, "filament_prime_volume"), 45),
            AdhesivenessCategory = Ints(cfg, "filament_adhesiveness_category"),
            FilamentDiameter = OrDefault(Floats(cfg, "filament_diameter"), 1.75),
            FilamentChangeLength = OrDefault(Floats(cfg, "filament_change_length"), 10),
        };
        return (lixEstimate ? TowerEstimate.FootprintLix(inputs) : TowerEstimate.Footprint(inputs), inputs);
    }

    /// <summary>
    /// 本盘耗材（1 起，升序去重）〔Lix UsedFilaments.cpp，读码后自写〕：零件与修改器的 extruder 与按用途耗材、高度范围的耗材、有支撑材料时的两个支撑耗材。
    /// 支撑耗材为 0 而设了限制（喷嘴直径或材料）时要按限制选耗材，本期不夹取（返回 null）。
    /// 多色涂色的零件另计涂到的状态；零件自身耗材一律计入（原版全部面已涂时不计，但宽度裁切等会让内部仍是自身耗材，估算宁多勿少）。
    /// </summary>
    internal static SortedSet<int>? PlateFilaments(Scene scene, EffectiveConfig cfg, int filamentCount)
    {
        var set = new SortedSet<int>();
        foreach (ModelObject obj in scene.Objects)
        {
            int objectExtruder = Setting(obj.Settings, "extruder") is string ot && ConfigNumber.TryParseDouble(ot, out double ov) ? (int)ov : 0;
            foreach (Part part in obj.Parts)
            {
                if (part.Kind is not (PartKind.Printable or PartKind.Modifier))
                {
                    continue;
                }

                double own = Setting(part.Settings, "extruder") is string t && ConfigNumber.TryParseDouble(t, out double v) ? v : 0;
                int id = own > 0 ? (int)own : objectExtruder > 0 ? objectExtruder : 1;
                set.Add(id);
                IReadOnlyList<bool> painted = Mdl.PaintTree.UsedStates(part);
                for (int s = 1; s < painted.Count && s <= filamentCount; s++)
                {
                    if (painted[s])
                    {
                        set.Add(s);
                    }
                }

                AddRoles(set, cfg, part.Settings, obj.Settings);
            }

            foreach (HeightRange range in obj.HeightRanges)
            {
                if (Setting(range.Settings, "extruder") is string t && ConfigNumber.TryParseDouble(t, out double v) && v > 0)
                {
                    set.Add((int)v);
                }

                AddRoles(set, cfg, range.Settings, obj.Settings);
            }

            bool support = Truthy(Lookup(cfg, "enable_support", obj.Settings)) || Lookup(cfg, "enforce_support_layers", obj.Settings) > 0 || Lookup(cfg, "raft_layers", obj.Settings) > 0;
            if (support)
            {
                foreach (string key in (ReadOnlySpan<string>)["support_filament", "support_interface_filament"])
                {
                    int sid = (int)Lookup(cfg, key, obj.Settings);
                    if (sid == 0)
                    {
                        bool restricted = Lookup(cfg, "support_nozzle_diameter", obj.Settings) > 0
                            || !string.IsNullOrEmpty(LookupText(cfg, key == "support_filament" ? "support_base_material" : "support_interface_material", obj.Settings));
                        if (restricted)
                        {
                            return null;
                        }
                    }
                    else if (sid > 0)
                    {
                        set.Add(sid);
                    }
                }
            }
        }

        return set;
    }

    private static void AddRoles(SortedSet<int> set, EffectiveConfig cfg, IReadOnlyList<KeyValuePair<string, string>> region, IReadOnlyList<KeyValuePair<string, string>> obj)
    {
        double Get(string key) => Lookup(cfg, key, region, obj);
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
        if (wallLoops > 0 || LookupText(cfg, "brim_type", region, obj) is not ("no_brim" or null))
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

    private static int PrintableInstances(Scene scene)
    {
        int n = 0;
        foreach (ModelObject o in scene.Objects)
        {
            foreach (Instance i in o.Instances)
            {
                n += i.Printable ? 1 : 0;
            }
        }

        return n;
    }

    /// <summary>盘宽深：可打印区包围盒的尺寸，取整数 mm（原版 <c>int plate_width = m_width</c>）。</summary>
    private static (int W, int D)? PlateSize(EffectiveConfig cfg)
    {
        if (cfg.Get("printable_area") is not { IsUnparsed: false } v || v.Count == 0)
        {
            return null;
        }

        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (string p in v.Texts)
        {
            int k = p.IndexOf('x', StringComparison.Ordinal);
            if (k <= 0 || !ConfigNumber.TryParseDouble(p.AsSpan(0, k), out double px) || !ConfigNumber.TryParseDouble(p.AsSpan(k + 1), out double py))
            {
                return null;
            }

            minX = Math.Min(minX, px);
            minY = Math.Min(minY, py);
            maxX = Math.Max(maxX, px);
            maxY = Math.Max(maxY, py);
        }

        return ((int)(maxX - minX), (int)(maxY - minY));
    }

    // 浮点向量元素以 istringstream 读数，尾随 % 略去（同 WipeTowerPosition.Parse）；原版存为 double 后按 float 用。
    private static float ParseFloat(string t) =>
        ConfigNumber.TryParseDouble(t.EndsWith('%') ? t.AsSpan(0, t.Length - 1) : t, out double v) ? (float)v : 0f;

    private static string? Setting(IReadOnlyList<KeyValuePair<string, string>> settings, string key)
    {
        for (int i = settings.Count - 1; i >= 0; i--)
        {
            if (string.Equals(settings[i].Key, key, StringComparison.Ordinal))
            {
                return settings[i].Value.Trim();
            }
        }

        return null;
    }

    private static string? LookupText(EffectiveConfig cfg, string key, params IReadOnlyList<KeyValuePair<string, string>>[] scopes)
    {
        foreach (IReadOnlyList<KeyValuePair<string, string>> s in scopes)
        {
            if (Setting(s, key) is string t)
            {
                return t;
            }
        }

        return Text(cfg, key);
    }

    private static double Lookup(EffectiveConfig cfg, string key, params IReadOnlyList<KeyValuePair<string, string>>[] scopes)
    {
        string? t = LookupText(cfg, key, scopes);
        if (t is "true")
        {
            return 1;
        }

        return t is not null && ConfigNumber.TryParseDouble(t.EndsWith('%') ? t.AsSpan(0, t.Length - 1) : t, out double v) ? v : 0;
    }

    private static bool Truthy(double v) => v != 0;

    /// <summary>整份配置的按头层高规划（原版 <c>effective_extruder_layer_heights</c>，向量按喷嘴数补 0），物体只带层高覆盖。没有显式按头层高、或层高读不出时为 null（照工艺层高估算）。</summary>
    private static Slicing.MultiHead.GridPlan? PlannedLayers(EffectiveConfig cfg, IReadOnlyList<PlateObject> objects)
    {
        List<double> preferred = Floats(cfg, "extruder_layer_height");
        if (!preferred.Exists(h => h > 1e-4))
        {
            return null;
        }

        List<double> nozzles = Floats(cfg, "nozzle_diameter");
        List<double> mins = Floats(cfg, "min_layer_height");
        List<double> maxs = Floats(cfg, "max_layer_height");
        var heads = new List<Slicing.MultiHead.HeadLayerInput>();
        for (int e = 0; e < nozzles.Count; e++)
        {
            long d = Nm(nozzles[e]);
            if (d <= 0)
            {
                continue;
            }

            long min = Nm(At(mins, e));
            heads.Add(new Slicing.MultiHead.HeadLayerInput(e, Math.Max(0, Nm(At(preferred, e))), d, min > 0 ? min : null, Math.Max(0, Nm(At(maxs, e)))));
        }

        long layer = Nm(Scalar(cfg, "layer_height", 0));
        long first = Nm(Scalar(cfg, "initial_layer_print_height", 0));
        if (heads.Count == 0 || layer <= 0 || first <= 0)
        {
            return null;
        }

        var objectInputs = new List<Slicing.MultiHead.ObjectLayerInput>();
        foreach (PlateObject o in objects)
        {
            if (o.LayerNm is long ho && ho > 0)
            {
                objectInputs.Add(new Slicing.MultiHead.ObjectLayerInput(o.Index, o.Name, ho, []));
            }
        }

        var input = new Slicing.MultiHead.GridPlanInput(layer, first, Bool(cfg, "extruder_layer_height_exact"), true, heads, objectInputs) { AllHeads = heads };
        return Slicing.MultiHead.GridLayerPlanner.Plan(input);
    }

    private static double At(List<double> values, int index) => index < values.Count ? values[index] : 0;

    private static long Nm(double mm) => double.IsFinite(mm) ? LengthConversion.FromMm(mm).Value : 0;

    private static string? Text(EffectiveConfig cfg, string key) =>
        cfg.Get(key) is { IsUnparsed: false, Count: > 0 } v ? v.Texts[0].Trim() : null;

    private static bool Bool(EffectiveConfig cfg, string key) => Text(cfg, key) is "1" or "true";

    private static double Scalar(EffectiveConfig cfg, string key, double fallback)
    {
        string? t = Text(cfg, key);
        return t is not null && ConfigNumber.TryParseDouble(t.EndsWith('%') ? t.AsSpan(0, t.Length - 1) : t, out double v) ? v : fallback;
    }

    private static List<double> Floats(EffectiveConfig cfg, string key)
    {
        var list = new List<double>();
        if (cfg.Get(key) is { IsUnparsed: false } v)
        {
            foreach (string t in v.Texts)
            {
                string s = t.Trim();
                list.Add(s == "true" ? 1 : ConfigNumber.TryParseDouble(s.EndsWith('%') ? s.AsSpan(0, s.Length - 1) : s, out double d) ? d : 0);
            }
        }

        return list;
    }

    private static List<int> Ints(EffectiveConfig cfg, string key) => Floats(cfg, key).ConvertAll(d => (int)d);

    /// <summary>缺键（空表）时取定义缺省的 1 元表（原版 <c>option_of</c> 回落到 <c>def->default_value</c>）。</summary>
    internal static List<double> OrDefault(List<double> values, double fallback) => values.Count > 0 ? values : [fallback];
}
