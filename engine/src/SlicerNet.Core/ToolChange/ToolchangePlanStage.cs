using System;
using System.Collections.Generic;
using System.Linq;
using SlicerNet.Core.Config;
using SlicerNet.Core.GCode;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Warnings;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.ToolChange;

/// <summary>
/// P7t 换刀规划的阶段体（阶段 75，全局屏障）：调用 <see cref="ToolchangePlanner"/>，发布 <see cref="ToolchangePlan"/>（单色件同样发布）。
/// 错误（E-TC-*）映射为 <see cref="SceneIssue"/> 后一次抛出 <see cref="SceneValidationException"/>；警告（W-TC-*）经阶段接收器发出。
/// 写出器设置由 P8 的同一函数 <see cref="WriterSettingsBuilder.Build"/> 求得。
/// </summary>
public sealed partial class ToolchangePlanStage : StageBody
{
    private const string Owner = "P7t";
    private const string ReasonCode = "E-SUP-CONFIG";

    /// <summary>塔专用的类型化读取键及其量纲；与 <see cref="WriterSettingsBuilder.Keys"/> 不重复。</summary>
    public static IReadOnlyList<(string Key, KeyDimension Dimension)> TowerKeys { get; } =
    [
        ("prime_volume", KeyDimension.NonLength),
        // 排序矩阵项（贪心并列，ToolOrderSettings.GreedyKeepsStart）。
        ("prime_volume_mode", KeyDimension.Enumeration),
        ("flush_multiplier", KeyDimension.NonLength),
        ("flush_multiplier_fast", KeyDimension.NonLength),
        ("prime_tower_brim_width", KeyDimension.Length),
        // W₀（肋形墙第一遍规划 / 矩形墙塔宽）。
        ("prime_tower_width", KeyDimension.Length),
        // brim 倒角、肋形墙与圆角、卸料线宽倍数。
        ("prime_tower_brim_chamfer", KeyDimension.Boolean),
        ("prime_tower_brim_chamfer_max_width", KeyDimension.Length),
        ("wipe_tower_wall_type", KeyDimension.Enumeration),
        ("wipe_tower_rib_width", KeyDimension.Length),
        ("wipe_tower_extra_rib_length", KeyDimension.Length),
        ("wipe_tower_fillet_wall", KeyDimension.Boolean),
        // 墙缺口两键。
        ("prime_tower_skip_points", KeyDimension.Boolean),
        ("wipe_tower_wall_gap", KeyDimension.Boolean),
        ("ramming_line_width_ratio", KeyDimension.NonLength),
        ("wipe_tower_extra_spacing", KeyDimension.NonLength),
        ("wipe_tower_bridging", KeyDimension.Length),
        ("wipe_tower_max_purge_speed", KeyDimension.NonLength),
        ("wipe_tower_extra_flow", KeyDimension.NonLength),
        ("layer_height", KeyDimension.Length),
        ("max_layer_height", KeyDimension.Length), // 有筏裙边的层高上限
        ("standby_temperature_delta", KeyDimension.NonLength),
        ("ooze_prevention", KeyDimension.Boolean),
        ("preheat_time", KeyDimension.NonLength),
        ("preheat_steps", KeyDimension.WholeNumber),
        ("delta_temperature", KeyDimension.NonLength),
        ("wait_for_temp_on_wipe_tower", KeyDimension.Boolean),
        ("tool_change_on_wipe_tower", KeyDimension.Boolean),   // 换刀前进塔
        ("is_infill_first", KeyDimension.Boolean),             // 冲刷改派的首 / 末耗材
        // printable_area 已在 WriterSettingsBuilder.Keys 中（P8 运动终点断言），经并集声明，不在此重复。
        ("brim_type", KeyDimension.Enumeration),
        ("brim_width", KeyDimension.Length),
        ("brim_object_gap", KeyDimension.Length),
        ("skirt_loops", KeyDimension.WholeNumber),
        ("skirt_distance", KeyDimension.Length),
        ("skirt_height", KeyDimension.WholeNumber),
        ("min_skirt_length", KeyDimension.Length),
        ("skirt_start_angle", KeyDimension.NonLength),
        ("support_top_z_distance", KeyDimension.Length),     // 空层判定
        ("support_bottom_z_distance", KeyDimension.Length),
        ("skirt_type", KeyDimension.Enumeration),            // 逐物体裙边与防风墙
        ("draft_shield", KeyDimension.Enumeration),
        ("single_loop_draft_shield", KeyDimension.Boolean),
        ("wipe_tower_cone_angle", KeyDimension.NonLength),
        ("initial_layer_line_width", KeyDimension.LengthOrPercent),
        ("support_filament", KeyDimension.WholeNumber),       // 逐件净空的 object_skirt_offset：裙边流量列取第一个物体的支撑耗材（P2 经本声明的视图读）
        ("filament_minimal_purge_on_wipe_tower", KeyDimension.NonLength),
        ("filament_multitool_ramming_volume", KeyDimension.NonLength),
        ("filament_multitool_ramming_flow", KeyDimension.NonLength),
        ("idle_temperature", KeyDimension.NonLength),
        ("filament_multitool_ramming", KeyDimension.Boolean),
        ("wipe_tower_x", KeyDimension.Length),
        ("wipe_tower_rotation_angle", KeyDimension.NonLength),
        ("wipe_tower_y", KeyDimension.Length),
        // 冲刷进填充 / 进物体的改派：P7 改派表经本声明的视图读取（区域键逐区域配置表项一个视图）。
        ("flush_into_infill", KeyDimension.Boolean),
        ("flush_into_objects", KeyDimension.Boolean),
        ("filament_soluble", KeyDimension.Boolean),
        ("filament_is_support", KeyDimension.Boolean),
        ("filament_tower_ironing_area", KeyDimension.NonLength),   // mm²，非长度
        // 塔接口层：子键只在 enable_tower_interface_features = 1 时读取。
        ("enable_tower_interface_features", KeyDimension.Boolean),
        ("enable_tower_interface_cooldown_during_tower", KeyDimension.Boolean),
        ("filament_tower_interface_print_temp", KeyDimension.NonLength),
        ("filament_tower_interface_purge_volume", KeyDimension.NonLength),         // mm 线材长度（原版按线材截面换成体积），非 XY 长度
        ("filament_tower_interface_pre_extrusion_dist", KeyDimension.Length),
        ("filament_tower_interface_pre_extrusion_length", KeyDimension.Length),    // mm 线材长度（E）；附录 A 量纲为长度
        ("wipe_tower_filament", KeyDimension.WholeNumber),
        // 普通塔按粘附类别分块〔2.4.1：WipeTower2.cpp〕。
        ("filament_adhesiveness_category", KeyDimension.WholeNumber),
        ("prime_tower_enable_framework", KeyDimension.NonLength),
        // 分道塔：只在 u1tco_lane_tower = 1 时读取。
        ("extruder_clearance_radius", KeyDimension.Length),
        ("extruder_clearance_dist_to_rod", KeyDimension.Length),
        ("extruder_clearance_height_to_rod", KeyDimension.ZLength),
        ("extruder_clearance_height_to_lid", KeyDimension.ZLength),
        ("machine_max_speed_z", KeyDimension.NonLength),
        ("initial_layer_print_height", KeyDimension.Length),
        // 塔宽线快起步：只在 u1tco_tower_wide_fast_purge = 1 时读取，作冲刷目标速度上限。
        ("machine_max_speed_x", KeyDimension.NonLength),
        ("machine_max_speed_y", KeyDimension.NonLength),
        ("single_extruder_multi_material_priming", KeyDimension.Boolean),
    ];

    /// <summary>按文本读取的塔键：全部按类型读取，表为空。</summary>
    public static IReadOnlyList<string> TowerTextKeys { get; } =
    [
        "first_layer_print_sequence", "other_layers_print_sequence", "other_layers_print_sequence_nums",
        "toolchange_ordering", "toolchange_cyclic_order", "toolchange_cyclic_first_layer",
        // 按头层高下的塔片稀疏化开关〔Lix ToolOrdering.cpp〕：按文本读取。
        "extruder_layer_height", "timelapse_type", "single_extruder_multi_material", "enable_wrapping_detection",
        "wipe_tower_no_sparse_layers", "extruder_clearance_dist_to_rod", "extruder_clearance_height_to_rod", "extruder_clearance_height_to_lid", "extruder_clearance_radius",
        TowerS4.SwitchKey, "print_sequence", PrintOrderKey,
        "wipe_tower_sparse_layers_combination",
        // 塔冲刷三个开关：按文本读取；按耗材冲刷打开时另读 filament_colour。
        TowerPrime.ByMaterialKey, TowerPrime.FlowKey, TowerPrime.FirstSpeedKey, TowerPrime.UnloadCapKey, "filament_colour",
        PurgeExactKey,
        U1tcoSwitches.SkipTowerIroningKey,
        U1tcoSwitches.TowerWideFastPurgeKey,
        U1tcoSwitches.TowerOfficial241Key,
        U1tcoSwitches.TowerUnifiedWallFilamentKey,
        U1tcoSwitches.TowerFirstLayerFillKey,
        // 料架起挤开关：只在闸门打开时声明，闸门关闭时读集与此前相同（P2 判 TC_OPTIMIZER_SWITCH）。
        .. (TowerlessGate.DockPrimeOpen ? (string[])[ToolChangeSupportRules.DockPrimeKey] : []),
        // 开打调平范围：打开时本阶段留下首层凸包点。
        GCode.AdaptiveMesh.SwitchKey,
        // 分道塔开关与排除区：按文本读取。
        LaneSwitchKey, "bed_exclude_area",
        // 缠绕检测：强制塔层数与禁区按文本读取。
        "wrapping_detection_layers", Pipeline.Stages.WrappingArea.Key,
        // 各头可打印区：塔的终值越界检查与进塔绕行用各头区域的交；按文本读取。
        Pipeline.Stages.ExtruderAreas.AreaKey, Pipeline.Stages.ExtruderAreas.HeightKey, "nozzle_diameter",
        // type1 塔（D-WT1-001 块 B / D）：塔型、冲刷矩阵、grab 扣减、塔内擦料量按文本读取，只在 type1 时解析。
        "wipe_tower_type", "flush_volumes_matrix", "grab_length", "filament_prime_volume", "filament_prime_volume_nc",
    ];

    internal const string LaneSwitchKey = "u1tco_lane_tower";

    internal const string PurgeExactKey = "u1tco_purge_exact";

    internal const string PrimingKey = "single_extruder_multi_material_priming";

    private readonly ConfigView _view;
    private readonly IReadOnlyList<int> _judged;

    /// <param name="view">本阶段的配置视图，按 <see cref="Declaration"/> 构造。</param>
    /// <param name="judgedFilaments">P2 判过的逻辑耗材集合（P1 的 U_all）；本阶段用到的耗材须在其中。</param>
    public ToolchangePlanStage(ConfigView view, IReadOnlyList<int> judgedFilaments)
        : base(StageIds.ToolChange)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(judgedFilaments);
        _view = view;
        _judged = judgedFilaments;
    }

    /// <summary>物体所在区域配置表项不是表项 0 时该表项按本阶段声明的视图（键为物体序号），只读物体 brim 四项。为空时全部物体取全局值。</summary>
    internal IReadOnlyDictionary<int, ConfigView>? ObjectViews { get; init; }

    /// <summary>物体层高 H_o（与工艺层高不同的物体）：P2 塔上界重算的层高与 P2 同一函数求（<see cref="Pipeline.Stages.SupportAndPreSliceStage.TowerLayerNm"/>）。</summary>
    internal IReadOnlyDictionary<int, long> ObjectLayers { get; init; } = new Dictionary<int, long>();

    /// <summary>P1 把塔位夹回可打印区之前的配置塔位（mm；没有挪动时为 null）。分道塔按配置塔位放塔，经典塔用夹取后的值。</summary>
    internal (double X, double Y)? ConfiguredTowerPosition { get; init; }

    /// <summary>本次允许挪塔（第一次运行，与 P2 的擦拭塔自动避让同一开关 <c>TowerAvoidSearch</c>）：实际塔出可打印区时选新塔位。</summary>
    internal bool TowerAutoMove { get; init; }

    /// <summary>宿主开关 <c>u1tco_tower_object_avoid</c>：为 false（缺省）时移塔选位不按 P2 上界躲物体（下一次 P2 也不因此拒切），实际塔压物体照常挡住候选。</summary>
    internal bool TowerObjectAvoid { get; init; }

    /// <summary>P7t 的读取声明：P8 写出器设置的全部键（同一函数构造 <see cref="WriterSettings"/>）∪ 塔专用键。</summary>
    public static ConfigReadDeclaration Declaration(ConfirmedDimensions dimensions)
    {
        ArgumentNullException.ThrowIfNull(dimensions);
        var keys = new List<(string, ConfigAccess)>();
        foreach ((string key, KeyDimension _) in WriterSettingsBuilder.Keys)
        {
            keys.Add((key, ConfigAccess.Typed));
        }

        foreach (string key in WriterSettingsBuilder.TextKeys)
        {
            keys.Add((key, ConfigAccess.Text));
        }

        // 塔专用键与写出器键可以重叠（例如 initial_layer_line_width：裙边线宽与塔首层线宽），并集只声明一次。
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach ((string key, ConfigAccess _) in keys)
        {
            seen.Add(key);
        }

        foreach ((string key, KeyDimension _) in TowerKeys)
        {
            if (seen.Add(key))
            {
                keys.Add((key, ConfigAccess.Typed));
            }
        }

        foreach (string key in TowerTextKeys)
        {
            if (seen.Add(key))
            {
                keys.Add((key, ConfigAccess.Text));
            }
        }

        // type1 塔体与组装读的键：按文本读取，已按类型声明的键不重复。
        foreach (string key in (IEnumerable<string>)[.. Type1.Type1Tower.ConfigKeys, .. Type1AssemblyKeys])
        {
            if (seen.Add(key))
            {
                keys.Add((key, ConfigAccess.Text));
            }
        }

        return ConfigReadDeclaration.Create(Owner, keys, [], dimensions);
    }

    public override void Execute(PipelineRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        ObjectTable objects = run.Objects ?? throw new InvalidOperationException("object table not available");
        OutputLayerPlan output = run.Layers ?? throw new InvalidOperationException("output layer plan not available"); // P6s 之后为最终表
        UnitSlot<LayerToolpaths>[] slots = run.Upstream<UnitSlot<LayerToolpaths>[]>(StageIds.PathOrder);
        if (slots.Length != output.Count)
        {
            throw new InvalidOperationException("P7 output must have one slot per output layer");
        }

        var layers = new LayerToolpaths[slots.Length];
        int maxFilament = 0;
        for (int j = 0; j < layers.Length; j++)
        {
            layers[j] = slots[j].Value ?? throw new InvalidOperationException("P7 slot missing");
            foreach ((FilamentId f, ToolId _) in PrintFilaments(layers[j]))
            {
                maxFilament = Math.Max(maxFilament, f.Value);
            }
        }

        // 擦拭塔指定耗材：w 不在本件路径里时同样计入设置数组与已用集合（P2 已并入 U_all），否则 w 大于路径最大耗材时被静默忽略。只在多耗材时计入（同原版 extruders()）。
        int distinct = 0;
        var seen = new HashSet<int>();
        foreach (LayerToolpaths l in layers)
        {
            foreach ((FilamentId f, ToolId _) in PrintFilaments(l))
            {
                if (seen.Add(f.Value))
                {
                    distinct++;
                }
            }
        }

        int? towerW = distinct > 1 && WipeTowerPosition.ParseEnable(_view.GetText(WipeTowerPosition.EnableKey) is { IsOk: true } en ? en.Value : null) == true
            ? TowerFilamentConfigured(_view, true) : null;
        if (towerW is int tw)
        {
            maxFilament = Math.Max(maxFilament, tw);
        }

        // 已用耗材 = P7 路径中出现的耗材（P7t 传入它自己的已用集合；冷却键只为它们读取）。
        var used = new bool[maxFilament + 1];
        if (towerW is int tw2)
        {
            used[tw2] = true;
        }

        var usedHeads = new SortedSet<int>(); // 原版 used_heads
        foreach (LayerToolpaths l in layers)
        {
            foreach ((FilamentId f, ToolId t) in PrintFilaments(l))
            {
                used[f.Value] = true;
                usedHeads.Add(t.Value);
            }
        }

        WriterSettingsBuilder.RequireJudged(used, _judged, "P7t");

        // 空层（照原版界面：严重警告、照常出件）与首层为空（拒切）：在规划换刀之前，按 P7 的实际路径判。
        List<SceneIssue> emptyLayers = EmptyLayerCheck.Run(run.Plan ?? throw new InvalidOperationException("layer plan not available"), output, layers,
            run.Upstream<UnitSlot<SliceUnitResult>[]>(StageIds.Regions), objects, _view, ObjectViews, run.SceneWarnings);
        if (emptyLayers.Count > 0)
        {
            run.AddSceneIssues(emptyLayers);
        }
        ToolChangeSettings settings = BuildSettings(_view, maxFilament + 1, used, ObjectViews) with
        {
            TowerThin = TowerThinning(run.Upstream<Slicing.SliceStageOutput>(StageIds.Slice).Plan, objects, usedHeads),
        };
        settings = settings with { Lane = LaneSettingsOf(settings, usedHeads) };
        bool type1 = IsType1(_view);
        if (type1)
        {
            // type1 塔：规划只出塔层与步骤，塔体另由 type1 一支生成；原版 type1 无起打预挤、无分道塔〔Print.cpp、GCode.cpp〕。
            // 稀疏层跳过 / 合并由 type1 写出照原版处理，规划须保留全部名义塔层，塔层高按名义塔层算（ToolOrdering 口径）；
            // S4 与压缩塔净空（E-TC-007）只属 type2 塔。
            settings = settings with { Type1 = true, Priming = false, Lane = null };   // 稀疏层 / S4 / E-TC-007 已在 BuildSettings 去掉
        }

        if (settings.EnablePrimeTower && _judged.Count > 1 && run.Upstream<Slicing.SliceStageOutput>(StageIds.Slice).Rafts is { Count: > 0 })
        {
            // 筏层一律有塔片：只在原版出塔时（Print::extruders 即 U_all 多于 1 个，含筏的支撑耗材）〔Lix Print.cpp〕；
            // 路径只用到 1 个耗材时 BuildSettings 不读塔位，这里补读。
            settings = settings with { RaftForcesTower = true };
            if (settings.WipeTowerXMm is null || settings.WipeTowerYMm is null)
            {
                (double X, double Y) position = TowerPositionMm(_view);
                settings = settings with { WipeTowerXMm = position.X, WipeTowerYMm = position.Y };
            }
        }
        if (run.TryUpstream(StageIds.PostSliceChecks, out OutputLayerPlan? p5a) && p5a.HeaderOnlyZs.Count > 0
            && ToolOrderSettings.LookaheadCutOf(output, p5a.HeaderOnlyZs) is { } cut)
        {
            settings = settings with { ToolOrder = settings.ToolOrder with { LookaheadCut = cut } }; // 各头独立层高：空细层截断前瞻（与 P7 改派表同一份）
        }
        if (run.MaterialEffects is { } materials)
        {
            // 标定表 materials 块的停放温度：只在 S1 与防渗漏都开、有温度上限时生效（CalibrationMaterials.EffectsOf）。
            var withParked = new TowerFilamentSettings[settings.TowerFilaments.Count];
            for (int f = 0; f < withParked.Length; f++)
            {
                withParked[f] = f < materials.ParkedTemperatureC.Count && materials.ParkedTemperatureC[f] is double parked
                    ? settings.TowerFilaments[f] with { MaterialParkedC = parked } : settings.TowerFilaments[f];
            }

            settings = settings with { TowerFilaments = withParked };
        }
        if (settings.S4Requested && settings.CompactedClearance is { } s4c)
        {
            // S4 切片前决定〔Core：Print.cpp prepare_s4〕：占地同 E-TC-007 预查（P2 上界外缘每边再扩 2·nozzle_diameter[0]），
            // 时间模型的 Z 限值取 S7 校准表（未给表时为 v0 表 30 mm/s、500 mm/s²）。
            long s4Layer = Pipeline.Stages.SupportAndPreSliceStage.TowerLayerNm(objects, ObjectLayers, settings.LayerHeightNm);
            RectNm? zone = Pipeline.Stages.TowerPreCheck.Recompute(_view, _judged, objects, output[0].ThicknessNm, s4Layer, settings.RaftForcesTower) is { } pb ? pb.Edge.Expand(2 * s4c.Nozzle0Nm) : null;
            Estimate.TcoTimeTable table = run.TimeTable ?? Estimate.TcoTimeTable.V0;
            bool byObject = _view.GetText("print_sequence") is { IsOk: true } ps && ps.Value.Trim() is "by object" or "1";
            settings = settings with { S4 = TowerS4.Prepare(byObject, zone, objects, s4c, table.MaxZVelocity, table.MaxZAccel) };
        }

        // 逐件多耗材：无塔且有路径的实例多于一个时，按写出次序的扁平序列规划一次〔Lix GCode.cpp：每个物体的 ToolOrdering 起始耗材接上一个物体的末位〕；
        // 逐件次序与写出器同一函数。有塔（只剩 1 个物体多个实例）照原版按层写出，仍按层规划。
        bool byObjectSeq = _view.GetText(Pipeline.Stages.SequentialPrint.Key) is { IsOk: true } seqText && seqText.Value.Trim().Trim('"') is "by object" or "1";
        List<(ObjectRef Instance, int[] Layers)>? sequence = byObjectSeq && distinct > 1 && !settings.EnablePrimeTower
            ? GcodeWriter.SequentialSchedule(output.Layers.ToArray(), layers, null, objects) : null;
        ToolchangePlanResult result;
        if (sequence is not null)
        {
            (LayerToolpaths[] flat, OutputLayerPlan flatOutput) = SequentialFlatten.Build(layers, output, sequence);
            result = ToolchangePlanner.Plan(flat, flatOutput, objects, settings);
            if (result.Plan is ToolchangePlan seqPlan)
            {
                seqPlan.Sequential = sequence;
            }
        }
        else
        {
            result = ToolchangePlanner.Plan(layers, output, objects, settings);
        }

        // 跳过稀疏层的压缩塔净空终判不过（E-TC-007：落到压缩塔上时机头会碰物体，真实机头外形、实际塔高）：不拒切，本次改打整塔、
        // 发 W-TC-026（负责人 2026-12-09，D-TCO-005 0.4；原版在此抛 SlicingError〔OrcaSlicer 2.5.2 Print.cpp validate_compacted_wipe_tower_clearance〕）。
        // 整塔每层都打，塔顶随物体升高，不再有压缩塔的落差；撞头仿真照常终判。
        bool compactedFallback = false;
        if (!type1 && sequence is null && settings.SparseLayersSkipped && !settings.S4Requested && settings.CompactedClearance is not null
            && HasIssue(result.Issues, TcCodes.ETc007))
        {
            settings = settings with { SparseLayersSkipped = false, CompactedClearance = null };
            result = ToolchangePlanner.Plan(layers, output, objects, settings);   // 逐件扁平序列只在无塔时用，这里不会是它

            run.StageWarnings.Warn(TcWarnings.WTc026, default, Messages.MessageTable.Text("W-TC-026"));
            compactedFallback = true;
        }

        if (result.Plan is ToolchangePlan planned)
        {
            // 换刀涉及的耗材（换出 / 换入，含只在塔段挤出的）同样须是判过的耗材（dev-3：serves 与 tp.Used）。
            var serves = new bool[maxFilament + 1];
            foreach (ToolchangeEvent e in planned.Events)
            {
                serves[e.From.Value] = true;
                serves[e.To.Value] = true;
            }

            WriterSettingsBuilder.RequireJudged(serves, _judged, "P7t");
            _type1HullPoints = null;
            if (type1)
            {
                planned.Type1Tower = BuildType1Tower(planned, settings, distinct);
                if (planned.Type1Tower is { } t1w)
                {
                    // type1 塔不经 type2 的终检（CheckFinal）：按实际塔外框判 E-TC-001（物体、brim、支撑）/ E-TC-002 / W-TC-004，同一规则。
                    RectNm edge = Type1FootprintEdge(t1w, objects.Translation);
                    planned.Type1FootprintEdge = edge;
                    var t1Issues = new List<TcIssue>();
                    TowerChecks.Run(edge, objects, settings, TowerCheckTiming.Final, t1Issues, ToolchangePlanner.ActualObjectBrim(layers[0]), ToolchangePlanner.ActualSupport(layers));
                    if (t1Issues.Count > 0)
                    {
                        result = new ToolchangePlanResult(planned, [.. result.Issues, .. t1Issues]) { TowerActual = result.TowerActual };
                    }
                }

                // 裙边包络并入 type1 塔首层占地（原版 _make_wipe_tower 在 _make_skirt 之前）。
                _type1HullPoints = planned.Type1Tower is { } t1h ? Type1TowerHullPoints(t1h, settings.PrimeTowerWidthNm, Ok(_view.GetNumber("wipe_tower_cone_angle"), "wipe_tower_cone_angle").Value, objects.Translation) : null;
            }

            // 实际塔出可打印区时移塔：只有 E-TC-002 一类错误、本次允许挪塔时选新塔位，记进运行结果并以同一场景错误结束本次运行，
            // 调用方以塔位覆盖重准备、再切一次；第二次的 P7t 照常终检，仍出界照旧拒切。
            if (TowerAutoMove && !byObjectSeq && settings.Lane is null && OnlyOutOfBed(result.Issues)
                && settings.WipeTowerXMm is double fromX && settings.WipeTowerYMm is double fromY
                && (type1 ? planned.Type1FootprintEdge : result.TowerActual?.Edge) is RectNm actualEdge)
            {
                long fitLayer = Pipeline.Stages.SupportAndPreSliceStage.TowerLayerNm(objects, ObjectLayers, settings.LayerHeightNm);
                if (Pipeline.Stages.TowerPreCheck.FindFitPosition(actualEdge, objects, settings, fromX, fromY,
                        type1 ? ToolchangePlanner.ActualObjectBrim(layers[0]) : ToolchangePlanner.ActualObjectBrimSegments(layers[0]), ToolchangePlanner.ActualSupport(layers),
                        Pipeline.Stages.TowerPreCheck.Recompute(_view, _judged, objects, output[0].ThicknessNm, fitLayer, settings.RaftForcesTower), TowerObjectAvoid) is (float toX, float toY))
                {
                    run.TowerRelocation = new TowerRelocation(_view.Plate.Index, fromX, fromY, toX, toY, TowerRelocationReason.Bed);
                    Report(result, run.StageWarnings);
                }
            }

            PlanSkirt(run, planned, settings, output, objects, usedHeads, layers);
            RedoBlockStartsForSkirt(planned);
            if (_view.GetText(GCode.AdaptiveMesh.SwitchKey) is { IsOk: true } am && am.Value.Trim() == "1")
            {
                planned.FirstLayerHullPoints = FirstLayerHullPoints(run, planned, settings, output, usedHeads, layers, objects.Translation);
            }
            SkirtSources hullSources = SkirtSources.Of(run);
            planned.FirstLayerHull = () => FirstLayerHullOf(hullSources, planned, settings, output, usedHeads, layers, objects.Translation, objects);   // 模板变量，引用到才求
            PlanTowerWait(run, planned, settings, objects, layers);
            planned.S4Requested = settings.S4Requested;
            planned.SparseLayersSkipped = settings.SparseLayersSkipped;
            planned.CompactedFallback = compactedFallback;
            planned.S4Prepared = settings.S4;
            planned.PreheatSteps = settings.PreheatSteps;
            if (planned.Towers.Length > 0 && result.TowerActual is TowerActual actual)
            {
                planned.TowerFootprintEdge = actual.Edge;
                if (settings.WallGap)
                {
                    planned.TowerApproach = (actual.ApproachBox, actual.ApproachBody);   // 原版只在墙缺口打开时绕行
                }
                long boundLayer = Pipeline.Stages.SupportAndPreSliceStage.TowerLayerNm(objects, ObjectLayers, settings.LayerHeightNm); // 与 P2 预查同一入参
                // Local-Z 子层换刀使每层换刀数超出 P2 上界的前提（每层至多按耗材数换刀），不断言；终检照常按实际塔判。
                if (!HasLocalZ(planned)
                    && P2BoundExcess(planned.Towers[0], actual, Pipeline.Stages.TowerPreCheck.Recompute(_view, _judged, objects, output[0].ThicknessNm, boundLayer, settings.RaftForcesTower), boundLayer,
                        planned.Events) is { } excess)
                {
                    // 内部一致检查在测试 / CI 中照旧抛异常；生产出黄色 E-SELFCHECK.tower_bound 后继续——
                    // 塔由官方 2.4.1 生成器照原版生成，P7t 终检与撞头仿真照常按实际塔判，上界只是 P2 预查的估计。
                    if (StrictSelfChecks)
                    {
                        throw new InvalidOperationException(excess);
                    }

                    run.StageWarnings.Warn(SelfCheckWarnings.SelfCheck, default, Messages.MessageTable.Text("E-SELFCHECK.tower_bound", ("detail", excess)));
                }
            }
        }
        if (result.Plan is ToolchangePlan published)
        {
            published.TowerOverlapObjects = TowerOverlapObjects(result.Issues);
        }

        Report(result, run.StageWarnings);
        run.Publish(result.Plan ?? throw new InvalidOperationException("tool change plan missing without errors"));
    }

    /// <summary>规划结果里有这一码的问题。</summary>
    private static bool HasIssue(ReadOnlySpan<TcIssue> issues, string code)
    {
        foreach (TcIssue i in issues)
        {
            if (i.Code == code)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 本层出现的耗材与头：名义块，再加 Local-Z 子层路径的耗材。只出现在子层里的分量耗材同样计入，否则编号更大的分量在换刀设置或塔的 serves 数组里越界。
    /// </summary>
    private static List<(FilamentId Filament, ToolId Tool)> PrintFilaments(LayerToolpaths l)
    {
        var list = new List<(FilamentId, ToolId)>(l.Blocks.Length);
        foreach (ToolBlock b in l.Blocks)
        {
            list.Add((b.Filament, b.Tool));
        }

        if (l.LocalZPasses is { } passes)
        {
            foreach (LocalZPass p in passes)
            {
                foreach ((FilamentId f, ToolId t, IReadOnlyList<PathSegment> _) in p.ByFilament)
                {
                    list.Add((f, t));
                }
            }
        }

        return list;
    }

    /// <summary>错误恰为 E-TC-002（实际塔出可打印区）一类、至少一条（移塔的触发条件）；同时有别的错误时不挪塔。</summary>
    internal static bool OnlyOutOfBed(ReadOnlySpan<TcIssue> issues)
    {
        bool any = false;
        foreach (TcIssue i in issues)
        {
            if (i.Level == TcIssueLevel.Error)
            {
                if (i.Code != TcCodes.ETc002)
                {
                    return false;
                }

                any = true;
            }
        }

        return any;
    }

    private static bool HasLocalZ(ToolchangePlan plan)
    {
        foreach (PlannedLayer l in plan.Layers)
        {
            foreach (Paths.ToolBlock b in l.Layer.Blocks)
            {
                if (b.LocalZ)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// "P2 通过 ⇒ P7t 通过"：实际塔的尺寸与首层外缘必须在 P2 同一入参重算的上界之内，否则为内部错误（70），不出 G-code。
    /// 上界不存在（<paramref name="bound"/> 为 null）、塔层层厚不止"首层 + 其余层（<paramref name="layerNm"/>）"两类，或加过冲刷量（<see cref="TowerActual.PurgeRaised"/>）时不断言。
    /// </summary>
    internal static void AssertWithinP2Bound(TowerPlan tower, TowerActual actual, Pipeline.Stages.P2TowerBound? bound, long layerNm, ReadOnlySpan<ToolchangeEvent> events = default)
    {
        if (P2BoundExcess(tower, actual, bound, layerNm, events) is { } excess)
        {
            throw new InvalidOperationException(excess);
        }
    }

    /// <summary>
    /// 内部自检严格模式：为真时 P7t 上界自检（<see cref="AssertWithinP2Bound"/>）抛异常；生产（缺省假）出黄色 <c>E-SELFCHECK.tower_bound</c> 后继续。
    /// 与其他已降级的自检共用一个开关（<see cref="Pipeline.Warnings.SelfCheckWarnings.Strict"/>）；测试装配在模块初始化时打开。
    /// </summary>
    internal static bool StrictSelfChecks
    {
        get => Pipeline.Warnings.SelfCheckWarnings.Strict;
        set => Pipeline.Warnings.SelfCheckWarnings.Strict = value;
    }

    /// <summary><see cref="AssertWithinP2Bound"/> 的判定：实际塔超出上界时返回说明（英文诊断），否则或不断言时 null。</summary>
    internal static string? P2BoundExcess(TowerPlan tower, TowerActual actual, Pipeline.Stages.P2TowerBound? bound, long layerNm, ReadOnlySpan<ToolchangeEvent> events = default)
    {
        ArgumentNullException.ThrowIfNull(tower);
        if (actual.PurgeRaised || bound is not Pipeline.Stages.P2TowerBound b || tower.Layers.Length == 0 || tower.Layers[0].ThicknessNm != b.FirstLayerNm)
        {
            return null;
        }

        if (tower.CategoryBlocks && !EachFilamentOncePerLayer(tower, events))
        {
            // 分块上界的前提：没有自定顺序时每层每个耗材至多换入、换出各一次；不成立时不断言，终检照常按实际塔判。
            return null;
        }

        for (int j = 1; j < tower.Layers.Length; j++)
        {
            if (tower.Layers[j].ThicknessNm != layerNm || layerNm != b.LayerNm)
            {
                return null;
            }
        }

        bool ok = actual.Sizing.SideNm <= b.Size.Size.SideNm && actual.Sizing.DepthNm <= b.Size.Size.DepthNm
            && actual.Edge.MinX >= b.Edge.MinX && actual.Edge.MinY >= b.Edge.MinY && actual.Edge.MaxX <= b.Edge.MaxX && actual.Edge.MaxY <= b.Edge.MaxY;
        return ok ? null : FormattableString.Invariant(
            $"P7t tower exceeds the P2 upper bound (S-TC-001 3.6.5 item 4a): {actual.Sizing.SideNm}x{actual.Sizing.DepthNm} edge {actual.Edge} vs {b.Size.Size.SideNm}x{b.Size.Size.DepthNm} edge {b.Edge}");
    }

    /// <summary>分块上界的前提：塔的每层每个耗材至多换入一次、换出一次。没有给事件表时按不成立。</summary>
    private static bool EachFilamentOncePerLayer(TowerPlan tower, ReadOnlySpan<ToolchangeEvent> events)
    {
        if (events.IsEmpty)
        {
            return false;
        }

        foreach (TowerLayer l in tower.Layers)
        {
            var ins = new HashSet<int>();
            var outs = new HashSet<int>();
            foreach (TowerBand band in l.Bands)
            {
                ToolchangeEvent e = events[band.Event];
                if (!ins.Add(e.To.Value) || !outs.Add(e.From.Value))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// 把 <see cref="TcIssue"/> 交给流水线：Warning → 同码 <see cref="WarningCode"/>，经 <paramref name="sink"/> 发出；
    /// Error → <see cref="SceneIssue"/>，全部收齐后抛出一次 <see cref="SceneValidationException"/>。
    /// </summary>
    /// <remarks>W-TC-023（塔压物体）按物体各记一条 TcIssue，只发一次：原版整个作业只接一句〔官方 2.4.1 Print.cpp〕。</remarks>
    internal static void Report(ToolchangePlanResult result, IWarningSink sink)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(sink);
        var errors = new List<SceneIssue>();
        var unsupported = new List<SupportReason>();
        bool towerOverlapWarned = false;
        foreach (TcIssue i in result.Issues)
        {
            if (i.Code == TcCodes.WTc023 && i.Level == TcIssueLevel.Warning)
            {
                if (!towerOverlapWarned)
                {
                    towerOverlapWarned = true;
                    sink.Warn(WarningOf(i.Code), default, i.Message!);
                }
            }
            else if (i.Level == TcIssueLevel.Error)
            {
                errors.Add(new SceneIssue(i.ObjectOrder, i.RuleOrder, i.Message!, i.OptKey, i.ObjectName));
            }
            else if (i.Level == TcIssueLevel.Unsupported)
            {
                unsupported.Add(i.Reason ?? throw new InvalidOperationException("unsupported tool change issue without a reason: " + i.Code));
            }
            else
            {
                sink.Warn(WarningOf(i.Code), default, i.Message!);
            }
        }

        // 两类同时出现时取场景校验错误（与 P2 同一取法）。
        if (errors.Count > 0)
        {
            throw new SceneValidationException(errors);
        }

        if (unsupported.Count > 0)
        {
            throw PipelineFailureException.Unsupported(UnsupportedErrorCode, unsupported);
        }
    }

    internal static int[] TowerOverlapObjects(ReadOnlySpan<TcIssue> issues)
    {
        var list = new List<int>();
        foreach (TcIssue i in issues)
        {
            if (i.Code == TcCodes.WTc023 && i.ObjectOrder >= 0 && !list.Contains(i.ObjectOrder))
            {
                list.Add(i.ObjectOrder);
            }
        }

        return [.. list];
    }

    /// <summary>P7t 动态不支持的错误码（运行时"不支持"，与 P5 的 <c>WallReasons.ErrorCode</c> 同一个）。</summary>
    internal const string UnsupportedErrorCode = "E-SUP-RUNTIME";

    private static WarningCode WarningOf(string code)
    {
        foreach (WarningCode w in TcWarnings.All)
        {
            if (string.Equals(w.Code, code, StringComparison.Ordinal))
            {
                return w;
            }
        }

        throw new InvalidOperationException("unregistered tool change warning " + code);
    }

    /// <summary>
    /// 由声明键视图构造 P7t 设置。<paramref name="filamentCount"/> = 用到的最大逻辑耗材号 + 1。
    /// 流量系数取 <see cref="ExtrusionMath.FlowFactor"/>（PrimeTower，不乘 k_fil），与 P8 逐位相同。
    /// <paramref name="objectViews"/>：物体所在区域配置表项不是表项 0 时该表项按本阶段声明的视图（键为物体序号），
    /// 只从中读物体 brim 四项（<see cref="ToolChangeSettings.ObjectBrims"/>），读法与全局相同；null 表示全部物体取全局值。
    /// </summary>
    /// <summary>
    /// 按耗材的塔速度：各耗材所在头的工艺列，读法同写出器（<see cref="WriterSettingsBuilder.Build"/> 的 <c>processHead</c>）〔Lix WipeTower2.cpp〕。
    /// 所在头为头 0 时直接取头 0 的值。
    /// </summary>
    private static TowerHeadSpeeds[] HeadSpeedsOf(ConfigView view, WriterSettings ws, int[] heads)
    {
        var speeds = new TowerHeadSpeeds[heads.Length];
        double initial0 = Ok(view.GetNumber("initial_layer_speed", 0), "initial_layer_speed").Value;
        for (int f = 0; f < heads.Length; f++)
        {
            int h = heads[f];
            speeds[f] = h <= 0
                ? new TowerHeadSpeeds(initial0, ws.RoleSpeed[ExtrusionRole.SparseInfill], ws.TravelSpeed, ws.RoleSpeed[ExtrusionRole.InnerWall])
                : new TowerHeadSpeeds(
                    Ok(view.GetNumber("initial_layer_speed", h), "initial_layer_speed").Value,
                    Ok(view.GetNumber("sparse_infill_speed", h), "sparse_infill_speed").Value,
                    Ok(view.GetNumber("travel_speed", h), "travel_speed").Value,
                    Ok(view.GetNumber("inner_wall_speed", h), "inner_wall_speed").Value);
        }

        return speeds;
    }

    internal static ToolChangeSettings BuildSettings(ConfigView view, int filamentCount, IReadOnlyList<bool> used, IReadOnlyDictionary<int, ConfigView>? objectViews = null)
    {
        ArgumentNullException.ThrowIfNull(view);
        WriterSettings ws = WriterSettingsBuilder.Build(view, filamentCount, used);
        var heads = new int[filamentCount];
        var tower = new TowerFilamentSettings[filamentCount];
        for (int f = 0; f < filamentCount; f++)
        {
            // filament_map 按耗材展开（PerFilament）：头号只做越界检查，任何合法头号取到同一元素。
            heads[f] = Ok(view.GetFilamentInt("filament_map", f, 0), "filament_map") - 1;
        }

        // filament_multitool_ramming 为布尔；TowerFilamentSettings 逐耗材取，P7t 现行口径要求全体相同。
        bool ramming = Ok(view.GetFilamentBool("filament_multitool_ramming", 0, heads[0]), "filament_multitool_ramming");
        for (int f = 0; f < filamentCount; f++)
        {
            if (Ok(view.GetFilamentBool("filament_multitool_ramming", f, heads[f]), "filament_multitool_ramming") != ramming)
            {
                throw Unsupported("filament_multitool_ramming", string.Empty, "per-filament values differ (M4: one value for all filaments)");
            }
            tower[f] = new TowerFilamentSettings
            {
                MinimalPurgeOnWipeTowerMm3 = NonNegativeVolume(FilamentNumber(view, "filament_minimal_purge_on_wipe_tower", f, heads[f]), "filament_minimal_purge_on_wipe_tower"),
                MultitoolRamming = ramming,
                MultitoolRammingVolumeMm3 = NonNegativeVolume(FilamentNumber(view, "filament_multitool_ramming_volume", f, heads[f]), "filament_multitool_ramming_volume"),
                MultitoolRammingFlowMm3S = FilamentNumber(view, "filament_multitool_ramming_flow", f, heads[f]),
                IdleTemperatureC = RoundToInt(FilamentNumber(view, "idle_temperature", f, heads[f])),
                Soluble = view.GetFilamentBool("filament_soluble", f, heads[f]) is { } sol && (sol.Status != ReadStatus.Missing && Ok(sol, "filament_soluble")), // 缺键取原版缺省 0
                IsSupport = view.GetFilamentBool("filament_is_support", f, heads[f]) is { } sup && (sup.Status != ReadStatus.Missing && Ok(sup, "filament_is_support")),
                TowerIroningAreaMm2 = view.GetFilamentNumber("filament_tower_ironing_area", f, heads[f]) is { } ia && ia.Status != ReadStatus.Missing
                    ? Ok(ia, "filament_tower_ironing_area").Value : 4.0,   // 缺键取原版缺省 4〔Lix PrintConfig.cpp〕
                MaxLayerHeightNm = SparseLayersCombinedOf(view) ? CombineCapNm(view, heads[f]) : 0,
                AdhesivenessCategory = AdhesivenessCategoryOf(view, f, heads[f]),
                Colour = PrimeSwitchOn(view, TowerPrime.ByMaterialKey) && view.GetFilamentElementText("filament_colour", f, heads[f]) is { IsOk: true } col ? col.Value.Trim() : null,
            };
        }

        // 擦拭塔指定耗材：w 以外一律视为可溶〔Lix WipeTower2.cpp〕，可溶实心与收尾段选位随之生效。
        if (TowerFilamentOf(view, filamentCount, ws.EnablePrimeTower) is int towerW)
        {
            for (int f = 0; f < filamentCount; f++)
            {
                tower[f] = tower[f] with { Soluble = f != towerW };
            }
        }

        FilamentSettings fil0 = ws.Filaments[0];
        ObjectBrimSettings brim = ObjectBrimOf(view);
        var objectBrims = new Dictionary<int, ObjectBrimSettings>();
        foreach (KeyValuePair<int, ConfigView> ov in objectViews ?? new Dictionary<int, ConfigView>())
        {
            objectBrims[ov.Key] = ObjectBrimOf(ov.Value);
        }

        int usedCount = 0;
        foreach (bool u in used)
        {
            usedCount += u ? 1 : 0;
        }

        // 塔位只在用到擦拭塔时读取：单色、关塔的多盘件不因塔位向量短或写坏而失败（enable_prime_tower = 0 时只写配置块）。
        (double X, double Y)? position = WipeTowerPosition.TowerBuilt(ws.EnablePrimeTower, usedCount, WrappingForcesTowerOf(view)) ? TowerPositionMm(view) : null;
        ToolChangeSettings built = new ToolChangeSettings
        {
            Filaments = ws.Filaments,
            TowerFilaments = tower,
            EnablePrimeTower = ws.EnablePrimeTower,
            WipeTowerXMm = position?.X,
            WipeTowerYMm = position?.Y,
            TowerRotationDeg = RotationDeg(view),
            ToolOrder = ToolOrder(view, ws.Filaments.Count) with { TowerFilament = TowerFilamentOf(view, ws.Filaments.Count, ws.EnablePrimeTower), TowerFilamentHead = TowerFilamentOf(view, ws.Filaments.Count, ws.EnablePrimeTower) is int twf ? ws.Head(new FilamentId(twf)) : 0 },
            // 塔几何键的域检查与预检同一组：越域判不支持，不进入塔尺寸 / 外形计算。
            PrimeVolumeMm3 = NonNegativeVolume(Ok(view.GetNumber("prime_volume"), "prime_volume").Value, "prime_volume"),
            PrimeTowerBrimWidthNm = TowerBrimWidth(view, out bool brimAuto),
            PrimeTowerBrimAuto = brimAuto,
            PrimeTowerWidthNm = PrimeTowerWidth(view),
            ConfiguredNozzleMaxNm = ConfiguredNozzleMax(view),
            BrimChamfer = Ok(view.GetBool("prime_tower_brim_chamfer"), "prime_tower_brim_chamfer"),
            // 两键都为真时开墙缺口〔Lix use_gap_wall〕；锥形墙不开（缺口与带首熨烫都关）。
            WallGap = Ok(view.GetBool("prime_tower_skip_points"), "prime_tower_skip_points") && Ok(view.GetBool("wipe_tower_wall_gap"), "wipe_tower_wall_gap")
                && Ok(view.GetEnum("wipe_tower_wall_type"), "wipe_tower_wall_type") != "cone",
            ArcFitting = PrimeSwitchOn(view, "enable_arc_fitting"),   // 塔墙圆弧拟合〔Lix WipeTower2.cpp〕；写出器同键文本读取
            BrimChamferMaxWidthNm = NonNegative(Ok(view.GetLengthNm("prime_tower_brim_chamfer_max_width"), "prime_tower_brim_chamfer_max_width"), "prime_tower_brim_chamfer_max_width"),
            Outline = new TowerOutlineSettings(
                WallTypeOf(Ok(view.GetEnum("wipe_tower_wall_type"), "wipe_tower_wall_type")),
                NonNegative(Ok(view.GetLengthNm("wipe_tower_rib_width"), "wipe_tower_rib_width"), "wipe_tower_rib_width"),
                Ok(view.GetLengthNm("wipe_tower_extra_rib_length"), "wipe_tower_extra_rib_length"),
                Ok(view.GetBool("wipe_tower_fillet_wall"), "wipe_tower_fillet_wall"),
                ConeAngle(view)),
            RammingLineWidthRatio = PositiveRatio(Ok(view.GetNumber("ramming_line_width_ratio"), "ramming_line_width_ratio").Value),
            WipeTowerExtraSpacingPercent = ExtraSpacingPercent(view),
            WipeTowerBridgingNm = Ok(view.GetLengthNm("wipe_tower_bridging"), "wipe_tower_bridging"),
            WipeTowerMaxPurgeSpeed = Ok(view.GetNumber("wipe_tower_max_purge_speed"), "wipe_tower_max_purge_speed").Value,
            WipeTowerExtraFlowPercent = ExtraFlowPercent(view),
            InitialLayerSpeed = Ok(view.GetNumber("initial_layer_speed", 0), "initial_layer_speed").Value,
            SparseInfillSpeed = ws.RoleSpeed[ExtrusionRole.SparseInfill],
            InnerWallSpeed = ws.RoleSpeed[ExtrusionRole.InnerWall],
            TravelSpeed = ws.TravelSpeed,
            HeadSpeeds = HeadSpeedsOf(view, ws, heads),
            LayerHeightNm = Ok(view.GetLengthNm("layer_height"), "layer_height"),
            StandbyTemperatureDelta = RoundToInt(Ok(view.GetNumber("standby_temperature_delta"), "standby_temperature_delta").Value),
            // SEMM 时原版关掉防漏（无降温 / 恢复行）〔Lix GCode.cpp〕；SEMM 只在用 1 种耗材时放行。
            OozePrevention = Ok(view.GetBool("ooze_prevention"), "ooze_prevention") && !(view.GetText("single_extruder_multi_material") is { IsOk: true } semm && semm.Value.Trim() is "1" or "true"),
            DockPrime = TowerlessGate.DockPrimeOpen && view.GetText(ToolChangeSupportRules.DockPrimeKey) is { IsOk: true } dp && dp.Value.Trim() == "1",
            TowerInterface = TowerInterfaceOf(view, ws, heads),
            WaitForTempOnWipeTower = view.GetBool("wait_for_temp_on_wipe_tower") is { Status: ReadStatus.Missing } ? false
                : Ok(view.GetBool("wait_for_temp_on_wipe_tower"), "wait_for_temp_on_wipe_tower"), // 读不出按不支持（fail-closed）
            ToolChangeOnWipeTower = view.GetBool("tool_change_on_wipe_tower") is { Status: ReadStatus.Missing } ? false
                : Ok(view.GetBool("tool_change_on_wipe_tower"), "tool_change_on_wipe_tower"), // 同上
            PreheatTimeUs = SecondsToUs(Ok(view.GetNumber("preheat_time"), "preheat_time").Value),
            PreheatSteps = PreheatStepsOf(view),
            DeltaTemperature = DeltaTemperature(view),
            PrintableAreaBed = RectangularArea(view),
            SharedAreaBed = Pipeline.Stages.ExtruderAreas.Read(view, Unsupported).Shared(RectangularArea(view)),
            PrintableHeightNm = Ok(view.GetZNm("printable_height"), "printable_height"),
            ToolchangeSafeDeltaNm = Math.Max(2_500_000, Ok(view.GetLengthNm("nozzle_height"), "nozzle_height")),
            SparseLayersSkipped = SparseLayersSkippedOf(view),
            SparseLayersCombined = SparseLayersCombinedOf(view),
            WrappingTowerLayers = WrappingTowerLayersOf(view),
            WrappingForcesTower = WrappingForcesTowerOf(view),
            CompactedClearance = SparseLayersSkippedOf(view) ? CompactedClearanceOf(view, ws, Ok(view.GetLengthNm("nozzle_height"), "nozzle_height")) : null,
            S4Requested = SparseLayersSkippedOf(view) && S4RequestedOf(view),
            Priming = view.GetBool(PrimingKey) is { Status: ReadStatus.Missing } ? false : Ok(view.GetBool(PrimingKey), PrimingKey),   // 读不出按不支持（fail-closed）
            PrimeByMaterial = PrimeSwitchOn(view, TowerPrime.ByMaterialKey),
            PrimeFlowMm3S = PrimeNumber(view, TowerPrime.FlowKey, 0),
            PrimeFirstSpeed = PrimeNumber(view, TowerPrime.FirstSpeedKey, 40),
            UnloadFlowCap = PrimeSwitchOn(view, TowerPrime.UnloadCapKey),
            PurgeExact = PrimeSwitchOn(view, PurgeExactKey),
            SkipTowerIroning = PrimeSwitchOn(view, U1tcoSwitches.SkipTowerIroningKey),
            WideFastPurge = PrimeSwitchOn(view, U1tcoSwitches.TowerWideFastPurgeKey),
            UnifiedWallFilament = PrimeSwitchOn(view, U1tcoSwitches.TowerUnifiedWallFilamentKey),
            FirstLayerFill = PrimeSwitchOn(view, U1tcoSwitches.TowerFirstLayerFillKey),
            TowerGenerator = GeneratorOf(view),
            MachineMaxSpeedMmS = PrimeSwitchOn(view, U1tcoSwitches.TowerWideFastPurgeKey) ? MachineXyMaxSpeed(view) : 500,
            TowerFramework = TowerFrameworkOf(view),
            ObjectBrimEnabled = brim.Enabled,
            BrimAuto = brim.Auto,
            BrimWidthNm = brim.WidthNm,
            BrimObjectGapNm = brim.GapNm,
            ObjectBrims = objectBrims,
            SkirtLoops = Ok(view.GetInt("skirt_loops"), "skirt_loops"),
            SkirtDistanceNm = Ok(view.GetLengthNm("skirt_distance"), "skirt_distance"),
            InitialLayerLineWidthNm = MaxInitialLayerLineWidth(view, objectViews, heads),
            TowerFlowFactor = ExtrusionMath.FlowFactor(ExtrusionRole.PrimeTower, firstLayer: false, fil0, ws),
            TowerFlowFactorFirstLayer = ExtrusionMath.FlowFactor(ExtrusionRole.PrimeTower, firstLayer: true, fil0, ws),
        };

        // type1 塔：稀疏层跳过 / 合并由 type1 写出照原版处理，S4 与压缩塔净空（E-TC-007）只属 type2 塔；
        // P2 预查与 P7t 共用这份设置，两处同时去掉。
        return IsType1(view)
            ? built with { SparseLayersSkipped = false, SparseLayersCombined = false, S4Requested = false, CompactedClearance = null }
            : built;
    }

    /// <summary>物体 brim 四项（b_o 与保守估计 b̂_o 用；全局视图与逐物体视图同一读法）。</summary>
    private static ObjectBrimSettings ObjectBrimOf(ConfigView view)
    {
        string brimType = Ok(view.GetEnum("brim_type"), "brim_type");
        if (string.Equals(brimType, "no_brim", StringComparison.Ordinal))
        {
            // no_brim 时 b_o = 0，不读宽度与间隙：P2 不查 no_brim 物体的这两键，PB 对间隙容错读取。
            return new ObjectBrimSettings(false, false, 0, 0);
        }

        return new ObjectBrimSettings(
            true,
            string.Equals(brimType, "auto_brim", StringComparison.Ordinal),
            Ok(view.GetLengthNm("brim_width"), "brim_width"),
            Ok(view.GetLengthNm("brim_object_gap"), "brim_object_gap"));
    }

    /// <summary>
    /// 塔旁停靠等温：<c>wait_for_temp_on_wipe_tower</c> = 1 时逐个塔换刀求停靠点；求不出或离物体不足 2 mm 判 <c>WAIT_FOR_TEMP_ON_WIPE_TOWER</c>（回退原版）。
    /// </summary>
    /// <remarks>停靠点的物体占地另并入实际支撑全部层的占地。</remarks>
    private static void PlanTowerWait(PipelineRun run, ToolchangePlan planned, ToolChangeSettings settings, ObjectTable objects, LayerToolpaths[] layers)
    {
        if (!settings.WaitForTempOnWipeTower || planned.Towers.Length == 0)
        {
            return;
        }

        var keepOut = new List<RectNm>(ToolchangePlanner.ActualObjectBrim(layers[0]));
        foreach (SupportFootprint f in ToolchangePlanner.ActualSupport(layers))
        {
            keepOut.Add(f.Rect);
        }

        Point2?[]? parks = TowerWaitPark.Plan(planned, objects, settings, keepOut, out string? failure);
        if (parks is null)
        {
            run.SetSupportReasons([SupportReason.Of("model", "WAIT_FOR_TEMP_ON_WIPE_TOWER", failure ?? string.Empty, "WAIT_FOR_TEMP_ON_WIPE_TOWER")]);
            return;
        }

        planned.TowerWaitParks = parks;
    }

    /// <summary>写在物体上、不同于全局的 <c>skirt_start_angle</c>：按物体所在表项的视图（<see cref="ObjectViews"/>）读，没有为 null。</summary>
    private Dictionary<int, double>? ObjectStartAngles(double global)
    {
        Dictionary<int, double>? r = null;
        if (ObjectViews is null)
        {
            return r;
        }

        foreach (KeyValuePair<int, ConfigView> ov in ObjectViews)
        {
            double a = Ok(ov.Value.GetNumber("skirt_start_angle"), "skirt_start_angle").Value;
            if (a != global)
            {
                (r ??= [])[ov.Key] = a;
            }
        }

        return r;
    }

    private static List<Point2[]> AllLoops(SkirtPlan skirt)
    {
        var all = new List<Point2[]>();
        foreach (SkirtGroup g in skirt.Groups)
        {
            all.AddRange(g.Loops.ToArray());
        }

        return all;
    }

    /// <summary>
    /// 裙边：塔最终占地已知后求各圈，挂到计划上；越出可打印区或进入停靠区判 <c>SKIRT_OUT_OF_BOUNDS</c>（拒绝、不回退）。
    /// 圈距按第 0 层起始工具所在头的首层线宽。
    /// </summary>
    /// <summary>只有支撑的输出层（单元表为空）；没有时 null。</summary>
    private static bool[]? SupportOnly(OutputLayerPlan output)
    {
        bool[]? so = null;
        for (int j = 0; j < output.Count; j++)
        {
            if (output[j].Units.Length == 0)
            {
                (so ??= new bool[output.Count])[j] = true;
            }
        }

        return so;
    }

    private static long[] LayerZ(OutputLayerPlan output)
    {
        var z = new long[output.Count];
        for (int j = 0; j < z.Length; j++)
        {
            z[j] = output[j].ZNm;
        }

        return z;
    }

    /// <summary>有筏裙边的层高上限〔Lix ToolOrdering.cpp〕：所用头 <c>max_layer_height</c> 取小（0 取 0.75 × 喷嘴），再与各物体 <c>layer_height</c> 取大。</summary>
    private long RaftSkirtMaxLayer(SortedSet<int> usedHeads)
    {
        long layer = Ok(_view.GetLengthNm("layer_height"), "layer_height");
        foreach (KeyValuePair<int, ConfigView> ov in ObjectViews ?? new Dictionary<int, ConfigView>())
        {
            layer = Math.Max(layer, Ok(ov.Value.GetLengthNm("layer_height"), "layer_height"));
        }

        return Math.Max(HeadsMaxLayer(usedHeads), layer);
    }

    /// <summary>分道塔参数〔Core LaneEvents.cpp、LaneTower.cpp〕；开关不为 1 时 null。局部 Z 按所用头的 <c>extruder_layer_height</c>（取到 0.001 mm）不止一个判。</summary>
    private Lane.LaneSettings? LaneSettingsOf(ToolChangeSettings s, SortedSet<int> usedHeads)
    {
        string Text(string key) => _view.GetText(key) is { IsOk: true } r ? r.Value : string.Empty;
        static bool True(string t) => t.Trim() is "1" or "true";
        if (Text(LaneSwitchKey).Trim() != "1")
        {
            return null;
        }

        string[] heights = [.. Pipeline.Stages.SupportRuleEval.Elements(Text("extruder_layer_height"))];
        var distinct = new HashSet<long>();
        foreach (int h in usedHeads)
        {
            if (h >= 0 && h < heights.Length && double.TryParse(heights[h], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v))
            {
                distinct.Add((long)Math.Floor((v * 1000) + 0.5));
            }
        }

        var maxLayer = new double[s.Filaments.Count];
        var maxFlow = new double[s.Filaments.Count];
        var physical = new int[s.Filaments.Count];
        for (int f = 0; f < maxLayer.Length; f++)
        {
            int head = Ok(_view.GetFilamentInt("filament_map", f, 0), "filament_map") - 1;
            maxLayer[f] = Ok(_view.GetLengthNm("max_layer_height", Math.Max(head, 0)), "max_layer_height") / 1e6;
            maxFlow[f] = Ok(_view.GetFilamentNumber("filament_max_volumetric_speed", f, Math.Max(head, 0)), "filament_max_volumetric_speed").Value; // 读不到判不支持：不按不封顶放行
            physical[f] = head;
        }

        return new Lane.LaneSettings
        {
            RadiusMm = Ok(_view.GetLengthNm("extruder_clearance_radius"), "extruder_clearance_radius") / 1e6,
            NozzleHeightMm = Ok(_view.GetLengthNm("nozzle_height"), "nozzle_height") / 1e6,
            // 横杆按碰撞盒只收紧：高度不高于盒的 26、带宽不窄于盒的 41.2，旧工程的 27.5 / 40 不放宽规划与写出。
            HeightToRodMm = Math.Min(Ok(_view.GetZNm("extruder_clearance_height_to_rod"), "extruder_clearance_height_to_rod") / 1e6, Validation.Collision.ToolheadBox.U1.RodHeightMm),
            DistToRodMm = Math.Max(Ok(_view.GetLengthNm("extruder_clearance_dist_to_rod"), "extruder_clearance_dist_to_rod") / 1e6, Validation.Collision.ToolheadBox.U1.RodHalfBandMm),
            HeightToLidMm = Ok(_view.GetZNm("extruder_clearance_height_to_lid"), "extruder_clearance_height_to_lid") / 1e6,
            ZSpeedMmS = Math.Max(1, Ok(_view.GetMachineLimit("machine_max_speed_z", 0, 0), "machine_max_speed_z").Value),
            FirstLayerHeightMm = Ok(_view.GetLengthNm("initial_layer_print_height"), "initial_layer_print_height") / 1e6,
            MaxLayerHeightMm = maxLayer,
            MaxFlowMm3S = maxFlow,
            PhysicalHead = physical,
            SingleExtruderMultiMaterial = True(Text("single_extruder_multi_material")),
            SingleExtruderPriming = Ok(_view.GetBool("single_extruder_multi_material_priming"), "single_extruder_multi_material_priming"),
            LocalZ = distinct.Count > 1,
            HasExcludeArea = !Support.SupportConfig.ExcludeAreaEmpty(Text("bed_exclude_area")),
            TowerPosition = ConfiguredTowerPosition,
        };
    }

    /// <summary>稀疏层合并的层上限：头 <paramref name="head"/> 的 <c>max_layer_height</c>，0 取 0.75 × 该头喷嘴〔Lix WipeTower2.cpp〕。</summary>
    private static long CombineCapNm(ConfigView view, int head)
    {
        int h = Math.Max(head, 0);
        long m = Ok(view.GetLengthNm("max_layer_height", h), "max_layer_height");
        return m > 0 ? m : (long)Math.Floor((0.75 * Ok(view.GetLengthNm("nozzle_diameter", h), "nozzle_diameter")) + 0.5);
    }

    /// <summary>所用头 <c>max_layer_height</c> 取小，0 取 0.75 × 喷嘴〔Lix ToolOrdering.cpp〕；没有头时为 0。</summary>
    private long HeadsMaxLayer(SortedSet<int> usedHeads)
    {
        long cap = long.MaxValue;
        foreach (int h in usedHeads)
        {
            long m = Ok(_view.GetLengthNm("max_layer_height", h), "max_layer_height");
            cap = Math.Min(cap, m == 0 ? (long)Math.Floor((0.75 * Ok(_view.GetLengthNm("nozzle_diameter", h), "nozzle_diameter")) + 0.5) : m);
        }

        return cap == long.MaxValue ? 0 : cap;
    }

    /// <summary>
    /// 塔片稀疏化的输入〔Lix ToolOrdering.cpp〕：有按头层高（任一 <c>extruder_layer_height</c> &gt; 0）、不是平滑延时摄影、不是单挤出机多材料、不开缠绕检测时给出。
    /// 桥高按原版 calc_max_layer_height：物体层高取原版切片前改写后的值——多头规划启用时没有覆盖的物体为网格 G、有覆盖的为调匀后的物体层高，否则为 <c>layer_height</c>。
    /// </summary>
    /// <summary>塔跳过稀疏层〔Lix WipeTower.cpp〕：<c>wipe_tower_no_sparse_layers</c> 为真、<c>timelapse_type</c>
    /// 不是平滑、<c>enable_wrapping_detection</c> 为假。P2 只放行 0 / 1。</summary>
    private static bool SparseLayersSkippedOf(ConfigView view)
    {
        static bool True(string t) => t.Trim() is "1" or "true";
        string Text(string key) => view.GetText(key) is { IsOk: true } r ? r.Value : string.Empty;
        // S4 借用同一套压缩塔（塔类型只支持 type2）〔Core：WipeTower.cpp〕。
        return (True(Text("wipe_tower_no_sparse_layers")) || True(Text(TowerS4.SwitchKey))) && Text("timelapse_type").Trim() is not ("1" or "smooth")
            && !True(Text("enable_wrapping_detection"));
    }

    /// <summary>
    /// 塔合并稀疏层〔Lix WipeTower.cpp〕：<c>wipe_tower_sparse_layers_combination</c> 为真、不跳稀疏层（含 S4 借用的压缩塔）、
    /// <c>timelapse_type</c> 不是平滑、<c>enable_wrapping_detection</c> 为假。
    /// </summary>
    private static bool SparseLayersCombinedOf(ConfigView view)
    {
        static bool True(string t) => t.Trim() is "1" or "true";
        string Text(string key) => view.GetText(key) is { IsOk: true } r ? r.Value : string.Empty;
        return True(Text("wipe_tower_sparse_layers_combination")) && !SparseLayersSkippedOf(view) && Text("timelapse_type").Trim() is not ("1" or "smooth")
            && !True(Text("enable_wrapping_detection"));
    }

    /// <summary>塔冲刷布尔开关按文本读取：1 / true 为开。</summary>
    /// <summary>
    /// 缠绕检测强制的塔层数〔Lix ToolOrdering.cpp〕：开关关闭为 0；开时取 <c>wrapping_detection_layers</c>
    /// （原版 min 0，P2 照键区间拒负值）。
    /// </summary>
    private static int WrappingTowerLayersOf(ConfigView view)
    {
        if (!WrappingOn(view))
        {
            return 0;
        }

        string t = view.GetText("wrapping_detection_layers") is { IsOk: true } r ? r.Value.Trim().Trim('"') : string.Empty;
        return int.TryParse(t, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out int n)
            ? Math.Max(0, n)
            : throw Unsupported("wrapping_detection_layers", t, "wrapping_detection_layers is not an integer");
    }

    /// <summary>缠绕检测单独出塔〔Lix Print.cpp〕：开关开且 <c>wrapping_exclude_area</c> 多于 2 点（开塔另判）。</summary>
    private static bool WrappingForcesTowerOf(ConfigView view) => Pipeline.Stages.WrappingDetection.ForcesTower(view);

    private static bool WrappingOn(ConfigView view) => view.GetText("enable_wrapping_detection") is { IsOk: true } r && r.Value.Trim() is "1" or "true";

    private static bool PrimeSwitchOn(ConfigView view, string key) => view.GetText(key) is { IsOk: true } r && r.Value.Trim() is "1" or "true";

    /// <summary>普通塔生成器：开关 <c>u1tco_tower_official_241</c> 有值时照它，缺键照进程内部开关（<see cref="TowerGeneratorSwitch"/>）。</summary>
    internal static TowerGenerator GeneratorOf(ConfigView view) =>
        TowerGeneratorSwitch.FromText(view.GetText(U1tcoSwitches.TowerOfficial241Key) is { IsOk: true } r ? r.Value : null);

    /// <summary>机器 XY 最高速 min(<c>machine_max_speed_x</c>[0], <c>machine_max_speed_y</c>[0])（mm/s）；读不出或不为正的一项按 500〔Bambu Studio
    /// <c>WipeTower.cpp</c>〕。</summary>
    private static double MachineXyMaxSpeed(ConfigView view)
    {
        double Axis(string key) => view.GetMachineLimit(key, 0, 0) is { IsOk: true } r && double.IsFinite(r.Value.Value) && r.Value.Value > 0 ? r.Value.Value : 500;
        return Math.Min(Axis("machine_max_speed_x"), Axis("machine_max_speed_y"));
    }

    /// <summary>塔冲刷数值开关按文本读取；缺键或读不出取原版缺省值（取值范围由 P2 TC_OPTIMIZER_SWITCH 判）。</summary>
    private static double PrimeNumber(ConfigView view, string key, double fallback) =>
        view.GetText(key) is { IsOk: true } r && double.TryParse(r.Value.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v)
            && double.IsFinite(v) ? v : fallback;

    /// <summary>S4 请求：开关打开且原版的 <c>wipe_tower_no_sparse_layers</c> 未开（后者开时照原版规则与报错，S4 不起作用）〔Core：TowerS4.cpp s4_requested〕。</summary>
    internal static bool S4RequestedOf(ConfigView view)
    {
        static bool True(string t) => t.Trim() is "1" or "true";
        string Text(string key) => view.GetText(key) is { IsOk: true } r ? r.Value : string.Empty;
        return True(Text(TowerS4.SwitchKey)) && !True(Text("wipe_tower_no_sparse_layers"));
    }

    /// <summary>
    /// 压缩塔净空设置（E-TC-007）〔Lix Print.cpp〕：四个 <c>extruder_clearance_*</c> 按文本读取，读不出或为负判不支持（fail-closed）。
    /// 螺旋外扩 2ρ 取各耗材 <c>z_hop</c> 最大者的本库写出器螺旋半径（<see cref="GCode.TravelPlanner.SpiralRadiusNm"/>）。
    /// </summary>
    private static CompactedTowerClearanceSettings CompactedClearanceOf(ConfigView view, WriterSettings ws, long nozzleHeightNm)
    {
        long Mm(string key)
        {
            string t = view.GetText(key) is { IsOk: true } r ? r.Value.Trim() : string.Empty;
            if (!double.TryParse(t, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) || !double.IsFinite(v) || v < 0)
            {
                throw Unsupported(key, t, "compacted wipe tower clearance needs a non-negative number (D-TCO-005)");
            }

            return TowerFootprint.BedNm(v);
        }

        long reach = 0;
        foreach (FilamentSettings f in ws.Filaments)
        {
            if (f.ZHopNm > 0)
            {
                reach = Math.Max(reach, (long)Math.Ceiling(2 * GCode.TravelPlanner.SpiralRadiusNm(f.ZHopNm, f.TravelSlopeRad)));
            }
        }

        return new CompactedTowerClearanceSettings(reach, Mm("extruder_clearance_dist_to_rod"), Mm("extruder_clearance_height_to_rod"), Mm("extruder_clearance_height_to_lid"),
            Mm("extruder_clearance_radius"), nozzleHeightNm, ws.Filaments.Count > 0 ? ws.Filaments[0].NozzleDiameterNm : 0);
    }

    private TowerThinning? TowerThinning(Slicing.SlicePlan plan, ObjectTable objects, SortedSet<int> usedHeads)
    {
        static bool True(string t) => t.Trim() is "1" or "true";
        string Text(string key) => _view.GetText(key) is { IsOk: true } r ? r.Value : string.Empty;
        bool heights = false;
        foreach (string e in Pipeline.Stages.SupportRuleEval.Elements(Text("extruder_layer_height")))
        {
            heights |= double.TryParse(e, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double h) && h > 0;
        }

        if (!heights || Text("timelapse_type").Trim() is "1" or "smooth" || True(Text("single_extruder_multi_material")) || True(Text("enable_wrapping_detection")))
        {
            return null;
        }

        long layer;
        if (plan.Settings.MultiHead is { Enabled: true } grid)
        {
            layer = 0;
            foreach (ObjectInfo o in objects.Objects)
            {
                long own = grid.GridNm;
                foreach (Slicing.MultiHead.ObjectGridPlan op in grid.Objects)
                {
                    own = op.Index == o.Index ? op.GridNm : own;
                }

                layer = Math.Max(layer, own);
            }
        }
        else
        {
            layer = Ok(_view.GetLengthNm("layer_height"), "layer_height");
            foreach (KeyValuePair<int, ConfigView> ov in ObjectViews ?? new Dictionary<int, ConfigView>())
            {
                layer = Math.Max(layer, Ok(ov.Value.GetLengthNm("layer_height"), "layer_height"));
            }
        }

        return new TowerThinning(Math.Max(HeadsMaxLayer(usedHeads), layer), plan.HeaderOnlyTopsNm);
    }

    /// <summary>
    /// 开打调平范围用的首层凸包点〔U1-TCO Core RC1 Print.cpp first_layer_convex_hull〕：brim 区外轮廓、各组裙边占地凸包、首层支撑出线点、塔首层四角与锥包络。
    /// 只取点，外包由写出器合并。
    /// </summary>
    private List<Point2> FirstLayerHullPoints(PipelineRun run, ToolchangePlan planned, ToolChangeSettings settings, OutputLayerPlan output, SortedSet<int> usedHeads, LayerToolpaths[] layers, Slicing.TaskTranslation translation)
    {
        var pts = new List<Point2>();
        if (run.TryUpstream(StageIds.Brim, out Brim.BrimPlan? brim))
        {
            foreach (Brim.InstanceBrim b in brim.Instances)
            {
                for (int p = 0; p < b.Zone.Count; p++)
                {
                    pts.AddRange(b.Zone[p].Outer.ToArray());
                }
            }
        }

        if (planned.Skirt is { } skirt)
        {
            foreach (SkirtGroup g in skirt.Groups)
            {
                pts.AddRange(SkirtPlanner.SkirtHullPoints(g));
            }
        }
        else if (output.Count > 0 && (Ok(_view.GetInt("skirt_height"), "skirt_height") > 0 || HasBrim() || PaintedBrim(run)
            || (settings.SkirtLoops > 0 && Ok(_view.GetEnum("draft_shield"), "draft_shield") == "enabled")))
        {
            // 不出裙边圈时原版照样调 _make_skirt 并收集占地凸包（U1-TCO Core RC1 Print.cpp；SkirtPlanner.HullOnlyPoints）。
            pts.AddRange(SkirtPlanner.HullOnlyPoints(SkirtInput(run, planned, settings, output, usedHeads, layers)));
        }

        // 原版无裙边与 brim 时取首层岛（含支撑首层）；岛在实例外包之内，这里只补首层支撑出线点。
        if (layers.Length > 0)
        {
            foreach ((Model.ObjectRef _, long _, Point2[] points) in SupportPoints(layers, layers[0].ZNm))
            {
                pts.AddRange(points);
            }
        }

        if (planned.Towers.Length > 0)
        {
            TowerPlan tower = planned.Towers[0];
            pts.AddRange(SkirtPlanner.TowerHullPoints(tower, settings.PrimeTowerWidthNm, TowerFootprint.BrimWidthNm(settings, tower.HeightNm),
                Ok(_view.GetNumber("wipe_tower_cone_angle"), "wipe_tower_cone_angle").Value));
        }
        else if (planned.Lane is { } lane)
        {
            // 分道塔：原版首层凸包含配置塔位的塔（分道塔同在配置塔位），这里取分道塔底面连 brim 的四角。
            long x0 = (long)Math.Floor(((lane.XMm - lane.BrimMm) * 1e6) + 0.5), y0 = (long)Math.Floor(((lane.YMm - lane.BrimMm) * 1e6) + 0.5);
            long x1 = (long)Math.Floor(((lane.XMm + lane.SideMm + lane.BrimMm) * 1e6) + 0.5), y1 = (long)Math.Floor(((lane.YMm + lane.SideMm + lane.BrimMm) * 1e6) + 0.5);
            pts.Add(translation.ToInternal(new Point2(x0, y0)));
            pts.Add(translation.ToInternal(new Point2(x1, y0)));
            pts.Add(translation.ToInternal(new Point2(x1, y1)));
            pts.Add(translation.ToInternal(new Point2(x0, y1)));
        }

        return pts;
    }

    /// <summary>
    /// 原版 <c>Print::has_brim()</c>：有物体 brim 类型不是 no_brim 且宽度 &gt; 0，或为 auto_brim。原版另要求该物体无筏、painted 类型有涂点；这里不细分（只在 skirt_height = 0 时起作用）。
    /// </summary>
    /// <summary>painted 类型宽度为 0 时上式漏判：按 PB 实际出了 brim 补上。</summary>
    private static bool PaintedBrim(PipelineRun run) =>
        run.TryUpstream(StageIds.Brim, out Brim.BrimPlan? b) && b.Instances.Length > 0;

    private bool HasBrim()
    {
        static bool On(ConfigView v) => ObjectBrimOf(v) is var b && b.Enabled && (b.Auto || b.WidthNm > 0);
        if (On(_view))
        {
            return true;
        }

        foreach (ConfigView v in (ObjectViews ?? new Dictionary<int, ConfigView>()).Values)
        {
            if (On(v))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>支撑出线点（含筏）：P7 各层（Z ≤ <paramref name="maxZNm"/>）支撑用途路径的点，按所属实例与层 Z〔Lix Print.cpp support_fills.collect_points〕。</summary>
    private static List<(Model.ObjectRef, long, Point2[])> SupportPoints(IReadOnlyList<LayerToolpaths> layers, long maxZNm)
    {
        var list = new List<(Model.ObjectRef, long, Point2[])>();
        foreach (LayerToolpaths l in layers)
        {
            if (l.ZNm > maxZNm)
            {
                break;   // 输出层按 Z 递增
            }

            foreach (ToolBlock b in l.Blocks)
            {
                foreach (PathSegment seg in b.Segments)
                {
                    if (seg.Owner is not Model.ObjectRef owner)
                    {
                        continue;
                    }

                    foreach (ExtrusionPath p in seg.Paths)
                    {
                        if (p.Role is ExtrusionRole.Support or ExtrusionRole.SupportInterface or ExtrusionRole.SupportTransition)
                        {
                            list.Add((owner, l.ZNm, p.Points.ToArray()));
                        }
                    }
                }
            }
        }

        return list;
    }

    private void PlanSkirt(PipelineRun run, ToolchangePlan planned, ToolChangeSettings settings, OutputLayerPlan output, ObjectTable objects, SortedSet<int> usedHeads, IReadOnlyList<LayerToolpaths> layers)
    {
        int loops = settings.SkirtLoops;
        int height = Ok(_view.GetInt("skirt_height"), "skirt_height");
        bool draftShield = Ok(_view.GetEnum("draft_shield"), "draft_shield") == "enabled";   // 旧值 limited 读为 disabled
        long width = SkirtWidth(_view, ObjectViews, planned.Initial is { } init ? init.Tool.Value : 0);
        if (width <= 0 && output.Count > 0 && (height > 0 || HasBrim() || (loops > 0 && draftShield)))
        {
            // 原版在 has_skirt ∨ has_brim ∨ has_infinite_skirt 时都调 _make_skirt 求裙边流量（与裙边圈数无关）〔Lix Print.cpp〕；
            // 首层线宽值 ≤ 0 时取第一个物体的 line_width 原文，0% 换算得 0，抛负线距不出件，照拒。
            throw Unsupported("line_width", "0%", "skirt line width resolves to " + width.ToString(System.Globalization.CultureInfo.InvariantCulture) + " nm");
        }

        if (loops <= 0 || (height <= 0 && !draftShield) || output.Count == 0)
        {
            return;
        }

        SkirtPlanner.Input input = SkirtInput(run, planned, settings, output, usedHeads, layers);
        SkirtPlan? skirt = SkirtPlanner.Plan(input);
        if (skirt is not null)
        {
            SequentialSkirt(planned, settings, output, objects, layers, skirt, input.RaftMaxLayerNm is not null);
        }

        PlanSkirtRest(run, planned, settings, objects, skirt, width, _type1HullPoints);
    }

    /// <summary>
    /// 逐件合并裙边表：逐件无塔、物体层网格不同、合并裙边（非逐物体、非防风墙）、<c>skirt_height</c> &gt; 1，且有筏或只有支撑的层时，
    /// 按写出器同一逐件次序逐实例求原版的裙边层与层高（<see cref="SkirtPlanner.SequentialMerged"/>）；层高上限照原版 calc_max_layer_height 按本物体。其余情形不给表。
    /// </summary>
    private void SequentialSkirt(ToolchangePlan planned, ToolChangeSettings settings, OutputLayerPlan output, ObjectTable objects, IReadOnlyList<LayerToolpaths> layers, SkirtPlan skirt, bool raft)
    {
        bool byObjectSeq = _view.GetText(Pipeline.Stages.SequentialPrint.Key) is { IsOk: true } seqText && seqText.Value.Trim().Trim('"') is "by object" or "1";
        if (!byObjectSeq || skirt.PerObject || skirt.Infinite || skirt.Height <= 1 || (!raft && skirt.SupportOnlyLayers is null)
            || planned.Towers.Length > 0 || planned.Lane is not null || settings.EnablePrimeTower)
        {
            return;
        }

        List<(ObjectRef Instance, int[] Layers)>? order = planned.Sequential is { } seq ? [.. seq]
            : GCode.GcodeWriter.SequentialSchedule(output.Layers.ToArray(), layers, planned, objects);
        if (order is null || !order.Exists(e => e.Layers[^1] != e.Layers.Length - 1))
        {
            return; // 物体层网格相同：按物体层号查即原版的层
        }

        var instances = new List<(long[] Z, bool[] HasObject, long MaxLayerNm)>(order.Count);
        foreach ((ObjectRef inst, int[] outs) in order)
        {
            var z = new long[outs.Length];
            var hasObject = new bool[outs.Length];
            var heads = new SortedSet<int>();
            for (int i = 0; i < outs.Length; i++)
            {
                z[i] = output[outs[i]].ZNm;
                foreach (ToolBlock b in layers[outs[i]].Blocks)
                {
                    foreach (PathSegment seg in b.Segments)
                    {
                        if ((seg.Owner ?? seg.Attribution) != inst || seg.Paths.Length == 0)
                        {
                            continue;
                        }

                        heads.Add(b.Tool.Value);
                        foreach (ExtrusionPath p in seg.Paths)
                        {
                            hasObject[i] |= p.Role is not (ExtrusionRole.Support or ExtrusionRole.SupportInterface or ExtrusionRole.SupportTransition);
                        }
                    }
                }
            }

            ConfigView objView = ObjectViews is not null && ObjectViews.TryGetValue(inst.ObjectIndex.Value, out ConfigView? ov) ? ov : _view;
            long objectLayer = Ok(objView.GetLengthNm("layer_height"), "layer_height");
            instances.Add((z, hasObject, Math.Max(HeadsMaxLayer(heads), objectLayer)));
        }

        skirt.SequentialHeights = SkirtPlanner.SequentialMerged(instances, skirt.Height);
        skirt.SequentialOrder = order;
    }

    /// <summary>
    /// 裙边定出之后重排块首：合并裙边照原版在本层第一块之前打（逐件打印只在第一个实例的各层，同写出器 _mergedSkirtDone）；
    /// 逐物体裙边在块内第一次访问实例、所在组本层该打时打（<see cref="GcodeWriter.DueSkirtGroup(SkirtPlan, ValueTuple{int, int, long}[], Model.ObjectRef, int)"/>）。
    /// 逐件打印时层号同写出器取物体层号（<see cref="GcodeWriter"/> ObjectLayer）。裙边与块内次序无关，重排不影响它。
    /// </summary>
    private static void RedoBlockStartsForSkirt(ToolchangePlan planned)
    {
        if (planned.Skirt is not { } skirt || planned.RedoBlockStarts is not { } redo)
        {
            return;
        }

        PlannedLayer[] layers = planned.Layers.ToArray();
        var index = new int[layers.Length];
        int mergedLayers = int.MaxValue;
        if (planned.Sequential is { Count: > 0 } seq)
        {
            mergedLayers = seq[0].Layers.Length;
            int k = 0;
            foreach ((Model.ObjectRef _, int[] outs) in seq)
            {
                for (int i = 0; i < outs.Length; i++)
                {
                    index[k++] = i;
                }
            }
        }
        else
        {
            for (int j = 0; j < layers.Length; j++)
            {
                index[j] = layers[j].Layer.OutputLayer;
            }
        }

        // 逐件合并裙边表：扁平计划按扁平位置查；按层计划（单耗材逐件）时本输出层任一实例打裙边即算。
        bool[]? seqAt = null;
        if (skirt.SequentialHeights is long[] sh && planned.Sequential is null && skirt.SequentialOrder is { } so)
        {
            seqAt = new bool[layers.Length];
            int f = 0;
            foreach ((Model.ObjectRef _, int[] outs) in so)
            {
                foreach (int o in outs)
                {
                    seqAt[o] |= sh[f++] > 0;
                }
            }
        }

        Func<int, bool> layerSkirt = skirt.SequentialHeights is long[] seqH
            ? j => planned.Sequential is not null ? seqH[j] > 0 : seqAt![j]
            : j => !skirt.PerObject && j < mergedLayers && skirt.PrintsOn(index[j]);
        (int Count, int LastLayer, long LastZNm)[]? done = null;
        Func<int, ToolBlock, bool>? blockStart = !skirt.PerObject ? null : (j, block) =>
        {
            int layer = index[j];
            bool first = true, due = false;
            foreach (PathSegment seg in block.Segments)
            {
                if (seg.Paths.Length == 0)
                {
                    continue;
                }

                if (seg.Attribution is Model.ObjectRef a && GcodeWriter.DueSkirtGroup(skirt, done, a, layer) is int g and >= 0)
                {
                    done ??= new (int, int, long)[skirt.Groups.Length];
                    done[g] = (done[g].Count + 1, layer, layers[j].Layer.ZNm);
                    due |= first;
                }

                first = false;
            }

            return due;
        };
        redo(layerSkirt, blockStart);
    }

    /// <summary>裙边规划的输入：z_s 以下的物体层、brim 区、塔与配置；不出裙边时求占地凸包也用它。</summary>
    private SkirtPlanner.Input SkirtInput(PipelineRun run, ToolchangePlan planned, ToolChangeSettings settings, OutputLayerPlan output, SortedSet<int> usedHeads, IReadOnlyList<LayerToolpaths> layers) =>
        SkirtInput(SkirtSources.Of(run), planned, settings, output, usedHeads, layers);

    /// <summary>裙边输入所需的上游数据（P7t 执行时取好，供写出阶段惰性求首层凸包时用，那时已不能再读上游）。</summary>
    internal sealed record SkirtSources(LayerPlan Plan, UnitSlot<SliceUnitResult>[] Regions, Slicing.SliceStageOutput Slice, Brim.BrimPlan? Brim)
    {
        public static SkirtSources Of(PipelineRun run) => new(
            run.Plan ?? throw new InvalidOperationException("layer plan not available"),
            run.Upstream<UnitSlot<SliceUnitResult>[]>(StageIds.Regions),
            run.Upstream<Slicing.SliceStageOutput>(StageIds.Slice),
            run.TryUpstream(StageIds.Brim, out Brim.BrimPlan? brim) ? brim : null);
    }

    private SkirtPlanner.Input SkirtInput(SkirtSources src, ToolchangePlan planned, ToolChangeSettings settings, OutputLayerPlan output, SortedSet<int> usedHeads, IReadOnlyList<LayerToolpaths> layers)
    {
        int loops = settings.SkirtLoops;
        int height = Ok(_view.GetInt("skirt_height"), "skirt_height");
        bool draftShield = Ok(_view.GetEnum("draft_shield"), "draft_shield") == "enabled";   // 旧值 limited 读为 disabled
        LayerPlan plan = src.Plan;
        UnitSlot<SliceUnitResult>[] regions = src.Regions;
        var objectLayers = new List<(Model.ObjectRef, long, PolygonSet)>();
        // 裙边凸包取各物体层的 lslices〔Lix Print.cpp〕（象脚层为补偿前的值〔PrintObjectSlice.cpp〕），每实例每层一份，取共用表。
        Slicing.LayerSlices lslices = Slicing.LayerSlices.For(regions, src.Slice.Plan);
        var seen = new HashSet<(Model.ObjectRef, long)>();
        for (int t = 0; t < regions.Length; t++)
        {
            if (regions[t].Value is not { Regions.Length: > 0 })
            {
                continue;
            }

            Model.RegionGroupKey key = plan.GroupKey(plan.UnitOfSlot(t).Group);
            var owner = new Model.ObjectRef(key.ObjectIndex, key.Instance);
            long top = plan.LayerOfSlot(t).TopNm;
            if (seen.Add((owner, top)) && lslices.At(owner, top) is { Count: > 0 } outline)
            {
                objectLayers.Add((owner, top, outline));
            }
        }

        var brims = new List<(Model.ObjectRef, PolygonSet)>();
        if (src.Brim is { } brim)
        {
            foreach (Brim.InstanceBrim b in brim.Instances)
            {
                brims.Add((b.Owner, b.Zone));
            }
        }

        int head = planned.Initial is { } init ? init.Tool.Value : 0;
        long width = SkirtWidth(_view, ObjectViews, head);
        var areas = new List<double>();
        for (int f = 0; f < settings.Filaments.Count; f++)
        {
            areas.Add(ExtrusionMath.FilamentAreaMm2(settings.Filaments[f]));
        }

        double angle = Ok(_view.GetNumber("skirt_start_angle"), "skirt_start_angle").Value;
        bool raft = src.Slice.Rafts is { Count: > 0 };
        return new SkirtPlanner.Input(
            loops, settings.SkirtDistanceNm, height,
            Ok(_view.GetLengthNm("min_skirt_length"), "min_skirt_length") / 1e6,
            angle,
            width, output[0].ThicknessNm, objectLayers, brims,
            planned.Towers.Length > 0 ? planned.Towers[0] : null,
            settings.PrimeTowerWidthNm, planned.Towers.Length > 0 ? TowerFootprint.BrimWidthNm(settings, planned.Towers[0].HeightNm) : settings.PrimeTowerBrimWidthNm,
            Ok(_view.GetNumber("wipe_tower_cone_angle"), "wipe_tower_cone_angle").Value,
            areas, output.Count)
        {
            PerObject = Ok(_view.GetEnum("skirt_type"), "skirt_type") == "perobject",
            DraftShield = draftShield,
            SingleLoopAfterFirst = Ok(_view.GetBool("single_loop_draft_shield"), "single_loop_draft_shield"),
            ObjectStartAngles = ObjectStartAngles(angle),
            FirstObject = output[0].FirstObject,
            SupportOnlyLayers = SupportOnly(output),
            OutputLayerZ = SupportOnly(output) is null ? null : LayerZ(output),
            RaftMaxLayerNm = raft ? RaftSkirtMaxLayer(usedHeads) : null,
            SupportPoints = zs => SupportPoints(layers, zs),
            Type1TowerPoints = _type1HullPoints,
        };
    }

    // type1 塔首层占地点（裙边包络与裙边–塔检查用，D-WT1-001 E 块）；非 type1 为 null。
    private IReadOnlyList<Point2>? _type1HullPoints;

    private static void PlanSkirtRest(PipelineRun run, ToolchangePlan planned, ToolChangeSettings settings, ObjectTable objects, SkirtPlan? skirt, long width, IReadOnlyList<Point2>? type1Hull = null)
    {
        planned.Skirt = skirt;
        if (skirt is null)
        {
            return;
        }

        // 两项检查的半线宽取各头首层线宽的最大值：写出时按实际打裙边的头的线宽，逐物体模式与多层裙边可能由更宽的头打。
        long checkWidth = Math.Max(width, settings.InitialLayerLineWidthNm);

        // 与塔不相交：各圈挤出占位（中心线 ± 半线宽）与塔首层占地（外缘外扩塔 brim）的交须为空，否则内部错误 70。
        if (planned.Towers.Length > 0 || type1Hull is { Count: >= 4 })
        {
            // 旋转后的塔占地多边形精确判（不用包围盒，免得误报 70）。type1：塔外框（含 brim）四角。
            Point2[] corners;
            if (planned.Towers.Length > 0)
            {
                RectNm t = planned.Towers[0].OuterEdge.Expand(TowerFootprint.BrimWidthNm(settings, planned.Towers[0].HeightNm));
                corners = planned.Towers[0].Rotation.Corners(t);
            }
            else
            {
                corners = [type1Hull![0], type1Hull[1], type1Hull[2], type1Hull[3]];
            }

            PolygonSet towerArea = RegionOps.Union(RingInput.FromRings([corners]), FillRule.NonZero, new RegionOptions());
            var oo = new OffsetOptions { Join = JoinKind.Round, Region = new RegionOptions() };
            foreach (Point2[] ring in AllLoops(skirt))
            {
                PolygonSet band = RegionOps.Difference(
                    RingInput.FromSet(RegionOps.Offset(RingInput.FromRings([ring]), (checkWidth + 1) / 2, oo)), FillRule.NonZero,
                    RingInput.FromSet(RegionOps.Offset(RingInput.FromRings([ring]), -((checkWidth + 1) / 2), oo)), FillRule.NonZero, new RegionOptions());
                if (RegionOps.Intersection(RingInput.FromSet(band), FillRule.NonZero, RingInput.FromSet(towerArea), FillRule.NonZero, new RegionOptions()).Count > 0)
                {
                    throw new InvalidOperationException("internal error: a skirt loop overlaps the wipe tower footprint (S-SKIRT-001 6.2)");
                }
            }
        }

        // 越界：每圈中心线外扩半线宽须在可打印区内；U1 停靠区下界与可打印区 Y 上界重合（271），按可打印区判。
        BoundingBox2 bed = settings.PrintableAreaBed;
        long half = (checkWidth + 1) / 2;
        foreach (Point2[] ring in AllLoops(skirt))
        {
            foreach (Point2 q in ring)
            {
                Point2 p = objects.Translation.ToBed(q);
                if (p.X - half < bed.Min.X || p.X + half > bed.Max.X || p.Y - half < bed.Min.Y || p.Y + half > bed.Max.Y)
                {
                    run.SetSupportReasons([SupportReason.Of("model", "SKIRT_OUT_OF_BOUNDS", FormattableString.Invariant($"({p.X / 1e6:F3}, {p.Y / 1e6:F3})"), "SKIRT_OUT_OF_BOUNDS") with
                    {
                        Hint = SafetyHints.Build(SafetyHints.SkirtOutOfBounds, new Dictionary<string, string>()),
                    }]);
                    return;
                }
            }
        }
    }

    private static int RoundToInt(double v) => double.IsFinite(v)
        ? checked((int)ExactRational.FromDouble(v).HalfUpToInt64())
        : throw new ArgumentOutOfRangeException(nameof(v), "value must be finite");

    /// <summary>
    /// 塔接口层设置：<c>enable_tower_interface_features</c> 缺键取原版缺省 0；为 1 时逐耗材读各子键（读不出判不支持）。
    /// 接口温度 −1 取 <c>nozzle_temperature_range_high</c>〔Lix WipeTower2.cpp、GCode.cpp〕。
    /// </summary>
    private static TowerInterfaceSettings? TowerInterfaceOf(ConfigView view, WriterSettings ws, int[] heads)
    {
        var on = view.GetBool("enable_tower_interface_features");
        if (on.Status == ReadStatus.Missing || !Ok(on, "enable_tower_interface_features"))
        {
            return null;
        }

        int n = heads.Length;
        var temp = new int[n];
        var purge = new double[n];
        var preDist = new long[n];
        var preLen = new long[n];
        for (int f = 0; f < n; f++)
        {
            int t = RoundToInt(FilamentNumber(view, "filament_tower_interface_print_temp", f, heads[f]));
            temp[f] = t == -1 ? ws.Filaments[f].NozzleTemperatureRangeHigh : t;
            purge[f] = FilamentNumber(view, "filament_tower_interface_purge_volume", f, heads[f]);
            preDist[f] = Ok(view.GetFilamentLengthNm("filament_tower_interface_pre_extrusion_dist", f, heads[f]), "filament_tower_interface_pre_extrusion_dist");
            preLen[f] = Ok(view.GetFilamentLengthNm("filament_tower_interface_pre_extrusion_length", f, heads[f]), "filament_tower_interface_pre_extrusion_length");
        }

        var cool = view.GetBool("enable_tower_interface_cooldown_during_tower");
        return new TowerInterfaceSettings(temp, purge, preDist, preLen, cool.Status != ReadStatus.Missing && Ok(cool, "enable_tower_interface_cooldown_during_tower"));
    }

    /// <summary><c>delta_temperature</c>（整数 ℃，原版缺省 0）：缺键取 0；读不出判不支持。</summary>
    private static int DeltaTemperature(ConfigView view)
    {
        var read = view.GetNumber("delta_temperature");
        return read.Status == ReadStatus.Missing ? 0 : RoundToInt(Ok(read, "delta_temperature").Value);
    }

    /// <summary>
    /// <c>preheat_steps</c>：缺键取原版缺省 1；小于 1 时取 1（原版 sanity check〔Lix GCodeProcessor.cpp〕）；读不出判不支持。
    /// </summary>
    private static int PreheatStepsOf(ConfigView view)
    {
        ConfigRead<int> read = view.GetInt("preheat_steps");
        return read.Status == ReadStatus.Missing ? 1 : Math.Max(1, Ok(read, "preheat_steps"));
    }

    private static long SecondsToUs(double seconds)
    {
        if (!(seconds >= 0) || !double.IsFinite(seconds))
        {
            throw Unsupported("preheat_time", string.Empty, "must be a finite non-negative number");
        }

        return (ExactRational.FromDouble(seconds) * ExactRational.FromInt(1_000_000)).HalfUpToInt64();
    }

    /// <summary>
    /// <c>printable_area</c> 只支持轴对齐矩形（4 个顶点，热床坐标）；非矩形为"不支持"，不取包围盒（包围盒会漏报超床）。
    /// </summary>
    private static BoundingBox2 RectangularArea(ConfigView view)
    {
        var pts = new List<Point2>();
        for (int i = 0; i < 64; i++)
        {
            ConfigRead<(long X, long Y)> r = view.GetPointNm("printable_area", i);
            if (!r.IsOk)
            {
                break;
            }

            pts.Add(new Point2(r.Value.X, r.Value.Y));
        }

        if (pts.Count != 4)
        {
            throw Unsupported("printable_area", string.Empty, "only an axis-aligned rectangle is supported");
        }

        BoundingBox2 bb = BoundingBox2.Of(pts.ToArray());
        foreach (Point2 p in pts)
        {
            bool cornerX = p.X == bb.Min.X || p.X == bb.Max.X;
            bool cornerY = p.Y == bb.Min.Y || p.Y == bb.Max.Y;
            if (!cornerX || !cornerY)
            {
                throw Unsupported("printable_area", string.Empty, "only an axis-aligned rectangle is supported");
            }
        }

        for (int i = 0; i < 4; i++)
        {
            for (int k = i + 1; k < 4; k++)
            {
                if (pts[i] == pts[k])
                {
                    throw Unsupported("printable_area", string.Empty, "only an axis-aligned rectangle is supported");
                }
            }
        }

        return bb;
    }

    /// <summary>
    /// 回退前路径冲突预检专用的塔尺寸入参：只读塔几何相关的键，逐项取上界，不经 <see cref="BuildSettings"/>（不因 <c>print_extruder_id</c> 等无关键判不支持）。
    /// 喷嘴按全部物理头的最大喷嘴；冲刷 / 卸料量取各头读值的最大，卸料开关任一头为真即真。
    /// 塔流量系数 k = <c>print_flow_ratio</c>，与 <see cref="ExtrusionMath.FlowFactor"/> 的塔一行同式（不乘耗材系数与 <c>first_layer_flow_ratio</c>）；
    /// 行数 n = ⌈V / (A·k̂·L)⌉，k̂ = min(1, k) 越小塔越大，所以取全部头（含逐头工艺槽位）上的最小值。
    /// 其余键与 <see cref="BuildSettings"/> 同一读取与校验；只有墙型 <c>cone</c> 按 <c>rectangle</c> 求外形（原版锥形墙的塔框与矩形墙相同，稳定锥由预检另行外扩）。
    /// 任一所需键读不出、k 不是正有限数等，以"不支持"类 <see cref="PipelineFailureException"/> 结束；预检把它当作"塔外形无上界"，不成 70。
    /// </summary>
    internal static TowerSizingInputs BuildSizingForPrecheck(ConfigView view, ExpandedConfig config, int filamentCount, int headCount)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(config);
        if (filamentCount < 1 || headCount < 1)
        {
            throw Unsupported("filament_map", string.Empty, "no configured filament or head");
        }

        long nozzleMax = 0;
        double printFlowMin = double.PositiveInfinity;
        for (int h = -1; h < headCount; h++)
        {
            if (h >= 0)
            {
                long n = Ok(view.GetLengthNm("nozzle_diameter", h), "nozzle_diameter");
                nozzleMax = n > 0 ? Math.Max(nozzleMax, n) : throw Unsupported("nozzle_diameter", string.Empty, "must be positive");
            }

            // 有逐头表的键（逐头工艺槽位）按头读，标量键只读全局值（h = -1）。
            if (h < 0 || config.GetHeadTable("print_flow_ratio") is not null)
            {
                printFlowMin = Math.Min(printFlowMin, PositiveFlow(view, "print_flow_ratio", h));
            }
        }

        var nozzles = new long[filamentCount];
        var purge = new TowerPurgeSettings[filamentCount];
        for (int f = 0; f < filamentCount; f++)
        {
            nozzles[f] = nozzleMax;
            double minimal = 0, rammingVolume = 0;
            bool ramming = false, flowPositive = false;
            for (int h = 0; h < headCount; h++)
            {
                minimal = Math.Max(minimal, NonNegativeVolume(FilamentNumber(view, "filament_minimal_purge_on_wipe_tower", f, h), "filament_minimal_purge_on_wipe_tower"));
                rammingVolume = Math.Max(rammingVolume, NonNegativeVolume(FilamentNumber(view, "filament_multitool_ramming_volume", f, h), "filament_multitool_ramming_volume"));
                ramming |= Ok(view.GetFilamentBool("filament_multitool_ramming", f, h), "filament_multitool_ramming");
                flowPositive |= FilamentNumber(view, "filament_multitool_ramming_flow", f, h) > 0;
            }

            purge[f] = new TowerPurgeSettings(minimal, ramming, rammingVolume, flowPositive);
        }

        // 粘附类别：有 ≥ 2 个类别时上界另按分块求（取大）。
        var categories = new int[filamentCount];
        bool differ = false;
        for (int f = 0; f < filamentCount; f++)
        {
            categories[f] = AdhesivenessCategoryOf(view, f, 0);
            differ |= categories[f] != categories[0];
        }

        if (!(double.IsFinite(printFlowMin) && printFlowMin > 0))
        {
            throw Unsupported("print_flow_ratio", string.Empty, "the tower flow factor is not a positive finite number");
        }

        // 塔路径不乘 print_flow_ratio：原版塔的 G 代码由 WipeTower2 直接写出，不经 _extrude 的 print_flow_ratio〔Lix GCode.cpp〕。
        // 与 P7t 的 ExtrusionMath.FlowFactor(PrimeTower) 同口径。
        const double k = 1.0;

        (double x, double y) = TowerPositionMm(view);
        return new TowerSizingInputs
        {
            NozzleDiameterNm = nozzles,
            Purge = purge,
            PrimeVolumeMm3 = NonNegativeVolume(Ok(view.GetNumber("prime_volume"), "prime_volume").Value, "prime_volume"),
            RammingLineWidthRatio = PositiveRatio(Ok(view.GetNumber("ramming_line_width_ratio"), "ramming_line_width_ratio").Value),
            WipeTowerExtraSpacingPercent = ExtraSpacingPercent(view),
            TowerFlowFactor = k,
            TowerFlowFactorFirstLayer = k,
            Outline = new TowerOutlineSettings(
                WallTypeOf(PrecheckWallType(Ok(view.GetEnum("wipe_tower_wall_type"), "wipe_tower_wall_type"))),
                NonNegative(Ok(view.GetLengthNm("wipe_tower_rib_width"), "wipe_tower_rib_width"), "wipe_tower_rib_width"),
                Ok(view.GetLengthNm("wipe_tower_extra_rib_length"), "wipe_tower_extra_rib_length"),
                Ok(view.GetBool("wipe_tower_fillet_wall"), "wipe_tower_fillet_wall")),
            PrimeTowerBrimWidthNm = TowerBrimWidth(view, out _),
            WMaxNozzleNm = nozzleMax,
            PrimeTowerWidthNm = PrimeTowerWidth(view),
            ExtraFlow = PrecheckExtraFlow(view),
            WipeTowerXMm = x,
            WipeTowerYMm = y,
            TowerRotationDeg = RotationDeg(view),
            ToolOrder = ToolOrder(view, filamentCount),
            Categories = differ ? categories : null,
            TowerFramework = TowerFrameworkOf(view),
            WideTowerLine = PrimeSwitchOn(view, U1tcoSwitches.TowerWideFastPurgeKey),
            Generator = GeneratorOf(view),
        };
    }

    /// <summary>
    /// <c>filament_adhesiveness_category</c>（逐耗材）：缺键取原版缺省 100〔2.4.1 PrintConfig.cpp〕，读不出判不支持。
    /// </summary>
    internal static int AdhesivenessCategoryOf(ConfigView view, int filament, int head) =>
        view.GetFilamentInt("filament_adhesiveness_category", filament, head) is { Status: ReadStatus.Missing } ? 100
            : Ok(view.GetFilamentInt("filament_adhesiveness_category", filament, head), "filament_adhesiveness_category");

    /// <summary><c>prime_tower_enable_framework</c>（只在分块模式下生效）：非 0 为真，缺键为假。</summary>
    internal static bool TowerFrameworkOf(ConfigView view) =>
        view.GetNumber("prime_tower_enable_framework") is { IsOk: true } fw && fw.Value.Value != 0;

    /// <summary>
    /// 改派配置：两键按区域配置表项的视图逐项读（<paramref name="regionViews"/> 下标即 <see cref="RegionConfigRef.Index"/>），其余键逐已配置耗材读，层内顺序设置同 P7t。缺键取原版缺省 0；读不出判不支持。
    /// </summary>
    internal static FlushSettings FlushSettingsOf(ConfigView view, IReadOnlyList<ConfigView> regionViews, FilamentMap map)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(regionViews);
        ArgumentNullException.ThrowIfNull(map);
        static bool Flag(ConfigRead<bool> r, string key) => r.Status == ReadStatus.Missing ? false : Ok(r, key);
        var region = new (bool Infill, bool Objects)[regionViews.Count];
        var infillFirst = new bool[regionViews.Count];
        for (int e = 0; e < region.Length; e++)
        {
            region[e] = (Flag(regionViews[e].GetBool("flush_into_infill"), "flush_into_infill"), Flag(regionViews[e].GetBool("flush_into_objects"), "flush_into_objects"));

            // is_infill_first 决定改派的首 / 末耗材〔Lix ToolOrdering.cpp〕；只在开了改派的区域读。
            infillFirst[e] = (region[e].Infill || region[e].Objects) && Flag(regionViews[e].GetBool("is_infill_first"), "is_infill_first");
        }

        int n = map.Count;
        var soluble = new bool[n];
        var support = new bool[n];
        var nozzle = new long[n];
        for (int f = 0; f < n; f++)
        {
            int head = map.ToolOf(new FilamentId(f)).Value;
            soluble[f] = Flag(view.GetFilamentBool("filament_soluble", f, head), "filament_soluble");
            support[f] = Flag(view.GetFilamentBool("filament_is_support", f, head), "filament_is_support");
            nozzle[f] = Ok(view.GetLengthNm("nozzle_diameter", head), "nozzle_diameter");
        }

        return new FlushSettings
        {
            Soluble = soluble,
            IsSupport = support,
            NozzleNm = nozzle,
            Map = map,
            Order = ToolOrder(view, n) with { TowerFilament = TowerFilamentOf(view, n, EnableOf(view)), TowerFilamentHead = TowerFilamentOf(view, n, EnableOf(view)) is int twf ? map.ToolOf(new FilamentId(twf)).Value : 0 },
            Region = c => (uint)c.Index < (uint)region.Length ? region[c.Index] : throw new InvalidOperationException("region config entry out of range"),
            InfillFirst = c => (uint)c.Index < (uint)infillFirst.Length ? infillFirst[c.Index] : throw new InvalidOperationException("region config entry out of range"),
            AnyOn = Array.Exists(region, x => x.Infill || x.Objects),
            TowerBuilt = EnableOf(view) && (n > 1 || WrappingForcesTowerOf(view)), // 不出塔时不改派〔Lix Print.cpp〕
            TourStart = TourStartOf(WipeTowerPosition.Read(view)),
            InstanceLevel = (view.GetText(Pipeline.Stages.SequentialPrint.Key) is { IsOk: true } ps && ps.Value.Trim().Trim('"') is "by object" or "1")
                || IslandOrderOf(view) == Paths.IslandOrder.AsObjectList,
            IslandOrder = IslandOrderOf(view),
        };
    }

    internal const string PrintOrderKey = "print_order";

    /// <summary>
    /// 岛级路线策略〔Lix PrintConfig.cpp、GCode.cpp〕：缺键为原版缺省 default；
    /// 原版读配置时未知枚举值换成缺省（Config.cpp），照办。
    /// </summary>
    private static Paths.IslandOrder IslandOrderOf(ConfigView view) =>
        view.GetText(PrintOrderKey) is { IsOk: true } t
            ? t.Value.Trim().Trim('"') switch
            {
                "as_obj_list" => Paths.IslandOrder.AsObjectList,
                "best_of" => Paths.IslandOrder.BestOf,
                "snake" => Paths.IslandOrder.Snake,
                _ => Paths.IslandOrder.Default,
            }
            : Paths.IslandOrder.Default;

    /// <summary>
    /// P7 岛级路线起点：原版不论建不建塔都取所选盘的塔位，以 mm 数值四舍五入作坐标〔Lix GCode.cpp、Point.hpp〕。
    /// 写坏时取 0（不报错：路线起点不涉及安全，塔位的前置条件另由 E-TC-006 判）。
    /// </summary>
    private static Geo.Point2 TourStartOf(WipeTowerPosition.Reading r)
    {
        static long Of(double? mm) => mm is double v ? Geo.SegmentVoronoi.MedialAxisGeometry.RoundHalfAway(v) : 0;
        return new Geo.Point2(Of(r.X.Mm), Of(r.Y.Mm));
    }

    /// <summary>
    /// 自定换刀顺序：缺键取原版缺省（序列 0、组数 0、default、空串、0）；整数向量写坏、组格式不合、
    /// <c>toolchange_ordering</c> 不是 default / cyclic 时判不支持。
    /// </summary>
    /// <summary>
    /// `wipe_tower_filament`：开塔且 1 ≤ w ≤ 耗材数时返回逻辑号 w − 1，否则 null（0 为自动；越界归零与"头数 ≥ w &gt; 耗材数"由 P2 判定，
    /// 到这里只按无效处理）。缺键取原版缺省 0。
    /// </summary>
    internal static int? TowerFilamentOf(ConfigView view, int filamentCount, bool towerOn)
    {
        if (!towerOn)
        {
            return null;
        }

        ConfigRead<int> r = view.GetInt("wipe_tower_filament");
        if (r.Status == ReadStatus.Missing || !r.IsOk)
        {
            return null;
        }

        // 有效 = 1 ≤ w ≤ 头数且 ≤ 已配置耗材数（越界照原版归零）；还须落在本设置的耗材数组内（调用方负责把 w 计入数组大小）。
        int heads = view.GetText("nozzle_diameter") is { IsOk: true } nd ? SlicerNet.Core.Pipeline.Stages.SupportRuleEval.Elements(nd.Value).Length : 0;
        int configured = view.GetText("filament_diameter") is { IsOk: true } fd ? SlicerNet.Core.Pipeline.Stages.SupportRuleEval.Elements(fd.Value).Length : filamentCount;
        return r.Value >= 1 && r.Value <= heads && r.Value <= configured && r.Value <= filamentCount ? r.Value - 1 : null;
    }

    /// <summary>`wipe_tower_filament` 的有效取值（不看本设置的数组大小），供 P7t 把 w 计入设置数组。</summary>
    internal static int? TowerFilamentConfigured(ConfigView view, bool towerOn) => TowerFilamentOf(view, int.MaxValue, towerOn);

    private static bool EnableOf(ConfigView view) => view.GetBool("enable_prime_tower") is { IsOk: true } e && e.Value;

    private static ToolOrderSettings ToolOrder(ConfigView view, int filamentCount)
    {
        string Text(string key, string absent)
        {
            ConfigRead<string> r = view.GetText(key);
            return r.Status == ReadStatus.Missing ? absent : r.IsOk ? r.Value : throw Unsupported(key, string.Empty, "unreadable (D-MC-001 MC-5)");
        }

        int[] first = ToolOrderSettings.ParseInts(Text("first_layer_print_sequence", "0"))
            ?? throw Unsupported("first_layer_print_sequence", string.Empty, "must be a list of integers");
        int[] seq = ToolOrderSettings.ParseInts(Text("other_layers_print_sequence", "0"))
            ?? throw Unsupported("other_layers_print_sequence", string.Empty, "must be a list of integers");
        int[] nums = ToolOrderSettings.ParseInts(Text("other_layers_print_sequence_nums", "0")) is { Length: 1 } nv ? nv
            : throw Unsupported("other_layers_print_sequence_nums", string.Empty, "must be one integer");
        ToolOrderGroup[] groups = ToolOrderSettings.ParseGroups(nums[0], seq)
            ?? throw Unsupported("other_layers_print_sequence", string.Empty, "length is not a multiple of other_layers_print_sequence_nums, or a group has no filament (S-TC-001 3.2.4a)");
        string ordering = Text("toolchange_ordering", "default").Trim().Trim('"');
        bool cyclic = ordering switch
        {
            "default" => false,
            "cyclic" => true,
            _ => throw Unsupported("toolchange_ordering", ordering, "must be default or cyclic"),
        };
        string firstCyclic = Text("toolchange_cyclic_first_layer", "0").Trim();
        bool cyclicFirst = firstCyclic switch
        {
            "0" or "false" => false,
            "1" or "true" => true,
            _ => throw Unsupported("toolchange_cyclic_first_layer", firstCyclic, "must be 0 or 1"),
        };
        var firstLayer = new int[first.Length];
        for (int i = 0; i < first.Length; i++)
        {
            firstLayer[i] = first[i] - 1;
        }

        return new ToolOrderSettings(firstLayer, groups, cyclic, cyclic ? ToolOrderSettings.ParseCyclicOrder(Text("toolchange_cyclic_order", string.Empty), filamentCount) : [], cyclicFirst)
        {
            GreedyKeepsStart = GreedyKeepsStart(view),
            Type1SortMatrix = Type1Flush(view)?.SortMatrix(),
        };
    }

    /// <summary>
    /// type1 塔的冲刷量：<c>wipe_tower_type</c> = type1 时由配置原文构造，否则 null。耗材数取 <c>filament_colour</c>、喷嘴数取 <c>nozzle_diameter</c> 的元素数
    /// （照原版 Print.cpp）；矩阵元素数不符时判不支持（原版同样报错）。
    /// </summary>
    internal static Type1.Type1Flush? Type1Flush(ConfigView view)
    {
        string? Raw(string key) => view.GetText(key) is { IsOk: true } r ? r.Value : null;
        if ((Raw("wipe_tower_type") ?? string.Empty).Trim().Trim('"') != "type1")
        {
            return null;
        }

        int filaments = Raw("filament_colour") is string fc ? Pipeline.Stages.SupportRuleEval.Elements(fc).Length : 0;
        int nozzles = Raw("nozzle_diameter") is string nd ? Pipeline.Stages.SupportRuleEval.Elements(nd).Length : 0;
        return ToolChange.Type1.Type1Flush.Parse(Raw, filaments, nozzles)
            ?? throw Unsupported("flush_volumes_matrix", string.Empty, "flush volumes matrix does not match the filament and nozzle counts (D-WT1-001)");
    }

    /// <summary>
    /// 排序矩阵项 v = float(prime_volume) × 第 0 个喷嘴的倍率（Fast 时 <c>flush_multiplier_fast</c>，否则 <c>flush_multiplier</c>，缺省 1），结果存为 float
    /// 〔Lix ToolOrdering.cpp〕；v 为整数时贪心保留起点（<see cref="ToolOrderSettings.GreedyKeepsStart"/>）。读不出时按整数（只影响多于 20 个耗材的层）。
    /// </summary>
    private static bool GreedyKeepsStart(ConfigView view)
    {
        if (view.GetNumber("prime_volume") is not { IsOk: true } pv)
        {
            return true;
        }

        string mode = view.GetText("prime_volume_mode") is { IsOk: true } m ? m.Value.Trim().Trim('"') : string.Empty;
        double mult = 1;
        if (mode != "Fast")
        {
            mult = view.GetNumber("flush_multiplier", 0) is { IsOk: true } fm ? fm.Value.Value : 1;
        }
        else if (view.GetText("flush_multiplier_fast") is { IsOk: true } ff
            && SlicerNet.Core.Pipeline.Stages.SupportRuleEval.Elements(ff.Value) is { Length: > 0 } els
            && ConfigNumber.TryParseDouble(els[0], out double d))
        {
            mult = d;
        }

        float v = (float)((float)pv.Value.Value * mult); // float 项乘 double 倍率，存回 float
        return float.IsFinite(v) && v == MathF.Floor(v);
    }

    private static double RotationDeg(ConfigView view)
    {
        var read = view.GetNumber("wipe_tower_rotation_angle");
        if (read.Status == ReadStatus.Missing)
        {
            return 0;
        }

        double d = Ok(read, "wipe_tower_rotation_angle").Value;
        return double.IsFinite(d) ? d : throw Unsupported("wipe_tower_rotation_angle", string.Empty, "must be a finite number");
    }

    /// <summary><c>prime_tower_width</c>：须为正，否则"不支持"（原版以它作第一遍塔宽）。</summary>
    private static long PrimeTowerWidth(ConfigView view)
    {
        long w = Ok(view.GetLengthNm("prime_tower_width"), "prime_tower_width");
        return w > 0 ? w : throw Unsupported("prime_tower_width", string.Empty, "must be positive (S-TC-001 3.6.5 item 2)");
    }

    /// <summary>全部已配置物理头的最大喷嘴直径；须为正。</summary>
    private static long ConfiguredNozzleMax(ConfigView view)
    {
        long max = 0;
        for (int h = 0; h < view.HeadCount; h++)
        {
            long n = Ok(view.GetLengthNm("nozzle_diameter", h), "nozzle_diameter");
            max = n > 0 ? Math.Max(max, n) : throw Unsupported("nozzle_diameter", string.Empty, "must be positive");
        }

        return max > 0 ? max : throw Unsupported("nozzle_diameter", string.Empty, "no configured head");
    }

    /// <summary>回退前预检的 f = <c>wipe_tower_extra_flow</c> ÷ 100（原版带深按它求）；须为正有限数。</summary>
    private static double PrecheckExtraFlow(ConfigView view)
    {
        double v = Ok(view.GetNumber("wipe_tower_extra_flow"), "wipe_tower_extra_flow").Value / 100.0;
        return double.IsFinite(v) && v > 0 ? v : throw Unsupported("wipe_tower_extra_flow", string.Empty, "must be a positive finite percentage");
    }

    /// <summary>流量比（无量纲，不接受百分比写法）：须为正有限数，否则"不支持"。<paramref name="head"/> = -1 为全局值。</summary>
    private static double PositiveFlow(ConfigView view, string key, int head)
    {
        ConfigNumberValue v = Ok(view.GetNumber(key, head), key);
        return !v.IsPercent && double.IsFinite(v.Value) && v.Value > 0 ? v.Value : throw Unsupported(key, string.Empty, "must be a positive finite ratio for the tower upper bound");
    }

    private static double NonNegativeVolume(double v, string key) =>
        double.IsFinite(v) && v >= 0 ? v : throw Unsupported(key, string.Empty, "must be a finite non-negative volume");

    private static double FilamentNumber(ConfigView view, string key, int f, int head) =>
        Ok(view.GetFilamentNumber(key, f, head), key).Value;

    /// <summary>
    /// <c>wipe_tower_x/y</c>：按所选盘取元素（下标 <c>plater_id</c> − 1，越界照原版取第 0 个元素），经 <see cref="WipeTowerPosition.Read(ConfigView)"/>（P2 同一函数）。
    /// 写坏由 P2 判 E-TC-006；到此仍写坏为第二道保险，同样以 E-TC-006 前置条件失败结束（退出码 5，不回退）。越界的 W-TC-014 由 P2 发出，这里不重复。
    /// </summary>
    private static (double X, double Y) TowerPositionMm(ConfigView view)
    {
        WipeTowerPosition.Reading r = WipeTowerPosition.Read(view);
        if (!r.Valid)
        {
            // 写坏：E-TC-006（前置条件）。整键缺省：P2 已判 KEY_MISSING_NO_CONVENTION 结束，走到这里即内部错误（70）。
            IReadOnlyList<SceneIssue> e = WipeTowerPosition.Precondition(enablePrimeTower: true, r);
            if (e.Count > 0)
            {
                throw new PipelineFailureException(GeoErrorCategory.Precondition, e[0].Text);
            }

            throw new InvalidOperationException("wipe tower position key missing at P7t (P2 should have ended the job, S-CFG-001 3.6.11)");
        }

        return (r.X.Mm!.Value, r.Y.Mm!.Value);
    }

    /// <summary>墙型：<c>rib</c> / <c>rectangle</c> / <c>cone</c>；其他值由 P2 判不支持，到此为编程错误兜底。</summary>
    private static TowerWallType WallTypeOf(string v) => v switch
    {
        "rib" => TowerWallType.Rib,
        "rectangle" => TowerWallType.Rectangle,
        "cone" => TowerWallType.Cone,
        _ => throw Unsupported("wipe_tower_wall_type", v, "only rib, rectangle and cone walls are supported (S-TC-001 3.7.5, 3.12.4)"),
    };

    /// <summary>
    /// <c>wipe_tower_cone_angle</c>（°）：只有锥形墙读，须在 [0, 90] 内（原版键范围〔Lix PrintConfig.cpp〕；P2 先判，此处兜底）。
    /// 其他墙型返回 0（不读）。
    /// </summary>
    private static double ConeAngle(ConfigView view)
    {
        const string key = "wipe_tower_cone_angle";
        if (Ok(view.GetEnum("wipe_tower_wall_type"), "wipe_tower_wall_type") != "cone")
        {
            return 0;
        }

        double v = Ok(view.GetNumber(key), key).Value;
        return double.IsFinite(v) && v >= 0 && v <= 90 ? v : throw Unsupported(key, string.Empty, "must be between 0 and 90 degrees (D-TCN-001)");
    }

    /// <summary>预检求塔外形时的墙型：<c>cone</c> 的塔框按 <c>rectangle</c>（见 <see cref="BuildSizingForPrecheck"/>）。</summary>
    private static string PrecheckWallType(string v) => v == "cone" ? "rectangle" : v;

    /// <summary>
    /// <c>prime_tower_brim_width</c>（nm）：b ≥ 0 照值；−1 ≤ b &lt; 0 为自动（<paramref name="auto"/> 为真），按塔高求〔Lix WipeTower.cpp
    /// <c>get_auto_brim_by_height</c>〕。
    /// 切片前塔高未知，先取自动宽度的上界 8 mm 供预检与 P2 上界用；P7t 定塔高后换成实际值（<see cref="TowerFootprint.BrimWidthNm"/>）。b &lt; −1 判不支持。
    /// </summary>
    private static long TowerBrimWidth(ConfigView view, out bool auto)
    {
        // 符号按原版的 float 值判（m_wipe_tower_brim_width = float(config)），不按换算成 nm 之后判：−0.0000001 取整为 0 nm，原版仍为自动。
        double mm = Ok(view.GetLengthMm("prime_tower_brim_width"), "prime_tower_brim_width").Value;
        auto = (float)mm < 0f && mm >= -1;
        return auto ? TowerFootprint.AutoBrimMaxNm : NonNegative(Ok(view.GetLengthNm("prime_tower_brim_width"), "prime_tower_brim_width"), "prime_tower_brim_width");
    }

    private static long NonNegative(long v, string key) =>
        v >= 0 ? v : throw Unsupported(key, v.ToString(System.Globalization.CultureInfo.InvariantCulture), "must not be negative (S-TC-001 3.12.4a item 5)");

    private static double PositiveRatio(double v) =>
        double.IsFinite(v) && v > 0 ? v : throw Unsupported("ramming_line_width_ratio", string.Empty, "must be a positive number (S-TC-001 3.6.2)");

    /// <summary><c>wipe_tower_extra_spacing</c>：比例 %（无基准键）；带不带 % 都按百分比，须在 [100%, 300%] 内（原版键范围；P2 先判，此处兜底）。</summary>
    private static double ExtraSpacingPercent(ConfigView view)
    {
        const string key = "wipe_tower_extra_spacing";
        string text = Ok(view.GetText(key), key).Trim();
        double? p = ToolChangeSupportRules.SpacingPercent(text);
        return p is double v && v >= 100 && v <= 300 ? v : throw Unsupported(key, text, "must be between 100% and 300% (S-TC-001 3.7.8)");
    }

    /// <summary><c>wipe_tower_extra_flow</c>：比例 %，须在 [100%, 300%] 内（原版键范围）。</summary>
    private static double ExtraFlowPercent(ConfigView view)
    {
        const string key = "wipe_tower_extra_flow";
        double v = Ok(view.GetNumber(key), key).Value;
        return double.IsFinite(v) && v >= 100 && v <= 300 ? v : throw Unsupported(key, Ok(view.GetText(key), key), "must be between 100% and 300% (S-TC-001 3.9.3)");
    }

    private static bool ParseBool(string text, string key)
    {
        if (string.Equals(text, "1", StringComparison.Ordinal) || string.Equals(text, "true", StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(text, "0", StringComparison.Ordinal) || string.Equals(text, "false", StringComparison.Ordinal))
        {
            return false;
        }

        throw Unsupported(key, text, "not a boolean");
    }

    /// <summary>
    /// 首层线宽 w₀：取各耗材所在头（<paramref name="heads"/> 是 U_all 的超集）中的最大值，用于对象 brim 保守估计 b̂_o 与裙边环带，取大只会更严。
    /// </summary>
    private static long MaxInitialLayerLineWidth(ConfigView view, IReadOnlyDictionary<int, ConfigView>? objectViews, int[] heads)
    {
        long w = 0;
        ConfigView first = LineWidthResolver.FirstObjectView(view, objectViews);
        foreach (int h in heads.Distinct())
        {
            // 首层线宽为 0 时按原版回落：裙边链（→ line_width → 自动）与 brim 链（→ 内墙 → line_width → 自动）取大，只会更严；首层线宽 > 0 时两者都是它。
            w = Math.Max(w, Math.Max(SkirtWidth(view, objectViews, h), Ok(LineWidthResolver.BrimNm(view, first, h), LineWidthResolver.BrimSource(view, first, h).Key)));
        }

        return w;
    }

    /// <summary>
    /// 裙边线宽（<see cref="LineWidthResolver.SkirtNm"/>：全局首层线宽 → 第一个物体的 <c>line_width</c> → 自动）；第一个物体按物体 0 所在表项的视图
    /// （<paramref name="objectViews"/>，<see cref="LineWidthResolver.FirstObjectView"/>）。写出器按同一函数求。
    /// </summary>
    private static long SkirtWidth(ConfigView view, IReadOnlyDictionary<int, ConfigView>? objectViews, int head)
    {
        ConfigView first = LineWidthResolver.FirstObjectView(view, objectViews);
        return Ok(LineWidthResolver.SkirtNm(view, first, head), LineWidthResolver.SkirtSource(view, first, head).Key);
    }

    private static T Ok<T>(ConfigRead<T> read, string key) => read.Status == ReadStatus.Ok
        ? read.Value
        : throw Unsupported(key, string.Empty, "required value is " + read.Status.ToString().ToLowerInvariant());

    private static PipelineFailureException Unsupported(string key, string value, string message)
    {
        SupportReason reason = SupportReason.Of("config", key, value, "E-SUP-CONFIG.key", ("problem", message));
        return PipelineFailureException.Unsupported(ReasonCode, reason);
    }
}
