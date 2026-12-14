using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Messages;
using SlicerNet.Core.Pipeline.Stages;

namespace SlicerNet.Core.Session;

/// <summary>
/// 场景校验的一项（应用形状）。<see cref="OptKey"/> 为 null 时：内核项不写该字段，构建体积项写 <c>"optKey": null</c>（<see cref="Bounds"/>，同原版）。
/// <see cref="ObjectIndex"/>、<see cref="ShellLayerLimit"/> 只有壳层数错误才有。
/// </summary>
public sealed record SceneCheckItem(string Message, string? OptKey, string? ObjectName, int? ObjectIndex = null, int? ShellLayerLimit = null, bool Bounds = false);

/// <summary>scene-validation 的结果：<see cref="ErrorCode"/> 为 Success 时 <see cref="Errors"/>、<see cref="Warnings"/> 有效。</summary>
public sealed record SceneCheckResult(string ErrorCode, string? Message, IReadOnlyList<SceneCheckItem> Errors, IReadOnlyList<SceneCheckItem> Warnings)
{
    public bool Ok => Errors.Count == 0;
}

/// <summary>
/// 模型模式的切片前场景校验（照 RC2 <c>orca_validate_scene_json</c>）。只读：不改会话、不释放作业。输出：至多一条内核错误（原版 <c>Print::validate</c> 遇第一个错误即返回，此前收集到的警告全部带出），然后每个对象至多一条构建体积错误。
/// <para>
/// 内核部分是原版 <c>Print::validate</c> 中只凭会话配置与网格就能判的子集，按原版次序，另含逐层打印的间隙检查（<see cref="SceneClearance"/>）与多头层高告警（经 <see
/// cref="RegionHeightWarnings"/> 执行管线到 P3）。
/// 已知差异：逐对象打印的间隙检查、紧凑塔间隙、线宽检查、支撑类检查不做；层数按均匀层高求（层高曲线、高度范围不计）；收缩补偿超高不判；非矩形床按包围盒判。
/// </para>
/// </summary>
public static class SceneValidation
{
    private const string Success = "Success";

    private const double Epsilon = 1e-4;

    /// <summary>部分出界（原版 GLCanvas3D 的 object_clashed_text msgid）。</summary>
    public const string PartlyOutsideMessage =
        "An object is laid over the boundary of plate or exceeds the height limit.\n"
        + "Please solve the problem by moving it totally on or off the plate, and confirming that the height is within the build volume.";

    /// <summary>完全出界或不在任何盘上（原版桥接层文本，桌面端翻译）。</summary>
    public const string FullyOutsideMessage = "An object is completely outside the plate. Move it onto the plate.";

    /// <summary>点列表的点数，照原版按逗号 getline 读：末尾的逗号不另成一项（照 Lix ConfigOptionPoints::deserialize）。</summary>
    private static int AreaPoints(string text)
    {
        string[] items = text.Split(',');
        return items.Length > 0 && items[^1].Length == 0 ? items.Length - 1 : items.Length;
    }

    private static readonly SceneCheckItem[] None = [];

    /// <summary>运行校验。空场景回 ImportFailed；配置带自动混色配方回 Unsupported。</summary>
    public static SceneCheckResult Run(DocumentState s)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (s.IsEmpty)
        {
            return new("ImportFailed", "Import a model before validating.", None, None);
        }

        if (HasAutoMixRecipe(s.Config))
        {
            return new("Unsupported", "Persisted automatic mixed recipes are not supported by this engine slicing pipeline; definitions retained.", None, None);
        }

        var warnings = new List<SceneCheckItem>();
        (SceneCheckItem? error, int validated) = Kernel(s, warnings);
        var errors = new List<SceneCheckItem>();
        if (error is not null)
        {
            errors.Add(error);
        }

        errors.AddRange(BoundsErrors(s, validated));

        // 贴花（本库新增项）：派生失败的对象带着过期的派生零件，报错拒切；待确认的对象按普通零件切，只给警告。
        foreach (DocumentObject o in s.Objects)
        {
            if (o.Manifest is { Status: DecalStatus.Failed } m)
            {
                errors.Add(new SceneCheckItem(DecalDerivation.FailedMessage(o, m), null, o.Name));
            }
            else if (o.Manifest is { Status: DecalStatus.NeedsConfirmation })
            {
                warnings.Add(new SceneCheckItem(DecalDerivation.PendingMessage(o), null, o.Name));
            }
            else if (DecalDerivation.HasSceneWarnings(o))
            {
                // 派生提示只给警告，不拒切；只有自检提示的不给。
                warnings.Add(new SceneCheckItem(DecalDerivation.WarningMessage(o), null, o.Name));
            }
        }

        return new(Success, null, errors, warnings);
    }

    /// <summary>写出 <c>sceneValidation</c> 的值（import、set-instance-transforms 等的应答用）：校验成功为 <c>{errors, ok, warnings}</c>，否则为 null（同原版）。</summary>
    public static void WriteValue(Utf8JsonWriter w, DocumentState s)
    {
        ArgumentNullException.ThrowIfNull(w);
        SceneCheckResult r = Run(s);
        if (r.ErrorCode == Success)
        {
            Write(w, r);
        }
        else
        {
            w.WriteNullValue();
        }
    }

    /// <summary>写出结果对象 <c>{errors, ok, warnings}</c>；键按字节序（同原版 std::map）。</summary>
    public static void Write(Utf8JsonWriter w, SceneCheckResult r)
    {
        ArgumentNullException.ThrowIfNull(w);
        ArgumentNullException.ThrowIfNull(r);
        w.WriteStartObject();
        w.WriteStartArray("errors");
        foreach (SceneCheckItem i in r.Errors)
        {
            WriteItem(w, i);
        }

        w.WriteEndArray();
        w.WriteBoolean("ok", r.Ok);
        w.WriteStartArray("warnings");
        foreach (SceneCheckItem i in r.Warnings)
        {
            WriteItem(w, i);
        }

        w.WriteEndArray();
        w.WriteEndObject();
    }

    private static void WriteItem(Utf8JsonWriter w, SceneCheckItem i)
    {
        w.WriteStartObject();
        w.WriteString("message", i.Message);
        if (i.ObjectIndex is int oi)
        {
            w.WriteNumber("objectIndex", oi);
        }

        if (i.ObjectName is not null)
        {
            w.WriteString("objectName", i.ObjectName);
        }

        if (i.OptKey is not null)
        {
            w.WriteString("optKey", i.OptKey);
        }
        else if (i.Bounds)
        {
            w.WriteNull("optKey");
        }

        if (i.ShellLayerLimit is int limit)
        {
            w.WriteNumber("shellLayerLimit", limit);
        }

        w.WriteEndObject();
    }

    /// <summary>配置带自动混色配方（照 RC2 <c>bridge_mixed_legacy_auto</c>）：<c>mixed_filament_definitions</c> 非空，且有一行（以 ';' 分隔）的第 4 个逗号字段为 0（非自定义行）。</summary>
    internal static bool HasAutoMixRecipe(SessionConfig cfg)
    {
        // 宿主开关 u1tco_auto_generate_gradients 开时自动行照原版 GUI 载入，不再拒。
        if (AutoGenerateOn(cfg) || !cfg.TryGet("mixed_filament_definitions", out string text))
        {
            return false;
        }

        string defs = text.Trim('"');
        if (defs.Length == 0)
        {
            return false;
        }

        foreach (string row in defs.Split(';'))
        {
            string[] f = row.Split(',');
            if (f.Length >= 5 && int.TryParse(f[3].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int custom) && custom == 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>配置中宿主开关 <c>u1tco_auto_generate_gradients</c> 为开。</summary>
    internal static bool AutoGenerateOn(SessionConfig cfg) =>
        cfg.TryGet(Mixed.MixedFilamentManager.AutoGenerateKey, out string text) && Mixed.MixedFilamentManager.AutoGenerateOn(text);

    // ---- 内核校验（Print::validate 子集）----

    /// <summary>返回第一个内核错误（无则 null）与它点名的对象下标（无则 −1）；警告按原版次序追加到 <paramref name="warnings"/>。</summary>
    /// <summary>
    /// Worker 切片前的净空预检：原版 Worker 切片先 <c>Print::validate</c>，逐层打印的间隙检查报错即回 <c>ConfigurationInvalid</c>。这里只做它（错误；警告不拦），且只在能确定原版 Print
    /// 的对象就是全部可打印实例时判：单盘、每个可打印实例都在该盘上；逐件打印不判。
    /// 其余情形不判，兜底仍有 P7t E-TC-002 与校验器（宁可不拦，不能拦下原版切得出的作业）。
    /// 塔出可打印区不在这里判（D-TWC-002 0.4）：这里只有原版的占地估算，比实际塔大；切片按实际塔判，出界时自动移进可打印区，放不下才以 E-TC-002 拒切。
    /// 官方 2.4.1 的 validate 本无此判定。
    /// </summary>
    public static SceneCheckItem? SlicePrecheck(DocumentState s)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (s.Plates.Length > 1 || PlateLayout.TryCreate(s.Config, 1) is not { PlateCount: 1 } layout)
        {
            return null;
        }

        var objects = new List<int>();
        int copies = 0;
        for (int o = 0; o < s.Objects.Length; o++)
        {
            if (!SessionLookup.HasPrintableInstance(s.Objects[o]))
            {
                continue;
            }

            objects.Add(o);
            foreach (DocumentInstance i in s.Objects[o].Instances)
            {
                if (i.Printable && layout.PlateOf(s.Objects[o], i) != 0)
                {
                    return null;
                }

                copies += i.Printable ? 1 : 0;
            }
        }

        bool byObject = SessionLookup.Text(s.Config, "print_sequence") is string ps && NativeOptionCodec.TrimC(ps) == "by object";
        if (objects.Count == 0 || (byObject && (objects.Count > 1 || copies > 1)))
        {
            return null;
        }

        return SceneClearance.Layered(s, objects, towerBedFit: false).Error;
    }

    /// <summary>模型模式的多盘：盘 <paramref name="plate"/>（0 起）上有没有可打印实例（盘布局同 <see cref="BoundsErrors"/>）。布局读不出时按有。切片前检查（D-VAL-003）照官方空盘不判用。</summary>
    public static bool PlateHasPrintable(DocumentState s, int plate)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (PlateLayout.TryCreate(s.Config, Math.Max(1, s.Plates.Length)) is not { } layout)
        {
            return true;
        }

        foreach (DocumentObject o in s.Objects)
        {
            foreach (DocumentInstance i in o.Instances)
            {
                if (i.Printable && layout.PlateOf(o, i) == plate)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static (SceneCheckItem? Error, int ObjectIndex) Kernel(DocumentState s, List<SceneCheckItem> warnings)
    {
        SessionConfig cfg = s.Config;
        var objects = new List<int>();
        int copies = 0;
        for (int o = 0; o < s.Objects.Length; o++)
        {
            if (!SessionLookup.HasPrintableInstance(s.Objects[o]))
            {
                continue;
            }

            objects.Add(o);
            foreach (DocumentInstance i in s.Objects[o].Instances)
            {
                copies += i.Printable ? 1 : 0;
            }
        }

        if (objects.Count == 0)
        {
            return (null, -1); // 原版：没有打印对象时 validate 不报错
        }

        bool byObject = SessionLookup.Text(cfg, "print_sequence") is string ps && NativeOptionCodec.TrimC(ps) == "by object";
        bool smooth = SessionLookup.Text(cfg, "timelapse_type") is string tl && NativeOptionCodec.TrimC(tl) is "1" or "smooth";
        bool wrapping = SessionLookup.Bool(cfg, "enable_wrapping_detection");
        if (byObject && (objects.Count > 1 || copies > 1))
        {
            if (smooth)
            {
                return (new("Smooth mode of timelapse is not supported when \"by object\" sequence is enabled.", null, null), -1);
            }

            if (wrapping)
            {
                return (new("Clumping detection is not supported when \"by object\" sequence is enabled.", "enable_wrapping_detection", null), -1);
            }
        }
        else
        {
            // 逐层打印的间隙检查：错误立即返回（不带此警告），否则警告在此处带出。
            (SceneCheckItem? clearanceError, SceneCheckItem? clearanceWarning) = SceneClearance.Layered(s, objects);
            if (clearanceError is not null)
            {
                return (clearanceError, -1);
            }

            if (clearanceWarning is not null)
            {
                warnings.Add(clearanceWarning);
            }
        }

        bool primeTower = SessionLookup.Bool(cfg, "enable_prime_tower");
        if (primeTower)
        {
            foreach (int o in objects)
            {
                if (SessionLookup.Bool(cfg, "precise_z_height", s.Objects[o].ExactConfig))
                {
                    warnings.Add(new("Enabling both precise Z height and the prime tower may cause slicing errors.", "precise_z_height", null));
                    break;
                }
            }
        }
        else if (wrapping)
        {
            warnings.Add(new("A prime tower is required for clumping detection; otherwise, there may be flaws on the model.", "enable_prime_tower", null));
        }

        if (SessionLookup.Bool(cfg, "spiral_mode") && copies > 1 && !byObject)
        {
            return (new("Please select \"By object\" print sequence to print multiple objects in spiral vase mode.", "spiral_mode", null), -1);
        }

        // 逐对象：壳层数、涂色渗透层数、超高（照 Lix Print.cpp）。
        double first = SessionLookup.Number(cfg, "initial_layer_print_height", 0);
        double maxHeight = SessionLookup.Number(cfg, "printable_height", 0);
        foreach (int o in objects)
        {
            DocumentObject obj = s.Objects[o];
            double layer = SessionLookup.Number(cfg, "layer_height", 0, obj.ExactConfig);
            if (ObjectLayers(obj, first, layer) is not (int count, double bottom, double top))
            {
                continue;
            }

            foreach ((string key, string which) in (ReadOnlySpan<(string, string)>)[("top_shell_layers", "top"), ("bottom_shell_layers", "bottom")])
            {
                int max = MaxRegionInt(cfg, obj, key);
                if (max > count)
                {
                    string msg = FormattableString.Invariant($"The shell layers (current: {max}) exceed the model layers (total: {count}). Please reduce the {which} shell layers.");
                    return (new(msg, key, obj.Name, o, count), o);
                }
            }

            foreach ((string key, string which) in (ReadOnlySpan<(string, string)>)[("top_color_penetration_layers", "top"), ("bottom_color_penetration_layers", "bottom")])
            {
                int max = MaxRegionInt(cfg, obj, key);
                if (max > count)
                {
                    string msg = FormattableString.Invariant($"The paint penetration layers (current: {max}) exceed the model layers (total: {count}). Please reduce the {which} paint penetration layers.");
                    return (new(msg, key, obj.Name), o);
                }
            }

            if (top > maxHeight + Epsilon)
            {
                MessageText text = (0.5 * (bottom + top)) > maxHeight + Epsilon
                    ? MessageTable.Text("E-SLC-TOO-TALL.whole", ("object", obj.Name))
                    : MessageTable.Text("E-SLC-TOO-TALL.last_layer", ("object", obj.Name));
                return (new(text.Text, null, obj.Name), o);
            }
        }

        // 用到的耗材（部件、修改器、涂色、按用途耗材与生效的支撑耗材；原版 Print::extruders）。
        var used = new SortedSet<int>();
        var perObject = new Dictionary<int, SortedSet<int>>();
        foreach (int o in objects)
        {
            var set = new SortedSet<int>();
            SessionLookup.AddObjectFilaments(s.Objects[o], cfg, set, roles: true);
            perObject[o] = set;
            used.UnionWith(set);
        }

        // 擦料塔（照 Lix Print.cpp has_wipe_tower 一支）。
        if (primeTower && used.Count > 1)
        {
            if (!SessionLookup.Bool(cfg, "use_relative_e_distances"))
            {
                return (new("The Wipe Tower is currently only supported with the relative extruder addressing (use_relative_e_distances=1).", null, null), -1);
            }

            // 防渗与单头多料同开（照 Lix Print.cpp）：只在塔一支，常规多头（单头多料为 0）不受影响。
            if (SessionLookup.Bool(cfg, "ooze_prevention") && SessionLookup.Bool(cfg, "single_extruder_multi_material"))
            {
                return (new("Ooze prevention is only supported with the wipe tower when 'single_extruder_multi_material' is off.", null, null), -1);
            }

            if (byObject)
            {
                return (new("A prime tower is not supported in “By object” print.", "enable_prime_tower", null), -1);
            }

            if (objects.Count > 1)
            {
                double layer0 = SessionLookup.Number(cfg, "layer_height", 0, s.Objects[objects[0]].ExactConfig);
                foreach (int o in objects)
                {
                    if (Math.Abs(SessionLookup.Number(cfg, "layer_height", 0, s.Objects[o].ExactConfig) - layer0) > Epsilon)
                    {
                        return (new("A prime tower requires that all objects are sliced with the same layer height.", null, s.Objects[o].Name), o);
                    }
                }
            }
        }

        // 防渗与单头多料同开，用到的耗材不足 2 个而原版仍出塔时（上面的块不进）：原版的塔判定看缠绕检测禁区、平滑延时摄影与工程耗材数（照 Lix has_wipe_tower）。
        if (primeTower && used.Count <= 1 && SessionLookup.Bool(cfg, "ooze_prevention") && SessionLookup.Bool(cfg, "single_extruder_multi_material"))
        {
            bool wrappingArea = wrapping && SessionLookup.Text(cfg, "wrapping_exclude_area") is string area && AreaPoints(area) > 2;
            if (wrappingArea || smooth || (!SessionLookup.Bool(cfg, "spiral_mode") && cfg.FilamentCount > 1))
            {
                return (new("Ooze prevention is only supported with the wipe tower when 'single_extruder_multi_material' is off.", null, null), -1);
            }
        }

        // 耗材号越界（照 Lix Print.cpp）。
        int filaments = cfg.FilamentCount;
        foreach (int id in used)
        {
            if (id > filaments)
            {
                return (new("One or more object were assigned an extruder that the printer does not have.", null, null), -1);
            }
        }

        // 逐对象：支撑强制器警告、层高与喷嘴（照 Lix Print.cpp）。
        List<double> nozzles = SessionLookup.Numbers(cfg, "nozzle_diameter");
        List<double> map = SessionLookup.Numbers(cfg, "filament_map");
        IReadOnlyList<(int Object, string Message)>? heightWarnings = null;
        foreach (int o in objects)
        {
            DocumentObject obj = s.Objects[o];
            bool support = SessionLookup.Bool(cfg, "enable_support", obj.ExactConfig) || SessionLookup.Number(cfg, "enforce_support_layers", 0, obj.ExactConfig) > 0;
            if (!support && obj.Volumes.Any(v => v.Type == DocumentVolumeType.SupportEnforcer))
            {
                warnings.Add(new("Support enforcers are used but support is not enabled. Please enable support.", null, obj.Name));
            }

            double minNozzle = double.MaxValue;
            foreach (int id in perObject[o])
            {
                int head = map.Count >= id && map[id - 1] >= 1 ? (int)map[id - 1] - 1 : id - 1;
                double n = nozzles.Count == 0 ? 0.4 : nozzles[head >= 0 && head < nozzles.Count ? head : 0];
                minNozzle = Math.Min(minNozzle, n);
            }

            if (minNozzle != double.MaxValue)
            {
                if (first > minNozzle)
                {
                    return (new(MessageTable.Text("E-SLC-FIRST-LAYER-HEIGHT").Text, "initial_layer_print_height", obj.Name), o);
                }

                if (SessionLookup.Number(cfg, "layer_height", 0, obj.ExactConfig) > minNozzle)
                {
                    return (new(MessageTable.Text("E-SLC-LAYER-HEIGHT").Text, "layer_height", obj.Name), o);
                }
            }

            // 多头层高的逐区域告警（照 Lix Print.cpp，同一逐对象循环内、层高 > ε 且有头设了首选层高时）：由切片管线到 P3 求出（同类全作业一条），
            // 在所属对象处按原版次序带出，optKey 为 extruder_layer_height。
            if (SessionLookup.Number(cfg, "layer_height", 0, obj.ExactConfig) > Epsilon && HeightsFeatureActive(cfg))
            {
                heightWarnings ??= RegionHeightWarnings?.Invoke(s) ?? [];
                foreach ((int at, string message) in heightWarnings)
                {
                    if (at == o)
                    {
                        warnings.Add(new(message, "extruder_layer_height", obj.Name));
                    }
                }
            }
        }

        return (G92Check(cfg), -1);
    }

    /// <summary>多头层高的逐区域告警（原版 Print::validate 逐对象循环里 extruder_layer_height 一段）：要执行切片管线到 P3，由 Worker 装上；返回（对象下标，消息），对象下标同 <see
    /// cref="DocumentState.Objects"/>。null 为不判（只读 Core 时）。</summary>
    public static Func<DocumentState, IReadOnlyList<(int Object, string Message)>>? RegionHeightWarnings { get; set; }

    /// <summary>has_extruder_layer_heights：有头的首选层高 &gt; 0。</summary>
    private static bool HeightsFeatureActive(SessionConfig cfg)
    {
        foreach (double v in SessionLookup.Numbers(cfg, "extruder_layer_height"))
        {
            if (v > 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 换层 G-code 里的 "G92 E0" 与 E 寻址方式（照 Lix Print.cpp，逐对象循环之后）：相对 E 时大小写不对报错，Marlin（marlin / marlin2）两处都没有确切的 "G92 E0" 报错；
    /// 绝对 E 时任一处出现（不分大小写）报错。原版另有"BBL 打印机不要求"一条，本库不支持 BBL 机型，按非 BBL 判。行首 / 行尾按原版 boost 正则的行边界（含 CRLF）。
    /// </summary>
    private static SceneCheckItem? G92Check(SessionConfig cfg)
    {
        // 会话存原版序列化文本（换行写成 "\n"），按原版 unescape_string_cstyle 读回内存值再匹配。
        string before = Decoded(SessionLookup.Text(cfg, "before_layer_change_gcode"));
        string layer = Decoded(SessionLookup.Text(cfg, "layer_change_gcode"));
        bool beforeAny = G92Any.IsMatch(before);
        bool layerAny = G92Any.IsMatch(layer);
        if (SessionLookup.Bool(cfg, "use_relative_e_distances"))
        {
            bool beforeExact = G92Exact.IsMatch(before);
            bool layerExact = G92Exact.IsMatch(layer);
            if (beforeAny && !beforeExact)
            {
                return new("\"G92 E0\" was found in before_layer_change_gcode, but the G or E are not uppercase. Please change them to the exact uppercase \"G92 E0\".", "before_layer_change_gcode", null);
            }

            if (layerAny && !layerExact)
            {
                return new("\"G92 E0\" was found in layer_change_gcode, but the G or E are not uppercase. Please change them to the exact uppercase \"G92 E0\".", "layer_change_gcode", null);
            }

            string flavor = NativeOptionCodec.TrimC(SessionLookup.Text(cfg, "gcode_flavor") ?? "");
            if (flavor is "marlin" or "marlin2" && !beforeExact && !layerExact)
            {
                return new("Relative extruder addressing requires resetting the extruder position at each layer to prevent loss of floating point accuracy. Add \"G92 E0\" to layer_gcode.", "before_layer_change_gcode", null);
            }

            return null;
        }

        if (beforeAny)
        {
            return new("\"G92 E0\" was found in before_layer_change_gcode, which is incompatible with absolute extruder addressing.", "before_layer_change_gcode", null);
        }

        return layerAny
            ? new("\"G92 E0\" was found in layer_change_gcode, which is incompatible with absolute extruder addressing.", "layer_change_gcode", null)
            : null;
    }

    private static string Decoded(string? serialized) =>
        serialized is null ? string.Empty : Config.ConfigTextCodec.TryUnescapeCStyle(serialized, out string v) ? v : serialized;

    private static readonly Regex G92Any = new(@"^[ \t]*[gG]92[ \t]*[eE](0(\.0*)?|\.0+)[ \t]*(;[^\r\n]*)?\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant);
    private static readonly Regex G92Exact = new(@"^[ \t]*G92[ \t]*E(0(\.0*)?|\.0+)[ \t]*(;[^\r\n]*)?\r?$", RegexOptions.Multiline | RegexOptions.CultureInvariant);

    /// <summary>对象的层数与末层（mm）：均匀层高（首层 <paramref name="first"/>，其后 <paramref name="layer"/>）；高度取各可打印实例 max(Z) − max(0,
    /// min(Z))（下沉部分不切、悬空落床）。无层时为 null。</summary>
    private static (int Count, double Bottom, double Top)? ObjectLayers(DocumentObject obj, double first, double layer)
    {
        if (!(first > 0) || !(layer > 0))
        {
            return null;
        }

        double height = 0;
        foreach (DocumentInstance i in obj.Instances)
        {
            if (i.Printable && PlateLayout.WorldBounds(obj, i) is { } b)
            {
                height = Math.Max(height, b.MaxZ - Math.Max(0, b.MinZ));
            }
        }

        long h0 = Nm(first), h = Nm(layer), z = Nm(height);
        if (h0 <= 0 || h <= 0 || z <= 0 || SupportAndPreSliceStage.LastLayerTop(z, h0, h) is not long top)
        {
            return null;
        }

        // 层数超出 int 时按 int 上限计（只用于与层数上限比较；放大到极端的模型不得让校验抛出）。
        int count = top == h0 ? 1 : (int)Math.Min(((top - h0) / h) + 1, int.MaxValue);
        long bottom = count == 1 ? 0 : top - h;
        return (count, bottom / 1e6, top / 1e6);
    }

    private static long Nm(double mm) => (long)Math.Floor((mm * 1e6) + 0.5);

    /// <summary>对象各打印区域（模型部件与修改器）上整数键的最大生效值。</summary>
    private static int MaxRegionInt(SessionConfig cfg, DocumentObject obj, string key)
    {
        int max = 0;
        bool any = false;
        foreach (DocumentVolume v in obj.Volumes)
        {
            if (SessionLookup.IsRegionVolume(v))
            {
                max = Math.Max(max, (int)SessionLookup.Number(cfg, key, 0, v.ExactConfig, obj.ExactConfig));
                any = true;
            }
        }

        return any ? max : (int)SessionLookup.Number(cfg, key, 0, obj.ExactConfig);
    }

    // ---- 构建体积 ----

    /// <summary>
    /// 每个对象至多一条构建体积错误（照 RC2 <c>scene_bounds_errors</c>、Lix <c>calc_print_volume_state</c>）：可打印实例逐个按所在盘的体积
    /// （printable_area + 盘原点，高 printable_height，外扩 1e-4）判，部件按变换后包围盒；多盘场景按实例所在盘，不在任何盘上的算完全出界。
    /// <paramref name="validated"/> 为内核错误点名的对象：XY 在床面内的实例不再重复报。部分出界优先于完全出界。缺 printable_area（少于 3 点）或 printable_height 时不检查。
    /// </summary>
    private static List<SceneCheckItem> BoundsErrors(DocumentState s, int validated)
    {
        var errors = new List<SceneCheckItem>();
        SessionConfig cfg = s.Config;
        if (!cfg.TryGetPoints("printable_area", out (double X, double Y)[] area) || area.Length < 3 || !cfg.TryGetDouble("printable_height", out double height))
        {
            return errors;
        }

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach ((double x, double y) in area)
        {
            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
        }

        PlateLayout? layout = s.Plates.Length > 1 ? PlateLayout.TryCreate(cfg, s.Plates.Length) : null;
        bool anyOnPlate = false;
        var fullyOutside = new List<string>();
        for (int o = 0; o < s.Objects.Length; o++)
        {
            DocumentObject obj = s.Objects[o];
            bool partly = false, fully = false;
            foreach (DocumentInstance inst in obj.Instances)
            {
                if (!inst.Printable)
                {
                    continue;
                }

                (double X, double Y) origin = (0, 0);
                if (layout is not null)
                {
                    if (layout.PlateOf(obj, inst) is not int plate)
                    {
                        fully = true;
                        continue;
                    }

                    (double ox, double oy, _) = layout.Origin(plate);
                    origin = (ox, oy);
                }

                var bed = new BedBox(minX + origin.X, minY + origin.Y, maxX + origin.X, maxY + origin.Y);
                VolumeState state = InstanceState(obj, inst, bed, height);
                if (state == VolumeState.Inside)
                {
                    anyOnPlate = true;
                    continue;
                }

                if (o == validated && InstanceState(obj, inst, bed, 0) == VolumeState.Inside)
                {
                    anyOnPlate = true;
                    continue;
                }

                if (state == VolumeState.Outside)
                {
                    fully = true;
                }
                else
                {
                    partly = true;
                    anyOnPlate = true;
                }
            }

            if (partly)
            {
                errors.Add(new(PartlyOutsideMessage, null, obj.Name, Bounds: true));
            }
            else if (fully)
            {
                fullyOutside.Add(obj.Name);
            }
        }

        // 完全在盘外的物体：照原版不属于任何盘、切片时丢掉，盘上还有可打印物体时不报（上游 2.5 已注释掉该提示）；盘上一个可打印物体都没有时照旧提示。
        if (!anyOnPlate)
        {
            foreach (string name in fullyOutside)
            {
                errors.Add(new(FullyOutsideMessage, null, name, Bounds: true));
            }
        }

        return errors;
    }

    private readonly record struct BedBox(double MinX, double MinY, double MaxX, double MaxY);

    private enum VolumeState
    {
        Inside,
        Partly,
        Outside,
    }

    /// <summary>
    /// 实例对体积的状态：各模型部件（局部包围盒有一维为 0 的略过）的变换后包围盒，XY 与床盒（含外扩）不相交为出界，否则包含为在内、严格相交为相交、其余出界；
    /// 全部在内为在内，全部出界（或没有可判的部件）为完全出界，其余为部分出界。<paramref name="height"/> 为 0 时不限高。
    /// </summary>
    private static VolumeState InstanceState(DocumentObject obj, DocumentInstance inst, BedBox bed, double height)
    {
        const double eps = PlateLayout.SceneEpsilon;
        // 底面不限（原版 volume_state_bbox 缺省 ignore_bottom = true）：下沉的模型不算出界。
        double bx0 = bed.MinX - eps, by0 = bed.MinY - eps, bz0 = double.MinValue;
        double bx1 = bed.MaxX + eps, by1 = bed.MaxY + eps, bz1 = height == 0 ? double.MaxValue : height + eps;
        bool inside = false, outside = false;
        foreach (DocumentVolume v in obj.Volumes)
        {
            if (v.Type != DocumentVolumeType.ModelPart || VolumeBox(v, Affine34.Identity, local: true) is not { } local
                || local.MaxX - local.MinX == 0 || local.MaxY - local.MinY == 0 || local.MaxZ - local.MinZ == 0)
            {
                continue;
            }

            Box b = VolumeBox(v, inst.Transform.Then(v.Transform), local: false)!.Value;
            bool overlap2d = bx0 <= b.MaxX && bx1 >= b.MinX && by0 <= b.MaxY && by1 >= b.MinY;
            if (!overlap2d)
            {
                outside = true;
            }
            else if (b.MinX >= bx0 && b.MaxX <= bx1 && b.MinY >= by0 && b.MaxY <= by1 && b.MinZ >= bz0 && b.MaxZ <= bz1)
            {
                inside = true;
            }
            else if (bx0 < b.MaxX && bx1 > b.MinX && by0 < b.MaxY && by1 > b.MinY && bz0 < b.MaxZ && bz1 > b.MinZ)
            {
                inside = outside = true;
            }
            else
            {
                outside = true;
            }
        }

        return inside && outside ? VolumeState.Partly : inside ? VolumeState.Inside : VolumeState.Outside;
    }

    private readonly record struct Box(double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ);

    private static Box? VolumeBox(DocumentVolume v, Affine34 m, bool local)
    {
        double[] c = v.Mesh.CoordinatesMm;
        if (c.Length < 3)
        {
            return null;
        }

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
        for (int p = 0; p + 2 < c.Length; p += 3)
        {
            (double x, double y, double z) = local ? (c[p], c[p + 1], c[p + 2]) : m.Apply(c[p], c[p + 1], c[p + 2]);
            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            minZ = Math.Min(minZ, z);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
            maxZ = Math.Max(maxZ, z);
        }

        return new Box(minX, minY, minZ, maxX, maxY, maxZ);
    }
}
