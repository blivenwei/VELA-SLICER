using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Stages;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Support;

/// <summary>
/// P6s 由配置组装有机树的设置。读键并入 P6s 声明会改变读集（KEY_MISSING / W-CFG-ASSUMED），所以只在开关打开时并入。读不出的键与未实现的写法 / 选项以"不支持"结束（带原因码，不得是内部错误 70）；
/// P2 用同一函数先做一次（<see cref="DryRun"/>），P6s 不会再遇到，万一遇到也只回退、不出件。
/// </summary>
internal static class SupportConfig
{
    /// <summary>树支撑最小顶盖面积（mm²）：写死 1，同 OrcaSlicer 2.5.2 与 Bambu。Snapmaker 2.4.1 读 support_interface_min_area（U1 预设 0.25），
    /// 斜面上每个支撑尖都被强制成顶。</summary>
    internal const double MinimumRoofAreaMm2 = 1.0;

    private static readonly string[] ExtraKeys =
    [
        "layer_height", "initial_layer_print_height", "line_width", "initial_layer_line_width", "outer_wall_line_width",
        "brim_type", "brim_object_gap", "support_speed", "support_interface_speed", "small_support_perimeter_speed",
        "small_support_perimeter_threshold", "filament_is_support", "resolution", "enable_arc_fitting", "spiral_mode",
        "tree_support_branch_diameter", "tree_support_branch_angle", "tree_support_branch_distance", "tree_support_transition_layers", "seam_gap", "bed_exclude_area",
        "enable_prime_tower", "single_extruder_multi_material", "timelapse_type", "enable_wrapping_detection",
        "sparse_infill_line_width",
        "filament_type",
        "flush_volumes_matrix",
        "raft_expansion", "raft_contact_distance", "initial_layer_print_height",
        Config.U1tcoSwitches.BambuTreeSupportKey, "impact_strength_z",
    ];

    internal static IReadOnlyList<string> GenerationKeys()
    {
        var seen = new SortedSet<string>(StringComparer.Ordinal);
        var keys = new List<string>();
        foreach (string k in (string[])[.. SupportStage.Keys, .. SupportParameters.Keys, .. ExtraKeys, BedPolygon.Key])
        {
            if (seen.Add(k))
            {
                keys.Add(k);
            }
        }

        return keys;
    }

    /// <summary>头块线宽注释的支撑一行〔Lix 3bd21e04 GCode.cpp <c>support_material_flow(first_object)</c>〕：基体的打支撑头，线宽 <c>support_line_width</c>
    /// 值 &gt; 0 取它，否则 <c>line_width</c>，再否则自动。与 <see cref="ReadInputs"/> 的基体一支同一读法；<paramref name="v"/> 为第一个物体的视图。</summary>
    internal static long HeaderLineWidthNm(ConfigView v, FilamentMap map)
    {
        ArgumentNullException.ThrowIfNull(v);
        ArgumentNullException.ThrowIfNull(map);
        int supportFilament = Int(v, "support_filament");
        supportFilament = supportFilament > map.Count ? 1 : supportFilament;
        var filamentHeads = new int[map.Count];
        for (int f = 0; f < filamentHeads.Length; f++)
        {
            filamentHeads[f] = map.ToolOf(new FilamentId(f)).Value;
        }

        SupportRestriction? restriction = SupportRestriction.Read(v, filamentHeads, out string? unreadable);
        if (unreadable is not null)
        {
            throw Unreadable(unreadable, "cannot be read");
        }

        int f0 = supportFilament > 0 ? supportFilament : restriction?.Resolve(false) ?? 0;
        int h = f0 > 0 ? map.ToolOf(FilamentId.FromConfigExtruder(f0)).Value : 0;
        long nozzle = Mm(v, "nozzle_diameter", h);
        return Resolved(v, LineWidthResolver.SupportWidthKey(v, h, false), h, nozzle, LineWidthRole.Support);
    }

    /// <summary>有机树与普通支撑共用的读键与输入组装（耗材号收回、打支撑的头与线宽、悬垂检测线宽、最大外墙线宽、lightning 改 rectilinear）。</summary>
    private static (SupportParameterInputs Inputs, string BasePattern) ReadInputs(ConfigView v, FilamentMap map, IReadOnlyList<int> used, bool customLayering)
    {
        ArgumentNullException.ThrowIfNull(v);
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(used);
        int supportFilament = Int(v, "support_filament");
        int interfaceFilament = Int(v, "support_interface_filament");

        // 耗材号：0 为跟随当前，1…N 为已配置耗材。大于 N 的照原版收回到耗材 1（〔Lix PrintObject.cpp clamp_exturder_to_default〕）。负数原版无定义，照旧判 R1。
        supportFilament = supportFilament > map.Count ? 1 : supportFilament;
        interfaceFilament = interfaceFilament > map.Count ? 1 : interfaceFilament;
        foreach ((string key, int f) in (ReadOnlySpan<(string, int)>)[("support_filament", supportFilament), ("support_interface_filament", interfaceFilament)])
        {
            if (f < 0)
            {
                throw Unsupported("SUPPORT_OPTION", key, f.ToString(CultureInfo.InvariantCulture),
                    FormattableString.Invariant($"{key} {f} is outside the configured filaments 0...{map.Count}"));
            }
        }
        string[] soluble = SupportRuleEval.Elements(Text(v, "filament_soluble"));

        // 打支撑的头（出线线宽按实际头），基体与界面各取一个〔Lix 3bd21e04：Flow.cpp support_head〕：显式耗材取其头；为 0 而限定生效时取限定解析出的耗材的头；否则取 0 号头。
        // 跟随当前而各头喷嘴不同时原版只告警（SupportStage 发 W-SUP-003），线宽照用 0 号头。
        var filamentHeads = new int[map.Count];
        for (int f = 0; f < filamentHeads.Length; f++)
        {
            filamentHeads[f] = map.ToolOf(new FilamentId(f)).Value;
        }

        SupportRestriction? restriction = SupportRestriction.Read(v, filamentHeads, out string? unreadable);
        if (unreadable is not null)
        {
            throw Unreadable(unreadable, "cannot be read");
        }

        int RoleHead(int configured, bool interfaceRole)
        {
            int f = configured > 0 ? configured : restriction?.Resolve(interfaceRole) ?? 0;
            return f > 0 ? map.ToolOf(FilamentId.FromConfigExtruder(f)).Value : 0;
        }

        int baseHead = RoleHead(supportFilament, false), interfaceHead = RoleHead(interfaceFilament, true);

        // 支撑线宽照原版〔Lix 3bd21e04：Flow.cpp〕：support_line_width 值 > 0 取它，否则 line_width，再不是百分数且 ≤ 0 取自动 1 × 喷嘴；首层线宽值 > 0 时首层取它，否则同上。
        // 基体流与首层流按基体头，界面流按界面头。
        long nozzleOf = Mm(v, "nozzle_diameter", baseHead), interfaceNozzle = Mm(v, "nozzle_diameter", interfaceHead);
        long line = Resolved(v, LineWidthResolver.SupportWidthKey(v, baseHead, false), baseHead, nozzleOf, LineWidthRole.Support);
        long first = Resolved(v, LineWidthResolver.SupportWidthKey(v, baseHead, true), baseHead, nozzleOf, LineWidthRole.Support);
        long interfaceLine = Resolved(v, LineWidthResolver.SupportWidthKey(v, interfaceHead, false), interfaceHead, interfaceNozzle, LineWidthRole.Support);

        long nozzle0 = Mm(v, "nozzle_diameter", 0);
        long detect = Width(v, "line_width", 0, nozzle0, 0); // 悬垂检测照原版用 0 号头，读原文不回落（0 即 0）
        long maxOuter = 0;
        foreach (int f in used)
        {
            int h = map.ToolOf(new FilamentId(f)).Value;
            long nozzle = Mm(v, "nozzle_diameter", h);
            // 原版取区域外墙流量的线宽〔Lix SupportParameters.hpp〕：外墙 0 → line_width → 自动 1.125 × 喷嘴。
            maxOuter = Math.Max(maxOuter, Resolved(v, LineWidthResolver.RegionKey(v, LineWidthRole.ExternalPerimeter, h, false), h, nozzle, LineWidthRole.ExternalPerimeter));
        }

        long minLayer = long.MaxValue;
        foreach (string e in SupportRuleEval.Elements(Text(v, "min_layer_height")))
        {
            minLayer = Math.Min(minLayer, MmText(e, "min_layer_height"));
        }

        // lightning 对有机树不适用，原版告警后按 rectilinear 出线〔Lix：Print.cpp、SupportParameters.hpp〕。
        string basePattern = Text(v, "support_base_pattern") is "lightning" ? "rectilinear" : Text(v, "support_base_pattern");
        var inputs = new SupportParameterInputs
        {
            SupportType = Text(v, "support_type"),
            SupportStyleText = Text(v, "support_style"),
            ObjectHasCustomLayering = customLayering,
            LayerHeightNm = Mm(v, "layer_height", -1),
            MinLayerHeightNm = minLayer,
            DetectLineWidthNm = detect,
            ThresholdAngleDeg = Num(v, "support_threshold_angle"),
            RemoveSmallOverhang = Bool(v, "support_remove_small_overhang"),
            CriticalRegionsOnly = Bool(v, "support_critical_regions_only"),
            OnBuildPlateOnly = Bool(v, "support_on_build_plate_only"),
            MaxBridgeLengthNm = Mm(v, "max_bridge_length", -1),
            TopZDistanceNm = Mm(v, "support_top_z_distance", -1),
            BottomZDistanceNm = Mm(v, "support_bottom_z_distance", -1),
            XyDistanceNm = Mm(v, "support_object_xy_distance", -1),
            FirstLayerGapNm = Mm(v, "support_object_first_layer_gap", -1),
            InterfaceTopLayers = Int(v, "support_interface_top_layers"),
            InterfaceBottomLayers = Int(v, "support_interface_bottom_layers"),
            InterfacePattern = Text(v, "support_interface_pattern"),
            InterfaceSpacingNm = Mm(v, "support_interface_spacing", -1),
            Ironing = Bool(v, "support_ironing"),
            BottomInterfaceSpacingNm = Mm(v, "support_bottom_interface_spacing", -1),
            InterfaceMinAreaMm2 = MinimumRoofAreaMm2, // 不读 support_interface_min_area（对齐 2.5.2 / Bambu，见 MinimumRoofAreaMm2）
            BasePattern = basePattern,
            BaseSpacingNm = Mm(v, "support_base_pattern_spacing", -1),
            SupportAngleDeg = Num(v, "support_angle"),
            SupportFilament = supportFilament,
            InterfaceFilament = interfaceFilament,
            InterfaceSoluble = interfaceFilament > 0 && IsTrue(SupportRuleEval.ElementForHead(soluble, interfaceFilament - 1)),
            BaseSoluble = supportFilament > 0 && IsTrue(SupportRuleEval.ElementForHead(soluble, supportFilament - 1)),
            BaseHead = baseHead,
            InterfaceHead = interfaceHead,
            SupportLineWidthNm = line,
            InterfaceLineWidthNm = interfaceLine,
            FirstLayerLineWidthNm = first,
            MaxOuterWallLineWidthNm = maxOuter,
            FirstLayerExpansionNm = SignedMm(v, "raft_first_layer_expansion"),
            FirstLayerDensityPercent = Percent(v, "raft_first_layer_density"),
            BranchAngleDeg = Num(v, "tree_support_branch_angle_organic"),
            AngleSlowDeg = Num(v, "tree_support_angle_slow"),
            BranchDiameterAngleDeg = Num(v, "tree_support_branch_diameter_angle"),
            BranchDiameterNm = Mm(v, "tree_support_branch_diameter_organic", -1),
            BranchDistanceNm = Mm(v, "tree_support_branch_distance_organic", -1),
            TipDiameterNm = Mm(v, "tree_support_tip_diameter", -1),
            TopRatePercent = Percent(v, "tree_support_top_rate"),
            TreeWallCount = Int(v, "tree_support_wall_count"),
            MinFeatureSizePercent = Percent(v, "min_feature_size"),
            NozzleNm = nozzleOf,
            ResolutionNm = Mm(v, "resolution", -1),
        };

        return (inputs, basePattern);
    }

    /// <summary>一个物体的设置（逐物体覆盖支撑键判不支持，按全局视图）。<paramref name="map"/> 为耗材 → 头，<paramref name="used"/> 为 U_all（0 起）。</summary>
    /// <param name="customLayering">物体有自定义分层（<see cref="Pipeline.Stages.SlicingSupportRules.HasCustomLayering"/>）。</param>
    /// <param name="global">全局视图：小支撑周边两键照原版取全局值；null 时即 <paramref name="v"/>。</param>
    internal static OrganicSupport.ObjectSettings Build(ConfigView v, FilamentMap map, IReadOnlyList<int> used, bool customLayering, ConfigView? global = null)
    {
        (SupportParameterInputs inputs, string basePattern) = ReadInputs(v, map, used, customLayering);
        bool bambu = BambuTreeOn(v);
        if (bambu)
        {
            // Bambu 版读经典树的分枝键、慢角固定 25°、顶部比例固定 30%〔Bambu TreeSupportCommon.hpp〕。
            inputs = inputs with
            {
                BambuTree = true,
                BranchAngleDeg = Num(v, "tree_support_branch_angle"),
                AngleSlowDeg = BambuAngleSlowDeg,
                BranchDiameterNm = Mm(v, "tree_support_branch_diameter", -1),
                BranchDistanceNm = Mm(v, "tree_support_branch_distance", -1),
                TopRatePercent = BambuTopRatePercent,
            };
        }

        CommonSupportParameters common = SupportParameters.DeriveCommon(inputs);
        if (bambu)
        {
            common = common with { DoubleWallAreaMm2 = SupportParameters.BambuDoubleWallAreaMm2(inputs.TreeWallCount, ImpactStrengthZ(v, inputs.SupportFilament, used)) };
        }

        OrganicTreeParameters tree = SupportParameters.DeriveOrganic(inputs, common);
        if (common.Style != SupportStyle.Organic)
        {
            throw Unsupported("SUPPORT_STYLE", "support_style", inputs.SupportStyleText, "support style resolves to " + common.Style + ", not organic (S-SUP-001 3.1.3)");
        }

        // 生长与模型体积的入口前提（TreeGrowth.Grow、ModelVolumes 构造的参数检查）在这里先判，不留到 P6s 中途以内部错误结束。
        if (tree.TipLayers <= 0 || tree.LayerHeightNm <= 0 || tree.LineWidthNm <= 0)
        {
            throw Unsupported("SUPPORT_TREE_PARAM_RANGE", "tree_param_out_of_range", "derived",
                "organic tree parameters derive to a non-positive tip layer count, layer height or line width (S-SUP-002 3.1)");
        }


        int enforce = Int(v, "enforce_support_layers");
        OverhangDetectionSettings detection = OverhangDetectionSettings.From(inputs, common, enforce) with { SupportEnabled = Bool(v, "enable_support"), KeepDeepSmall = !bambu };
        (long brimGap, BrimZoneMode brim) = BrimZone(v);
        bool hollow = basePattern is "default" or "hollow"; // hollow = 原版 smpNone
        Slicing.RaftPlan? raft = Slicing.RaftPlan.From(k => Int(v, k), (k, h) => Mm(v, k, h), k => Bool(v, k), v.HeadCount, inputs.LayerHeightNm);
        var growth = new TreeGrowthSettings(tree, common) { RaftExpansionNm = raft is null ? 0 : SignedMm(v, "raft_expansion"), Bambu = bambu };
        var support = new OrganicSupportSettings(growth, brimGap, brim, inputs.SupportFilament, inputs.InterfaceFilament, BaseHasFill: !hollow)
        {
            BambuLightning = bambu ? BambuLightning(v, map, common.LineWidthNm, inputs.LayerHeightNm) : null,
        };

        // 原版有机树在求出基体写法之后强制护套〔Lix 3bd21e04：TreeSupport3D.cpp support_params.with_sheath = true〕：非中空的基体写法一律先出周边再填充，
        // 过渡层（filler_base_interface）随之为直线；基体写法本身不变。
        SupportPathSettings paths = Paths(v, global ?? v, map, inputs, common, basePattern, hollow, "organic") with
        {
            WithSheath = true,
            TransitionPattern = SupportFillPattern.Rectilinear,
            // Bambu 版接触面角〔Bambu SupportParameters.hpp：非网格、界面写法不是 rectilinear 时逐层 ±45° 交替〕。
            BambuInterfaceAngle = inputs.InterfacePattern != "rectilinear",
        };
        if (raft is not null)
        {
            paths = RaftPaths(paths, raft, inputs, common) with
            {
                RaftOutsideIslands = true,
                RaftBasePattern = basePattern is "default" or "hollow" ? SupportFillPattern.Rectilinear : paths.BasePattern,
            };
        }

        return new OrganicSupport.ObjectSettings(detection, support with { Ironing = paths.Ironing is not null })
        {
            Paths = paths,
            Raft = raft,
            RaftGapStepNm = raft is null ? 0 : MaxSupportLayerHeight(v, map, used, inputs.SupportFilament, inputs.InterfaceFilament),
        };
    }

    /// <summary>普通支撑一个物体的设置：与有机树同一读键与输入组装、同一选项判定与出线设置，基体不中空（原版普通支撑 default 基体为 rectilinear 类填充〔Lix：SupportParameters.hpp〕）。样式须解析为
    /// grid。<paramref name="towerOn"/>：开塔（同步层高的条件之一）。</summary>
    internal static NormalSupport.ObjectSettings BuildNormal(ConfigView v, FilamentMap map, IReadOnlyList<int> used, bool customLayering, bool towerOn, ConfigView? global = null)
    {
        (SupportParameterInputs inputs, string basePattern) = ReadInputs(v, map, used, customLayering);
        CommonSupportParameters common = SupportParameters.DeriveCommon(inputs);
        // 有机树只筏走本生成器的只筏路径：不检测悬垂，筏接触层与护套照有机树原版。
        bool organicRaft = common.Style == SupportStyle.Organic && TreeRaftOnly(v);
        if (common.Style is not (SupportStyle.Grid or SupportStyle.Snug) && !organicRaft)
        {
            throw Unsupported("SUPPORT_STYLE", "support_style", inputs.SupportStyleText, "support style resolves to " + common.Style + ", not grid or snug (S-SUP-003 3.1)");
        }

        int enforce = Int(v, "enforce_support_layers");
        (long brimGap, BrimZoneMode brim) = BrimZone(v);

        // 尖尾传递与小悬垂聚类的线宽：打界面的头的 line_width（跟随当前时取 0 号头，限定生效时取解析出的耗材的头）。
        int head = inputs.InterfaceHead;
        long nozzle = Mm(v, "nozzle_diameter", head);
        long sharpTail = Width(v, "line_width", head, nozzle, 0); // 原版读原文不回落（0 即 0）
        bool synced = !Bool(v, "independent_support_layer_height") || towerOn;
        bool thick = Bool(v, "thick_bridges");
        Slicing.RaftPlan? raft = Slicing.RaftPlan.From(k => Int(v, k), (k, h) => Mm(v, k, h), k => Bool(v, k), v.HeadCount, inputs.LayerHeightNm);
        bool raftOnly = raft is not null && !Bool(v, "enable_support") && enforce == 0;
        NormalContactSettings contacts = NormalContactSettings.From(
            inputs, common, enforce, SignedMm(v, "support_expansion"), synced, Mm(v, "initial_layer_print_height", -1), sharpTail) with
        {
            ThickBridges = thick,
            BridgeNoSupport = Bool(v, "bridge_no_support"),
            ThresholdOverlap = NumberOrPercent(v, "support_threshold_overlap").Value,
            ThresholdOverlapPercent = NumberOrPercent(v, "support_threshold_overlap").Percent,
            Raft = raft,
            RaftExpansionNm = raft is null ? 0 : SignedMm(v, "raft_expansion"),
            RaftOnly = raftOnly,
            OrganicRaft = organicRaft,
        };
        NormalLayerSettings layers = NormalLayerSettings.From(inputs, common, contacts, thick) with
        {
            MaxSupportLayerHeightNm = synced ? 0 : MaxSupportLayerHeight(v, map, used, inputs.SupportFilament, inputs.InterfaceFilament),
            Raft = raft,
        };
        if (!synced && thick && !common.BottomZeroGap)
        {
            // 底部接触按桥接流量：层厚 = bridge_flow × 界面头喷嘴径〔Lix：SupportParameters.hpp Flow::bridging_flow〕。原版 r 取物体各打印区域的平均；这里读物体级的 bridge_flow（修饰体改
            // bridge_flow 时与原版不同）。
            layers = layers with { BottomInterfaceHeightNm = TreeGeometry.RoundNm(Num(v, "bridge_flow") * nozzle) };
        }
        SupportPathSettings paths = Paths(v, global ?? v, map, inputs, common, basePattern, hollow: false, "normal");
        if (raft is not null)
        {
            paths = RaftPaths(paths, raft, inputs, common);
        }

        if (organicRaft)
        {
            // 有机树强制带护套，基体写法随之为 rectilinear〔Lix：TreeSupport3D.cpp、SupportParameters.hpp〕。
            paths = paths with { WithSheath = true, RaftOutsideIslands = true, BasePattern = basePattern == "default" ? SupportFillPattern.Rectilinear : paths.BasePattern };
        }

        // 接触环照原版：只有普通支撑的接触层带悬垂区，有机树原版环恒为空、经典树不读此键〔Lix 3bd21e04：SupportCommon.cpp〕。
        return new NormalSupport.ObjectSettings(common, contacts, layers, paths, brimGap, brim, inputs.SupportFilament, inputs.InterfaceFilament)
        {
            InterfaceLoops = Bool(v, "support_interface_loop_pattern"),
        };
    }

    /// <summary>经典树一个物体的设置：与有机树同一读键与输入组装、同一选项判定与出线设置，另读经典树自己的分支键（非 organic 后缀）与 <c>tree_support_transition_layers</c>、
    /// <c>seam_gap</c>。无塔独立层高另做，lightning 基体照原版范围判不支持。</summary>
    internal static ClassicSupport.ObjectSettings BuildClassic(ConfigView v, FilamentMap map, IReadOnlyList<int> used, bool customLayering, ConfigView? global = null)
    {
        (SupportParameterInputs inputs, string _) = ReadInputs(v, map, used, customLayering);
        CommonSupportParameters common = SupportParameters.DeriveCommon(inputs);
        if (common.Style is not (SupportStyle.TreeSlim or SupportStyle.TreeStrong or SupportStyle.Hybrid))
        {
            throw Unsupported("SUPPORT_STYLE", "support_style", inputs.SupportStyleText, "support style resolves to " + common.Style + ", not tree_slim, tree_strong or tree_hybrid (D-SUP-004 3)");
        }

        // 独立层高〔Lix：SupportParameters.hpp〕：开塔时网格对齐，否则自由层高。开塔取原版 normalize_fdm_2 之后的值〔Lix：PrintConfig.cpp〕：整件只用一个耗材、且不是平滑延时摄影、
        // 不开缠绕检测时原版把塔关掉。
        bool towerOn = Bool(v, "enable_prime_tower") && (used.Count > 1 || Text(v, "timelapse_type").Trim() == "1" || Bool(v, "enable_wrapping_detection"));
        bool gridAligned = Bool(v, "independent_support_layer_height") && towerOn;
        bool free = Bool(v, "independent_support_layer_height") && !towerOn;

        string basePattern = Text(v, "support_base_pattern");

        int enforce = Int(v, "enforce_support_layers");
        OverhangDetectionSettings detection = OverhangDetectionSettings.From(inputs, common, enforce) with { SupportEnabled = Bool(v, "enable_support") };
        (long brimGap, BrimZoneMode brim) = BrimZone(v);
        // hybrid 的 default 基体按 rectilinear 判"带填充"（树干按普通支撑出线）〔Lix：TreeSupport.cpp〕；写法本身仍按 support_base_pattern 推导。
        bool withInfill = basePattern != "hollow" && (basePattern != "default" || common.Style == SupportStyle.Hybrid);
        // 经典树原版不熨烫，界面与筏界面密度按自己的 support_interface_spacing 求〔Lix 3bd21e04：TreeSupport.cpp〕；但接触写法取 contact_fill_pattern，support_ironing
        // 时它随实心顶部密度变为直线，照原版保留。
        SupportPathSettings paths = Paths(v, global ?? v, map, inputs, common, basePattern, !withInfill, "classic tree") with { Ironing = null };

        // 经典树的支撑线宽 support_extrusion_width 取界面头的支撑线宽，界面流取 support_material_interface_flow 函数本身（不随界面层数为 0 并回基体流）
        // 〔Lix 3bd21e04：SupportParameters.hpp、TreeSupport.cpp〕。
        long classicWidth = common.RaftInterfaceLineWidthNm, classicSpacing = common.RaftInterfaceFlowSpacingNm;
        double classicSpacingMm = common.RaftInterfaceFlowSpacingMm;
        paths = paths with { LineWidthNm = classicWidth, SpacingNm = classicSpacing, SpacingMm = classicSpacingMm, InterfaceLineWidthNm = classicWidth, InterfaceSpacingNm = classicSpacing, InterfaceSpacingMm = classicSpacingMm };

        double layerHeight = Num(v, "layer_height");
        double branchDiameter = Num(v, "tree_support_branch_diameter");
        double minLayer = Math.Min(MinLayerHeightMm(v, map, used, inputs.SupportFilament, inputs.InterfaceFilament), layerHeight);
        var tree = new ClassicTreeParameters
        {
            Style = common.Style,
            BaseRadius = Math.Max(ClassicTreeParameters.MinBranchRadius, branchDiameter / 2),
            DiameterAngleScale = Math.Clamp(Num(v, "tree_support_branch_diameter_angle") * Math.PI / 180.0, 0.0, (0.5 * Math.PI) - ClassicTreeParameters.Epsilon),
            BranchAngleDeg = Num(v, "tree_support_branch_angle"),
            BranchDistance = Num(v, "tree_support_branch_distance"),
            MaxBridgeLength = Num(v, "max_bridge_length"),
            XyDistance = Num(v, "support_object_xy_distance"),
            TopZDistance = ClassicTreeParameters.AdjustTopZ(Num(v, "support_top_z_distance"), layerHeight, minLayer, gridAligned),
            LayerHeight = layerHeight,
            InterfaceTopLayers = Int(v, "support_interface_top_layers"),
            TransitionLayersConfig = Int(v, "tree_support_transition_layers"),
            InterfaceMinAreaMm2 = MinimumRoofAreaMm2, // 不读 support_interface_min_area（对齐 2.5.2 / Bambu，见 MinimumRoofAreaMm2）
            SupportExpansion = Num(v, "support_expansion"),
            WallCount = Int(v, "tree_support_wall_count"),
            OnBuildPlateOnly = Bool(v, "support_on_build_plate_only"),
            ZeroGapInterfaceTop = common.TopZeroGap,
            SupportExtrusionWidth = classicWidth * 1e-6,
            LineWidth = LineWidthHead0(v),
        };

        // 接触点取样步长 < 1 nm 时原版不终止（ClassicContactPoints 拒绝）：在此判出，P2 同一函数判 R1，不在 P6s 抛出。
        double spread = ClassicTreeParameters.Scale(tree.BranchDistance);
        if (!(spread >= 1.0) || !(Math.Max(spread, ClassicTreeParameters.Scale(tree.MaxBridgeLength) / 2) >= 1.0) || !(ClassicTreeParameters.Scale(tree.LayerHeight) >= 1.0))
        {
            throw new ArgumentOutOfRangeException(nameof(v), "tree_support_branch_distance and layer_height must be at least 1 nm (D-SUP-004 1.4)");
        }

        long maxSupportNm = MaxSupportLayerHeight(v, map, used, inputs.SupportFilament, inputs.InterfaceFilament);
        Slicing.RaftPlan? raft = Slicing.RaftPlan.From(k => Int(v, k), (k, h) => Mm(v, k, h), k => Bool(v, k), v.HeadCount, inputs.LayerHeightNm);
        ClassicGridSettings? grid = gridAligned ? Grid(v, map, used, inputs.SupportFilament, inputs.InterfaceFilament, layerHeight, minLayer, maxSupportNm / 1e6) : null;
        // gap_object_support〔Lix：Slicing.cpp〕：零间距为 0；同步层高或开塔时按 round(g / h + ε)·h 取整（mm double），自由层高（独立且无塔）取原值。
        double bottomGapRaw = Num(v, "support_bottom_z_distance");
        double bottomGap = common.BottomZeroGap ? 0.0 : free ? bottomGapRaw : Math.Floor((bottomGapRaw / layerHeight) + ClassicTreeParameters.Epsilon + 0.5) * layerHeight;

        // support_line_width 按第 0 个喷嘴取绝对值（原版 get_abs_value，0 即 0）。
        (double slw, bool slwPct) = NumberOrPercent(v, "support_line_width");
        double nozzle0 = Mm(v, "nozzle_diameter", 0) * 1e-6;
        int bottomLayers = Int(v, "support_interface_bottom_layers");
        var draw = new ClassicDrawSettings
        {
            BranchRadius = branchDiameter / 2,
            TopZDistance = tree.TopZDistance,
            FirstLayerGap = Num(v, "support_object_first_layer_gap"),
            OnBuildPlateOnly = tree.OnBuildPlateOnly,
            TopInterfaceLayers = common.TopInterfaceLayers,
            TransitionLayers = tree.TransitionLayers,
            BottomInterfaceLayers = bottomLayers < 0 ? tree.InterfaceTopLayers : bottomLayers,
            BottomBaseInterfaceLayers = common.BottomTransitionLayers,
            LineWidth = slwPct ? slw * nozzle0 / 100.0 : slw,
            SupportExtrusionWidth = tree.SupportExtrusionWidth,
            FirstLayerExpansion = (float)Num(v, "raft_first_layer_expansion"),
            TreeBrimWidth = (float)Num(v, "tree_support_brim_width"),
            AutoBrim = Bool(v, "tree_support_auto_brim"),
            FirstLayerSupportSpeed = HeadNumber(v, "support_speed", 0),
            BrimSkirtLayers = 0, // 成形层的 lslices 只供原版 brim / skirt；本引擎 brim 按支撑出线足迹（BrimStage），不读
            MachineBorder = PolygonSet.Empty, // 生成时按床形填入（ClassicSupport）
            BottomGap = bottomGap,
            SlicingLayerHeight = layerHeight,
            Interlaced = paths.Interlaced,
            WithInfill = withInfill,
            Lightning = basePattern == "lightning" ? ClassicLightning(v, paths.LineWidthNm, Mm(v, "layer_height", -1)) : null,
            ZeroGapTop = common.TopZeroGap,
            ThickBridges = Bool(v, "thick_bridges"),
            Raft = raft is not null,
        };

        int head = inputs.SupportFilament > 0 ? map.ToolOf(FilamentId.FromConfigExtruder(inputs.SupportFilament)).Value : 0;
        (double gap, bool gapPct) = NumberOrPercent(v, "seam_gap");
        long seamGapNm = gapPct
            ? SupportRuleEval.PercentOfNm(Mm(v, "nozzle_diameter", head), gap) ?? throw Unreadable("seam_gap", Text(v, "seam_gap"))
            : MmText(SupportRuleEval.Elements(Text(v, "seam_gap"))[0], "seam_gap");
        var classicPaths = new ClassicPathSettings
        {
            Common = paths,
            WallCount = common.Style == SupportStyle.Hybrid && tree.WallCount == 0 ? 1 : Math.Max(0, tree.WallCount),
            ConfiguredWallCount = tree.WallCount,
            WithInfill = withInfill,
            DefaultBasePattern = basePattern == "default",
            LightningBase = basePattern == "lightning",
            InterfaceSpacingNm = Mm(v, "support_interface_spacing", -1),
            BottomInterfaceSpacingNm = Mm(v, "support_bottom_interface_spacing", -1),
            BaseSpacingNm = Mm(v, "support_base_pattern_spacing", -1),
            SupportAngleDeg = Num(v, "support_angle"),
            SlicingLayerHeightNm = Mm(v, "layer_height", -1),
            BrimLineWidthNm = paths.FirstLayerLineWidthNm,
            BrimSpacingNm = paths.FirstLayerSpacingNm,
            LoopClipNm = Math.Max(0, seamGapNm),
        };

        // 首层以上底面是否记 stBottom〔Lix：PrintObject.cpp bottom_is_fully_supported；树类不看 bridge_no_support〕。
        bool fullySupported = (detection.SupportEnabled || enforce > 0) && inputs.TopZDistanceNm == 0 && inputs.SupportType.Trim() == "tree(auto)"
            && tree.InterfaceTopLayers > 0 && tree.MaxBridgeLength == 0 && !Bool(v, "support_critical_regions_only");
        return new ClassicSupport.ObjectSettings(detection, common, tree, draw, classicPaths, slw, brimGap, brim, inputs.SupportFilament, inputs.InterfaceFilament)
        {
            BottomFullySupported = fullySupported,
            Grid = grid,
            Free = free ? (minLayer, maxSupportNm / 1e6) : null,
            Raft = raft,
            RaftGapStepNm = raft is null ? 0 : maxSupportNm,
        };
    }

    /// <summary>
    /// 网格对齐层高的参数〔Lix：SupportParameters.hpp、TreeSupport.cpp、Slicing.cpp〕：细分档：单头多料为 1；<c>support_layer_height_step</c> = whole / half
    /// / quarter 为 1 / 2 / 4；auto / max 取 1、2、4 中能达到的高度最大的最粗一档；
    /// 片的最小层厚 = max(切片最小层高 <paramref name="minLayer"/>, 支撑最小层高)，最大层厚 = max(最大支撑层高, h / 档, 最小层厚)；塔片下限：平滑延时摄影时为所用耗材各头
    /// <c>min_layer_height</c>（0 记 0.07 mm）之大，否则为 0。
    /// <para>
    /// 开塔整层档（负责人 2026-12-16 方案 (c)，D-SUP-004 4q，K-SUP4-16）：本函数只在开塔且独立层高时调用，档的有效值钉为 whole（细分档 1、不按最大层高优先），
    /// 不出物体层之间的纯支撑分数层，支撑与物体共用同一条 Z 阶梯〔Bambu 2.9.2.62：src/libslic3r/SupportMergePlan.hpp 14–31〕；支撑片仍可把整数个物体层合成一片（不超过支撑喷嘴
    /// 最大层高）。官方 2.4.1 / 上游 2.5.2 开塔时直接关独立层高（PrintConfig.cpp normalize_fdm_2），我们保留整层合并（K-SUP4-16）。旧的 half / quarter / auto / max
    /// 细分只在进程环境变量 <see cref="FractionalStepUnderTowerVariable"/> = 1 时保留（对照与基准用，验证后删）。
    /// </para>
    /// </summary>
    private static ClassicGridSettings Grid(ConfigView v, FilamentMap map, IReadOnlyList<int> used, int supportFilament, int interfaceFilament, double h, double minLayer, double maxSupport)
    {
        const double Eps = ClassicTreeParameters.Epsilon;
        int step = 1;
        bool maxPriority = false;
        if (FractionalStepUnderTower && !Bool(v, "single_extruder_multi_material"))
        {
            string text = Text(v, "support_layer_height_step").Trim();
            switch (text)
            {
                case "whole":
                    break;
                case "half":
                    step = 2;
                    break;
                case "quarter":
                    step = 4;
                    break;
                case "auto" or "max":
                    maxPriority = text == "max";
                    double reachOf = Math.Max(maxSupport, h);
                    double best = 0;
                    foreach (int s in (int[])[1, 2, 4])
                    {
                        double reach = Math.Floor((reachOf / (h / s)) + Eps) * (h / s);
                        if (reach > best + Eps)
                        {
                            best = reach;
                            step = s;
                        }
                    }

                    break;
                default:
                    throw Unreadable("support_layer_height_step", text);
            }
        }

        double HeadMin(int head)
        {
            double m = Mm(v, "min_layer_height", head) * 1e-6;
            return m == 0 ? 0.07 : Math.Max(0.01, m);
        }

        double Limit(int configured)
        {
            if (configured > 0)
            {
                return HeadMin(map.ToolOf(FilamentId.FromConfigExtruder(configured)).Value);
            }

            double m = 0;
            foreach (int f in used)
            {
                m = Math.Max(m, HeadMin(map.ToolOf(new FilamentId(f)).Value));
            }

            return m;
        }

        double minSupport = supportFilament != 0 || interfaceFilament != 0 ? Math.Max(Limit(supportFilament), Limit(interfaceFilament)) : 0;
        double minPiece = Math.Max(minLayer, minSupport);
        double maxPiece = Math.Max(Math.Max(maxSupport, h / step), minPiece);
        double slab = 0;
        bool smooth = Text(v, "timelapse_type").Trim() == "1";
        if (smooth)
        {
            foreach (int f in used)
            {
                double m = Mm(v, "min_layer_height", map.ToolOf(new FilamentId(f)).Value) * 1e-6;
                slab = Math.Max(slab, m == 0 ? 0.07 : m);
            }
        }

        return new ClassicGridSettings(step, maxPriority, minPiece, maxPiece, slab, step > 1 && !smooth, TowerBridgeHeadsMm(v, map, used));
    }

    /// <summary>进程环境变量：= 1 时开塔下仍按 <c>support_layer_height_step</c> 取细分档（可出 1/2、1/4 分数层，旧行为）；缺省或其他值时开塔钉为 whole。</summary>
    internal const string FractionalStepUnderTowerVariable = "SLICERNET_SUPPORT_FRACTIONAL_STEP_UNDER_TOWER";

    /// <summary><see cref="FractionalStepUnderTowerVariable"/> 的值（进程内只读一次）。</summary>
    internal static readonly bool FractionalStepUnderTower = Environment.GetEnvironmentVariable(FractionalStepUnderTowerVariable)?.Trim() == "1";

    /// <summary>塔片可跨高度的头部分（mm）：所用耗材各头 <c>max_layer_height</c> 取小，为 0 的头取 0.75 × 喷嘴径；没有所用耗材时为
    /// 0〔Lix：ToolOrdering.cpp calc_max_layer_height〕。</summary>
    internal static double TowerBridgeHeadsMm(ConfigView v, FilamentMap map, IReadOnlyList<int> used)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(used);
        double bridge = double.MaxValue;
        foreach (int f in used)
        {
            int head = map.ToolOf(new FilamentId(f)).Value;
            double mlh = Mm(v, "max_layer_height", head) * 1e-6;
            bridge = Math.Min(bridge, mlh == 0 ? 0.75 * Mm(v, "nozzle_diameter", head) * 1e-6 : mlh);
        }

        return bridge == double.MaxValue ? 0 : bridge;
    }

    /// <summary><c>bed_exclude_area</c> 为空：文本为空，或各点（<c>XxY</c>，逗号分隔）围成的面积为 0（如缺省 <c>0x0</c>）。读不出的点按非空（fail-closed）。</summary>
    internal static bool ExcludeAreaEmpty(string text)
    {
        var pts = new List<(double X, double Y)>();
        foreach (string e in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] xy = e.Split('x');
            if (xy.Length != 2
                || !double.TryParse(xy[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double x)
                || !double.TryParse(xy[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double y))
            {
                return false;
            }

            pts.Add((x, y));
        }

        double a2 = 0;
        for (int i = 0; i < pts.Count; i++)
        {
            (double X, double Y) p = pts[i], q = pts[(i + 1) % pts.Count];
            a2 += (p.X * q.Y) - (q.X * p.Y);
        }

        return pts.Count < 3 || a2 == 0;
    }

    /// <summary>切片参数的最小层高（开支撑时）〔Lix：Slicing.cpp〕：支撑耗材、界面耗材（为 0 时取所用耗材）与所用耗材各头的下限（<c>min_layer_height</c> = 0 时 0.07 mm，否则不低于 0.01 mm）
    /// 之最大者；调用方再与层高取小。</summary>
    private static double MinLayerHeightMm(ConfigView v, FilamentMap map, IReadOnlyList<int> used, int supportFilament, int interfaceFilament)
    {
        double Head(int h)
        {
            double min = Mm(v, "min_layer_height", h) * 1e-6;
            return min == 0 ? 0.07 : Math.Max(0.01, min);
        }

        double m = 0.01;
        foreach (int f in used)
        {
            m = Math.Max(m, Head(map.ToolOf(new FilamentId(f)).Value));
        }

        foreach (int configured in (int[])[supportFilament, interfaceFilament])
        {
            if (configured > 0)
            {
                m = Math.Max(m, Head(map.ToolOf(FilamentId.FromConfigExtruder(configured)).Value));
            }
        }

        return m;
    }

    /// <summary>自由层高的最大支撑层高〔Lix：Slicing.cpp〕：基体耗材与界面耗材各取其头的上限（耗材为 0 时取本物体所用耗材各头上限的最小值），两者取小；头上限 = <c>max_layer_height</c>（0 时 0.75 ×
    /// 喷嘴径），不低于该头最小层高。</summary>
    private static long MaxSupportLayerHeight(ConfigView v, FilamentMap map, IReadOnlyList<int> used, int supportFilament, int interfaceFilament)
    {
        long Head(int h)
        {
            long min = Mm(v, "min_layer_height", h);
            min = min == 0 ? 70_000 : Math.Max(10_000, min);
            long max = Mm(v, "max_layer_height", h);
            return Math.Max(min, max == 0 ? (long)Numerics.Rounding.HalfUp((Int128)Mm(v, "nozzle_diameter", h) * 3, 4) : max);
        }

        long Limit(int configured)
        {
            if (configured > 0)
            {
                return Head(map.ToolOf(FilamentId.FromConfigExtruder(configured)).Value);
            }

            long limit = long.MaxValue;
            foreach (int f in used)
            {
                limit = Math.Min(limit, Head(map.ToolOf(new FilamentId(f)).Value));
            }

            return limit == long.MaxValue ? Head(0) : limit;
        }

        return Math.Min(Limit(supportFilament), Limit(interfaceFilament));
    }

    /// <summary>有机树与普通支撑共用的选项判定（接触环、支撑熨烫，判 R1）。<paramref name="style"/> 写进说明。</summary>
    /// <summary>
    /// 经典树闪电基体的树尺寸〔Lix 3bd21e04 TreeSupport.cpp、Fill/Lightning/Generator.cpp〕：密度 d = min(1, 2·s /
    /// (<c>support_base_pattern_spacing</c> + s))，s 为支撑线宽在 <c>layer_height</c> 下的流线距，
    /// 照原版按单精度 mm 求（<c>Flow::rounded_rectangle_extrusion_spacing</c>；除法取双精度），转单精度后取 max(0.15, d)；线宽 w = 最大喷嘴所在头的
    /// <c>sparse_infill_line_width</c>，小于 1e-4 mm 时取该列 <c>line_width</c>，再小取 1.125 × 最大喷嘴，
    /// 换成 nm 后存为单精度；半径 R = ⌊⌊w⌋ ÷ d⌋（单精度除法）；墙距、修剪长、拉直距 = ⌊h·tan(π/4)⌋，角度固定不读配置。区域配置取物体的生成视图（原版取物体的首个打印区域）。
    /// </summary>
    private static Infill.Lightning.LightningParameters ClassicLightning(ConfigView v, long supportWidthNm, long layerHeightNm)
    {
        // 原版 support_material_flow(...).spacing()：单精度 mm〔Flow.cpp〕；support_spacing = support_base_pattern_spacing（双精度）+
        // s〔TreeSupport.cpp〕。
        float wS = (float)(supportWidthNm / 1e6);
        float hS = (float)Num(v, "layer_height");
        float sp = wS - (hS * (float)(1.0 - 0.25 * Math.PI));
        float density = Math.Max(0.15f, (float)Math.Min(1.0, sp / (Num(v, "support_base_pattern_spacing") + sp) * 2));
        int head = 0;
        long max = long.MinValue;
        for (int i = 0; i < Math.Max(1, v.HeadCount); i++)
        {
            ConfigRead<string> nz = v.GetHeadElementText("nozzle_diameter", i);
            long n = nz.IsOk ? MmText(nz.Value.Trim(), "nozzle_diameter") : long.MinValue;
            if (n > max)
            {
                max = n;
                head = i;
            }
        }

        double nozzle = max / 1_000_000.0;
        double WidthMm(string key)
        {
            ConfigRead<string> r = v.GetHeadElementText(key, head);
            string t = r.IsOk ? r.Value.Trim() : throw Unreadable(key, "no element for head");
            return SupportRuleEval.TryNumber(t, out double w, out bool pct) ? (pct ? nozzle * w / 100 : w) : throw Unreadable(key, t);
        }

        float widthNm = (float)(WidthMm("sparse_infill_line_width") / 1e-6);
        if (widthNm < 1e-4)
        {
            double line = WidthMm("line_width");
            widthNm = (float)((line < 1e-4 ? 1.125f * (float)nozzle : line) / 1e-6);
        }

        long radius = (long)((long)widthNm / density);
        double h = layerHeightNm / 1_000_000.0 / 1e-6;
        long wall = (long)(h * Math.Tan(Math.PI / 4));
        return new Infill.Lightning.LightningParameters(radius, wall, wall, wall);
    }

    /// <summary>有机树与普通支撑共用的出线设置与写法判定（R1）。<paramref name="hollow"/>：基体为中空树干（有机树 default / hollow，经典树无填充）。</summary>
    /// <remarks>
    /// 小支撑周边速度按打该类路径的耗材所在头取（跟随当前（0）时先取 0 号头；各头值不同时 P7 按实际打印的头重判，见 <see cref="SmallByHead"/>），
    /// 同原版写出时按当前耗材的工艺列取〔Lix：GCode.cpp <c>NOZZLE_CONFIG</c>〕。
    /// 小支撑周边两键取 <paramref name="g"/>（全局视图）：原版出支撑前先套全局区域配置再套物体配置，两键是区域键，物体与零件上的覆盖不起作用。
    /// </remarks>
    private static SupportPathSettings Paths(ConfigView v, ConfigView g, FilamentMap map, SupportParameterInputs inputs, CommonSupportParameters common, string basePattern, bool hollow, string style)
    {
        long l0 = inputs.FirstLayerLineWidthNm;
        bool topOn = common.TopInterfaceLayers > 0, botOn = common.BottomInterfaceLayers > 0;
        double transitionDensity = topOn || !botOn ? common.TopInterfaceDensity : common.BottomInterfaceDensity;
        int baseHead = inputs.BaseHead, interfaceHead = inputs.InterfaceHead;
        double Small(string baseKey, int head)
        {
            double baseSpeed = HeadNumber(v, baseKey, head);
            (double smallValue, bool smallPct) = HeadNumberOrPercent(g, "small_support_perimeter_speed", head);
            return smallValue == 0 ? baseSpeed * 0.5 : smallPct ? baseSpeed * smallValue / 100.0 : smallValue;
        }

        var paths = new SupportPathSettings
        {
            LineWidthNm = common.LineWidthNm,
            SpacingNm = common.FlowSpacingNm,
            SpacingMm = common.FlowSpacingMm,
            InterfaceLineWidthNm = common.InterfaceLineWidthNm,
            InterfaceSpacingNm = common.InterfaceFlowSpacingNm,
            InterfaceSpacingMm = common.InterfaceFlowSpacingMm,
            RaftInterfaceLineWidthNm = common.RaftInterfaceLineWidthNm,
            RaftInterfaceSpacingNm = common.RaftInterfaceFlowSpacingNm,
            RaftInterfaceSpacingMm = common.RaftInterfaceFlowSpacingMm,
            TopInterfaceOn = common.TopInterfaceLayers > 0,
            BottomInterfaceOn = common.BottomInterfaceLayers > 0,
            FirstLayerLineWidthNm = l0,
            FirstLayerSpacingNm = Infill.InfillSpacing.LineSpacingNm(l0, Mm(v, "initial_layer_print_height", -1)),
            FirstLayerSpacingMm = Walls.WallSpacing.LixSpacingF(l0, Mm(v, "initial_layer_print_height", -1)),
            BaseAngleDeg = common.BaseAngleDeg,
            InterfaceAngleDeg = common.InterfaceAngleDeg,
            Interlaced = inputs.InterfacePattern == "rectilinear_interlaced",
            SnugRectilinearInterface = common.Style == SupportStyle.Snug && inputs.InterfacePattern == "rectilinear",
            BaseGrid = basePattern == "rectilinear-grid", // 原版拼写〔Lix PrintConfig.cpp〕
            BaseDensity = common.BaseDensity,
            TopInterfaceDensity = common.TopInterfaceDensity,
            BottomInterfaceDensity = common.BottomInterfaceDensity,
            TransitionDensity = transitionDensity,
            FirstLayerDensity = inputs.FirstLayerDensityPercent / 100.0,
            HollowBase = hollow,
            BasePattern = common.BasePattern,
            ContactPattern = common.ContactPattern,
            TransitionPattern = transitionDensity > 0.95 || inputs.TreeWallCount > 0 ? SupportFillPattern.Rectilinear : SupportFillPattern.SupportBase,
            WithSheath = inputs.TreeWallCount > 0,
            TreeSupportWipe = v.GetText("support_type") is { IsOk: true } st && SupportParameters.IsTree(st.Value.Trim()),
            DoubleWallAreaMm2 = common.DoubleWallAreaMm2,
            TransitionPerimeter = Bool(v, "support_transition_perimeter"),
            // 阈值同速度按打该类路径的头取（原版 coFloats、NOZZLE_CONFIG〔Lix 3bd21e04：PrintConfig.cpp、GCode.cpp〕）。
            SmallPerimeterLengthNm = SmallLength(HeadNumber(g, "small_support_perimeter_threshold", baseHead)),
            SmallPerimeterInterfaceLengthNm = SmallLength(HeadNumber(g, "small_support_perimeter_threshold", interfaceHead)),
            SmallSpeedBaseMmS = Small("support_speed", baseHead),
            SmallSpeedInterfaceMmS = Small("support_interface_speed", interfaceHead),
            SmallByHead = SmallByHead(g, baseHead, interfaceHead, Small),
            ResolutionNm = Mm(v, "resolution", -1),
            ArcFitting = Text(v, "enable_arc_fitting") is "1" or "true" && Text(v, "spiral_mode") is not ("1" or "true"),
        };

        return inputs.Ironing && topOn ? paths with { Ironing = IroningOf(v, inputs, common) } : paths;
    }

    /// <summary>支撑熨烫的出线参数〔Lix 3bd21e04：SupportParameters.hpp〕：线宽为界面流线宽（并回基体流之前的值），厚度 = 物体层高 × <c>support_ironing_flow</c>%，线距
    /// <c>support_ironing_spacing</c>；写法 rectilinear 或 concentric，其余取值判 SUPPORT_OPTION。只在有顶部界面层时出。</summary>
    private static SupportIroningSettings IroningOf(ConfigView v, SupportParameterInputs inputs, CommonSupportParameters common)
    {
        string pattern = Text(v, "support_ironing_pattern").Trim();
        bool concentric = pattern switch
        {
            "rectilinear" or "zig-zag" => false,
            "concentric" => true,
            _ => throw Unsupported("SUPPORT_OPTION", "support_ironing_pattern", pattern, "support ironing pattern must be rectilinear or concentric (S-SUP-001 2)"),
        };

        long height = (long)Math.Floor((inputs.LayerHeightNm * Percent(v, "support_ironing_flow") / 100.0) + 0.5);
        return new SupportIroningSettings(common.RaftInterfaceLineWidthNm, height, Mm(v, "support_ironing_spacing", -1), concentric);
    }

    /// <summary>
    /// 筏的出线参数〔Lix：SupportParameters.hpp〕：筏界面流 = 支撑界面流（不随界面层数为 0 并回基体流）；筏界面密度 = min(1, s / (<c>support_interface_spacing</c> + s))，
    /// <c>support_ironing</c> 时间距取 0（实心）；
    /// 角度按基层数 b 与界面层数 i：b &gt; 1 时第 0 层取界面角、基层取基体角、界面取界面角（i 为偶数时再 + 90°）；b = 1 或 i &gt; 1 时第 0 层取基体角、界面取界面角 + 90°；只有接触层时都取 90°。
    /// </summary>
    private static SupportPathSettings RaftPaths(SupportPathSettings paths, Slicing.RaftPlan raft, SupportParameterInputs inputs, CommonSupportParameters common)
    {
        long s = common.RaftInterfaceFlowSpacingNm;
        double density = Math.Min(1.0, (double)s / ((inputs.Ironing ? 0 : inputs.InterfaceSpacingNm) + s));
        double first = 0, baseAngle = 0, iface = 0;
        int b = raft.BaseLayers, i = raft.InterfaceLayers;
        if (b > 1)
        {
            first = common.InterfaceAngleDeg;
            baseAngle = common.BaseAngleDeg;
            iface = common.InterfaceAngleDeg + ((i & 1) == 0 ? 90 : 0);
        }
        else if (b == 1 || i > 1)
        {
            first = common.BaseAngleDeg;
            iface = common.InterfaceAngleDeg + 90;
        }
        else if (i == 1)
        {
            first = 90;
            iface = 90;
        }

        return paths with
        {
            RaftAngleFirstDeg = first,
            RaftAngleBaseDeg = baseAngle,
            RaftAngleInterfaceDeg = iface,
            RaftInterfaceDensity = density,
            RaftInterfacePattern = density > 0.95 ? SupportFillPattern.Rectilinear : SupportFillPattern.SupportBase,
            TopInterfaceOn = common.TopInterfaceLayers > 0,
        };
    }

    /// <summary>树形支撑类型的只筏：<c>support_type</c> 为 tree 类、<c>raft_layers</c> &gt; 0、<c>enable_support</c> = 0 且
    /// <c>enforce_support_layers</c> = 0。原版有机树此时不检测悬垂，只出筏接触层并经 <c>generate_raft_base</c> 出筏〔Lix：TreeSupport.cpp、TreeSupport3D.cpp〕；
    /// 样式是否解析为有机树由调用方判。读不出即否。</summary>
    internal static bool TreeRaftOnly(ConfigView v)
    {
        ArgumentNullException.ThrowIfNull(v);
        return v.GetText("support_type") is { IsOk: true } t && SupportParameters.IsTree(t.Value.Trim())
            && Count("raft_layers") > 0 && v.GetText("enable_support") is { IsOk: true } e && !IsTrue(e.Value.Trim()) && Count("enforce_support_layers") == 0;

        int Count(string key) => v.GetText(key) is { IsOk: true } r && int.TryParse(r.Value.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int n) ? n : -1;
    }

    /// <summary>P2 的先行一次：用 P6s 同一视图、同一函数组装设置，能组装则 null，否则给出 R1 原因。只在有机树生成可达、支撑生效且样式解析为有机树时由 P2 调用。</summary>
    internal static SupportReason? DryRun(ConfigView v, FilamentMap map, IReadOnlyList<int> used, bool customLayering)
    {
        // 普通支撑：同一视图、同一函数 BuildNormal。开塔只决定同步与否（取整口径），不影响能否组装，这里按不开塔求。
        bool normal = v.GetText("support_type") is { IsOk: true } t && !SupportParameters.IsTree(t.Value.Trim());
        bool classic = false;
        try
        {
            // 树形类型先解析样式（读不出 / 越界同样在下面按原因返回）；有机树只筏走普通生成器。
            SupportStyle? treeStyle = normal ? null : SupportParameters.DeriveCommon(ReadInputs(v, map, used, customLayering).Inputs).Style;
            normal |= treeStyle == SupportStyle.Organic && TreeRaftOnly(v);
            if (normal)
            {
                _ = BuildNormal(v, map, used, customLayering, towerOn: false);
            }
            else if (treeStyle is SupportStyle.TreeSlim or SupportStyle.TreeStrong or SupportStyle.Hybrid)
            {
                classic = true;
                _ = BuildClassic(v, map, used, customLayering);
            }
            else
            {
                _ = Build(v, map, used, customLayering);
            }

            return null;
        }
        catch (PipelineFailureException e) when (e.Category == GeoErrorCategory.Unsupported && e.Reasons.Count > 0)
        {
            return e.Reasons[0];
        }
        catch (ArgumentOutOfRangeException e) when (normal)
        {
            return SupportRuleEval.Reason("config", "normal_param_out_of_range", e.ParamName ?? "derived", "SUPPORT_OPTION.derive", ("detail", e.Message));
        }
        catch (ArgumentOutOfRangeException e)
        {
            return SupportRuleEval.Reason("config", "tree_param_out_of_range", e.ParamName ?? "derived", "SUPPORT_TREE_PARAM_RANGE.derive",
                ("style", classic ? "classic" : "organic"), ("detail", e.Message));
        }
    }

    private static PipelineFailureException Unsupported(string code, string key, string value, string what)
    {
        SupportReason reason = SupportReason.Of("config", key, value, code + ".p6s", ("problem", what));
        return PipelineFailureException.Unsupported(ToolChange.ToolchangePlanStage.UnsupportedErrorCode, reason);
    }

    // ------------------------------------------------------------ 读取

    /// <summary>支撑首层扣除的物体 brim 区：<c>brim_object_gap</c> 与 brim 类型（auto_brim / outer_only / brim_ears 只外圈，inner_only 只内孔，
    /// outer_and_inner 内外；其余由 P2 判 BRIM_TYPE）〔Lix：SupportCommon.cpp〕。原版 auto_brim、brim_ears 两旗皆否、不留 gap；本引擎按外圈留（保守，与 auto_brim 现行一致）。
    /// </summary>
    internal static (long GapNm, BrimZoneMode Mode) BrimZone(ConfigView v)
    {
        ArgumentNullException.ThrowIfNull(v);
        // no_brim 时不扣 brim 区，也不读 brim_object_gap：P2 不查 no_brim 物体的间隙，PB 对它容错读取。
        return Text(v, "brim_type") switch
        {
            "no_brim" => (0, BrimZoneMode.None),
            "inner_only" => (Mm(v, "brim_object_gap", -1), BrimZoneMode.Inner),
            "outer_and_inner" => (Mm(v, "brim_object_gap", -1), BrimZoneMode.OuterAndInner),
            _ => (Mm(v, "brim_object_gap", -1), BrimZoneMode.Outer),
        };
    }

    /// <summary>Bambu 版慢角（度）与顶部比例（%）〔Bambu TreeSupportCommon.hpp："TODO add a setting?"〕。</summary>
    internal const double BambuAngleSlowDeg = 25;
    internal const double BambuTopRatePercent = 30;

    /// <summary>耗材预设缺 <c>impact_strength_z</c> 时的取值：Bambu 全部耗材继承的 fdm_filament_common.json 的 10。</summary>
    internal const double ImpactStrengthZMissing = 10;

    /// <summary>有机树照 Bambu（宿主开关）：出现且为 1 才开，缺键为关（Orca 版）。</summary>
    internal static bool BambuTreeOn(ConfigView v) =>
        v.GetText(Config.U1tcoSwitches.BambuTreeSupportKey) is { IsOk: true } r && SupportRuleEval.Elements(r.Value)[0].Trim() is "1" or "true";

    /// <summary>双圈门槛直径（mm）〔Bambu SupportParameters.hpp〕：支撑耗材（从 1 起）的 <c>impact_strength_z</c>；跟随当前（0）时取本盘所用耗材中最小者。缺键、缺元素或读不出取
    /// <see cref="ImpactStrengthZMissing"/>。</summary>
    private static double ImpactStrengthZ(ConfigView v, int supportFilament, IReadOnlyList<int> used)
    {
        ConfigRead<string> r = v.GetText("impact_strength_z");
        string[] e = r.IsOk ? SupportRuleEval.Elements(r.Value) : [];
        double At(int f) => f >= 0 && f < e.Length && SupportRuleEval.TryNumber(e[f].Trim(), out double x, out _) && double.IsFinite(x) ? x : ImpactStrengthZMissing;
        if (supportFilament > 0)
        {
            return At(supportFilament - 1);
        }

        double min = double.MaxValue;
        foreach (int f in used)
        {
            min = Math.Min(min, At(f));
        }

        return min == double.MaxValue ? At(0) : min;
    }

    /// <summary>Bambu 版中空树干闪电线的树尺寸〔Bambu TreeSupport3D.cpp、Fill/Lightning/Generator.cpp〕：密度 d = max(0.15, min(1, l /
    /// (<c>support_base_pattern_spacing</c> + l) · 2))，l 为支撑线宽（mm）；半径 R = max(⌊w / d⌋, 0.05 mm)；墙距、修剪长、拉直距 = ⌊h·tan 45°⌋。</summary>
    private static Infill.Lightning.LightningParameters BambuLightning(ConfigView v, FilamentMap map, long lineWidthNm, long layerHeightNm)
    {
        double l = lineWidthNm / 1e6;
        double spacing = Num(v, "support_base_pattern_spacing") + l;
        float density = (float)(spacing > 1e-6 ? Math.Min(1.0, l / spacing * 2.0) : 0.15);
        density = Math.Max(0.15f, density);
        int supportFilament = Int(v, "support_filament");
        int head = supportFilament > 0 && supportFilament <= map.Count ? map.ToolOf(FilamentId.FromConfigExtruder(supportFilament)).Value : 0;
        double nozzle = Mm(v, "nozzle_diameter", head) / 1e6;
        (double w, bool pct) = HeadNumberOrPercent(v, "sparse_infill_line_width", head);
        double widthMm = pct ? nozzle * w / 100.0 : w;
        if (widthMm < 1e-4)
        {
            widthMm = 1.125 * nozzle;
        }

        float widthNm = (float)(widthMm * 1e6);
        long radius = Math.Max((long)(widthNm / density), 50_000);
        long wall = (long)(layerHeightNm * Math.Tan(Math.PI / 4));
        return new Infill.Lightning.LightningParameters(radius, wall, wall, wall);
    }

    private static string Text(ConfigView v, string key)
    {
        ConfigRead<string> r = v.GetText(key);
        return r.IsOk ? r.Value : throw Unreadable(key, r.Status.ToString());
    }

    /// <summary>小支撑周边的按头表：各头的门限与两个速度都与建路径的头相同时为 null（出件不变），否则每头一组。跟随当前（0）的支撑与指定为混色槽的支撑会在 P7 按解析出的耗材所在头改取。</summary>
    private static SmallSupportHeads? SmallByHead(ConfigView v, int baseHead, int interfaceHead, Func<string, int, double> small)
    {
        int n = v.HeadCount;
        var len = new double[n];
        var bas = new double[n];
        var itf = new double[n];
        for (int h = 0; h < n; h++)
        {
            len[h] = SmallLength(HeadNumber(v, "small_support_perimeter_threshold", h));
            bas[h] = small("support_speed", h);
            itf[h] = small("support_interface_speed", h);
        }

        for (int h = 0; h < n; h++)
        {
            foreach (int b in (ReadOnlySpan<int>)[baseHead, interfaceHead])
            {
                if (b >= 0 && b < n && (len[h] != len[b] || bas[h] != bas[b] || itf[h] != itf[b]))
                {
                    return new SmallSupportHeads(len, bas, itf, baseHead, interfaceHead);
                }
            }
        }

        return null;
    }

    private static double SmallLength(double thresholdMm) => thresholdMm > 0 ? thresholdMm * 1e6 * 2 * Math.PI : 0;

    private static double Num(ConfigView v, string key)
    {
        string t = SupportRuleEval.Elements(Text(v, key))[0];
        return SupportRuleEval.TryNumber(t, out double x, out _) ? x : throw Unreadable(key, t); // 带 % 照原版按数读（浮点键尾随的 % 不读）
    }

    private static double HeadNumber(ConfigView v, string key, int head) => HeadNumberOrPercent(v, key, head).Value;

    private static (double Value, bool Percent) HeadNumberOrPercent(ConfigView v, string key, int head)
    {
        ConfigRead<string> r = v.GetHeadElementText(key, head);
        string t = r.IsOk ? r.Value.Trim() : throw Unreadable(key, r.Status.ToString());
        return SupportRuleEval.TryNumber(t, out double x, out bool pct) ? (x, pct) : throw Unreadable(key, t);
    }

    private static (double Value, bool Percent) NumberOrPercent(ConfigView v, string key)
    {
        string t = SupportRuleEval.Elements(Text(v, key))[0];
        return SupportRuleEval.TryNumber(t, out double x, out bool pct) ? (x, pct) : throw Unreadable(key, t);
    }

    /// <summary>line_width 的第 0 列按第 0 个喷嘴取绝对值（mm；百分数按喷嘴，0 即 0，原版 get_abs_value_at 不回落）。</summary>
    private static double LineWidthHead0(ConfigView v)
    {
        (double w, bool pct) = NumberOrPercent(v, "line_width");
        return pct ? w * Mm(v, "nozzle_diameter", 0) * 1e-6 / 100.0 : w;
    }

    private static double Percent(ConfigView v, string key)
    {
        string t = SupportRuleEval.Elements(Text(v, key))[0];
        return SupportRuleEval.TryNumber(t, out double x, out bool _) ? x : throw Unreadable(key, t);
    }

    private static int Int(ConfigView v, string key)
    {
        string t = SupportRuleEval.Elements(Text(v, key))[0];
        return int.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int x) ? x : throw Unreadable(key, t);
    }

    private static bool Bool(ConfigView v, string key) => IsTrue(SupportRuleEval.Elements(Text(v, key))[0]);

    private static bool IsTrue(string? t) => t is "1" or "true";

    private static long Mm(ConfigView v, string key, int head)
    {
        string[] e = SupportRuleEval.Elements(Text(v, key));
        string? t = head < 0 ? e[0] : SupportRuleEval.ElementForHead(e, head);
        return t is null ? throw Unreadable(key, "no element for head " + head.ToString(CultureInfo.InvariantCulture)) : MmText(t, key);
    }

    private static long SignedMm(ConfigView v, string key)
    {
        string t = SupportRuleEval.Elements(Text(v, key))[0];
        if (t.StartsWith('-'))
        {
            return -MmText(t[1..], key);
        }

        return MmText(t, key);
    }

    private static long MmText(string t, string key) => ConfigMm.Nm(t.Trim(), key) is long x ? x : throw Unreadable(key, t); // 尾随 % 由 ConfigMm.Nm 照原版略去

    private static long Width(ConfigView v, string key, int head, long nozzle, long fallback)
    {
        // 线宽键原版每头一列：按槽位身份取该头的元素（布局 B 不按下标取）。
        ConfigRead<string> r = v.GetHeadElementText(key, head);
        string t = (r.IsOk ? r.Value : throw Unreadable(key, "no element for head")).Trim();
        long w;
        if (t.EndsWith('%'))
        {
            w = SupportRuleEval.TryNumber(t, out double pct, out bool _) && SupportRuleEval.PercentOfNm(nozzle, pct) is long x ? x : throw Unreadable(key, t);
        }
        else
        {
            w = MmText(t, key);
        }

        return w > 0 ? w : fallback;
    }

    /// <summary>
    /// 按 <see cref="LineWidthResolver"/> 选定的键求线宽（原版 <c>new_from_config_width</c>）：不是百分数且 ≤ 0 取 <paramref name="role"/> 的自动线宽，
    /// 否则按 <see cref="Width"/> 换算；换算得 ≤ 0（如 <c>0%</c>，原版抛负线距）判不支持。
    /// </summary>
    private static long Resolved(ConfigView v, string key, int head, long nozzle, LineWidthRole role)
    {
        if (LineWidthResolver.IsAuto(v, key, head))
        {
            return LineWidthResolver.AutoOfNozzleMm(role, nozzle / 1e6) is long a ? a : throw Unreadable(key, "auto width");
        }

        long w = Width(v, key, head, nozzle, 0);
        return w > 0 ? w : throw Unreadable(key, "line width resolves to " + w.ToString(CultureInfo.InvariantCulture) + " nm");
    }

    private static PipelineFailureException Unreadable(string key, string value) =>
        Unsupported("SUPPORT_OPTION", key, value, "support setting " + key + " cannot be read (" + value + ")");
}
