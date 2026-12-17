using System;
using System.Collections.Generic;
using System.Numerics;
using SlicerNet.Core.Collections;
using SlicerNet.Core.GCode;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Arcs;
using SlicerNet.Core.Model;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.ToolChange;

/// <summary>换刀顺序策略；M4 只有 <see cref="ObservedAscending"/>。</summary>
internal enum ToolOrderStrategy
{
    ObservedAscending = 0,
    MinFlush = 1,
}

/// <summary>
/// P7t 换刀规划。纯函数：只依赖输入与生效配置，单线程、整数 nm，输出确定。不调用流水线；消息以 <see cref="TcIssue"/> 返回，由阶段包装映射。
/// </summary>
/// <summary>稀疏区填法。</summary>
internal enum SparseFill
{
    Sparse = 0,
    Solid = 1,
    FirstLayerSolid = 2,
}

internal static partial class ToolchangePlanner
{
    private const long Mm = 1_000_000;
    private const long WipeStartLengthNm = 3 * Mm;
    private const long WipeBoxHalfNm = 1 * Mm;
    private const int WipeBoxFeed = 600;
    private const int WipeReturnFeed = 240;
    /// <summary>塔墙圈数：外形一圈，同原版。</summary>
    private const int WallLoops = 1;

    /// <summary>第一遍的事件草稿（第二遍回填塔号、带号、带起点）。</summary>
    private sealed class EventDraft
    {
        public required int Index { get; init; }

        public required int Layer { get; init; }

        /// <summary>物体内输出层号：降温与恢复行选首层温度用（逐件扁平序列中与 <see cref="Layer"/> 不同；原版按物体层号）。</summary>
        public required int OutputLayer { get; init; }

        public required long ZNm { get; init; }

        public required FilamentId From { get; init; }

        public required FilamentId To { get; init; }

        public required ToolId? FromTool { get; init; }

        public required ToolId? ToTool { get; init; }

        public required int BeforeBlock { get; init; }

        public required double WipeMm3 { get; set; }

        public required double UnloadMm3 { get; init; }

        public required Int128 WipeNm3 { get; set; }

        public required Int128 UnloadNm3 { get; init; }

        public required bool FirstUse { get; init; }

        public required long RetractOutNm { get; init; }

        public required long RestoreInNm { get; set; }

        /// <summary>换入头此刻的累计回抽量 r_in（<see cref="RestoreInNm"/> − restart_extra）；S6 规划后改为宏后的 0.5 mm + <see cref="DockRetractNm"/>。</summary>
        public long RetractedInNm { get; set; }

        /// <summary>S6 之后、回零件之前的原地回抽 r_t（换入耗材 retraction_length）；没有 S6 时为 0。</summary>
        public long DockRetractNm { get; set; }

        /// <summary>S6 料架起挤总长（nm）；没有 S6 时为 null。</summary>
        public long? DockPrimeNm { get; set; }

        /// <summary>S6 的行数（照原版为 1）。</summary>
        public int DockPrimeLines { get; set; }

        /// <summary>起打前预挤的换刀：在全部层事件之前，不进层步骤。</summary>
        public bool Prime { get; init; }

        /// <summary>不足时照原版不补量：S3 降低了本次冲刷量，或有塔作业。</summary>
        public bool NoTopUp { get; set; }

        public int? Band { get; set; }

        public Point2? BandStart { get; set; }
    }

    public static ToolchangePlanResult Plan(
        IReadOnlyList<LayerToolpaths> layers, OutputLayerPlan output, ObjectTable objects, ToolChangeSettings s)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(s);
        if (layers.Count != output.Count)
        {
            throw new ArgumentException("toolpath layers must match the output layer plan", nameof(layers));
        }

        if (s.Filaments.Count != s.TowerFilaments.Count)
        {
            throw new ArgumentException("filament and tower filament settings must have the same length", nameof(s));
        }

        if (!(double.IsFinite(s.TowerFlowFactor) && s.TowerFlowFactor > 0 && double.IsFinite(s.TowerFlowFactorFirstLayer) && s.TowerFlowFactorFirstLayer > 0))
        {
            throw new ArgumentException("tower flow factors must be positive and finite (ExtrusionMath.FlowFactor, R-0044 M-4)", nameof(s));
        }

        var issues = new List<TcIssue>();
        // 无塔时不写只换刀的空块（与原版的已知差异：原版无塔时同样换刀再换走）：空块之后没有下一块的起点可作首条定位，且换入后立即换出只多一次回抽与起挤。
        // 层内定序仍按含空块的层耗材集合求，排好后才去掉空块：原版的层耗材集合含这些耗材，冲刷排序按它定序〔Lix ToolOrdering.cpp、ToolOrderUtils.cpp〕。
        bool dropReserved = !s.EnablePrimeTower;
        IReadOnlyList<LayerToolpaths>? withReserved = dropReserved ? layers : null;   // 有塔时 layers 本身含空块（其后还可能补塔耗材块）
        if (dropReserved)
        {
            layers = WithoutReservedBlocks(layers);
        }

        // 擦拭塔指定耗材：塔层范围按插入前的最后一次换刀层定，范围内缺 w 的层补只换刀的空块；与 P7 改派表、支撑跟随同一函数。
        int wtfTowerTop = -1;
        // 初始工具按插入前的层求（原版先定首个工具）；有冲刷改派时 w 可有改派来的实块，插入前只取改派表层集合中的块。
        IReadOnlyList<LayerToolpaths> preInsertion = PreInsertion(layers);
        if (s.EnablePrimeTower && s.ToolOrder.TowerFilament is int)
        {
            LayerToolpaths[] plain = [.. preInsertion];
            _ = LayerOrders(plain, s.ToolOrder with { TowerFilament = null }, (_, _) => null, out wtfTowerTop);
            if (wtfTowerTop >= 0)
            {
                var withW = new LayerToolpaths[layers.Count];
                for (int j = 0; j < withW.Length; j++)
                {
                    withW[j] = WithTowerFilament(layers[j], j, wtfTowerTop, s.ToolOrder);
                }

                layers = withW;
            }
        }

        // ---- 第一遍：按输出层递增，只依赖前缀 ----
        for (int j = 0; j < layers.Count && layers[j].Blocks.Length == 0; j++)
        {
            CheckLayer(layers[j], output[j], j, output.IsFlattened);
        }

        (FilamentId? initial, ToolId initialTool, int firstNonEmpty) = Initial(preInsertion, s.ToolOrder);
        if (firstNonEmpty >= 0)
        {
            CheckLayer(layers[firstNonEmpty], output[firstNonEmpty], firstNonEmpty, output.IsFlattened);
        }

        LayerToolpaths[] reordered;
        List<EventDraft> drafts;
        List<int>[] eventsByLayer;
        ToolId?[] lastTool;
        List<FilamentId> firstUseOrder;
        bool[] usedSet;
        FilamentId? current;

        // 起打前预挤：第一遍得知出塔与用到的耗材后，按预挤次序重走第一遍；首层第一次来访这些耗材时照原版恢复预挤卸下时的回抽，不再是首次换入〔Lix GCode.cpp；WipeTower2.cpp〕。
        FilamentId[]? primeTools = null;
        ToolId?[]? primeHeads = null;
        int issuesBefore = issues.Count;
        bool anyLocalZ = false;             // 有 Local-Z 子层块
        for (int pass = 0; ; pass++)
        {
            reordered = new LayerToolpaths[layers.Count];
            drafts = new List<EventDraft>();
            eventsByLayer = new List<int>[layers.Count];
            lastTool = new ToolId?[FilamentId.MaxCount];
            var used = new bool[FilamentId.MaxCount];
            firstUseOrder = new List<FilamentId>();
            var retractAccum = new Dictionary<int, long>();

            usedSet = new bool[FilamentId.MaxCount];
            current = initial;
            FilamentId? orderChain = initial;   // 排序链（原版 ToolOrdering 自己的末位），见 RotateToCurrent
            FilamentId? preChain = initial;     // 预排链 p′（原版 handle_dontcare_extruder 的 last_extruder_id），见 PreOrder
            anyLocalZ = false;
            // 逐件扁平序列中上一层有槽位子层组：原版写出器的当前耗材停在混色槽号上，下一层不在层耗材表中，不旋转。
            bool slotCurrent = false;
            if (primeTools is not null)
            {
                current = SeedPriming(primeTools, primeHeads!, output, s, drafts, used, firstUseOrder, lastTool, retractAccum);
                if (current != initial)
                {
                    throw new InvalidOperationException("priming must end on the first printing filament (S-TC-001 3.7.10)");
                }
            }
            else if (initial is FilamentId f0)
            {
                used[f0.Value] = true;
                firstUseOrder.Add(f0);
                lastTool[f0.Value] = initialTool;
            }

            for (int j = 0; j < layers.Count; j++)
            {
                LayerToolpaths layer = (withReserved ?? layers)[j];
                if (j >= firstNonEmpty)
                {
                    CheckLayer(layers[j], output[j], j, output.IsFlattened);
                }

                // 筏下补出的塔层换入其上原有层的首耗材；原版在排序之后插入此层，排序链不经过它。
                FilamentId? gapChain = orderChain;
                bool gap = false;
                if (output[j].TowerGap && layer.Blocks.Length == 0 && GapSeed(layers, output, j, orderChain, preChain, s.ToolOrder, current) is ToolBlock seed)
                {
                    layer = layer.WithReservedBlock(seed.Filament, seed.Tool);
                    gap = true;
                }

                eventsByLayer[j] = [];
                // 层内顺序：有自定顺序的层按它排，不做"上一层末位先打"与前瞻；否则按基本规则排，再前瞻（第 2 个输出层起）。
                // 层号与前瞻按输出层（逐件扁平序列中实例之间层号回到 0，前瞻不跨实例：原版每个物体各自的 ToolOrdering）；层号取层表（逐件时为物体层号）。
                int real = output[j].Index;
                LayerToolpaths? next = j + 1 < layers.Count && output[j + 1].Index == real + 1 ? (withReserved ?? layers)[j + 1] : null;
                // 后续实例的首层照原版另起排序（每个物体新建 ToolOrdering，首层不接排序链、不旋转到在用工具；对象间先换到该层首个耗材）〔Lix ToolOrdering.cpp；GCode.cpp〕。
                bool fresh = j > 0 && real == 0;

                // Local-Z 子层路径〔Lix GCode.cpp〕：名义层之前从当前耗材起排出子层块，名义层的耗材表再旋转到子层排完时的耗材（原版 nominal_layer_start_extruder）；排序链不经过子层。
                ToolBlock[] phases = [];
                FilamentId? nominalStart = current;
                if (layer.LocalZPasses is { Count: > 0 } localPasses)
                {
                    (phases, nominalStart) = LocalZSchedule.Phases(localPasses, current);
                    anyLocalZ |= phases.Length > 0;
                }

                // 预排：后续实例另起（原版每个物体各建一份排序）；筏下补出的塔层不经过预排。
                if (fresh)
                {
                    preChain = null;
                }

                int[]? pre = !gap && layer.Blocks.Length > 0 ? PreOrder(layer, preChain, s.ToolOrder) : null;
                int[] order = OrderOf(layer, next, real, fresh ? null : orderChain, s.ToolOrder, issues, pre);
                if (pre is not null)
                {
                    preChain = NextPreChain(layer, pre, order, real);
                }

                order = SlotComponentOrder(order, layer);
                // 逐件时上一层有槽位子层组：照原版不旋转到在用耗材，子层按分量次序自下而上打〔Lix GCode.cpp：只在当前耗材在层耗材表中时旋转〕。
                bool keepSlotOrder = output.IsFlattened && slotCurrent && !fresh;
                (order, orderChain) = fresh || keepSlotOrder
                    ? (order, order.Length > 0 ? layer.Blocks[order[^1]].Filament : orderChain)
                    : RotateToCurrent(order, layer.Blocks, nominalStart, orderChain);
                slotCurrent = output.IsFlattened && layer.SlotGroups is { Count: > 0 };
                orderChain = gap ? gapChain : orderChain;
                reordered[j] = layer.WithBlockOrder(order);
                // 筏下补出的塔层原版在排序之后才插入，改派表不含它，不核对。
                if (!gap)
                {
                    CheckFlushOrder(layer, reordered[j], j);
                }
                if (dropReserved)
                {
                    reordered[j] = reordered[j].WithoutReservedBlocks();
                }

                reordered[j] = reordered[j].WithLocalZPhases(phases);
                ReadOnlySpan<ToolBlock> blocks = reordered[j].Blocks;
                for (int b = 0; b < blocks.Length; b++)
                {
                    FilamentId to = blocks[b].Filament;
                    usedSet[to.Value] = true;
                    if (current is FilamentId from && from != to)
                    {
                        ToolId? fromTool = lastTool[from.Value];
                        ToolId toTool = blocks[b].Tool;
                        bool firstUse = !used[to.Value];
                        long retractOut = s.Filament(from).RetractLengthToolchangeNm;
                        long restoreIn = 0;
                        long retractedIn = 0;
                        if (!firstUse && retractAccum.TryGetValue(to.Value, out long acc))
                        {
                            retractedIn = acc;

                            // 第 17 步恢复量 = 累计回抽 + 换入耗材的普通 retract_restart_extra（照原版）：换入之后、恢复之前总有一次回抽调用（2.4.1 / Lix 塔的 Force restore
                            // layer Z 之前的 retract()、
                            // 2.5.2 进塔空驶的 retract()），Extruder::retract 不论是否真回抽都把 m_restart_extra 改写成普通值，实测四色件 5 → 5.3。
                            // 负的 restart_extra 原版写成负 E（再回抽）；本实现不写负恢复，恢复量截到 0（已知差异）。
                            restoreIn = Math.Max(0, checked(acc + s.Filament(to).RetractRestartExtraNm));
                        }

                        // 回抽累计按耗材（照原版：每个耗材一个挤出机状态〔Snapmaker Orca 2.4.1 GCodeWriter m_extruder 按耗材号〕）：换出时置为 R_out；换入写出第 17 步后清零。
                        // 映射一一对应时与按物理头相同；所用耗材多于头数、两个耗材共用一头时照原版各记各的（D-CFG-003 0.5 第 9 节）。
                        if (fromTool is not null)
                        {
                            retractAccum[from.Value] = retractOut;
                        }

                        retractAccum[to.Value] = 0;
                        (double vw, double vu) = PurgeVolumes(s, from, to);
                        drafts.Add(new EventDraft
                        {
                            Index = drafts.Count,
                            Layer = j,
                            OutputLayer = real,
                            ZNm = layer.ZNm,
                            From = from,
                            To = to,
                            FromTool = fromTool,
                            ToTool = toTool,
                            BeforeBlock = b,
                            WipeMm3 = vw,
                            UnloadMm3 = vu,
                            WipeNm3 = VolumeNm3(vw),
                            UnloadNm3 = VolumeNm3(vu),
                            FirstUse = firstUse,
                            RetractOutNm = retractOut,
                            RestoreInNm = restoreIn,
                            RetractedInNm = retractedIn,
                        });
                        eventsByLayer[j].Add(drafts.Count - 1);
                        if (firstUse)
                        {
                            used[to.Value] = true;
                            firstUseOrder.Add(to);
                        }
                    }

                    lastTool[to.Value] = blocks[b].Tool;
                    current = to;
                }
            }

            bool towerSoFar = s.EnablePrimeTower && (drafts.Count > 0 || (s.WrappingForcesTower && s.WrappingTowerLayers > 0 && initial is not null));
            // 只用一个耗材时不预挤（已知差异：原版单耗材缠绕检测塔仍会预挤一块）。
            if (pass == 0 && s.Priming && towerSoFar && PrimeOrder(usedSet, initial!.Value) is { Length: >= 2 } primeOrder)
            {
                primeTools = primeOrder;
                primeHeads = (ToolId?[])lastTool.Clone();
                issues.RemoveRange(issuesBefore, issues.Count - issuesBefore);   // 第二遍重出本遍的排序消息
                continue;
            }

            break;
        }

        for (int j = 0; j < reordered.Length; j++)
        {
            // 物体 brim 改放到按终值块序第一次来访该实例的块（照原版）；不改块序与耗材，换刀事件不受影响。逐件时每个实例的首层各做一次。
            if (output[j].Index == 0)
            {
                reordered[j] = reordered[j].WithBrimAtFirstVisit();
                CheckBrimFirstVisit(reordered[j]);
            }
        }

        if (anyLocalZ)
        {
            // 有 Local-Z 子层换刀时不合并稀疏塔层〔Lix 3bd21e04 WipeTower2.cpp plan_has_local_z〕。
            s = s with { SparseLayersCombined = false };
        }

        TemperatureRequirement[] temps = Temperatures(drafts, s);

        // ---- 第二遍 ----
        // 缠绕检测〔Lix Print.cpp；ToolOrdering.cpp〕：禁区多于 2 点时没有换刀也出塔；前 wrapping_detection_layers 个不可免塔片的层都有塔片，塔顶取它与末次换刀层的较高者。
        // 筏层一律有塔片：没有换刀也出塔（RaftForcesTower）。
        bool raftTower = s.RaftForcesTower && initial is not null;
        // 官方 2.4.1 生成器：全塔没有一次换刀时各计划层深都 < w，generate_new 整层跳过，塔一行不出；筏层与缠绕检测强制的塔（Lix 出首层塔料）在这一支照官方不出塔。type1 塔不受开关影响。
        bool degenerate241 = s.TowerGenerator == TowerGenerator.Official241 && !s.Type1 && drafts.Count == 0;
        bool hasTower = s.EnablePrimeTower && !degenerate241 && (drafts.Count > 0 || (s.WrappingForcesTower && s.WrappingTowerLayers > 0 && initial is not null) || raftTower);
        if (!hasTower && s.DockPrime)
        {
            PlanDockPrime(drafts, s);
        }

        int lastChangeLayer = drafts.Count > 0 ? drafts[^1].Layer : -1;
        int l0 = lastChangeLayer;
        if (hasTower && s.WrappingTowerLayers > 0)
        {
            l0 = Math.Max(l0, WrappingTowerTop(output, s.WrappingTowerLayers, s.TowerThin?.EmptyTopsNm ?? []));
        }

        if (hasTower && raftTower)
        {
            l0 = Math.Max(l0, 0); // 塔顶至少为首层（原版只在首层出塔料，见 RaftForcesTower）
        }
        bool[]? slabs = hasTower ? TowerSlabs(output, l0, s.TowerThin?.EmptyTopsNm ?? []) : null;
        if (slabs is not null && s.TowerThin is TowerThinning thin)
        {
            ThinTowerSlabs(slabs, output, drafts, thin);
        }

        // 塔跳过稀疏层〔Lix GCode.cpp〕：首层以外没有换刀的塔层不打；塔规划仍按全部塔片层（baseSlabs）做，尺寸、方向与收尾状态照原版逐层推进。
        bool[]? baseSlabs = slabs;
        bool[]? combinedAwayLayers = null;   // 稀疏层合并并掉的塔层（按输出层）
        bool[]? s4Skipped = null;   // S4 跳过的塔片层：补量不扣、不补，P8 不判跨这些层的来访；离网格层与塔稀疏化缺的层不在其中
        if (slabs is not null && s.SparseLayersSkipped)
        {
            baseSlabs = (bool[])slabs.Clone();
            s4Skipped = s.S4Requested ? new bool[slabs.Length] : null;
            for (int j = 1; j < slabs.Length; j++)
            {
                slabs[j] &= eventsByLayer[j].Count > 0;
                if (s4Skipped is not null)
                {
                    s4Skipped[j] = baseSlabs[j] && !slabs[j];
                }
            }
        }
        else if (slabs is not null && s.SparseLayersCombined)
        {
            // 稀疏层合并〔Lix WipeTower2.cpp〕：并掉的塔片层不写塔段；塔规划仍按全部塔片层，在 BuildTower 里用同一规则把片厚并到每段的末层。
            baseSlabs = (bool[])slabs.Clone();
            List<int> slabLayers = SlabLayers(slabs, l0);
            long[] thickness = SlabThickness(output, slabLayers);
            bool[] away = CombineSparseTowerLayers(thickness, slabLayers, eventsByLayer, drafts, initial!.Value, s);
            combinedAwayLayers = new bool[slabs.Length];
            for (int t = 0; t < away.Length; t++)
            {
                slabs[slabLayers[t]] &= !away[t];
                combinedAwayLayers[slabLayers[t]] = away[t];
            }
        }

        // S14 分道塔（u1tco_lane_tower = 1）：计划可用时代替经典塔，否则照原版退回经典塔〔Core LaneIntegration.cpp make_lane_tower〕。
        // 离网格无塔片层上的换刀照 Core 不计入分道输入，原地换刀、不冲刷〔Core LaneEvents.cpp〕。
        Lane.LaneTowerPlan? lane = null;
        // 分道塔状态的停用原因（tco.lane_plan/1 的 emitted）：开关关闭为 switch_off；全部换刀都在离网格无塔片层上时记 off_grid_layers；
        // 缠绕检测要求的塔层高过末次换刀层时分道计划不含这些层，退回经典塔，原因记 wrapping_layers。无塔时为 null。
        bool wrappingAboveChanges = l0 > lastChangeLayer;
        string? laneOff = !hasTower ? null : s.Lane is null ? "switch_off" : wrappingAboveChanges ? "wrapping_layers" : "off_grid_layers";
        if (hasTower && s.Lane is not null && !wrappingAboveChanges && slabs is not null && drafts.Count > 0)
        {
            var laneEvents = new List<Lane.LaneEventInput>(drafts.Count);
            foreach (EventDraft d in drafts)
            {
                // 与下面事件的 OffGridSupportSwitch 同一判定（该层不是纯支撑层时那里判内部错误）。
                laneEvents.Add(new Lane.LaneEventInput(d.Layer, d.ZNm, d.From, d.To, d.WipeMm3, d.UnloadMm3, OffGrid: !d.Prime && !slabs[d.Layer]));
            }

            // 分道塔不做补量试算退回经典塔：照 Core 出分道塔（红线按原版标准）〔Core LaneIntegration.cpp make_lane_tower 无此判定〕。
            lane = Lane.LaneTowerBuilder.TryBuild(laneEvents, output, objects, s, initial!.Value, out laneOff, reordered); // 排好的层（含 Local-Z 子层块）：近区按实际挤出
        }

        if (lane is null)
        {
            EnsureRetractAdvance(drafts, reordered, s, hasTower, issues, slabs);
        }

        CheckDockPrimeLength(drafts, issues);
        CheckTopToolchangeZ(drafts, s, issues);
        int lastSlab = slabs is null ? -1 : Array.LastIndexOf(slabs, true);
        if (wtfTowerTop >= 0 && baseSlabs is not null && Array.IndexOf(baseSlabs, false) is int noSlab and >= 0)
        {
            // 指定塔耗材 + 离网格无塔片层：原版只在有塔片的层插入 w〔Lix ToolOrdering.cpp〕，
            // 我方的插入（与 P7 改派表共用）先于塔片判定，未建模，判回退（R1）。
            throw PipelineFailureException.Unsupported(ToolchangePlanStage.UnsupportedErrorCode,
                [SupportReason.Of("dynamic", "wipe_tower_filament", FormattableString.Invariant($"off_grid_support_layer {noSlab + 1}"), "WIPE_TOWER_FILAMENT.off_grid")]);
        }

        if (wtfTowerTop >= 0 && lastChangeLayer > wtfTowerTop)
        {
            // 塔顶之上不得有换刀（安全项）：插入 w 后末位与上一层不接续时会在无塔层换刀，原版照做，我方判回退（R1）。
            throw PipelineFailureException.Unsupported(ToolchangePlanStage.UnsupportedErrorCode,
                [SupportReason.Of("dynamic", "wipe_tower_filament", FormattableString.Invariant($"layer {lastChangeLayer + 1}"), "WIPE_TOWER_FILAMENT.above_top")]);
        }

        var servesList = new List<FilamentId>();
        for (int f = 0; f < FilamentId.MaxCount; f++)
        {
            if (usedSet[f])
            {
                servesList.Add(new FilamentId(f));
            }
        }

        TowerPlan? tower = null;
        FinalCpBlock? finalCp = null;
        RectNm lastInner;
        TowerActual? towerActual = null;
        if (hasTower && lane is null && !s.Type1 && s.UnifiedWallFilament && s.TowerGenerator == TowerGenerator.Official241 && baseSlabs is not null)
        {
            // 塔墙全塔统一耗材（D-TCO-041 B）：按全部塔片层求一次，塔层与收尾段位置（ClosureAfter，含下面的 Steps）都用它。
            s = s with { GlobalWallFilament = GlobalWallFilament241(eventsByLayer, drafts, SlabLayers(baseSlabs, lastSlab), s) };
        }

        if (hasTower && lane is null && !s.Type1)
        {
            tower = BuildTower(reordered, output, drafts, eventsByLayer, baseSlabs!, lastSlab, servesList.ToArray(), initial!.Value, objects, s, issues, out lastInner, out towerActual, slabs);
            if (tower is null)
            {
                return new ToolchangePlanResult(null, issues.ToArray());
            }

            if (s4Skipped is not null)
            {
                for (int j = 0; j < s4Skipped.Length; j++)
                {
                    s4Skipped[j] &= !slabs![j]; // 保留层（整塔回退时全部）已并入 slabs
                }
            }

            if (lastSlab == layers.Count - 1)
            {
                finalCp = FinalCp(tower, lastInner, current!.Value, s, tower.Layers.Length - 1);
            }
        }
        else if (drafts.Count > 0 && !(hasTower && s.Type1))
        {
            WarnReturnWithoutTower(drafts, issues);
        }

        var planned = new PlannedLayer[layers.Count];
        for (int j = 0; j < layers.Count; j++)
        {
            // 分道塔：只有输出层 0 有塔步骤（首层底座），在第一次换刀之前、无换刀时在层首〔Core LaneIntegration.cpp lane_tool_change：先打非换刀项〕。
            planned[j] = new PlannedLayer(reordered[j], lane is not null
                ? Steps(reordered[j], eventsByLayer[j], drafts, j == 0, -1)
                : Steps(reordered[j], eventsByLayer[j], drafts, slabs is not null && j <= lastSlab && slabs[j], ClosureAfter(eventsByLayer[j], drafts, s, reordered[j])));
        }

        var events = new ToolchangeEvent[drafts.Count];
        for (int i = 0; i < events.Length; i++)
        {
            EventDraft d = drafts[i];
            // 去处：无塔时首次换入由模板料架起挤（dock），写 S6 的换入同为 dock，其余 none（W-TC-005）。
            // 有塔而本层无塔片（离网格纯支撑层）：照原版走普通换刀、不冲刷（窄口，只许换到本层支撑耗材）。
            bool offGrid = !d.Prime && slabs is not null && !slabs[d.Layer];
            if (offGrid && output[d.Layer].Units.Length != 0)
            {
                throw new InvalidOperationException(FormattableString.Invariant($"tool change without a tower slab on output layer {d.Layer + 1}, which is not a support-only layer (ADR-048 addendum A.3 item 4)"));
            }

            PurgeDest dest = d.Prime ? PurgeDest.Prime : hasTower && !offGrid ? PurgeDest.Tower : d.FirstUse || d.DockPrimeNm is not null ? PurgeDest.Dock : PurgeDest.None;
            bool inTower = dest == PurgeDest.Tower;
            events[i] = new ToolchangeEvent(
                i + 1, d.Layer, d.ZNm, d.From, d.To, d.FromTool, d.ToTool, d.BeforeBlock,
                inTower ? 0 : null, !inTower || lane is not null ? null : d.Band, !inTower || lane is not null ? null : d.BandStart, dest,
                d.WipeNm3, d.UnloadNm3, d.FirstUse, d.RetractOutNm, d.RestoreInNm)
            {
                DockPrimeNm = d.DockPrimeNm, DockPrimeLines = d.DockPrimeLines, DockRetractNm = d.DockRetractNm, OffGridSupportSwitch = offGrid, NoTopUp = d.NoTopUp,
                RestartExtraNm = d.RestoreInNm - d.RetractedInNm,
            };
        }

        // 起打前预挤：只在出塔时；首层从末块终点出发〔Lix GCode.cpp set_last_pos(end_pos)〕。
        PrimingPlan? priming = primeTools is not null ? BuildPriming(primeTools, drafts, output, s, objects.Translation) : null;
        if (priming is not null && PrimingOverlaps(priming, reordered, tower, objects.Translation))
        {
            issues.Add(new TcIssue(TcCodes.WTc020, TcIssueLevel.Warning, Messages.MessageTable.Text("W-TC-020")));
        }
        Geo.Point2 startPos = objects.Translation.ToInternal(default(Geo.Point2));
        if (priming is not null && PrimingEnd(priming) is Geo.Point2 pe)
        {
            startPos = pe;
        }

        TowerPlan? towerPlan = tower;
        Func<int, Geo.Point2?> eventExit = e => lane is not null ? (lane.Visits[e].InTower ? objects.Translation.ToInternal(lane.ToBed(lane.Visits[e].End)) : null)
                : events[e].Band is int band && towerPlan?.LayerFor(drafts[e].Layer) is TowerLayer bl && band < bl.Bands.Length
                // 官方 2.4.1 一支：冲刷后有块填充时写出终点是填充的末点（merge_tcr 的 end_pos）。
                ? (towerPlan.Official241 ? Paths.BlockStartReplan.LastPoint(bl.Bands[band].PostWipeFill) : null)
                    ?? Paths.BlockStartReplan.LastPoint(bl.Bands[band].Wipe) ?? Paths.BlockStartReplan.LastPoint(bl.Bands[band].Unload)
                : null;
        Func<int, Geo.Point2?> closureExit = j => lane is not null ? (j == 0 ? objects.Translation.ToInternal(lane.ToBed(lane.Base.End)) : null)
                : towerPlan?.LayerFor(j) is TowerLayer tl
                // 官方 2.4.1 一支：块填充并在收尾段之后时写出终点是最后一段填充的末点。
                ? (tl.FillsAfterWall241 ? Paths.BlockStartReplan.LastPoint(tl.SparseGrid) : null)
                    ?? Paths.BlockStartReplan.LastPoint(tl.Brim) ?? Paths.BlockStartReplan.LastPoint(tl.Walls) ?? Paths.BlockStartReplan.LastPoint(tl.SparseGrid)
                : null;
        bool startDefined = priming is not null; // 初始换刀之后位置未定义；预挤之后已定义
        Func<ToolBlock, Geo.Point2?> layerWipe = b => LayerChangeWipeEnd(b, s.Filaments);
        Paths.BlockStartReplan.Apply(planned, startPos, eventExit, closureExit, System.Threading.CancellationToken.None, startDefined, layerChangeWipe: layerWipe);

        // 预挤时初始耗材为预挤次序的第一个（原版 first_extruder）。
        FilamentId? initFilament = primeTools is not null ? primeTools[0] : initial;
        ToolId initTool = primeTools is not null ? primeHeads![primeTools[0].Value]!.Value : initialTool;
        InitialToolchange? init = initFilament is FilamentId fi
            // 多耗材形式照原版按"用到的最大耗材号 > 0"判定：只用一个非 0 号耗材的任务也走换刀模板形式。
            ? new InitialToolchange(fi, initTool, firstUseOrder.Exists(f => f.Value > 0), PrintTemp(s, fi, 0), WritesRestore(s))
            : null;
        TowerInterfaceSettings? iface = lane is null ? s.TowerInterface : null;
        if (iface is not null)
        {
            temps = InterfaceWaits(temps, events, iface);
        }

        var plan = new ToolchangePlan(
            init, firstUseOrder.ToArray(), planned, events, tower is null ? [] : [tower], temps, finalCp)
        {
            Lane = lane, LaneOffReason = laneOff, S4SkippedLayers = lane is null ? s4Skipped : null, TowerInterface = iface, Priming = priming,
            CombinedAwayLayers = lane is null ? combinedAwayLayers : null,
            RedoBlockStarts = (layerSkirt, blockStart) => Paths.BlockStartReplan.Apply(
                planned, startPos, eventExit, closureExit, System.Threading.CancellationToken.None, startDefined, layerSkirt, blockStart, layerWipe),
        };
        ToolchangeInvariants.CheckSteps(plan, j => lane is not null ? j == 0 : slabs is not null && j <= lastSlab && slabs[j]);
        return new ToolchangePlanResult(plan, issues.ToArray()) { TowerActual = towerActual };
    }

    /// <summary>
    /// 块以其最后一条路径结束一层后的换层擦嘴终点（同写出器换层回抽：<c>retract_when_changing_layer</c>、擦嘴开、回抽长度 &gt; 0 时沿该路径擦 <c>wipe_distance</c>）；
    /// 不擦嘴时为 null〔Lix change_layer → retract → Wipe::wipe〕。外墙环收尾内移不计入。
    /// </summary>
    private static Geo.Point2? LayerChangeWipeEnd(ToolBlock b, IReadOnlyList<GCode.FilamentSettings> filaments)
    {
        GCode.FilamentSettings f = filaments[b.Filament.Value];
        if (!f.RetractWhenChangingLayer || !f.Wipe || f.RetractLengthNm <= 0)
        {
            return null;
        }

        for (int i = b.Segments.Length - 1; i >= 0; i--)
        {
            if (b.Segments[i].Paths.Length > 0)
            {
                var moves = new List<GCode.MotionRequest>();
                GCode.TravelPlanner.Wipe(b.Segments[i].Paths[^1], f, 1.0, f.RetractLengthNm, moves, xyOnly: true);
                GCode.MotionRequest last = moves.FindLast(m => m.Kind == GCode.MotionKind.WipeMove);
                return last.Kind == GCode.MotionKind.WipeMove ? new Geo.Point2(last.X, last.Y) : null;
            }
        }

        return null;
    }

    // ---- 第一遍 ----

    private static void CheckLayer(LayerToolpaths layer, OutputLayer ol, int j, bool flattened)
    {
        // 逐件扁平序列中第 j 项的层号不是 j：层号对表中该项，只对 Z。
        if ((!flattened && layer.OutputLayer != ol.Index) || layer.ZNm != ol.ZNm)
        {
            throw new ArgumentException(FormattableString.Invariant($"toolpath layer does not match the output layer plan (planned layer {j + 1})"));
        }

        foreach (ToolBlock b in layer.Blocks)
        {
            int paths = 0;
            foreach (PathSegment seg in b.Segments)
            {
                foreach (ExtrusionPath p in seg.Paths)
                {
                    if (p.Role == ExtrusionRole.PrimeTower)
                    {
                        throw new ArgumentException("P7 blocks must not contain prime tower paths");
                    }

                    paths++;
                }
            }

            if ((paths == 0) != b.Reserved)
            {
                throw new ArgumentException(b.Reserved ? "P7 reserved tool blocks must be empty" : "P7 tool blocks must not be empty");
            }
        }
    }

    /// <summary>
    /// 按终值块序，每个实例的物体 brim 片段必须在第一次来访该实例的块里、排在该实例全部片段之前；违反按内部错误处理（退出码 70）。
    /// </summary>
    internal static void CheckBrimFirstVisit(LayerToolpaths first)
    {
        var seen = new HashSet<ObjectRef>();
        foreach (ToolBlock b in first.Blocks)
        {
            if (b.LocalZ)
            {
                continue; // 子层路径不算来访（同 WithBrimAtFirstVisit）
            }

            foreach (PathSegment seg in b.Segments)
            {
                if (seg.Attribution is not ObjectRef a || (seg.Owner is not null && SupportOnly(seg)))
                {
                    continue;
                }

                if (seg.Owner is null && seen.Contains(a))
                {
                    throw new InvalidOperationException(
                        "P7t invariant violated: object brim is not in the first block visiting its instance (S-PATH-001 3.5b.1)");
                }

                seen.Add(a);
            }
        }
    }

    private static bool SupportOnly(PathSegment seg)
    {
        foreach (ExtrusionPath p in seg.Paths)
        {
            // 支撑熨烫（不来自区域的熨烫）算支撑，同 PathTypes 的归类。
            if (p.Role is not (ExtrusionRole.Support or ExtrusionRole.SupportInterface or ExtrusionRole.SupportTransition) && !(p.Role == ExtrusionRole.Ironing && p.Source is null))
            {
                return false;
            }
        }

        return seg.Paths.Length > 0;
    }

    /// <summary>初始工具：第一个非空层中逻辑号最小的耗材；该层为首层且有首层自定顺序时取其首位。返回（初始耗材，其头，第一个非空层下标；全空为 −1）。</summary>
    internal static (FilamentId? Initial, ToolId Tool, int FirstNonEmpty) Initial(IReadOnlyList<LayerToolpaths> layers, ToolOrderSettings o)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(o);
        for (int j = 0; j < layers.Count; j++)
        {
            ReadOnlySpan<ToolBlock> blocks = layers[j].Blocks;
            if (blocks.Length == 0)
            {
                continue;
            }

            ToolBlock min = blocks[0];
            for (int b = 1; b < blocks.Length; b++)
            {
                if (blocks[b].Filament < min.Filament)
                {
                    min = blocks[b];
                }
            }

            // 首层自定顺序：初始工具取首层顺序的首位（无自定时即最小号）。
            // 分组图案的层：首个工具取收集次序的首位（原版 first_extruder 取首个非空层排好后的首位）。
            if ((j == 0 || layers[j].PreserveOrder is not null) && CustomOrder(layers[j], j, o, null) is int[] firstOrder)
            {
                min = blocks[firstOrder[0]];
            }

            return (min.Filament, min.Tool, j);
        }

        return (null, default, -1);
    }

    /// <summary>
    /// 筏下补出的塔层（<see cref="OutputLayer.TowerGap"/>）要换入的块：其上第一个原有层按当前排序链与当前工具求得的首块〔Lix ToolOrdering.cpp〕；
    /// 其上没有有块的原有层时为 null（本层只出塔片）。
    /// </summary>
    private static ToolBlock? GapSeed(
        IReadOnlyList<LayerToolpaths> layers, OutputLayerPlan output, int j, FilamentId? chain, FilamentId? preChain, ToolOrderSettings o, FilamentId? current = null)
    {
        int k = j + 1;
        while (k < layers.Count && output[k].TowerGap)
        {
            k++;
        }

        if (k >= layers.Count || layers[k].Blocks.Length == 0)
        {
            return null;
        }

        int[] order = OrderOf(layers[k], k + 1 < layers.Count ? layers[k + 1] : null, k, chain, o, null, PreOrder(layers[k], preChain, o));
        (order, _) = RotateToCurrent(order, layers[k].Blocks, current, chain);
        return layers[k].Blocks[order[0]];
    }

    /// <summary>
    /// 槽位式混色的分量次序〔Lix ToolOrdering.cpp：冲刷排序之后 <c>enforce_mixed_component_order</c>〕：本层有子层组时，名义块序按各组分量次序拓扑调整（同级按冲刷排序的位置）；
    /// 没有子层组时原样返回。子层块另由 <see cref="LocalZSchedule"/> 排在名义块之前。
    /// </summary>
    private static int[] SlotComponentOrder(int[] order, LayerToolpaths layer)
    {
        if (layer.SlotGroups is not { Count: > 0 } groups)
        {
            return order;
        }

        ReadOnlySpan<ToolBlock> blocks = layer.Blocks;
        var filaments = new List<int>(order.Length);
        var blockOf = new Dictionary<int, int>();
        foreach (int k in order)
        {
            filaments.Add(blocks[k].Filament.Value);
            blockOf[blocks[k].Filament.Value] = k;
        }

        List<int> enforced = Mixed.MixedSlotPlanner.EnforceComponentOrder(filaments, groups);
        var result = new int[order.Length];
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = blockOf[enforced[i]];
        }

        return result;
    }

    internal static int[] OrderOf(LayerToolpaths layer, LayerToolpaths? next, int j, FilamentId? current, ToolOrderSettings o, List<TcIssue>? issues, int[]? pre = null)
    {
        if (o.LookaheadCut is { } cut && cut.Contains(j))
        {
            next = null; // 下一物体层是合层跳过的空细层（ToolOrderSettings.LookaheadCut）
        }

        int ins = j == 0 ? TowerInsertIndex(layer, o) : -1;
        if (ins < 0)
        {
            return CustomOrder(layer, j, o, issues)
                ?? (o.Type1SortMatrix is { } m && j >= 1 ? Type1LayerOrder(layer, next, current, m)
                : WithoutForecast(layer, next, j) ? NoForecastOrder(layer, current, o.GreedyKeepsStart, pre) : Lookahead(BlockOrder(layer, current), layer, next, current, j));
        }

        // 首层插入的擦拭塔指定耗材排在最后：原版先排好各层，再把塔耗材追加到缺它的层末尾后重排一次，重排不动首层〔Lix ToolOrdering.cpp insert_wipe_tower_extruder〕。
        // 其余块按不含它的层排，再把它追加在末位。
        ReadOnlySpan<ToolBlock> blocks = layer.Blocks;
        var rest = new ToolBlock[blocks.Length - 1];
        for (int k = 0, m = 0; k < blocks.Length; k++)
        {
            if (k != ins)
            {
                rest[m++] = blocks[k];
            }
        }

        LayerToolpaths without = layer.WithBlocks(rest);
        int[] order = CustomOrder(without, j, o, issues) ?? Lookahead(BlockOrder(without, current), without, next, current, j);
        var result = new int[blocks.Length];
        for (int k = 0; k < order.Length; k++)
        {
            result[k] = order[k] < ins ? order[k] : order[k] + 1;
        }

        result[^1] = ins;
        return result;
    }

    /// <summary>
    /// type1 塔的层内次序〔Lix ToolOrderUtils.cpp <c>get_extruders_order</c>〕：本层耗材升序、下一层耗材升序（没有下一层或前瞻截断时为空），起点为排序链末位，按真实冲刷矩阵求次序，再映射回块下标。
    /// </summary>
    internal static int[] Type1LayerOrder(LayerToolpaths layer, LayerToolpaths? next, FilamentId? current, float[][] matrix)
    {
        ReadOnlySpan<ToolBlock> blocks = layer.Blocks;
        var cur = new List<int>(blocks.Length);
        foreach (ToolBlock b in blocks)
        {
            cur.Add(b.Filament.Value);
        }

        StableSort.Sort(cur);
        var nxt = new List<int>();
        if (next is not null)
        {
            foreach (ToolBlock b in next.Blocks)
            {
                nxt.Add(b.Filament.Value);
            }

            StableSort.Sort(nxt);
        }

        int[] seq = Type1.Type1Order.Order(matrix, cur, nxt, current?.Value);
        var taken = new bool[blocks.Length];
        var result = new int[seq.Length];
        for (int k = 0; k < seq.Length; k++)
        {
            for (int b = 0; b < blocks.Length; b++)
            {
                if (!taken[b] && blocks[b].Filament.Value == seq[k])
                {
                    taken[b] = true;
                    result[k] = b;
                    break;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// 首层由擦拭塔指定耗材插入的块的下标，没有为 −1：P7t 补的空块（<see cref="ToolBlock.TowerInsert"/>），或 P7 改派后有了路径、但不在插入前层集合
    /// （<see cref="LayerToolpaths.FlushSet"/>）里的塔耗材块（原版冲刷改派在定序之后，塔耗材仍是追加进来的）。
    /// </summary>
    internal static int TowerInsertIndex(LayerToolpaths layer, ToolOrderSettings o)
    {
        ReadOnlySpan<ToolBlock> blocks = layer.Blocks;
        for (int k = 0; k < blocks.Length; k++)
        {
            if (blocks[k].TowerInsert
                || (o.TowerFilament is int w && blocks[k].Filament.Value == w && layer.FlushSet is IReadOnlySet<int> set && !set.Contains(w)))
            {
                return blocks.Length > 1 ? k : -1;
            }
        }

        return -1;
    }

    /// <summary>
    /// 只按各层耗材集合求层内顺序（P7 改派表用），与 <see cref="Plan"/> 用同一套函数。<paramref name="resolve"/> 在进入第 j 层时以当前耗材调用，
    /// 可返回替换该层的耗材集合（空层取"任意"）；返回 null 用原层。<paramref name="lastEventLayer"/> 为最后一次换刀所在层（无换刀为 −1），即塔层范围的上端。
    /// </summary>
    internal static FilamentId[][] LayerOrders(
        LayerToolpaths[] layers, ToolOrderSettings o, Func<int, FilamentId?, LayerToolpaths?> resolve, out int lastEventLayer) =>
        LayerOrders(layers, o, resolve, out lastEventLayer, out _);

    /// <summary>同上，另出各层旋转前的排序链次序 <paramref name="chains"/>（原版 <c>lt.extruders</c>；写出时才旋转到在用工具）。冲刷改派与"代打"按它取首末。</summary>
    internal static FilamentId[][] LayerOrders(
        LayerToolpaths[] layers, ToolOrderSettings o, Func<int, FilamentId?, LayerToolpaths?> resolve, out int lastEventLayer, out FilamentId[][] chains)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(o);
        ArgumentNullException.ThrowIfNull(resolve);
        FilamentId[][] orders = LayerOrdersOnce(layers, o, resolve, -1, out lastEventLayer, out chains);
        if (o.TowerFilament is int && lastEventLayer >= 0)
        {
            orders = LayerOrdersOnce(layers, o, resolve, lastEventLayer, out lastEventLayer, out chains);
        }

        return orders;
    }

    /// <summary>
    /// 层内顺序的两条链〔Lix reorder_extruders_for_minimum_flush_volume 按它自己的上一层末位排序；GCode.cpp 写出时把每层旋转到以实际在用的工具开头〕：
    /// <paramref name="order"/> 按排序链求得；本层含实际工具 <paramref name="actual"/> 时旋转到以它开头。返回旋转后的次序与新的排序链（旋转前的末位）。
    /// 两条链平时相同，插入塔耗材等情形下会分叉。
    /// </summary>
    internal static (int[] Order, FilamentId? Chain) RotateToCurrent(int[] order, ReadOnlySpan<ToolBlock> blocks, FilamentId? actual, FilamentId? chain)
    {
        if (order.Length == 0)
        {
            return (order, chain);
        }

        FilamentId nextChain = blocks[order[^1]].Filament;
        int at = -1;
        for (int k = 0; actual is FilamentId a && k < order.Length; k++)
        {
            if (blocks[order[k]].Filament == a)
            {
                at = k;
                break;
            }
        }

        if (at <= 0)
        {
            return (order, nextChain);
        }

        var rotated = new int[order.Length];
        for (int k = 0; k < order.Length; k++)
        {
            rotated[k] = order[(at + k) % order.Length];
        }

        return (rotated, nextChain);
    }

    /// <summary>擦拭塔指定耗材的空块：<paramref name="j"/> ≤ <paramref name="towerTop"/> 且本层没有 w 时补一个只换刀的空块；否则原样。</summary>
    internal static LayerToolpaths WithTowerFilament(LayerToolpaths layer, int j, int towerTop, ToolOrderSettings o) =>
        o.TowerFilament is int w && j <= towerTop ? layer.WithReservedBlock(new FilamentId(w), new ToolId(o.TowerFilamentHead), towerInsert: true) : layer;

    private static FilamentId[][] LayerOrdersOnce(
        LayerToolpaths[] layers, ToolOrderSettings o, Func<int, FilamentId?, LayerToolpaths?> resolve, int towerTop, out int lastEventLayer, out FilamentId[][] chains)
    {
        LayerToolpaths At(int k) => WithTowerFilament(layers[k], k, towerTop, o);

        (FilamentId? current, _, _) = Initial(layers, o);
        lastEventLayer = -1;
        var orders = new FilamentId[layers.Length][];
        chains = new FilamentId[layers.Length][];
        FilamentId? chain = current;   // 排序链（原版 ToolOrdering 自己的末位），见 RotateToCurrent
        FilamentId? preChain = current;
        for (int j = 0; j < layers.Length; j++)
        {
            LayerToolpaths layer = WithTowerFilament(resolve(j, current) ?? layers[j], j, towerTop, o);
            int[]? pre = layer.Blocks.Length > 0 ? PreOrder(layer, preChain, o) : null;
            int[] order = OrderOf(layer, j + 1 < layers.Length ? At(j + 1) : null, j, chain, o, null, pre);
            if (pre is not null)
            {
                preChain = NextPreChain(layer, pre, order, j);
            }

            ReadOnlySpan<ToolBlock> blocks = layer.Blocks;
            chains[j] = new FilamentId[order.Length];
            for (int b = 0; b < order.Length; b++)
            {
                chains[j][b] = blocks[order[b]].Filament;
            }

            (order, chain) = RotateToCurrent(order, blocks, current, chain);
            orders[j] = new FilamentId[order.Length];
            for (int b = 0; b < order.Length; b++)
            {
                FilamentId to = blocks[order[b]].Filament;
                orders[j][b] = to;
                if (current is FilamentId from && from != to)
                {
                    lastEventLayer = j;
                }

                current = to;
            }
        }

        return orders;
    }

    /// <summary>P7 改派表的层内顺序须与本处按块重算的一致，否则内部错误。</summary>
    private static IReadOnlyList<LayerToolpaths> PreInsertion(IReadOnlyList<LayerToolpaths> layers)
    {
        LayerToolpaths[]? result = null;
        for (int j = 0; j < layers.Count; j++)
        {
            LayerToolpaths pre = layers[j].PreInsertion();
            if (!ReferenceEquals(pre, layers[j]))
            {
                result ??= [.. layers];
                result[j] = pre;
            }
        }

        return result ?? layers;
    }

    private static void CheckFlushOrder(LayerToolpaths layer, LayerToolpaths reordered, int j)
    {
        if (layer.FlushOrder is not IReadOnlyList<FilamentId> expected)
        {
            return;
        }

        ReadOnlySpan<ToolBlock> blocks = reordered.Blocks;
        bool same = expected.Count == blocks.Length;
        for (int b = 0; same && b < blocks.Length; b++)
        {
            same = expected[b] == blocks[b].Filament;
        }

        if (!same)
        {
            throw new InvalidOperationException(FormattableString.Invariant(
                $"P7t invariant violated: tool order of output layer {j + 1} differs from the P7 flush override table (D-MC-001 5h)"));
        }
    }

    /// <summary>c ∈ U_j 时 c 排第一，其余按逻辑耗材号升序；否则全部升序。返回原块下标的排列。</summary>
    /// <summary>原版只在本层与下一层的耗材都不多于此数时前瞻〔Lix ToolOrderUtils.cpp〕。</summary>
    internal const int MaxForecastFilaments = 5;

    /// <summary>原版不前瞻时，本层耗材不多于此数用状态压缩 DP，否则用贪心〔Lix ToolOrderUtils.cpp〕。</summary>
    internal const int MaxDpFilaments = 20;

    /// <summary>第 2 个输出层起本层或下一层的耗材多于 5 个：原版不前瞻〔Lix ToolOrderUtils.cpp〕。首层原版取已定的首层顺序，不在此列。</summary>
    internal static bool WithoutForecast(LayerToolpaths layer, LayerToolpaths? next, int j) =>
        j >= 1 && layer.Blocks.Length >= 2 && (layer.Blocks.Length > MaxForecastFilaments || (next is not null && next.Blocks.Length > MaxForecastFilaments));

    /// <summary>
    /// 不前瞻时的层内顺序。U1（type2 塔）排序用的冲刷矩阵各项都是 <c>prime_volume</c>，各排列冲刷量相同，结果只由原版的并列取法定。
    /// A 为本层耗材的预排次序（<paramref name="pre"/>，见 <see cref="PreOrder"/>；省略时为升序）〔Lix ToolOrdering.cpp；ToolOrderUtils.cpp〕。
    /// DP（≤ 20 个）〔solve_extruder_order〕：c ∈ A 时把 c 与 A[0] 对换，结果 A[0]、A[n−1]、A[n−2] … A[1]；c ∉ A 时为 A 倒序；无 c 时为 A[0]、A[n−1] … A[1]。
    /// 贪心（&gt; 20 个）〔solve_extruder_order_with_greedy〕：冲刷量相等时只有"等于上一耗材"能替换：矩阵项为整数（<paramref name="greedyKeepsStart"/>）且 c ∈ A 时 c 在前、其余按 A 的次序，否则为 A。
    /// </summary>
    internal static int[] NoForecastOrder(LayerToolpaths layer, FilamentId? current, bool greedyKeepsStart = true, int[]? pre = null)
    {
        ReadOnlySpan<ToolBlock> blocks = layer.Blocks;
        int[] a = pre is null ? Ascending(blocks) : (int[])pre.Clone();
        if (a.Length != blocks.Length)
        {
            throw new InvalidOperationException("pre-order must list every block of the layer once (D-SKL-001 6.2)");
        }

        int at = 0;
        if (current is FilamentId c)
        {
            at = -1;
            for (int k = 0; k < a.Length && at < 0; k++)
            {
                at = blocks[a[k]].Filament == c ? k : -1;
            }
        }

        if (a.Length > MaxDpFilaments)
        {
            if (!greedyKeepsStart || at <= 0)
            {
                return a;
            }

            var g = new int[a.Length];
            g[0] = a[at];
            for (int k = 0, m = 1; k < a.Length; k++)
            {
                if (k != at)
                {
                    g[m++] = a[k];
                }
            }

            return g;
        }

        if (at < 0)
        {
            Array.Reverse(a); // c 不在本层：A 倒序
            return a;
        }

        (a[0], a[at]) = (a[at], a[0]);
        var r = new int[a.Length];
        r[0] = a[0];
        for (int k = 1; k < a.Length; k++)
        {
            r[k] = a[a.Length - k];
        }

        return r;
    }

    /// <summary>本层块下标按逻辑耗材号升序（稳定）。</summary>
    private static int[] Ascending(ReadOnlySpan<ToolBlock> blocks)
    {
        var a = new int[blocks.Length];
        var keys = new FilamentId[blocks.Length];
        for (int i = 0; i < a.Length; i++)
        {
            a[i] = i;
            keys[i] = blocks[i].Filament;
        }

        StableSort.Sort(a, Comparer<int>.Create((x, y) => keys[x].CompareTo(keys[y])));
        return a;
    }

    /// <summary>
    /// 本层的预排次序 P〔Lix ToolOrdering.cpp handle_dontcare_extruder〕：本层耗材升序；预排链 <paramref name="pre"/> 在其中且下标 ≥ 1 时把它挪到最前，其余次序不变；
    /// <c>toolchange_ordering</c> = cyclic 时不挪。混色保序层取本层收集次序、不挪。
    /// </summary>
    internal static int[] PreOrder(LayerToolpaths layer, FilamentId? pre, ToolOrderSettings o)
    {
        ReadOnlySpan<ToolBlock> blocks = layer.Blocks;
        if (layer.PreserveOrder is { } preserved)
        {
            return PreservedOrder(blocks, preserved);
        }

        int[] a = Ascending(blocks);
        if (o.Cyclic || pre is not FilamentId c)
        {
            return a;
        }

        int at = -1;
        for (int k = 1; k < a.Length; k++)
        {
            if (blocks[a[k]].Filament == c)
            {
                at = k;
                break;
            }
        }

        if (at >= 1)
        {
            int moved = a[at];
            Array.Copy(a, 0, a, 1, at);
            a[0] = moved;
        }

        return a;
    }

    /// <summary>
    /// 本层之后的预排链：混色保序层与其余层取 P 的末位；第 1 层（物体层号 0，非保序）取首层顺序的末位（即 <paramref name="firstLayerOrder"/>）
    /// 〔Lix ToolOrdering.cpp：首层再按易溶耗材与 first_layer_print_sequence 调整，之后 last_extruder_id = 调整后的末位〕。
    /// </summary>
    internal static FilamentId NextPreChain(LayerToolpaths layer, int[] pre, int[] firstLayerOrder, int j) =>
        layer.Blocks[j == 0 && layer.PreserveOrder is null && firstLayerOrder.Length > 0 ? firstLayerOrder[^1] : pre[^1]].Filament;

    internal static int[] BlockOrder(LayerToolpaths layer, FilamentId? current)
    {
        ReadOnlySpan<ToolBlock> blocks = layer.Blocks;
        var idx = new int[blocks.Length];
        for (int i = 0; i < idx.Length; i++)
        {
            idx[i] = i;
        }

        FilamentId[] keys = new FilamentId[blocks.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            keys[i] = blocks[i].Filament;
        }

        StableSort.Sort(idx, Comparer<int>.Create((a, b) =>
        {
            bool ca = current is FilamentId c && keys[a] == c;
            bool cb = current is FilamentId c2 && keys[b] == c2;
            return ca != cb ? (ca ? -1 : 1) : keys[a].CompareTo(keys[b]);
        }));
        return idx;
    }

    /// <summary>
    /// 自定层顺序〔Lix ToolOrdering、ToolOrderUtils〕；无自定时返回 null。首层：升序，<c>first_layer_print_sequence</c> 元素数 ≥ 首层耗材数时按其位置稳定重排（未列出者在后），
    /// 循环且 <c>toolchange_cyclic_first_layer</c> 时改循环顺序。其余层：落在某自定组（取最后一组）时按组序列，否则循环时按循环顺序。
    /// <paramref name="issues"/> 为 null 时不记（求初始工具用）。
    /// </summary>
    internal static int[]? CustomOrder(LayerToolpaths layer, int j, ToolOrderSettings o, List<TcIssue>? issues)
    {
        ReadOnlySpan<ToolBlock> blocks = layer.Blocks;
        if (blocks.Length == 0)
        {
            return null;
        }

        if (layer.PreserveOrder is { } preserved)
        {
            return PreservedOrder(blocks, preserved);
        }

        var fil = new int[blocks.Length];
        var idx = new int[blocks.Length];
        for (int i = 0; i < idx.Length; i++)
        {
            idx[i] = i;
            fil[i] = blocks[i].Filament.Value;
        }

        int[] Ascending()
        {
            var a = (int[])idx.Clone();
            StableSort.Sort(a, Comparer<int>.Create((x, y) => fil[x].CompareTo(fil[y])));
            return a;
        }

        int[] ByRank(int[] baseOrder, int[] seq)
        {
            var a = (int[])baseOrder.Clone();
            StableSort.Sort(a, Comparer<int>.Create((x, y) => Rank(seq, fil[x]).CompareTo(Rank(seq, fil[y]))));
            return a;
        }

        if (j == 0)
        {
            bool byFirst = o.FirstLayer.Length >= blocks.Length && Array.Exists(o.FirstLayer, v => v >= 0);
            bool byCyclic = o.Cyclic && o.CyclicFirstLayer;
            if (!byFirst && !byCyclic)
            {
                return null;
            }

            int[] first = Ascending();
            if (byFirst)
            {
                first = ByRank(first, o.FirstLayer);
            }

            return byCyclic ? ByRank(Ascending(), o.CyclicOrder) : first;
        }

        for (int g = o.Groups.Length - 1; g >= 0; g--)
        {
            ToolOrderGroup grp = o.Groups[g];
            if (j + 1 < grp.FromLayer || j + 1 > grp.ToLayer)
            {
                continue;
            }

            // TOOLCHANGE_CUSTOM_SEQUENCE_INCOMPLETE 不再判不支持：漏列的耗材按 Rank 排在本层最后（已知差异：原版把漏列耗材从
            // 该层的顺序中丢掉、其挤出不打〔Lix ToolOrderUtils.cpp、ToolOrdering.cpp〕；我方不丢材料）。
            return ByRank(idx, grp.Filaments);
        }

        return o.Cyclic ? ByRank(Ascending(), o.CyclicOrder) : null;
    }

    /// <summary>
    /// 按墙圈分组的手动图案的层〔Lix get_custom_seq 对 <c>preserve_extruder_order</c> 的层直接取收集次序，不重排、不旋转〕：块按 <see cref="LayerToolpaths.PreserveOrder"/> 排，
    /// 不在其中的块（塔指定耗材的插入块等，原版追加在末尾）按耗材号升序排在后面。
    /// </summary>
    private static int[] PreservedOrder(ReadOnlySpan<ToolBlock> blocks, IReadOnlyList<FilamentId> preserved)
    {
        var idx = new int[blocks.Length];
        var rank = new int[blocks.Length];
        var fil = new int[blocks.Length];
        for (int i = 0; i < idx.Length; i++)
        {
            idx[i] = i;
            fil[i] = blocks[i].Filament.Value;
            int r = -1;
            for (int k = 0; k < preserved.Count; k++)
            {
                if (preserved[k] == blocks[i].Filament)
                {
                    r = k;
                    break;
                }
            }

            rank[i] = r < 0 ? preserved.Count : r;
        }

        StableSort.Sort(idx, Comparer<int>.Create((x, y) => rank[x] != rank[y] ? rank[x].CompareTo(rank[y]) : fil[x].CompareTo(fil[y])));
        return idx;
    }

    private static int Rank(int[] seq, int f)
    {
        int r = Array.IndexOf(seq, f);
        return r < 0 ? seq.Length : r;
    }

    /// <summary>前瞻〔Lix〕：第 2 个输出层起（j ≥ 1），下一输出层非空时，I = U_j ∩ U_{j+1}（c ∈ U_j 时去掉 c）；o 的末位不在 U_{j+1} 中且 I 非空时，把 max(I) 移到末位，其余次序不变。</summary>
    internal static int[] Lookahead(int[] order, LayerToolpaths layer, LayerToolpaths? next, FilamentId? current, int j)
    {
        if (j < 1 || next is null || next.Blocks.Length == 0 || order.Length < 2)
        {
            return order;
        }

        var nextSet = new bool[FilamentId.MaxCount];
        foreach (ToolBlock b in next.Blocks)
        {
            nextSet[b.Filament.Value] = true;
        }

        ReadOnlySpan<ToolBlock> blocks = layer.Blocks;
        if (TieCurrentLast(order, blocks, nextSet, current) is int[] tie)
        {
            return tie;
        }

        if (nextSet[blocks[order[^1]].Filament.Value])
        {
            return order;
        }

        int best = -1;
        for (int k = 0; k < order.Length; k++)
        {
            FilamentId f = blocks[order[k]].Filament;
            if (nextSet[f.Value] && f != current && (best < 0 || f > blocks[order[best]].Filament))
            {
                best = k;
            }
        }

        if (best < 0)
        {
            return order;
        }

        var r = new int[order.Length];
        int w = 0;
        for (int k = 0; k < order.Length; k++)
        {
            if (k != best)
            {
                r[w++] = order[k];
            }
        }

        r[w] = order[best];
        return r;
    }

    /// <summary>
    /// 前瞻的并列情形〔Lix solve_extruder_order_with_forcast〕：冲刷矩阵均匀时各排列冲刷量相同，按"本层 + 下一层"的换刀次数取最少，并列取耗材号字典序最小的排列。
    /// c ∈ U_j、U_j ∩ U_{j+1} = {c} 且 U_j 另有比 c 小的耗材时，"c 先打"与"c 末打"次数相同，原版取后者（其余升序、c 在末位）。
    /// 排序链因此与实际在用工具分叉，由 <see cref="RotateToCurrent"/> 照原版写出时的旋转还原打印次序。其余情形返回 null。
    /// </summary>
    private static int[]? TieCurrentLast(int[] order, ReadOnlySpan<ToolBlock> blocks, bool[] nextSet, FilamentId? current)
    {
        if (current is not FilamentId c || !nextSet[c.Value])
        {
            return null;
        }

        int at = -1;
        FilamentId min = c;
        for (int k = 0; k < order.Length; k++)
        {
            FilamentId f = blocks[order[k]].Filament;
            if (f == c)
            {
                at = k;
            }
            else if (nextSet[f.Value])
            {
                return null;
            }
            else if (f < min)
            {
                min = f;
            }
        }

        if (at < 0 || min == c)
        {
            return null;
        }

        var rest = new int[order.Length - 1];
        int w = 0;
        for (int k = 0; k < order.Length; k++)
        {
            if (k != at)
            {
                rest[w++] = order[k];
            }
        }

        FilamentId[] keys = new FilamentId[blocks.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            keys[i] = blocks[i].Filament;
        }

        StableSort.Sort(rest, Comparer<int>.Create((x, y) => keys[x].CompareTo(keys[y])));
        return [.. rest, order[at]];
    }

    /// <summary>V_w = max(prime_volume, 最小冲刷[to])（S3 按材料族）；V_u = ramming[from] ? ramming_volume[from] : 0。</summary>
    internal static (double Wipe, double Unload) PurgeVolumes(ToolChangeSettings s, FilamentId from, FilamentId to) =>
        PurgeVolumes(s.SizingInputs, from, to);

    internal static (double Wipe, double Unload) PurgeVolumes(TowerSizingInputs s, FilamentId from, FilamentId to)
    {
        double vw = TowerPrime.Volume(s, from, to);   // S3 关闭时 = max(prime_volume, 最小冲刷[to])
        TowerPurgeSettings tf = s.PurgeOf(from);
        // 有卸料 = 开关为真、体积 > 0、流量 > 0〔Lix〕；否则不卸料。
        double vu = tf.MultitoolRamming && tf.MultitoolRammingVolumeMm3 > 0 && tf.RammingFlowPositive ? tf.MultitoolRammingVolumeMm3 : 0.0;
        if (vw < 0 || vu < 0)
        {
            throw new ArgumentException("purge volumes must be non-negative");
        }

        return (vw, vu);
    }

    /// <summary>mm³ → nm³：精确值 × 10^18 一次取整。BigInteger：负指数分母可达 2^1074（登记例外）。</summary>
    internal static Int128 VolumeNm3(double mm3)
    {
        ExactRational r = ExactRational.FromDouble(mm3) * ExactRational.FromInt(BigInteger.Pow(10, 18));
        BigInteger v = ExactRational.FloorDiv((2 * r.Numerator) + r.Denominator, 2 * r.Denominator);
        return (Int128)v;
    }

    private static int PrintTemp(ToolChangeSettings s, FilamentId f, int layer) =>
        layer == 0 ? s.Filament(f).NozzleTemperatureInitialLayer : s.Filament(f).NozzleTemperature;

    /// <summary>恢复温度行照原版 post_toolchange：只在 <c>ooze_prevention</c> 开且 <c>standby_temperature_delta</c> ≠ 0 时写。到温仍由第 12 步等温或模板的 <c>M109
    /// T</c> 保证。</summary>
    private static bool WritesRestore(ToolChangeSettings s) => s.OozePrevention && s.StandbyTemperatureDelta != 0;

    /// <summary>
    /// 塔接口层的等温目标：塔换刀的 Wait 需求改为换入耗材的接口温度（&gt; 0 时）——塔旁停靠等温照原版等接口温度，换刀前的预设同为接口温度；模板自带 <c>M109</c> 时按它确认。
    /// </summary>
    private static TemperatureRequirement[] InterfaceWaits(TemperatureRequirement[] temps, ToolchangeEvent[] events, TowerInterfaceSettings iface)
    {
        var o = (TemperatureRequirement[])temps.Clone();
        for (int i = 0; i < o.Length; i++)
        {
            TemperatureRequirement r = o[i];
            if (r.Kind == TempKind.Wait && events[r.Event].Dest == PurgeDest.Tower && iface.TempC[r.Filament.Value] > 0)
            {
                o[i] = new TemperatureRequirement(r.Kind, r.Event, r.Filament, r.Tool, iface.TempC[r.Filament.Value], r.LeadUs, r.PairedEvent);
            }
        }

        return o;
    }

    private static TemperatureRequirement[] Temperatures(List<EventDraft> drafts, ToolChangeSettings s)
    {
        var list = new List<TemperatureRequirement>();
        for (int i = 0; i < drafts.Count; i++)
        {
            EventDraft e = drafts[i];
            if (s.OozePrevention)
            {
                int? nextIn = null;
                for (int k = i + 1; k < drafts.Count; k++)
                {
                    if (drafts[k].To == e.From)
                    {
                        nextIn = k;
                        break;
                    }
                }

                // 降温行照原版 pre_toolchange：idle_temperature > 0 取它；否则只在 standby_temperature_delta ≠ 0 时取 T_p + delta；两者都没有时不写降温行。
                // 标定表 materials 块的停放温度先于两者（四舍五入取整）。
                int idle = s.Tower(e.From).IdleTemperatureC;
                if (s.Tower(e.From).MaterialParkedC is double parked)
                {
                    list.Add(new TemperatureRequirement(TempKind.SwapOutCool, i, e.From, e.FromTool, Machine.CalibrationMaterials.LRound(parked), 0, nextIn));
                }
                else if (idle > 0 || s.StandbyTemperatureDelta != 0)
                {
                    int standby = idle > 0 ? idle : PrintTemp(s, e.From, e.OutputLayer) + s.StandbyTemperatureDelta;
                    list.Add(new TemperatureRequirement(TempKind.SwapOutCool, i, e.From, e.FromTool, Math.Max(0, standby), 0, nextIn));
                }

                int? prevOut = null;
                for (int k = i - 1; k >= 0; k--)
                {
                    if (drafts[k].From == e.To)
                    {
                        prevOut = k;
                        break;
                    }
                }

                // 预热温度 = T_p + delta_temperature，钳在 [0, nozzle_temperature_range_high]（硬件安全）。T_p 按写出流的层号（原版逐层累计，逐件不按物体重置）。
                int preheat = Math.Clamp(PrintTemp(s, e.To, e.Layer) + s.DeltaTemperature, 0, Math.Max(0, s.Filament(e.To).NozzleTemperatureRangeHigh));
                list.Add(new TemperatureRequirement(TempKind.Preheat, i, e.To, e.ToTool, preheat, s.PreheatTimeUs, prevOut));
            }

            // 等温目标与换料模板 M109 同口径：模板按 layer_num（逐件不按物体重置）选首层温度。
            // 降温与恢复行照原版 OozePrevention::_get_temp 按物体层号，逐件扁平序列中后续物体首层取首层温度。
            int tp = PrintTemp(s, e.To, e.Layer);
            list.Add(new TemperatureRequirement(TempKind.Wait, i, e.To, e.ToTool, tp, 0, null));
            if (WritesRestore(s))
            {
                list.Add(new TemperatureRequirement(TempKind.Restore, i, e.To, e.ToTool, PrintTemp(s, e.To, e.OutputLayer), 0, null));
            }
        }

        return list.ToArray();
    }

    /// <summary>
    /// 塔收尾段排在本层第几次换刀之后〔Lix first_toolchange_to_nonsoluble_nonsupport，读码后自写〕：第一次换入"墙耗材"（非可溶、非支撑）的换刀；
    /// 没有时，首次换刀的换出耗材是墙耗材为 −1（收尾段在全部换刀之前），否则为 0。无换刀为 −1。指定塔耗材的一支本引擎未读 <c>wipe_tower_filament</c>（另报）。
    /// </summary>
    /// <summary>
    /// 输出层 0 … <paramref name="l0"/> 是否有塔片。输出层表没给出离网格桥高时全为真。否则无物体单元的离网格层可免塔片，但塔不得悬空：
    /// 从上一塔片到下一个非免塔片层的跨度大于桥高 + EPSILON 时，本层照样出塔片〔Lix ToolOrdering.cpp tower_skippable〕。
    /// </summary>
    private static bool[] TowerSlabs(OutputLayerPlan output, int l0, IReadOnlyList<long> emptyTops)
    {
        var slabs = new bool[Math.Max(l0 + 1, 0)];
        if (output.OffGridTowerBridgeNm is not long bridge)
        {
            Array.Fill(slabs, true);
            return slabs;
        }

        const long Epsilon = 100; // EPSILON 1e-4 mm
        bool Skippable(int j) => TowerSkippable(output, j, emptyTops);
        long? prevSlabZ = null;
        for (int j = 0; j <= l0; j++)
        {
            if (!Skippable(j) || prevSlabZ is not long prev)
            {
                slabs[j] = true;
            }
            else
            {
                int next = j + 1;
                while (next <= l0 && Skippable(next))
                {
                    next++;
                }

                // 塔顶之上的免塔片层不补（原版只在首末塔层之间补）。
                slabs[j] = next <= l0 && output[next].ZNm - prev > bridge + Epsilon;
            }

            if (slabs[j])
            {
                prevSlabZ = output[j].ZNm;
            }
        }

        return slabs;
    }

    /// <summary>原版 tower_skippable：无物体、不在物体网格的层（离网格纯支撑层或空层）。合层跳过的细层仍是物体层，Z 与之相同的输出层在网格上。输出层表没给出离网格桥高时没有可免塔片的层。</summary>
    private static bool TowerSkippable(OutputLayerPlan output, int j, IReadOnlyList<long> emptyTops)
    {
        if (output.OffGridTowerBridgeNm is null)
        {
            return false;
        }

        bool[] offGrid = output.OffGridLayers ?? throw new InvalidOperationException("off-grid tower bridge without the off-grid layer flags");
        return offGrid[j] && output[j].Units.Length == 0 && !NearAny(emptyTops, output[j].ZNm);
    }

    /// <summary>缠绕检测强制的塔顶：自下而上第 <paramref name="count"/> 个不可免塔片的输出层；不足时取最后一个。没有时为 −1。其间可免塔片的层由 <see cref="TowerSlabs"/> 照塔的连续性补。</summary>
    private static int WrappingTowerTop(OutputLayerPlan output, int count, IReadOnlyList<long> emptyTops)
    {
        int top = -1;
        for (int j = 0, marked = 0; j < output.Count && marked < count; j++)
        {
            if (!TowerSkippable(output, j, emptyTops))
            {
                top = j;
                marked++;
            }
        }

        return top;
    }

    /// <summary>
    /// 按头层高下的塔片稀疏化〔Lix tower_optional，读码后自写〕。候选为现有塔片层与首末塔片之间的空细层，按 Z 升序；本层不换刀且在物体网格上的为可选。
    /// 自下而上贪心：可选候选（不是首末候选）在其上一候选与上一保留候选的 Z 差不超过桥高 + EPSILON 时去掉。
    /// 空细层保留塔片时（原版在只写层头的层上打塔），本实现不写，判回退（R1）。<paramref name="slabs"/> 原地改。
    /// </summary>
    private static void ThinTowerSlabs(bool[] slabs, OutputLayerPlan output, List<EventDraft> drafts, TowerThinning thin)
    {
        const long Epsilon = 100; // EPSILON 1e-4 mm
        int first = Array.IndexOf(slabs, true);
        int last = Array.LastIndexOf(slabs, true);
        if (first < 0 || last <= first)
        {
            return;
        }

        var changes = new bool[slabs.Length];
        foreach (EventDraft d in drafts)
        {
            if (d.Layer < changes.Length)
            {
                changes[d.Layer] = true;
            }
        }

        IReadOnlyList<long> empties = thin.EmptyTopsNm;
        bool[]? offGrid = output.OffGridLayers;
        bool EmptyTop(long z) => NearAny(empties, z);

        // 原版 on_object_grid：本层 Z 是某个物体层的 Z（有物体单元、并表前的输出层或合层跳过的细层）。
        bool OnGrid(int j) => output[j].Units.Length > 0 || offGrid is { } f && !f[j] || EmptyTop(output[j].ZNm);

        var cand = new List<(long Z, int Layer, bool Optional)>(); // Layer = −1：空细层
        int e = 0;
        for (int j = first; j <= last; j++)
        {
            long z = output[j].ZNm;
            for (; e < empties.Count && empties[e] < z - Epsilon; e++)
            {
                if (j > first && empties[e] > output[j - 1].ZNm + Epsilon)
                {
                    cand.Add((empties[e], -1, true));
                }
            }

            for (; e < empties.Count && empties[e] <= z + Epsilon; e++)
            {
            }

            if (slabs[j])
            {
                cand.Add((z, j, !changes[j] && OnGrid(j)));
            }
        }

        int prev = -1;
        for (int i = 0; i < cand.Count; i++)
        {
            // 其上一候选此时仍有塔片（自下而上，上方未动）：i + 1。
            if (prev >= 0 && i < cand.Count - 1 && cand[i].Optional && cand[i + 1].Z - cand[prev].Z <= thin.BridgeNm + Epsilon)
            {
                if (cand[i].Layer >= 0)
                {
                    slabs[cand[i].Layer] = false;
                }

                continue;
            }

            if (cand[i].Layer < 0)
            {
                throw PipelineFailureException.Unsupported(ToolchangePlanStage.UnsupportedErrorCode,
                    [SupportReason.Of("dynamic", "extruder_layer_height", FormattableString.Invariant($"z {cand[i].Z / 1e6:F3}"), "EXTRUDER_LAYER_HEIGHT.empty_layer_tower")]);
            }

            prev = i;
        }
    }

    /// <summary><paramref name="zs"/> 中有与 <paramref name="z"/> 相差不超过 EPSILON（100 nm）的值。</summary>
    private static bool NearAny(IReadOnlyList<long> zs, long z)
    {
        foreach (long v in zs)
        {
            if (Math.Abs(v - z) <= 100)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 收尾段接在第几次换刀之后（−1 为全部换刀之前）。Local-Z 子层换刀（层首 <see cref="ToolBlock.LocalZ"/> 块之前的换刀）在塔上先于名义换刀，
    /// 收尾段只按名义换刀求位置〔Lix finish_layer 的下标只数 tool_changes〕：结果按全部换刀的下标给出，"名义换刀之前"即末次子层换刀之后。
    /// </summary>
    private static int ClosureAfter(List<int> evs, List<EventDraft> drafts, ToolChangeSettings s, LayerToolpaths layer)
    {
        int phaseBlocks = 0;
        while (phaseBlocks < layer.Blocks.Length && layer.Blocks[phaseBlocks].LocalZ)
        {
            phaseBlocks++;
        }

        int local = 0;
        while (local < evs.Count && drafts[evs[local]].BeforeBlock < phaseBlocks)
        {
            local++;
        }

        if (local == 0)
        {
            return ClosureAfterNominal(evs, drafts, s);
        }

        int nominal = ClosureAfterNominal(evs.GetRange(local, evs.Count - local), drafts, s);
        return nominal < 0 ? local - 1 : local + nominal;
    }

    private static int ClosureAfterNominal(List<int> evs, List<EventDraft> drafts, ToolChangeSettings s)
    {
        if (evs.Count == 0)
        {
            return -1;
        }

        if (s.TowerGenerator == TowerGenerator.Official241)
        {
            return ClosureAfter241(evs, drafts, s);
        }

        if (s.ToolOrder.TowerFilament is int w)
        {
            // 指定塔耗材时 w 以外一律视为可溶：收尾段接在第一次换入 w 之后，没有则在全部换刀之前。
            for (int i = 0; i < evs.Count; i++)
            {
                if (drafts[evs[i]].To.Value == w)
                {
                    return i;
                }
            }

            return -1;
        }

        bool Wall(FilamentId f) => !s.TowerFilaments[f.Value].Soluble && !s.TowerFilaments[f.Value].IsSupport;
        for (int i = 0; i < evs.Count; i++)
        {
            if (Wall(drafts[evs[i]].To))
            {
                return i;
            }
        }

        return Wall(drafts[evs[0]].From) ? -1 : 0;
    }

    private static LayerStep[] Steps(
        LayerToolpaths layer, List<int> evs, List<EventDraft> drafts, bool towerLayer, int closureAfter)
    {
        var steps = new List<LayerStep>();
        int e = 0;
        bool closureWritten = false;
        if (towerLayer && evs.Count == 0)
        {
            steps.Add(new LayerStep(LayerStepKind.TowerClosure, 0));
            closureWritten = true;
        }

        // Local-Z 子层换刀之后、名义换刀之前的收尾段照原版写在名义部分开头：第一次名义换刀之前，没有名义换刀时在第一个名义块之前。
        int phaseBlocks = 0;
        while (phaseBlocks < layer.Blocks.Length && layer.Blocks[phaseBlocks].LocalZ)
        {
            phaseBlocks++;
        }

        int local = 0;
        while (local < evs.Count && drafts[evs[local]].BeforeBlock < phaseBlocks)
        {
            local++;
        }

        bool deferred = towerLayer && local > 0 && closureAfter == local - 1;
        for (int b = 0; b < layer.Blocks.Length; b++)
        {
            if (deferred && !closureWritten && b == phaseBlocks && local == evs.Count)
            {
                steps.Add(new LayerStep(LayerStepKind.TowerClosure, 0));
                closureWritten = true;
            }

            while (e < evs.Count && drafts[evs[e]].BeforeBlock == b)
            {
                if (deferred && !closureWritten && e == local)
                {
                    steps.Add(new LayerStep(LayerStepKind.TowerClosure, 0));
                    closureWritten = true;
                }

                // 收尾段的位置：接在 first_toolchange_to_nonsoluble_nonsupport 之后，−1 时在全部换刀之前。
                if (towerLayer && !closureWritten && closureAfter < 0)
                {
                    steps.Add(new LayerStep(LayerStepKind.TowerClosure, 0));
                    closureWritten = true;
                }

                steps.Add(new LayerStep(LayerStepKind.Toolchange, evs[e]));
                e++;
                if (towerLayer && !closureWritten && !deferred && e - 1 == closureAfter)
                {
                    steps.Add(new LayerStep(LayerStepKind.TowerClosure, 0));
                    closureWritten = true;
                }
            }

            steps.Add(new LayerStep(LayerStepKind.Block, b));
        }

        if (e != evs.Count)
        {
            throw new InvalidOperationException("every toolchange must precede a block");
        }

        // 全层都是子层块（如只有混色槽支撑的层）时，收尾段单独接在子层换刀之后。
        if (deferred && !closureWritten)
        {
            steps.Add(new LayerStep(LayerStepKind.TowerClosure, 0));
        }

        return steps.ToArray();
    }

    // ---- 第二遍：塔 ----

    /// <summary>塔尺寸、塔层与路径、检查。</summary>
    /// <summary>
    /// 换刀回抽不重叠的 P7t 规划。对每个以换出结束的来访（耗材 f 的第 k 次换出，k ≥ 2），求净前进量下界 Δ^plan_k；Δ^plan_k &lt; r_tc(f) + ε_k 时照原版不补量，
    /// 只给本次换入打上 <see cref="EventDraft.NoTopUp"/>（P8 兜底不判）。Δ^plan_k 只计冲刷 E 下界、本次第 17 步恢复与上次第 3 步回抽之差、
    /// 负 <c>retract_restart_extra</c> × 恢复次数上界；对象路径 E、卸料 E、塔收尾段 E、正的 restart_extra 不计（只会偏小、多补，偏安全）。模板 E 由 P8 兜底。
    /// 无塔时冲刷量不写出，不计入；无塔作业与有塔作业里离网格纯支撑层上的换入照原版不补、不判。
    /// </summary>
    private static void EnsureRetractAdvance(List<EventDraft> drafts, LayerToolpaths[] layers, ToolChangeSettings s, bool towerJob, List<TcIssue> issues, bool[]? slabs)
    {
        long below = BelowPeakBound(drafts, layers, s);
        for (int i = 0; i < drafts.Count; i++)
        {
            EventDraft din = drafts[i];
            din.NoTopUp = false;
            if (din.FirstUse)
            {
                continue;
            }

            // 离网格纯支撑层上的换入不经塔，没有冲刷可加，照无塔不写 S6 的来访处理（不补、不判）。
            bool hasTower = towerJob && (slabs is null || slabs[din.Layer]);
            FilamentId f = din.To;
            int prevOut = drafts.FindLastIndex(i - 1, d => d.From == f);
            int nextOut = drafts.FindIndex(i + 1, d => d.From == f);
            if (prevOut < 0 || nextOut < 0)
            {
                continue; // 末次来访没有换出，不构成 Δ_k
            }

            FilamentSettings fil = s.Filament(f);
            (int paths, int points, int layersSpanned, int objectSegments) = VisitPaths(layers, din, drafts[nextOut]);
            long restores = paths + layersSpanned + 1;
            double areaNm2 = Math.PI * (fil.DiameterNm / 2.0) * (fil.DiameterNm / 2.0);
            long purgeNm = hasTower ? (long)Math.Min(Math.Floor((double)din.WipeNm3 / areaNm2) - 1, 1e15) // 封顶 1000 m：远大于任何 r_tc，免溢出（尺寸越界报 E-TC-003）
                : din.DockPrimeNm is long dock ? DockPrime.CreditNm(dock, din.DockPrimeLines) : 0;
            long delta = checked(purgeNm + din.RestoreInNm - din.DockRetractNm - drafts[prevOut].RetractOutNm   // 12b 步的 r_t 一退一补，不算回补（0.5p）
                + (restores * Math.Min(0, fil.RetractRestartExtraNm))
                - (objectSegments * (Math.Max(0, fil.RetractLengthNm) + below)));   // 每个对象片段扣一次回抽与 B（见 VisitPaths）
            long rtc = fil.RetractLengthToolchangeNm;
            long eps = checked(((points + (2 * restores) + TowerLineAllowance) * 5) + 1000); // ε_k = n_k × 0.5e-5 mm + 1e-3 mm（nm）
            long need = checked(rtc + eps - delta);
            if (need <= 0)
            {
                continue;
            }

            if (!hasTower && din.DockPrimeNm is not null)
            {
                // S6：照原版不加长；P8 兜底对无塔来访同样不判。
                continue;
            }

            if (!hasTower)
            {
                // 有塔作业里离网格纯支撑层上的换入同此：原版不冲刷、回抽重叠，照原版不补量、不拦。
                // 无塔作业（S6 关）：照原版不补量、不拦。原版无塔不冲刷，换刀回抽与恢复各 r_tc，正常打印时来访的对象挤出远大于 r_tc；
                // 运行时排除对象时我方的回抽 / 恢复在片段外、往复不累计，原版在片段内经固件补偿逐段累计，我方不劣于原版。校验器 X-RETRACT.4 按可见 E 照判。
                continue;
            }

            // 有塔作业同样照原版不补量：按最坏情况（来访内每个对象片段都被排除）求出的不足量可达米级（Buho：935 个片段 × 1.5 mm 回抽，补 3380 mm³，塔放大到 173 mm 出床），
            // P8 兜底对这次来访同样不判。S3 降低冲刷量的来访原已如此。
            din.NoTopUp = true;
        }
    }

    /// <summary>预挤次序：用到的耗材按号升序，首个打印的耗材移到末尾〔Lix ToolOrdering.cpp prime_multi_material〕。</summary>
    private static FilamentId[] PrimeOrder(bool[] usedSet, FilamentId first)
    {
        var order = new List<FilamentId>();
        for (int f = 0; f < usedSet.Length; f++)
        {
            if (usedSet[f] && f != first.Value)
            {
                order.Add(new FilamentId(f));
            }
        }

        order.Add(first);
        return [.. order];
    }

    /// <summary>
    /// 第一遍按预挤起头：初始耗材为预挤次序的第一个，逐个换到下一个耗材（预挤事件，首次换入），换出时照常记下换刀回抽，首层再来访时恢复。返回预挤后的当前耗材（末个预挤耗材）。
    /// 非末块冲刷 20 mm³，末块冲刷原版冲刷矩阵在上一耗材到它的量（非零元素取 max(<c>prime_volume</c>, 最少冲刷量)）〔Lix WipeTower2.cpp；Print.cpp〕。
    /// </summary>
    private static FilamentId SeedPriming(
        FilamentId[] tools, ToolId?[] heads, OutputLayerPlan output, ToolChangeSettings s, List<EventDraft> drafts, bool[] used, List<FilamentId> firstUseOrder,
        ToolId?[] lastTool, Dictionary<int, long> retractAccum)
    {
        FilamentId p0 = tools[0];
        used[p0.Value] = true;
        firstUseOrder.Add(p0);
        lastTool[p0.Value] = heads[p0.Value];
        for (int i = 1; i < tools.Length; i++)
        {
            FilamentId from = tools[i - 1];
            FilamentId to = tools[i];
            ToolId fromTool = heads[from.Value] ?? throw new InvalidOperationException("primed filament without a head");
            ToolId toTool = heads[to.Value] ?? throw new InvalidOperationException("primed filament without a head");
            long retractOut = s.Filament(from).RetractLengthToolchangeNm;
            retractAccum[from.Value] = retractOut;   // 按耗材记（见主循环）
            retractAccum[to.Value] = 0;
            (double tw, double vu) = PurgeVolumes(s, from, to);
            double vw = i == tools.Length - 1 ? tw : PrimeWipeMm3;
            drafts.Add(new EventDraft
            {
                Index = drafts.Count,
                Layer = 0,
                OutputLayer = 0,
                ZNm = output[0].ZNm,
                From = from,
                To = to,
                FromTool = fromTool,
                ToTool = toTool,
                BeforeBlock = -1,
                WipeMm3 = vw,
                UnloadMm3 = vu,
                WipeNm3 = VolumeNm3(vw),
                UnloadNm3 = VolumeNm3(vu),
                FirstUse = true,
                RetractOutNm = retractOut,
                RestoreInNm = 0,
                Prime = true,
            });
            used[to.Value] = true;
            firstUseOrder.Add(to);
            lastTool[to.Value] = toTool;
        }

        return tools[^1];
    }

    /// <summary>
    /// 预挤线形，照原版〔Lix prime、toolchange_Unload、toolchange_Wipe（priming = true、fill_box = false）〕，在热床坐标中求，最后转内部坐标。
    /// 框宽 b = min(0.9·W_bed ÷ n, 60 mm)，首框左下角 (x_min + 0.02·W_bed, y_min + 0.01 mm + ½w_max)，框深 100 mm，第 i 块右移 i·b（只支持矩形热床）。
    /// 冲刷从框左下角向右起写，4 行一周期，行距 f·w，行心越过框顶 − ½f·w 时写完本行即止；
    /// 卸料（非末块）框为冲刷框上移到冲刷末行 + w_max 处，写完后 F2400 空移到卸料末点之上。
    /// </summary>
    private static PrimingPlan BuildPriming(FilamentId[] tools, List<EventDraft> drafts, OutputLayerPlan output, ToolChangeSettings s, TaskTranslation t)
    {
        TowerSizingInputs si = s.SizingInputs;
        (TowerWidths[] widths, long wMax) = TowerSizer.WidthsFor(si, tools, TowerSizer.Spacing(si));
        long h = output[0].ThicknessNm;
        long z = output[0].ZNm;
        double fx = si.ExtraFlow;
        // 原版预挤时塔尚无首层，is_first_layer() 为假：行距、速度与流量都按非首层。
        double k = s.TowerFlowFactor;
        double spacing = si.WipeTowerExtraSpacingPercent / 100.0;
        BoundingBox2 bed = s.PrintableAreaBed;
        long bedW = bed.Max.X - bed.Min.X;
        int n = tools.Length;
        long boxW = Math.Min((long)Math.Floor((0.9 * bedW / n) + 0.5), 60 * Mm);
        long x0 = bed.Min.X + (long)Math.Floor((0.02 * bedW) + 0.5);
        long y0 = checked(bed.Min.Y + PrimeBoxInsetNm + HalfOf(wMax));
        long top = checked(y0 + PrimeBoxDepthNm);
        var blocks = new PrimeBlock[n];
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        void Grow(List<TowerItem> items)
        {
            foreach (TowerItem it in items)
            {
                if (it.Kind == TowerItemKind.Extrude)
                {
                    foreach (Point2 q in it.Path!.Points)
                    {
                        minX = Math.Min(minX, q.X);
                        minY = Math.Min(minY, q.Y);
                        maxX = Math.Max(maxX, q.X);
                        maxY = Math.Max(maxY, q.Y);
                    }
                }
            }
        }

        for (int i = 0; i < n; i++)
        {
            FilamentId tool = tools[i];
            FilamentSettings fil = s.Filament(tool);
            TowerWidths tw = widths[tool.Value];
            long xl = checked(x0 + (i * boxW));
            long xr = checked(xl + boxW);
            var start = new Point2(xl, y0);

            // ---- 冲刷。
            double vw = i == n - 1 ? (i == 0 ? 0 : drafts[i - 1].WipeMm3) : PrimeWipeMm3;
            long lw = (long)Math.Floor((tw.W * fx) + 0.5);
            long dy = (long)Math.Floor((tw.W * fx * spacing) + 0.5);
            long step = (long)Rounding.HalfUp(checked(3 * lw), 2);
            double kw = k * fx;
            int[] feeds = WipeFeeds(s, tool, tw.W, h, first: false, fx, k, slowFirst: false, (int)(PrimeBoxDepthNm / Math.Max(1, dy)) + 4);
            long toWipe = LengthForVolumeNm(vw, tw.W, h, fx);
            var wipe = new List<TowerItem>();
            long wipeE = 0;
            Point2 pos = start;
            bool ltr = true;
            bool boxFull = false;
            if ((ltr ? xr - pos.X : pos.X - xl) * 2 < 5 * lw)
            {
                pos = new Point2(ltr ? xr - lw : xl + lw, pos.Y + dy);
                wipe.Add(TowerItem.MoveInherit(TowerMotionFamily.Purge, [pos], TravelFeed(s, tool)));
                ltr = !ltr;
            }

            for (int r = 0; ; r++)
            {
                int feed = feeds[Math.Min(r, feeds.Length - 1)];
                long tx = pos.X;
                long endX = ltr ? xr - (r % 4 == 0 ? 0 : step) : xl + (r % 4 == 1 ? 0 : step);
                Extrude(wipe, TowerMotionFamily.Purge, ref pos, new Point2(endX, pos.Y), tw.W, h, true, fil, kw, feed, ref wipeE, fx);
                if (pos.Y + TowerEpsilonNm > top - HalfOf(lw))
                {
                    boxFull = true;
                    break;
                }

                toWipe -= Math.Abs(tx - pos.X);
                if (toWipe < TowerEpsilonNm)
                {
                    wipe.Add(TowerItem.Move(TowerMotionFamily.Purge, [new Point2(ltr ? xl + step : xr - step, pos.Y)], UnloadRowTravelFeed));
                    pos = new Point2(ltr ? xl + step : xr - step, pos.Y);
                    break;
                }

                long dx = r % 4 == 0 ? -step : r % 4 == 1 ? step : 0;
                Extrude(wipe, TowerMotionFamily.Purge, ref pos, new Point2(pos.X + dx, pos.Y + dy), tw.W, h, true, fil, kw, feed, ref wipeE, fx);
                ltr = !ltr;
            }

            Grow(wipe);

            // ---- 卸料（非末块）。
            var unload = new List<TowerItem>();
            long unloadE = 0;
            long eReqU = 0;
            Point2? next = null;
            if (i < n - 1)
            {
                EventDraft e = drafts[i];
                long by = checked(pos.Y + wMax);
                long uxl = xl + wMax, uxr = xr - wMax;
                var ramStart = new Point2(uxl, by + HalfOf(tw.Pu));
                if (e.UnloadMm3 > 0)
                {
                    eReqU = ExtrusionMath.VolumeToFilamentNm(e.UnloadMm3, fil);
                    if (s.WallGap)
                    {
                        unload.Add(TowerItem.MoveInherit(TowerMotionFamily.Unload, [new Point2(uxl, pos.Y)], TravelFeed(s, tool)));
                    }

                    unload.Add(TowerItem.MoveInherit(TowerMotionFamily.Unload, [ramStart], TravelFeed(s, tool)));
                    Point2 up = ramStart;
                    int feedU = UnloadFeed(s, tool, tw.Wu, h, false);
                    long left = LengthForVolumeNm(e.UnloadMm3, tw.Wu, h, 1.0);
                    long remaining = uxr - uxl;
                    bool rtl = true;
                    while (left > 0)
                    {
                        long dist = Math.Min(left, remaining);
                        Extrude(unload, TowerMotionFamily.Unload, ref up, new Point2(up.X + (rtl ? dist : -dist), up.Y), tw.Wu, h, true, fil, k, feedU, ref unloadE);
                        left -= dist;
                        remaining -= dist;
                        if (remaining < TowerEpsilonNm && left > 0)
                        {
                            up = new Point2(up.X, up.Y + tw.Pu);
                            unload.Add(TowerItem.Move(TowerMotionFamily.Unload, [up], UnloadRowTravelFeed));
                            rtl = !rtl;
                            remaining = uxr - uxl;
                        }
                    }

                    unload.Add(TowerItem.Move(TowerMotionFamily.Unload, [new Point2(up.X, up.Y + HalfOf(tw.Wu - wMax) + wMax)], AfterUnloadTravelFeed));
                    Grow(unload);
                }

                next = new Point2(xr, y0);
            }

            TowerItem[] wipeItems = TowerItem.Mapped([.. wipe], t.ToInternal);
            TowerItem[] unloadItems = TowerItem.Mapped(RamFeedLines(unload), t.ToInternal);
            blocks[i] = new PrimeBlock(
                tool, i - 1, t.ToInternal(start), wipeItems, unloadItems, next is Point2 nx ? t.ToInternal(nx) : null,
                tw.W, tw.Wu, boxFull ? wipeE : ExtrusionMath.VolumeToFilamentNm(vw, fil), eReqU, wipeE, unloadE);   // 框满截断时按写满框的量核对
        }

        return new PrimingPlan(tools, blocks, z, h, new RectNm(minX, minY, maxX, maxY));
    }

    /// <summary>首个预挤框距热床前沿 0.01 mm（另加 ½w_max）。</summary>
    private const long PrimeBoxInsetNm = 10_000;

    /// <summary>预挤框深 100 mm〔同上〕。</summary>
    private const long PrimeBoxDepthNm = 100 * Mm;

    /// <summary>预挤重叠告警：预挤挤出的包围盒外扩 0.5 mm，与前两个输出层全部路径点的包围盒并上塔占地外缘相交时为真。原版对非 Marlin 固件只发告警、照常打印。</summary>
    private static bool PrimingOverlaps(PrimingPlan p, LayerToolpaths[] layers, TowerPlan? tower, TaskTranslation t)
    {
        const long Margin = 500_000;
        Point2 lo = t.ToInternal(new Point2(p.Extents.MinX, p.Extents.MinY));
        Point2 hi = t.ToInternal(new Point2(p.Extents.MaxX, p.Extents.MaxY));
        var prime = new RectNm(lo.X - Margin, lo.Y - Margin, hi.X + Margin, hi.Y + Margin);
        long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
        for (int j = 0; j < Math.Min(2, layers.Length); j++)
        {
            foreach (ToolBlock b in layers[j].Blocks)
            {
                foreach (PathSegment seg in b.Segments)
                {
                    foreach (ExtrusionPath path in seg.Paths)
                    {
                        foreach (Point2 q in path.Points)
                        {
                            minX = Math.Min(minX, q.X);
                            minY = Math.Min(minY, q.Y);
                            maxX = Math.Max(maxX, q.X);
                            maxY = Math.Max(maxY, q.Y);
                        }
                    }
                }
            }
        }

        if (tower is not null)
        {
            RectNm e = FootprintEdge(tower);
            minX = Math.Min(minX, e.MinX);
            minY = Math.Min(minY, e.MinY);
            maxX = Math.Max(maxX, e.MaxX);
            maxY = Math.Max(maxY, e.MaxY);
        }

        return minX <= maxX && prime.MinX <= maxX && minX <= prime.MaxX && prime.MinY <= maxY && minY <= prime.MaxY;
    }

    /// <summary>预挤末块冲刷的终点（内部坐标）；末块没有冲刷项时为 null。</summary>
    internal static Point2? PrimingEnd(PrimingPlan p)
    {
        TowerItem[] w = p.Blocks[^1].Wipe;
        for (int i = w.Length - 1; i >= 0; i--)
        {
            if (w[i].Kind == TowerItemKind.Extrude)
            {
                return w[i].Path!.Points[^1];
            }

            if (w[i].Kind == TowerItemKind.Travel && w[i].Travel.Length > 0)
            {
                return w[i].Travel[^1];
            }
        }

        return null;
    }

    private const double PrimeWipeMm3 = 20;

    /// <summary>
    /// S6 料架起挤长度（照原版〔Core U1TCO/Prime.cpp〕）：无塔、S6 打开、换入耗材已用过（初始工具视为已用过）的换入写一行，
    /// L = max(<c>prime_volume</c>, 最少冲刷量) ÷ (π·(d_to/2)²)，取到 0.01 mm，不小于 0.5 mm；第 17 步恢复 0.5 mm + r_t + restart_extra。
    /// 首次换入不写（模板的料架起挤负责）。不加长补量。
    /// </summary>
    private static void PlanDockPrime(List<EventDraft> drafts, ToolChangeSettings s)
    {
        foreach (EventDraft d in drafts)
        {
            if (d.FirstUse)
            {
                continue;
            }

            TowerSizingInputs si = s.SizingInputs;
            double dMm = s.Filament(d.To).DiameterNm / 1e6;
            double lengthMm = dMm > 0 ? Math.Max(si.PrimeVolumeMm3, si.PurgeOf(d.To).MinimalPurgeOnWipeTowerMm3) / (0.25 * Math.PI * dMm * dMm) : 0;
            if (!(lengthMm < DockPrime.MaxTotalNm * 2.0 / 1e6))
            {
                lengthMm = DockPrime.MaxTotalNm * 2.0 / 1e6; // 超长照样判 TC_DOCK_PRIME_TOO_LONG，只防溢出
            }

            // 宏先回填换入头的累计回抽 r_in 再挤净量，所以 L 含 r_in，净冲刷才是 V_w；宏末尾留 R = 0.5 mm 回抽，换入头此后的累计回抽量记为 R，
            // 第 17 步恢复 R + restart_extra（照 Core 恢复 r_in 会使零件起点多挤 r_in − R，撞件）。
            long restartExtra = d.RestoreInNm - d.RetractedInNm;
            lengthMm += d.RetractedInNm / 1e6;
            (d.DockPrimeNm, d.DockPrimeLines) = (DockPrime.Single(lengthMm), 1);
            // 宏后只剩 0.5 mm 回抽，带压空驶回零件会渗丝，所以起挤之后再按换入耗材的 retraction_length 原地回抽 r_t；第 17 步恢复 0.5 + r_t + restart_extra。
            d.DockRetractNm = Math.Max(0, s.Filament(d.To).RetractLengthNm);
            d.RetractedInNm = DockPrime.EndRetractNm + d.DockRetractNm;
            d.RestoreInNm = d.RetractedInNm + restartExtra;
        }
    }

    /// <summary>S6 总长 &gt; 200 mm（含补量）→ 不支持 <c>TC_DOCK_PRIME_TOO_LONG</c>（类别 config；不截短）。</summary>
    private static void CheckDockPrimeLength(List<EventDraft> drafts, List<TcIssue> issues)
    {
        foreach (EventDraft d in drafts)
        {
            if (d.DockPrimeNm is long l && l > DockPrime.MaxTotalNm)
            {
                issues.Add(new TcIssue(TcCodes.DockPrimeTooLong, TcIssueLevel.Unsupported, null,
                    Reason: SupportReason.Of("config", TcCodes.DockPrimeTooLong, FormattableString.Invariant($"T{d.To.Value} L={l / 1e6:0.##}"), "TC_DOCK_PRIME_TOO_LONG",
                        ("filament", (d.To.Value + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)), ("layer", (d.Layer + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)),
                        ("total_mm", FormattableString.Invariant($"{l / 1e6:0.##}")))));
                return;
            }
        }
    }

    private static IReadOnlyList<LayerToolpaths> WithoutReservedBlocks(IReadOnlyList<LayerToolpaths> layers)
    {
        LayerToolpaths[]? copy = null;
        for (int j = 0; j < layers.Count; j++)
        {
            LayerToolpaths l = layers[j].WithoutReservedBlocks();
            if (!ReferenceEquals(l, layers[j]))
            {
                copy ??= [.. layers];
                copy[j] = l;
            }
        }

        return copy ?? layers;
    }

    /// <summary>E-TC-004 的 P7t 复查：最后一次换刀所在层的层顶 + Δ_safe &gt; <c>printable_height</c> → 错误（前置条件，退出码 5）。精确整数比较。P8 的 E-TC-004 保留作模板保守
    /// H_max 的兜底。</summary>
    private static void CheckTopToolchangeZ(List<EventDraft> drafts, ToolChangeSettings s, List<TcIssue> issues)
    {
        if (drafts.Count == 0)
        {
            return;
        }

        EventDraft last = drafts[^1];
        long z = checked(last.ZNm + s.ToolchangeSafeDeltaNm);
        if (z > s.PrintableHeightNm)
        {
            issues.Add(new TcIssue(TcCodes.ETc004, TcIssueLevel.Error, Messages.MessageTable.Text(
                "E-TC-004.plan",
                ("z_nm", FormattableString.Invariant($"{z}")),
                ("layer", FormattableString.Invariant($"{last.Layer + 1}")),
                ("top_nm", FormattableString.Invariant($"{last.ZNm}")),
                ("delta_nm", FormattableString.Invariant($"{s.ToolchangeSafeDeltaNm}")),
                ("height_nm", FormattableString.Invariant($"{s.PrintableHeightNm}"))),
                RuleOrder: TcCodes.RuleOrderETc004, OptKey: "printable_height"));
        }
    }

    /// <summary>
    /// 片段起点低于该头历史峰值的深度（H − x，扣除片段起点的一次回抽）在全程中的上界（nm）：
    /// 负的 <c>retract_restart_extra</c> × 全程恢复次数上界（路径数 + 层数 + 事件数；换入恢复也加普通 restart_extra）
    /// + 各头换入恢复量小于该头上次换出回抽量的差额之和。默认参数（restart_extra ≥ 0、换入恢复 = 换出回抽）为 0。
    /// </summary>
    private static long BelowPeakBound(List<EventDraft> drafts, LayerToolpaths[] layers, ToolChangeSettings s)
    {
        long restartNeg = 0;
        foreach (FilamentSettings f in s.Filaments)
        {
            restartNeg = Math.Max(restartNeg, -Math.Min(0, f.RetractRestartExtraNm));
        }

        long bound = 0;
        if (restartNeg > 0)
        {
            long restores = layers.Length + drafts.Count;
            foreach (LayerToolpaths l in layers)
            {
                foreach (ToolBlock b in l.Blocks)
                {
                    foreach (PathSegment seg in b.Segments)
                    {
                        restores += seg.Paths.Length;
                    }
                }
            }

            bound = checked(bound + (restores * restartNeg));
        }

        var lastOut = new Dictionary<int, long>();
        foreach (EventDraft d in drafts)
        {
            if (d.ToTool is ToolId to && lastOut.TryGetValue(to.Value, out long o))
            {
                // S6：宏后 + 第 17 步恢复（R + r_t + restart_extra），回补量 = 计入量 + 恢复量 − r_t（12b 步一退一补）。
                long back = d.DockPrimeNm is long dock ? DockPrime.CreditNm(dock, d.DockPrimeLines) + d.RestoreInNm - d.DockRetractNm : d.RestoreInNm;
                bound = checked(bound + Math.Max(0, o - back));
            }

            if (d.FromTool is ToolId from)
            {
                lastOut[from.Value] = d.RetractOutNm;
            }
        }

        return bound;
    }

    /// <summary>ε_k 中塔项行数的余量（塔尺寸未定时的上界取法）。</summary>
    private const long TowerLineAllowance = 1000;

    /// <summary>
    /// 一次来访（换入事件到下一次换出事件之间）的对象路径数、点数、跨越的层数与带物体归属的路径段数（对象片段数上界）。
    /// 补量的 P7t 下界按对象片段数扣回抽：对象片段的出口回抽照原版写在 <c>EXCLUDE_OBJECT_END</c> 之前，每个片段都以低于片段内峰值 <c>retraction_length</c> 结束，
    /// P8 精确扫描每段计 −r；片段起点的恢复也在片段内，不抵消。离塔与换层的回抽在片段外，其后由恢复补回，同样不抵消片段的 −r。
    /// 每个片段扣一次回抽是下界（只换刀出口的情形扣多了，只会多打 NoTopUp）；只在"片段之后紧接片段"的交界扣会少扣一段，冲刷量小时（PETG 36 mm³）P7t 判够而 P8 实测不足。
    /// </summary>
    private static (int Paths, int Points, int Layers, int ObjectSegments) VisitPaths(LayerToolpaths[] layers, EventDraft from, EventDraft to)
    {
        int paths = 0, points = 0, segments = 0;
        for (int j = from.Layer; j <= to.Layer; j++)
        {
            ReadOnlySpan<ToolBlock> blocks = layers[j].Blocks;
            int b0 = j == from.Layer ? from.BeforeBlock : 0;
            int b1 = j == to.Layer ? to.BeforeBlock : blocks.Length;
            for (int b = b0; b < b1; b++)
            {
                foreach (PathSegment seg in blocks[b].Segments)
                {
                    if (seg.Owner is not null)
                    {
                        segments++;
                    }

                    foreach (ExtrusionPath p in seg.Paths)
                    {
                        paths++;
                        points += p.Points.Length;
                    }
                }
            }
        }

        return (paths, points, to.Layer - from.Layer, segments);
    }

    /// <summary>P7t 终值检查：按实际首层外缘（含 brim）判 E-TC-001 / 002 / 003 与 W-TC-004。</summary>
    private static void CheckFinal(TowerPlan plan, TowerSizing sizing, ObjectTable objects, ToolChangeSettings s, List<TcIssue> issues, RectNm[] actualBrim, SupportFootprint[] support) =>
        TowerChecks.Run(TowerFootprint.Rotation(s, objects.Translation).Bounds(FootprintEdge(plan)), sizing, objects, s, TowerCheckTiming.Final, issues, actualBrim, support);

    /// <summary>
    /// 异材高塔的 P7t 终值复判：塔服务的耗材分属 ≥ 2 个材料族（<see cref="MaterialFamilies.Register"/>）时，H ÷ min(W_o, D_o) &gt; 2 → 不支持
    /// <c>MIXED_FAMILY_TALL_TOWER</c>（类别 config）；
    /// 否则发 W-TC-012（信息级，每个作业一次）。比较用整数。
    /// </summary>
    internal static void CheckMixedFamily(TowerPlan plan, ToolChangeSettings s, List<TcIssue> issues)
    {
        var families = new SortedSet<string>(StringComparer.Ordinal);
        foreach (FilamentId f in plan.Serves)
        {
            families.Add(MaterialFamilies.Register(s.Filament(f).FilamentType).Family);
        }

        if (families.Count < 2)
        {
            return;
        }

        long shortSide = Math.Min(plan.Outer.Width, plan.Outer.Depth);
        long milli = (long)(new BigInteger(plan.HeightNm) * 1000 / shortSide);
        string list = string.Join(",", families);
        string ratio = FormattableString.Invariant($"{milli / 1000}.{milli % 1000:D3}");
        // MIXED_FAMILY_TALL_TOWER 已撤销：原版没有材料族检查，塔的稳定性靠按高度加长的加强筋。只留警告。
        issues.Add(new TcIssue(TcCodes.WTc012, TcIssueLevel.Warning, Messages.MessageTable.Text("W-TC-012", ("families", list), ("ratio", ratio))));
    }

    /// <summary>首层物体 brim 的挤出占位：每条 <see cref="ExtrusionRole.Brim"/> 路径的包围盒外扩半个线宽。本引擎目前不生成物体 brim，正常输入下为空。</summary>
    internal static RectNm[] ActualObjectBrim(LayerToolpaths first)
    {
        var list = new List<RectNm>();
        foreach (ToolBlock b in first.Blocks)
        {
            foreach (PathSegment seg in b.Segments)
            {
                foreach (ExtrusionPath path in seg.Paths)
                {
                    if (path.Role == ExtrusionRole.Brim && path.Points.Length > 0)
                    {
                        list.Add(TowerOutline.Bounds(path.Points).Expand(HalfOf(path.WidthNm)));
                    }
                }
            }
        }

        return [.. list];
    }

    /// <summary>E-TC-001 用的首层物体 brim 占位：每条 brim 路径的每一段的包围盒外扩半个线宽。整条路径的包围盒会把环形 brim 中间与四角的空处也算进去，球形物体旁的塔会被误拒。</summary>
    internal static RectNm[] ActualObjectBrimSegments(LayerToolpaths first)
    {
        var list = new List<RectNm>();
        foreach (ToolBlock b in first.Blocks)
        {
            foreach (PathSegment seg in b.Segments)
            {
                foreach (ExtrusionPath path in seg.Paths)
                {
                    if (path.Role != ExtrusionRole.Brim || path.Points.Length == 0)
                    {
                        continue;
                    }

                    long half = HalfOf(path.WidthNm);
                    if (path.Points.Length == 1)
                    {
                        list.Add(TowerOutline.Bounds(path.Points).Expand(half));
                        continue;
                    }

                    for (int i = 1; i < path.Points.Length; i++)
                    {
                        Point2 a = path.Points[i - 1], c = path.Points[i];
                        list.Add(new RectNm(Math.Min(a.X, c.X), Math.Min(a.Y, c.Y), Math.Max(a.X, c.X), Math.Max(a.Y, c.Y)).Expand(half));
                    }
                }
            }
        }

        return [.. list];
    }

    /// <summary>实际支撑占地：逐层、逐实例（对象片段的 <see cref="PathSegment.Owner"/>），该实例全部支撑类路径的包围盒各外扩半个线宽后之并；同一（层，实例）只出一项。没有支撑路径时为空。</summary>
    internal static SupportFootprint[] ActualSupport(IReadOnlyList<LayerToolpaths> layers)
    {
        ArgumentNullException.ThrowIfNull(layers);
        var list = new List<SupportFootprint>();
        var at = new Dictionary<ObjectRef, int>();
        for (int j = 0; j < layers.Count; j++)
        {
            at.Clear();
            foreach (ToolBlock b in layers[j].Blocks)
            {
                foreach (PathSegment seg in b.Segments)
                {
                    if (seg.Owner is not ObjectRef owner)
                    {
                        continue;
                    }

                    foreach (ExtrusionPath path in seg.Paths)
                    {
                        if (path.Role is not (ExtrusionRole.Support or ExtrusionRole.SupportInterface or ExtrusionRole.SupportTransition) || path.Points.Length == 0)
                        {
                            continue;
                        }

                        RectNm r = TowerOutline.Bounds(path.Points).Expand(HalfOf(path.WidthNm));
                        if (at.TryGetValue(owner, out int k))
                        {
                            RectNm u = list[k].Rect;
                            list[k] = list[k] with { Rect = new RectNm(Math.Min(u.MinX, r.MinX), Math.Min(u.MinY, r.MinY), Math.Max(u.MaxX, r.MaxX), Math.Max(u.MaxY, r.MaxY)) };
                        }
                        else
                        {
                            at[owner] = list.Count;
                            list.Add(new SupportFootprint(j, owner, r));
                        }
                    }
                }
            }
        }

        return [.. list];
    }

    private static List<int> SlabLayers(bool[] slabs, int l0)
    {
        var slabLayers = new List<int>(l0 + 1);
        for (int j = 0; j <= l0; j++)
        {
            if (slabs[j])
            {
                slabLayers.Add(j);
            }
        }

        return slabLayers;
    }

    private static long[] SlabThickness(OutputLayerPlan output, List<int> slabLayers)
    {
        var thickness = new long[slabLayers.Count];
        for (int t = 0; t < thickness.Length; t++)
        {
            int j = slabLayers[t];
            thickness[t] = t == 0 ? output[j].ThicknessNm : output[j].ZNm - output[slabLayers[t - 1]].ZNm;
        }

        return thickness;
    }

    /// <summary>原版 EPSILON（1e-4 mm），nm。</summary>
    private const long CombineEpsilonNm = 100;

    /// <summary>
    /// 稀疏层合并（<c>wipe_tower_sparse_layers_combination</c>）〔Lix combine_sparse_wipe_tower_plan / combine_sparse_wipe_tower_layers〕：没有换刀的塔层为稀疏层；
    /// 层上限 = 该层装着的耗材所在头的 <c>max_layer_height</c>（0 取 0.75 × 喷嘴）。首层与有换刀的层清零累计；
    /// 稀疏层 i 的累计 = 待并 + 片厚 i，下一层存在、稀疏、且累计 + 片厚 i+1 ≤ 上限 i+1 + EPSILON 时 i 被并掉、累计待并，否则 i 取累计片厚。
    /// 就地改写 <paramref name="thickness"/>，返回各塔层是否并掉。
    /// </summary>
    private static bool[] CombineSparseTowerLayers(long[] thickness, List<int> slabLayers, List<int>[] eventsByLayer, List<EventDraft> drafts, FilamentId initial, ToolChangeSettings s)
    {
        int n = thickness.Length;
        var sparse = new bool[n];
        var caps = new long[n];
        FilamentId tool = initial;
        for (int t = 0; t < n; t++)
        {
            if (eventsByLayer[slabLayers[t]].Count > 0)
            {
                tool = drafts[eventsByLayer[slabLayers[t]][0]].From;
                break;
            }
        }

        for (int t = 0; t < n; t++)
        {
            List<int> evs = eventsByLayer[slabLayers[t]];
            sparse[t] = evs.Count == 0;
            caps[t] = tool.Value < s.TowerFilaments.Count ? s.TowerFilaments[tool.Value].MaxLayerHeightNm : 0;
            if (evs.Count > 0)
            {
                tool = drafts[evs[^1]].To;
            }
        }

        var away = new bool[n];
        long pending = 0;
        for (int i = 0; i < n; i++)
        {
            if (!sparse[i] || i == 0)
            {
                pending = 0;
                continue;
            }

            long merged = checked(pending + thickness[i]);
            if (i + 1 < n && sparse[i + 1] && merged + thickness[i + 1] <= caps[i + 1] + CombineEpsilonNm)
            {
                away[i] = true;
                pending = merged;
            }
            else
            {
                thickness[i] = merged;
                pending = 0;
            }
        }

        return away;
    }

    private static TowerPlan? BuildTower(
        LayerToolpaths[] layers, OutputLayerPlan output, List<EventDraft> drafts, List<int>[] eventsByLayer, bool[] slabs, int l0,
        FilamentId[] serves, FilamentId initial, ObjectTable objects, ToolChangeSettings s, List<TcIssue> issues, out RectNm lastInner,
        out TowerActual? actual, bool[]? stepSlabs = null)
    {
        lastInner = default;
        actual = null;
        int issuesAtEntry = issues.Count;
        long height = layers[l0].ZNm;
        if (s.PrimeTowerBrimAuto)
        {
            // 自动塔 brim：塔高定下后把上界换成实际宽度，本塔的 brim、倒角、占地与判定都用这一值。
            s = s with { PrimeTowerBrimWidthNm = TowerFootprint.BrimWidthNm(s, height), PrimeTowerBrimAuto = false };
        }

        TowerSizingInputs sizingInputs = s.SizingInputs;
        ExactRational p = TowerSizer.Spacing(sizingInputs);
        (TowerWidths[] widths, long wMax) = TowerSizer.WidthsFor(sizingInputs, serves, p);

        // ---- 塔片层：l0 为末个塔片层；片厚 = 本层 Z − 上一塔片 Z（没有免塔片的层时即输出层层厚）；塔层序号 t 只数塔片层 ----
        List<int> slabLayers = SlabLayers(slabs, l0);
        int n = slabLayers.Count;

        long[] thickness = SlabThickness(output, slabLayers);

        // 稀疏层合并：在 plan_tower 之前改写片厚，并掉的层仍照常规划，只是不打。
        bool[]? combinedAway = s.SparseLayersCombined && !s.SparseLayersSkipped
            ? CombineSparseTowerLayers(thickness, slabLayers, eventsByLayer, drafts, initial, s) : null;
        var events = new IReadOnlyList<TowerEvent>[n];
        for (int t = 0; t < n; t++)
        {
            int j = slabLayers[t];
            var list = new List<TowerEvent>(eventsByLayer[j].Count);
            foreach (int ei in eventsByLayer[j])
            {
                list.Add(Ev(drafts[ei]));
            }

            events[t] = list;
        }

        if (TowerSizer.Compute(sizingInputs, thickness, events, height, widths, wMax, issues) is not TowerSizing sizing)
        {
            return null;
        }

        // ---- S4 保留层〔Core WipeTower2.cpp〕：不生效（含时间模型改判整塔）时全部保留 ----
        bool[]? s4Keep = null;
        if (s.SparseLayersSkipped && s.S4 is { } s4)
        {
            var s4Layers = new TowerS4.Layer[n];
            for (int t = 0; t < n; t++)
            {
                s4Layers[t] = new TowerS4.Layer(output[slabLayers[t]].ZNm / 1e6, thickness[t] / 1e6, eventsByLayer[slabLayers[t]].Count);
            }

            s4Keep = TowerS4.Kept(s4Layers, ref s4, (sizing.PlanWidthNm > 0 ? sizing.PlanWidthNm : sizing.SideNm) / 1e6, sizing.DepthNm / 1e6);
            s = s with { S4 = s4 };
            if (!s4.Active)
            {
                // S4 不生效（零件离塔太近、时间模型判整塔、净空断言回退）即每层都打的整塔：同 E-TC-007 回退（ToolchangePlanStage）去掉"跳过稀疏层"，
                // 否则原版"跳过稀疏层且换刀 ≤ 1 次按首层打"会让第二次换刀前的每个塔层都打 brim、实心稀疏区、首层速度（D-TCO-006 0.x，负责人 12-11）。
                s = s with { SparseLayersSkipped = false };   // s4Keep 仍留着：塔片层表按跳过稀疏层裁过，靠它把无换刀层补回写出
            }
        }

        int s4SkippedCount = 0;
        double s4FirstSkippedZ = -1;
        if (s4Keep is not null)
        {
            for (int t = 1; t < n; t++)
            {
                if (eventsByLayer[slabLayers[t]].Count == 0 && !s4Keep[t] && s4SkippedCount++ == 0)
                {
                    s4FirstSkippedZ = output[slabLayers[t]].ZNm / 1e6;
                }
            }
        }

        var planDepths = new (long ZNm, long DepthNm)[n];
        for (int t = 0; t < n; t++)
        {
            planDepths[t] = (output[slabLayers[t]].ZNm, sizing.LayerDepth(t));
        }

        // ---- 首层墙外形包围盒最小点 = ToInternal(wipe_tower_x, y)，塔主体 R（= 原版墙框）缩进 δ；逐层 R_j 在 Y 向居中。
        TowerPlacement placement = TowerFootprint.Place(sizing, s, objects.Translation, height, layers[0].ZNm);
        if (sizing.Plan241 is Tower241Plan pp && Placement241(pp, s, objects.Translation, placement, height, layers[0].ZNm) is TowerPlacement placed241)
        {
            placement = placed241;
        }
        RectNm inner = placement.Inner, outer = placement.R;

        // ---- 塔层 q = 1 … n（n = 塔片层数；没有免塔片的层时 n = L₀ + 1）。
        var towerLayers = new TowerLayer[n];
        FilamentId current = initial;
        long firstBrimExtentCenterNm = 0;
        long prevBandsDepth = 0;              // 上一塔层的带深合计（Lix toolchanges_depth()）
        bool sparseLeftToRight = true;        // Lix m_left_to_right：稀疏区外框起角，跨层沿用最近一次冲刷的方向
        bool skipSparse = s.SparseLayersSkipped;
        var printed = new bool[n];            // 跳过稀疏层时：首层与有换刀的塔层；合并稀疏层时：未并掉的塔层；否则全部
        long compactedZ = 0;                  // 压缩塔顶：已打塔层的片厚累加〔Lix GCode.cpp m_last_wipe_tower_print_z + layer_height；起点 z_offset，打印坐标为 0〕
        int toolchangesDone = 0;              // 〔Lix〕`m_num_tool_changes`：此前已生成的塔换刀数
        bool prevInterface = false;
        Tower241State? state241 = sizing.Plan241 is null ? null : new Tower241State();
        for (int j = 0, t = 0; j <= l0; j++)
        {
            if (!slabs[j])
            {
                if (layers[j].Blocks.Length > 0)
                {
                    current = layers[j].Blocks[^1].Filament;
                }

                continue;
            }

            List<int> evs = eventsByLayer[j];
            int closureAfter = ClosureAfter(evs, drafts, s, layers[j]);
            FilamentId fc = closureAfter >= 0 ? drafts[evs[closureAfter]].To : evs.Count > 0 ? drafts[evs[0]].From : current;
            printed[t] = (!skipSparse || t == 0 || evs.Count > 0 || (s4Keep is not null && s4Keep[t])) && !(combinedAway is not null && combinedAway[t]);
            if (printed[t])
            {
                compactedZ = checked(compactedZ + thickness[t]);
            }

            // 跳过稀疏层时塔层打在压缩高度（锥形墙半径按它取）。
            long towerZ = skipSparse ? compactedZ : layers[j].ZNm;
            (RectNm innerJ, RectNm rJ) = sizing.Plan241 is null ? placement.Layer(sizing.LayerDepth(t)) : (inner, outer);
            // 原版肋长按本层打印高度 m_z_pos（不压缩），跳过稀疏层时恢复层肋端一次内收、新墙悬空。本库跳层时肋形墙与锥形墙一样按压缩高度（已知差异）。
            Point2[] outline = sizing.Plan241 is null ? LayerOutline(outer, rJ, s, height, towerZ) : [];
            // brim 倒角在本层规划深与首层不同时停；分块时规划深为 Σ 块的逐层深。
            bool depthChanged = sizing.PlanDepth(t) != sizing.PlanDepth(0);

            // 下一塔层有涉及可溶耗材的换刀时本层稀疏区改实心〔Lix layer_has_soluble_toolchange〕。
            bool solubleNext = false;
            if (t + 1 < n)
            {
                foreach (int ei in eventsByLayer[slabLayers[t + 1]])
                {
                    solubleNext |= s.TowerFilaments[drafts[ei].From.Value].Soluble || s.TowerFilaments[drafts[ei].To.Value].Soluble;
                }
            }

            // 跳过稀疏层时，已做换刀不超过 1 次的冲刷与收尾段按首层打。
            if (sizing.Plan241 is Tower241Plan p241)
            {
                towerLayers[t] = BuildTowerLayer241(t, j, towerZ, thickness[t], evs, drafts, fc, closureAfter, p241, state241!, outer, height, widths, wMax, s,
                    firstBrimExtentCenterNm, solubleNext, skipSparse ? toolchangesDone : int.MaxValue, prevInterface);
                innerJ = towerLayers[t].Body!.Value.Expand(-TowerFootprint.WallOffset(wMax));
            }
            else
            {
                towerLayers[t] = BuildTowerLayer(t, j, towerZ, thickness[t], evs, drafts, fc, innerJ, rJ, wMax, widths, s, outline,
                    firstBrimExtentCenterNm, sizing.PlanWidthNm, depthChanged, solubleNext, closureAfter, ref sparseLeftToRight, ref prevBandsDepth,
                    skipSparse ? toolchangesDone : int.MaxValue, prevInterface, sizing.Blocks, sizingInputs);
            }
            prevInterface = s.TowerInterface is not null && evs.Count > 0;
            toolchangesDone = checked(toolchangesDone + evs.Count);
            if (t == 0)
            {
                firstBrimExtentCenterNm = towerLayers[0].BrimLoops * TowerFootprint.BrimPitch(towerLayers[0].ClosureWidthNm, towerLayers[0].ThicknessNm);
            }

            if (j == l0)
            {
                lastInner = innerJ;
            }

            if (layers[j].Blocks.Length > 0)
            {
                current = layers[j].Blocks[^1].Filament;
            }

            t++;
        }

        if (skipSparse || combinedAway is not null)
        {
            // 跳过 / 并掉的塔层不进计划（不写出、不占路径）；塔高仍为未压缩的 H（brim 自动宽度、锥形墙按它，同原版 m_wipe_tower_height）。
            var kept = new List<TowerLayer>(n);
            for (int t = 0; t < n; t++)
            {
                if (printed[t])
                {
                    kept.Add(towerLayers[t]);
                }
            }

            towerLayers = [.. kept];
        }

        var report = new TowerReport(
            s.S4 is { } s4State ? new TowerS4Report(s4State.Active, s4State.OffReason, s4SkippedCount, s4FirstSkippedZ) : null, planDepths, inner.Depth);
        bool blockMode = sizing.Blocks is not null;
        bool official = sizing.Plan241 is not null;
        var plan = new TowerPlan(0, serves, inner, outer, wMax, WallLoops, height, towerLayers) { Report = report, CategoryBlocks = blockMode, Official241 = official, WallGap241 = official && s.WallGap, ExtraFlow241 = official ? Tower241Float.ExtraFlowOf(s.WipeTowerExtraFlowPercent) : 1f };
        if (ApplyIroningFallback(towerLayers, FootprintEdge(plan)))   // 起擦越界退化；外缘只取首层墙与 brim，不随带改变
        {
            plan = new TowerPlan(0, serves, inner, outer, wMax, WallLoops, height, towerLayers) { Report = report, CategoryBlocks = blockMode, Official241 = official, WallGap241 = official && s.WallGap, ExtraFlow241 = official ? Tower241Float.ExtraFlowOf(s.WipeTowerExtraFlowPercent) : 1f };
        }

        if (sizing.Plan241 is Tower241Plan pl)
        {
            CheckTower241(plan, FirstLayerOverrun241(pl), s.WideFastPurge);
        }
        else
        {
            ToolchangeInvariants.CheckTower(plan);
        }
        // 安全判定用旋转后外缘的轴对齐包围盒；计划不变式已在局部坐标判过。
        TowerRotation rotation = TowerFootprint.Rotation(s, objects.Translation);
        actual = new TowerActual(sizing, rotation.Bounds(FootprintEdge(plan)), false)
        {
            ApproachBox = rotation.Bounds(FirstOuterRingBounds(plan)),
            ApproachBody = rotation.Apply([new(outer.MinX, outer.MinY), new(outer.MaxX, outer.MinY), new(outer.MaxX, outer.MaxY), new(outer.MinX, outer.MaxY)]),
        };
        CheckFinal(plan, sizing, objects, s, issues, ActualObjectBrimSegments(layers[0]), ActualSupport(layers));
        if (s.CompactedClearance is { } cc && s.S4 is { } s4Final)
        {
            // S4：原版的切片后净空检查只作最后断言、不报错〔Core Print.cpp〕：不过时整塔重建；整塔仍不过才报 E-TC-007。
            var trial = new List<TcIssue>();
            CompactedTowerClearance.Check(EdgeCorners(actual!.Value.Edge), objects, cc, inst => CompactedRise(inst, plan, layers), trial);
            if (trial.Count > 0 && s4Final.OffReason != S4OffReason.ClearanceAssertion)
            {
                issues.RemoveRange(issuesAtEntry, issues.Count - issuesAtEntry);
                return BuildTower(layers, output, drafts, eventsByLayer, slabs, l0, serves, initial, objects,
                    s with { S4 = S4Settings.Off(S4OffReason.ClearanceAssertion, s4Final.ZVelocity, s4Final.ZAccel) }, issues, out lastInner, out actual, stepSlabs);
            }

            issues.AddRange(trial);
        }
        else if (s.CompactedClearance is { } cc2 && !s.S4Requested)
        {
            // 压缩塔净空终判（E-TC-007）：占地 = 实际塔外缘（含 brim，旋转后的包围盒，比原版的挤出点凸包大）；高出量 = 各打印塔层上 min(物体高, 该层 Z) − 塔层 Z 的最大值。
            CompactedTowerClearance.Check(EdgeCorners(actual!.Value.Edge), objects, cc2, inst => CompactedRise(inst, plan, layers), issues);
        }

        if (stepSlabs is not null && s4Keep is not null)
        {
            // S4 保留的塔层同样写塔段（步骤用的塔片层）。
            for (int t = 0; t < n; t++)
            {
                stepSlabs[slabLayers[t]] |= s4Keep[t];
            }
        }
        CheckMixedFamily(plan, s, issues);

        if (rotation.IsIdentity && !blockMode && !official)
        {
            // 分块模式不吸附：吸附按 Lix 逐层内转角的 float 运算串，分块各层不转。
            // 塔点吸附到原版 float 运算串的输出格：在全部判定之后做，移动 ≤ 1 µm；写出器、P7c 与 W-1 都看这份几何。塔有旋转角时原版另有一次 float 旋转，暂不吸附（已知差异）。
            plan = SnapToLixGrid(plan, objects.Translation, placement.Delta);
        }

        return rotation.IsIdentity ? plan : plan.Rotated(rotation); // MC-4：塔内全部点绕放置点旋转
    }

    private static Point2[] EdgeCorners(RectNm e) => [new(e.MinX, e.MinY), new(e.MaxX, e.MinY), new(e.MaxX, e.MaxY), new(e.MinX, e.MaxY)];

    private static long? CompactedRise(ObjectInstanceInfo inst, TowerPlan plan, LayerToolpaths[] layers)
    {
        if (inst.PlanHeightNm is not long top)
        {
            return null;
        }

        long rise = 0;
        foreach (TowerLayer tl in plan.Layers)
        {
            rise = Math.Max(rise, Math.Min(top, layers[tl.OutputLayer].ZNm) - tl.ZNm);
        }

        return rise;
    }

    /// <summary>
    /// 塔点吸附到原版的输出格（<see cref="LixTowerFloat"/>）：局部原点 = R 左下角，塔位 = 原点 − δ，W / D = R 的宽深，
    /// 内转角按输出层号，y_shift = 本层墙框相对全塔的 Y 缩进。离塔擦嘴路径不走塔的输出串，不吸附。
    /// </summary>
    private static TowerPlan SnapToLixGrid(TowerPlan plan, TaskTranslation t, Point2 delta)
    {
        RectNm outer = plan.Outer;
        Point2 originBed = t.ToBed(new Point2(outer.MinX, outer.MinY));
        Point2 anchorBed = t.ToBed(new Point2(outer.MinX - delta.X, outer.MinY - delta.Y));
        var lix = new LixTowerFloat(originBed, anchorBed, outer.Width, outer.Depth);
        var layers = new TowerLayer[plan.Layers.Length];
        for (int i = 0; i < layers.Length; i++)
        {
            TowerLayer l = plan.Layers[i];
            long ys = (l.Body?.MinY ?? outer.MinY) - outer.MinY;
            int q = i; // 内转角按塔层序号（没有免塔片的层时即输出层号）
            layers[i] = l.Mapped(p => t.ToInternal(lix.Snap(t.ToBed(p), q, ys)));
        }

        return new TowerPlan(plan.Id, plan.Serves.ToArray(), plan.Inner, outer, plan.WallPitchNm, plan.WallLoops, plan.HeightNm, layers) { Report = plan.Report, CategoryBlocks = plan.CategoryBlocks };
    }

    /// <summary>卸料挤出的 F 单独一行写（原版 ram 先写零长度带 F 的一行，再写不带 F 的挤出〔Lix WipeTowerWriter2::ram〕）。</summary>
    private static TowerItem[] RamFeedLines(List<TowerItem> unload)
    {
        var a = new TowerItem[unload.Count];
        for (int i = 0; i < a.Length; i++)
        {
            TowerItem it = unload[i];
            a[i] = it.Kind == TowerItemKind.Extrude ? it.WithSeparateFeed() : it;
        }

        return a;
    }

    /// <summary>
    /// 起擦方形螺旋的点列〔Lix spiral_flat_ironing〕：圈数 n = ⌈√A ÷ w_max ÷ 2⌉（A ≤ 0 或非有限时不走），第 k 圈 d = k·w_max。
    /// 圈数超过封顶（最外圈半宽 &gt; 500 mm，必然越出塔占地外缘）时返回 null，由调用方直接用退化写法（不得截断螺旋来"放得下"）。
    /// </summary>
    private static Point2[]? IroningSpiral(Point2 c, int dir, long wMax, double areaMm2)
    {
        if (!(areaMm2 > 0) || double.IsInfinity(areaMm2) || wMax <= 0)
        {
            return [];
        }

        double loops = Math.Ceiling(Math.Sqrt(areaMm2) * Mm / wMax / 2.0);
        if (loops * wMax > 500.0 * Mm)
        {
            return null;
        }

        int n = (int)loops;
        var pts = new Point2[4 * n];
        Point2 cur = c;
        for (int k = 1; k <= n; k++)
        {
            long d = k * wMax;
            cur = new Point2(c.X + d, cur.Y);
            pts[(4 * k) - 4] = cur;
            cur = new Point2(cur.X, c.Y + (dir * d));
            pts[(4 * k) - 3] = cur;
            cur = new Point2(c.X - d, cur.Y);
            pts[(4 * k) - 2] = cur;
            cur = new Point2(cur.X, c.Y - (dir * d));
            pts[(4 * k) - 1] = cur;
        }

        return pts;
    }

    /// <summary>
    /// 起擦越界退化：带的起擦空移有任一点在塔占地外缘 <paramref name="edge"/>（E-TC-001 同一外缘，局部坐标）之外时，
    /// 改用起擦方框。返回是否改过。
    /// </summary>
    private static bool ApplyIroningFallback(TowerLayer[] layers, RectNm edge)
    {
        bool changed = false;
        for (int j = 0; j < layers.Length; j++)
        {
            TowerLayer l = layers[j];
            TowerBand[]? nb = null;
            for (int b = 0; b < l.Bands.Length; b++)
            {
                TowerBand band = l.Bands[b];
                if (band.IroningFrom < 0 || IroningInside(band, edge))
                {
                    continue;
                }

                nb ??= l.Bands.ToArray();
                nb[b] = band.WithIroningFallback();
            }

            if (nb is not null)
            {
                layers[j] = l.WithBands(nb);
                changed = true;
            }
        }

        return changed;
    }

    private static bool IroningInside(TowerBand band, RectNm edge)
    {
        ReadOnlySpan<TowerItem> w = band.Wipe;
        for (int i = band.IroningFrom; i < band.IroningFrom + band.IroningCount; i++)
        {
            foreach (Point2 p in w[i].Travel)
            {
                if (!edge.Contains(p))
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>换料点 = 带起点沿推进方向 <paramref name="dir"/> 再进 w_max（<see cref="TowerBand.ChangeAt"/>；X 镜像不改 Y，镜像前后同式）。</summary>
    private static Point2 ChangePoint(Point2 start, int dir, long wMax) => new(start.X, start.Y + (dir * wMax));

    /// <summary>
    /// 换刀块之后的离塔擦嘴路径（<see cref="TowerBand.ExitWipe"/>）：从冲刷末点 E 沿推进反方向退一行 s_j，再沿与末行相反的方向走到末行起端一侧的墙中心线
    /// （内区边外 ½·w_max）〔Lix WipeTower2.cpp：先 y − dy，再到塔局部 x = 0 或塔宽，取决于末行方向〕。在已镜像的带坐标中求。
    /// </summary>
    private static Point2[] BandExitWipe(TowerItem[] wipe, int dir, long sj, RectNm inner, long wMax)
    {
        Point2? end = null;
        ExtrusionPath? lastRow = null;
        foreach (TowerItem i in wipe)
        {
            if (i.Kind == TowerItemKind.Extrude)
            {
                end = i.Path!.Points[^1];
                lastRow = i.Path;
            }
            else if (i.Kind == TowerItemKind.Travel)
            {
                end = i.Travel[^1];
            }
        }

        if (end is not Point2 e || lastRow is null)
        {
            return [];
        }

        bool rowWentLeft = lastRow.Points[^1].X < lastRow.Points[0].X;
        long farX = rowWentLeft ? inner.MaxX + HalfOf(wMax) : inner.MinX - HalfOf(wMax);
        long backY = e.Y - (dir * sj);
        return [e, new Point2(e.X, backY), new Point2(farX, backY)];
    }

    private static TowerEvent Ev(EventDraft e) => new(e.From, e.To, e.WipeMm3, e.UnloadMm3);

    private const int UnloadRowTravelFeed = 7200;

    private const int AfterUnloadTravelFeed = 2400;

    private const int ContactFeed = 1200;

    /// <summary>
    /// 一个换刀带的路径。<paramref name="offset"/> 为带起始边距本层内区起始边的距离；<paramref name="inner"/> 为本层内区。
    /// 行数与行位置取 <see cref="TowerSizer.Band"/>（按原版塔宽 <paramref name="planWidth"/>）；冲刷行端落在内区边上，计划 E 按 P8 同一挤出函数与流量系数逐条求出。
    /// </summary>
    /// <remarks>
    /// 分块模式：<paramref name="wipeOffset"/> 非空时卸料段放在 <paramref name="offset"/>（换出类别块的当前位置，卸料行整体下移 ½w_max），
    /// 冲刷段放在 <paramref name="wipeOffset"/>（换入类别块的当前位置），不走经典一支。<paramref name="fullUnload"/>：换出块本层为 Contact，卸料写满规划行
    /// 〔2.4.1 WipeTower2.cpp〕；<paramref name="contactWipe"/>：换入块本层为 Contact，冲刷写满规划行、每行不高于 F1200、不起擦。
    /// </remarks>
    private static TowerBand BuildBand(
        EventDraft e, int eventIndex, int j, long h, RectNm inner, RectNm body, int dir, long offset, TowerWidths[] widths, long wMax, long planWidth,
        ToolChangeSettings s, long prevBandsDepth, bool slowFirst = false, bool solubleNext = false, long? wipeOffset = null, bool fullUnload = false, bool contactWipe = false)
    {
        bool first = j == 0;
        // 塔接口层：有换刀的塔层即接口层〔Lix WipeTower2.cpp m_current_layer_has_interface = toolchanges_depth() > ε〕。
        TowerInterfaceSettings? iface = s.TowerInterface;
        TowerWidths wf = widths[e.From.Value];
        TowerWidths wt = widths[e.To.Value];
        double fx = s.SizingInputs.ExtraFlow;
        bool classic = !s.WallGap && e.UnloadMm3 > 0 && wipeOffset is null;
        BandPlan g = TowerSizer.Band(Ev(e), planWidth, h, first, widths, wMax, ExactRational.FromDouble(fx), classic, s.PurgeExact)
            ?? throw new InvalidOperationException("band plan must exist once the tower is sized");
        if (classic)
        {
            return BuildClassicBand(e, eventIndex, first, h, inner, dir, offset, widths, wMax, g, s, j >= 2 ? prevBandsDepth : null, slowFirst, iface);
        }

        long sj = g.Sj;
        long edge = dir < 0 ? inner.MaxY : inner.MinY;
        long Y(long off) => edge + (dir * off);
        double k = first ? s.TowerFlowFactorFirstLayer : s.TowerFlowFactor;
        long wipeStartX = inner.MinX + wMax;
        // 擦够即止〔Core 84406f5be6 WipeTower2.cpp〕：带按所需行数规划（TowerSizer.Band）；首层与下一塔层有
        // 可溶换刀的层仍写满规划的整行（原版 u1tco_layer_must_complete），其余层冲刷到量即停、卸料只写卸料量，卸料带余下部分留空。
        bool exactWipe = s.PurgeExact && !first && !solubleNext;
        bool exactUnload = exactWipe && !fullUnload;
        bool exactRows = exactWipe && !contactWipe;
        long wbase = wipeOffset is long wo ? wo - g.UnloadDepth : offset;   // 冲刷段相对冲刷首行的基准（不分块时即带起始边）
        long ubase = wipeOffset is null ? offset : offset - HalfOf(wMax);
        var start = new Point2(wipeStartX, Y(wbase + g.FirstWipeRow));

        // ---- 卸料：线宽 ρ·w_from，X ∈ [x_l + w_max, x_r − w_max]，n_u 行整行写满，行间空移。
        var unload = new List<TowerItem>();
        FilamentSettings ff = s.Filament(e.From);
        long eReqU = e.UnloadMm3 > 0 ? ExtrusionMath.VolumeToFilamentNm(e.UnloadMm3, ff) : 0;
        long wu = wf.Wu;
        long ux0 = inner.MinX + wMax;
        long ux1 = inner.MaxX - wMax;
        long unloadE = 0;
        long unloadRowE = 0;
        int unloadRows = 0;
        Point2 entry = start;
        if (g.Nu > 0)
        {
            if (ux1 <= ux0)
            {
                throw new InvalidOperationException("unload rows must have positive length (S-TC-001 3.7.3)");
            }

            int feed = UnloadFeed(s, e.From, wu, h, first);
            unloadRowE = ExtrusionMath.FilamentLengthNm(ux1 - ux0, wu, h, ff, k);
            entry = new Point2(ux0, Y(ubase + g.FirstUnloadRow));
            Point2 pos = entry;

            // 卸料本身长 L = V_u ÷ A(w_u, h)，之后把卸料带补齐到整行（预留行数）；原版两段分开写〔Lix WipeTower2.cpp：卸料段按卸料长度，
            // 停在行中时其后的补齐段另起一条〕，所以卸料止于某行中间时该行在 L 处拆为两段（总长与每毫米挤出不变）。
            long ramLeft = LengthForVolumeNm(e.UnloadMm3, wu, h, 1.0);
            if (exactUnload)
            {
                // 不补齐时卸料段自身须不少于 V_u：按 k 求长，另加 u_t + 1 nm（同经典一支）。
                ramLeft = LengthForVolumeNm(e.UnloadMm3, wu, h, k) + EUnitsLengthNm(s.TowerEUnitNm + 1, wu, h, ff, k);
            }
            for (int row = 0; row < g.Nu; row++)
            {
                long rowOff = ubase + g.FirstUnloadRow + (row * g.Pu);
                if (row > 0)
                {
                    pos = new Point2(pos.X, Y(rowOff));
                    unload.Add(TowerItem.Move(TowerMotionFamily.Unload, [pos], UnloadRowTravelFeed));
                }

                long rowEnd = row % 2 == 0 ? ux1 : ux0;
                long rowLen = ux1 - ux0;
                if (ramLeft > 0 && ramLeft < rowLen - TowerEpsilonNm)
                {
                    long splitX = pos.X + (row % 2 == 0 ? ramLeft : -ramLeft);
                    Extrude(unload, TowerMotionFamily.Unload, ref pos, new Point2(splitX, Y(rowOff)), wu, h, first, ff, k, feed, ref unloadE);
                }

                if (exactUnload && ramLeft < rowLen - TowerEpsilonNm)
                {
                    unloadRows++;
                    break;   // 卸料量写完即止，不补齐到行尾〔Core WipeTower2.cpp〕
                }

                ramLeft -= rowLen;
                Extrude(unload, TowerMotionFamily.Unload, ref pos, new Point2(rowEnd, Y(rowOff)), wu, h, first, ff, k, feed, ref unloadE);
                unloadRows++;
                if (exactUnload && ramLeft < TowerEpsilonNm)
                {
                    break;
                }
            }

            // 卸料后空移 F2400 到冲刷首行之上 w_max 处（换料点），换料后再落回首行〔Lix WipeTower2.cpp〕。
            unload.Add(TowerItem.Move(TowerMotionFamily.Unload, [ChangePoint(start, dir, wMax)], AfterUnloadTravelFeed));
        }

        // ---- 冲刷：起擦 + n_w 整行，行端在内区边 x_l、x_r。
        FilamentSettings ft = s.Filament(e.To);
        long eReqW = ExtrusionMath.VolumeToFilamentNm(e.WipeMm3, ft);
        long wx0 = inner.MinX;
        long wx1 = inner.MaxX;
        int[] feeds = WipeFeeds(s, e.To, wt.W, h, first, fx, k, slowFirst, Math.Max(1, g.Nw));   // 起擦用第 0 行速度
        if (contactWipe)
        {
            // 换入块为 Contact：冲刷速度不高于原版 m_contact_speed 20 mm/s（已知差异）。
            for (int i = 0; i < feeds.Length; i++)
            {
                feeds[i] = Math.Min(feeds[i], ContactFeed);
            }
        }
        var wipe = new List<TowerItem>();
        long wipeE = 0;
        double kw = k * fx; // 冲刷行每 mm 挤出 × f（原版 set_extrusion_flow(m_extrusion_flow · m_extra_flow)）
        long wipeRowE = ExtrusionMath.FilamentLengthNm(wx1 - wx0, wt.W, h, ft, kw);
        Point2 wpos = start;
        TowerItem[] boxStart = [];
        int ironFrom = -1, ironCount = 0;
        int preCount = PreExtrude(wipe, ref wpos, wx0, wx1, wt.W, h, first, ft, e.To, iface);
        Point2 wipeFrom = wpos;   // 预挤出不计入冲刷量（显式 E，不进 wipeE）
        // 起擦（照原版〔Lix toolchange_Wipe；spiral_flat_ironing〕）：开墙缺口、首行向右、起点离冲刷框左边
        // < 2.5·w 时才起擦；不开缺口时首行直接从起点写起。试验开关打开时不起擦，与不开缺口一支相同。
        if (s.WallGap && !s.SkipTowerIroning && iface is null && !contactWipe && 2 * (wipeStartX - wx0) < 5 * wt.W)
        {
            long ironLen = Math.Min(WipeStartLengthNm, Math.Max(wx1 - wipeStartX, 0));
            var p3 = new Point2(wipeStartX + ironLen, start.Y);
            Extrude(wipe, TowerMotionFamily.WipeStart, ref wpos, p3, wt.W, h, first, ft, kw, feeds[0], ref wipeE, fx);
            if (ft.RetractLengthNm > 0)
            {
                wipe.Add(TowerItem.EOnly(TowerItemKind.Retract, TowerMotionFamily.WipeStart, ft.RetractLengthNm, Feed(ExactRational.FromDouble(ft.RetractSpeed))));
            }

            // 原版：退回 1.5L（F600）→ 前进 0.5L 回到起点（F240）→ 以起点为中心的方形螺旋（每圈外扩 w_max，F600）→ 空移到铁平终点（冲刷首行速度）。
            ironFrom = wipe.Count;
            Point2 c = start;
            wipe.Add(TowerItem.Move(TowerMotionFamily.WipeStartIroning, [new Point2(p3.X - ironLen - HalfOf(ironLen), c.Y)], WipeBoxFeed));
            wipe.Add(TowerItem.Move(TowerMotionFamily.WipeStartIroning, [c], WipeReturnFeed));
            Point2[]? spiral = IroningSpiral(c, dir, wMax, s.Tower(e.To).TowerIroningAreaMm2);
            if (spiral is { Length: > 0 })
            {
                wipe.Add(TowerItem.Move(TowerMotionFamily.WipeStartIroning, spiral, WipeBoxFeed));
            }

            // 回铁平终点按冲刷首行速度，不超过空移速度。
            wipe.Add(TowerItem.Move(TowerMotionFamily.WipeStartIroning, [p3], Math.Min(feeds[0], TravelFeed(s, e.To))));
            ironCount = wipe.Count - ironFrom;

            // 退化写法（越出塔占地外缘时用）：现有起擦方框，按本层墙框 R_j 裁剪。
            long bx0 = Math.Max(start.X - WipeBoxHalfNm, body.MinX);
            long bx1 = Math.Min(start.X + WipeBoxHalfNm, body.MaxX);
            long by0 = Math.Max(start.Y - WipeBoxHalfNm, body.MinY);
            long by1 = Math.Min(start.Y + WipeBoxHalfNm, body.MaxY);
            boxStart =
            [
                TowerItem.Move(TowerMotionFamily.WipeStart, [new(bx0, by0), new(bx1, by0), new(bx1, by1), new(bx0, by1), new(bx0, by0)], WipeBoxFeed),
                TowerItem.Move(TowerMotionFamily.WipeStart, [p3], WipeReturnFeed),
            ];
            if (spiral is null)
            {
                // 螺旋大到必然越出塔占地外缘（超过封顶圈数）：直接用退化写法。
                wipe.RemoveRange(ironFrom, ironCount);
                wipe.AddRange(boxStart);
                ironFrom = -1;
                ironCount = 0;
                boxStart = [];
            }
            if (ft.RetractLengthNm > 0)
            {
                wipe.Add(TowerItem.EOnly(TowerItemKind.Deretract, TowerMotionFamily.WipeStart, ft.RetractLengthNm, Feed(ExactRational.FromDouble(ft.DeretractSpeed))));
            }
        }

        // 行形：4 行一周期，i mod 4 = 0 / 2 向右、1 / 3 向左；向右终点 x_r − (i mod 4 = 0 ? 0 : 1.5w)，向左终点 x_l + (i mod 4 = 1 ? 0 : 1.5w)；
        // 第 i 行之后的连接段斜移 ΔX = (i mod 4 = 0 ? −1.5w : i mod 4 = 1 ? +1.5w : 0)、推进 s_j，同样挤出。行数 n_w 不变。
        long step = (long)Rounding.HalfUp(checked(3 * wt.W), 2);
        // 擦够即止的冲刷长度：按 k̂ = min(1, k) 求，另加 u_t + 1 nm 与 ε（同经典一支）；起擦挤出的一段计入〔Core WipeTower2.cpp〕。
        long toWipe = exactRows
            ? LengthForVolumeNm(e.WipeMm3, wt.W, h, Math.Min(1.0, k) * fx) + EUnitsLengthNm(s.TowerEUnitNm + 1, wt.W, h, ft, kw) + TowerEpsilonNm - Math.Abs(wpos.X - wipeFrom.X)
            : 0;
        int wipeRows = 0;
        for (int row = 0; row < g.Nw; row++)
        {
            int feed = feeds[row];
            long rowOffset = wbase + g.FirstWipeRow + (row * sj);
            if (row > 0)
            {
                // 连接段沿用前一行速度：原版走完连接段后才在下一行开头改速〔Lix WipeTower2.cpp〕。
                int prev = (row - 1) % 4;
                long dx = prev == 0 ? -step : prev == 1 ? step : 0;
                toWipe -= (long)Math.Sqrt(((double)dx * dx) + ((double)sj * sj));   // 连接段也计入〔Core WipeTower2.cpp〕
                Extrude(wipe, TowerMotionFamily.Purge, ref wpos, new Point2(wpos.X + dx, Y(rowOffset)), wt.W, h, first, ft, kw, feeds[row - 1], ref wipeE, fx);
            }

            int m = row % 4;
            long endX = m == 0 ? wx1 : m == 1 ? wx0 : m == 2 ? wx1 - step : wx0 + step;
            if (exactRows && Math.Abs(endX - wpos.X) > Math.Max(0, toWipe))
            {
                endX = wpos.X + (m % 2 == 0 ? 1 : -1) * Math.Max(0, toWipe);   // 到量即停，可停在行中〔Core WipeTower2.cpp〕
            }

            Point2 end = new(endX, Y(rowOffset));
            toWipe -= Math.Abs(endX - wpos.X);
            if (endX != wpos.X)
            {
                Extrude(wipe, TowerMotionFamily.Purge, ref wpos, end, wt.W, h, first, ft, kw, feed, ref wipeE, fx);
            }

            wipeRows++;
            if (exactRows && toWipe < TowerEpsilonNm && row < g.Nw - 1)
            {
                // 到量后空移 F7200 到本行起始一侧〔Core WipeTower2.cpp〕；末行写完即出带，同原版 cleaning_box 顶的判断。
                wipe.Add(TowerItem.Move(TowerMotionFamily.Purge, [new Point2(m % 2 == 0 ? wx0 + step : wx1 - step, wpos.Y)], UnloadRowTravelFeed));
                break;
            }
        }

        if ((!exactUnload && unloadRows != g.Nu) || (!exactRows && wipeRows != g.Nw))
        {
            throw new InvalidOperationException("tower band rows differ from the planned row counts");
        }

        // ---- 从墙缺口入塔〔Lix WipeTower2.hpp〕：入塔点 P_e 在内区左边、冲刷首行（无卸料时为带起始边），
        // 框内先横移到 x_l + w_max，再到卸料首行起点（无卸料时到冲刷首行起点）。
        if (s.WallGap)
        {
            // 无卸料时原版换料前不动，换料后经换料点落回首行〔Lix WipeTower2.cpp 只 set_position〕，框内不先横移。
            Point2 gapPoint = new(inner.MinX, g.Nu > 0 ? start.Y : Y(wbase));
            if (g.Nu > 0)
            {
                unload.InsertRange(0, [
                    TowerItem.MoveInherit(TowerMotionFamily.Unload, [new Point2(wipeStartX, gapPoint.Y)], TravelFeed(s, e.From)),
                    TowerItem.MoveInherit(TowerMotionFamily.Unload, [entry], TravelFeed(s, e.From))]);
            }

            entry = gapPoint;
        }

        long actual = g.FirstWipeRow + ((wipeRows - 1) * sj) + HalfOf(wt.W);
        TowerItem[] unloadItems = RamFeedLines(unload), wipeItems = wipe.ToArray();

        // ---- X 镜像（原版每层转 180°）：起始边在 Y 最大一侧的层，带内全部运动 x′ = x_l + x_r − x。
        if (dir < 0)
        {
            long sum = inner.MinX + inner.MaxX;
            entry = MirrorX(entry, sum);
            start = MirrorX(start, sum);
            unloadItems = MirrorX(unloadItems, sum);
            wipeItems = MirrorX(wipeItems, sum);
            boxStart = MirrorX(boxStart, sum);
        }

        return new TowerBand(
            eventIndex, entry, start, ChangePoint(start, dir, wMax), g.Depth, actual, wu, g.Pu, unloadRows, wt.W, sj, wipeRows, eReqU, eReqW,
            unloadRowE, wipeRowE, unloadE, wipeE, unloadItems, wipeItems)
        {
            ExitWipe = BandExitWipe(wipeItems, dir, sj, inner, wMax),
            FromWidthNm = wf.W,
            IroningFrom = ironFrom,
            IroningCount = ironCount,
            IroningFallback = boxStart,
            PreExtrudeCount = preCount,
        };
    }

    /// <summary>
    /// 经典带排布（有卸料、不开墙缺口；〔Lix toolchange_Unload / toolchange_Wipe，boundary_wipe_start 为假的一支，读码后自行实现〕）。在未镜像的带坐标中求，最后镜像。
    /// 卸料端对齐：第 j ≥ 2 层（<paramref name="prevBandsDepth"/> 非空）、本带卸料末行 y₀ + n_u·p_u &gt; 上一层带深 + 1.5·w_max 时，
    /// 先按 w_from 写一段长 ℓ₁ − w_u 的前导线（ℓ₁ 为冲刷首行长），本行可用长度相应扣去。
    /// 卸料按体积求长 L_u = V_u ÷ (k·A(w_u, h))，写完即止（末行可只写一部分）；冲刷首行 y = 卸料末行 + ½(w_u − w_max)，沿卸料末行方向写。
    /// 冲刷按长度 x_w = V_w ÷ (f·A(w, h)) 计，每行写完扣去本行长度；行心越过带框顶 − ½w 时写完本行即止；行形与速度同塔冲刷，不起擦。
    /// </summary>
    private static TowerBand BuildClassicBand(
        EventDraft e, int eventIndex, bool first, long h, RectNm inner, int dir, long offset, TowerWidths[] widths, long wMax, BandPlan g, ToolChangeSettings s,
        long? prevBandsDepth, bool slowFirst = false, TowerInterfaceSettings? iface = null)
    {
        TowerWidths wf = widths[e.From.Value];
        TowerWidths wt = widths[e.To.Value];
        double fx = s.SizingInputs.ExtraFlow;
        long edge = dir < 0 ? inner.MaxY : inner.MinY;
        long Y(long off) => edge + (dir * off);
        double k = first ? s.TowerFlowFactorFirstLayer : s.TowerFlowFactor;

        // ---- 卸料。
        FilamentSettings ff = s.Filament(e.From);
        long eReqU = ExtrusionMath.VolumeToFilamentNm(e.UnloadMm3, ff);
        long wu = wf.Wu;
        long ux0 = inner.MinX + wMax, ux1 = inner.MaxX - wMax;
        if (ux1 <= ux0)
        {
            throw new InvalidOperationException("unload rows must have positive length (S-TC-001 3.7.3)");
        }

        Point2 entry = new(inner.MinX, Y(offset));
        var unload = new List<TowerItem>();
        long rowOff = offset + g.FirstUnloadRow;
        Point2 pos = new(ux0, Y(rowOff));
        unload.Add(TowerItem.MoveInherit(TowerMotionFamily.Unload, [pos], TravelFeed(s, e.From))); // 换刀前为换出耗材的头〔Lix WipeTower2.cpp〕
        int feedU = UnloadFeed(s, e.From, wu, h, first);
        long unloadRowE = ExtrusionMath.FilamentLengthNm(ux1 - ux0, wu, h, ff, k);
        long unloadE = 0;
        // 写出器按 E 精度 u_t 量化，一段写出量与规划量差 ≤ u_t（每行写完 |C − W| ≤ ½u_t），所以按 V_u 再加 u_t + 1 nm 的长度写，
        // 保证写出量不少于 V_u（原版按 float 写到量即止；已知差异）。
        long left = LengthForVolumeNm(e.UnloadMm3, wu, h, k) + EUnitsLengthNm(s.TowerEUnitNm + 1, wu, h, ff, k);
        bool ltr = true;
        long remaining = ux1 - ux0;
        int unloadRows = 1;
        if (prevBandsDepth is long pd && offset + g.UnloadDepth > pd + HalfOf(3 * wMax))
        {
            // 前导线按 w_from 的截面出料（原版 writer 的 m_extrusion_flow），线宽标注仍为 w_u（原版 change_analyzer_line_width）；
            // 速度取卸料首段速度（原版沿用前一空移的 F；已知差异）。
            long lead = g.FirstWipeLine - wu;
            if (lead != 0)
            {
                double r = (wf.W - (ExtrusionMath.Gamma * h)) / (wu - (ExtrusionMath.Gamma * h));   // A(w_from, h) ÷ A(w_u, h)
                Extrude(unload, TowerMotionFamily.Unload, ref pos, new Point2(pos.X + lead, pos.Y), wu, h, first, ff, k * r, feedU, ref unloadE, r);
                remaining -= lead;
            }
        }

        while (left > 0)
        {
            long dist = Math.Min(left, remaining);
            Extrude(unload, TowerMotionFamily.Unload, ref pos, new Point2(pos.X + (ltr ? dist : -dist), pos.Y), wu, h, first, ff, k, feedU, ref unloadE);
            left -= dist;
            remaining -= dist;
            if (remaining < TowerEpsilonNm)
            {
                rowOff += g.Pu;
                pos = new Point2(pos.X, Y(rowOff));
                unload.Add(TowerItem.Move(TowerMotionFamily.Unload, [pos], UnloadRowTravelFeed));
                ltr = !ltr;
                remaining = ux1 - ux0;
                unloadRows++;
            }
        }

        // 卸料后空移 F2400 到冲刷首行之上 w_max 处（换料点），换料后再落 w_max〔Lix WipeTower2.cpp〕；带起点为冲刷首行。
        long wipeOff = rowOff + HalfOf(wu - wMax);
        var start = new Point2(pos.X, Y(wipeOff));
        unload.Add(TowerItem.Move(TowerMotionFamily.Unload, [new Point2(pos.X, Y(wipeOff + wMax))], AfterUnloadTravelFeed));

        // ---- 冲刷。
        FilamentSettings ft = s.Filament(e.To);
        long eReqW = ExtrusionMath.VolumeToFilamentNm(e.WipeMm3, ft);
        long wx0 = inner.MinX, wx1 = inner.MaxX;
        long sj = g.Sj;
        long lw = wt.W;
        long step = (long)Rounding.HalfUp(checked(3 * lw), 2);
        long top = offset + g.Depth - HalfOf(wMax);          // 带框顶（原版 cleaning_box.lu.y）
        int maxRows = checked((int)((g.Depth / Math.Max(1, sj)) + 4));
        int[] feeds = WipeFeeds(s, e.To, lw, h, first, fx, k, slowFirst, maxRows);
        double kw = k * fx;
        long wipeRowE = ExtrusionMath.FilamentLengthNm(wx1 - wx0, lw, h, ft, kw);
        var wipe = new List<TowerItem>();
        long wipeE = 0;
        // 冲刷长度按 k̂ = min(1, k) 求（k < 1 时只多冲刷），另加 u_t + 1 nm 与 ε 的长度（同卸料）。
        // 接口层冲刷加长 filament_tower_interface_purge_volume × 线材截面（mm³），带深仍按原冲刷量规划，到带顶为止〔Lix WipeTower2.cpp〕。
        double wipeMm3 = e.WipeMm3;
        if (iface is not null && iface.PurgeLengthMm[e.To.Value] > 0)
        {
            wipeMm3 += iface.PurgeLengthMm[e.To.Value] * ExtrusionMath.FilamentAreaMm2(ft);
        }

        long toWipe = LengthForVolumeNm(wipeMm3, lw, h, Math.Min(1.0, k) * fx) + EUnitsLengthNm(s.TowerEUnitNm + 1, lw, h, ft, kw) + TowerEpsilonNm;
        Point2 wpos = start;
        long yOff = wipeOff;
        int preCount = PreExtrude(wipe, ref wpos, wx0, wx1, lw, h, first, ft, e.To, iface);
        if ((ltr ? wx1 - wpos.X : wpos.X - wx0) < (5 * lw / 2))
        {
            yOff += sj;
            wpos = new Point2(ltr ? wx1 - lw : wx0 + lw, Y(yOff));
            wipe.Add(TowerItem.MoveInherit(TowerMotionFamily.Purge, [wpos], TravelFeed(s, e.To)));
            ltr = !ltr;
        }

        int wipeRows = 0;
        bool topStopped = false;
        for (int i = 0; ; i++)
        {
            int feed = feeds[Math.Min(i, feeds.Length - 1)];
            long tx = wpos.X;
            long endX = ltr ? wx1 - (i % 4 == 0 ? 0 : step) : wx0 + (i % 4 == 1 ? 0 : step);
            Extrude(wipe, TowerMotionFamily.Purge, ref wpos, new Point2(endX, wpos.Y), lw, h, first, ft, kw, feed, ref wipeE, fx);
            wipeRows++;
            if (yOff + TowerEpsilonNm > top - HalfOf(lw))
            {
                // 带顶停写时擦料长度尚未写完：记为带顶截停（Lix 同样停写）
                topStopped = toWipe - Math.Abs(tx - wpos.X) >= TowerEpsilonNm;
                break;
            }

            toWipe -= Math.Abs(tx - wpos.X);
            if (toWipe < TowerEpsilonNm)
            {
                wipe.Add(TowerItem.Move(TowerMotionFamily.Purge, [new Point2(ltr ? wx0 + step : wx1 - step, wpos.Y)], UnloadRowTravelFeed));
                break;
            }

            long dx = i % 4 == 0 ? -step : i % 4 == 1 ? step : 0;
            yOff += sj;
            Extrude(wipe, TowerMotionFamily.Purge, ref wpos, new Point2(wpos.X + dx, Y(yOff)), lw, h, first, ft, kw, feed, ref wipeE, fx);
            ltr = !ltr;
        }

        long actual = yOff - offset + HalfOf(lw);
        TowerItem[] unloadItems = RamFeedLines(unload), wipeItems = wipe.ToArray();
        if (dir < 0)
        {
            long sum = inner.MinX + inner.MaxX;
            entry = MirrorX(entry, sum);
            start = MirrorX(start, sum);
            unloadItems = MirrorX(unloadItems, sum);
            wipeItems = MirrorX(wipeItems, sum);
        }

        return new TowerBand(
            eventIndex, entry, start, ChangePoint(start, dir, wMax), g.Depth, actual, wu, g.Pu, unloadRows, lw, sj, wipeRows, eReqU, eReqW,
            unloadRowE, wipeRowE, unloadE, wipeE, unloadItems, wipeItems)
        {
            ExitWipe = BandExitWipe(wipeItems, dir, sj, inner, wMax),
            FromWidthNm = wf.W,
            PreExtrudeCount = preCount,
            TopStopped = topStopped,
        };
    }

    /// <summary>
    /// 接口层预挤出〔Lix extrude_explicit〕：距离与长度都 &gt; 0 时，从冲刷起点沿塔局部 +X 走 <c>pre_extrusion_dist</c>（钳在冲刷框内），挤出 E = <c>pre_extrusion_length</c>，
    /// F600 按 <c>filament_max_volumetric_speed</c> 限速。放在 <paramref name="wipe"/> 开头（项的 <see cref="TowerItem.ENm"/> 为显式 E）。返回项数（0 或 1）。
    /// </summary>
    private static int PreExtrude(List<TowerItem> wipe, ref Point2 pos, long xl, long xr, long w, long h, bool first, FilamentSettings fil, FilamentId to, TowerInterfaceSettings? iface)
    {
        if (iface is null || iface.PreDistNm[to.Value] <= 0 || iface.PreLengthNm[to.Value] <= 0)
        {
            return 0;
        }

        long x = Math.Max(xl, Math.Min(xr, pos.X + iface.PreDistNm[to.Value]));
        double eMm = iface.PreLengthNm[to.Value] / (double)Mm;
        double f = PreExtrudeFeed((x - pos.X) / (double)Mm, eMm, fil);
        if (x != pos.X && f < SpeedPlanner.MinFeedMmPerMin)
        {
            // 偏离原版：XY 很短时原版按体积流量把 F 压到 60 mm/min 以下（极短时写出 F0，固件报错停打），
            // 本引擎不写 F < 60 的运动，改为原地只挤 E（按 len == 0 的限速），不走这段不足约 0.25 mm 的 XY。
            x = pos.X;
            f = PreExtrudeFeed(0, eMm, fil);
        }

        int feed = Math.Max(1, (int)Math.Floor(f + 0.5));
        if (x == pos.X)
        {
            // 终点被钳回起点：原版不跳过，仍写只含 E 的一行 G1 E{e} F{f}（无 XY），时间按 |e| ÷ F。
            wipe.Add(TowerItem.ExplicitEOnly(TowerMotionFamily.WipeStart, iface.PreLengthNm[to.Value], feed));
            return 1;
        }

        var end = new Point2(x, pos.Y);
        wipe.Add(TowerItem.ExtrudeExplicit(TowerMotionFamily.WipeStart, TowerPath(pos, end, w, h, first), iface.PreLengthNm[to.Value], feed));
        pos = end;
        return 1;
    }

    /// <summary>
    /// 预挤出的 F：600 mm/min 按 <c>filament_max_volumetric_speed</c> ÷ 线材截面限速，len == 0 时以 |e| 代替 len
    /// 〔Lix 3bd21e04 WipeTower2.cpp extrude_explicit e_speed〕。
    /// </summary>
    private static double PreExtrudeFeed(double lenMm, double eMm, FilamentSettings fil)
    {
        double f = 600;
        if (fil.MaxVolumetricSpeed != 0)
        {
            double eSpeed = eMm / ((lenMm == 0 ? Math.Abs(eMm) : lenMm) / f * 60);
            f /= Math.Max(1.0, eSpeed / (fil.MaxVolumetricSpeed / ExtrusionMath.FilamentAreaMm2(fil)));
        }

        return f;
    }

    /// <summary>挤出 <paramref name="eNm"/> 线材所需的路径长度（nm，向上取整）。</summary>
    private static long EUnitsLengthNm(long eNm, long w, long h, FilamentSettings fil, double k)
    {
        long perMm = ExtrusionMath.FilamentLengthNm(Mm, w, h, fil, k);
        return perMm > 0 ? (long)Math.Ceiling((double)eNm * Mm / perMm) : 0;
    }

    /// <summary>体积 <paramref name="volumeMm3"/> 按线宽 <paramref name="w"/>、层厚 <paramref name="h"/> 与系数 <paramref name="factor"/> 摊成的长度 V ÷ (factor·A(w, h))（nm，HalfUp）。</summary>
    private static long LengthForVolumeNm(double volumeMm3, long w, long h, double factor)
    {
        ExactRational a = TowerSizer.CrossSection(w, h) * ExactRational.FromDouble(factor);
        return a.IsPositive ? (ExactRational.FromDouble(volumeMm3) * ExactRational.FromInt(BigInteger.Pow(10, 18)) / a).HalfUpToInt64() : 0;
    }

    private static Point2 MirrorX(Point2 p, long sum) => new(sum - p.X, p.Y);

    /// <summary>塔内项按 x′ = <paramref name="sum"/> − x 镜像（挤出路径、空移点；只含 E 的项不变）。</summary>
    private static TowerItem[] MirrorX(TowerItem[] items, long sum)
    {
        var o = new TowerItem[items.Length];
        for (int i = 0; i < items.Length; i++)
        {
            TowerItem it = items[i];
            if (it.Path is ExtrusionPath p)
            {
                var pts = new Point2[p.Points.Length];
                for (int k = 0; k < pts.Length; k++)
                {
                    pts[k] = MirrorX(p.Points[k], sum);
                }

                o[i] = it.WithGeometry(new ExtrusionPath(pts, p.Closed, p.WidthNm, p.HeightNm, p.Role, p.FirstLayer, default, source: null), []);   // 镜像保留出料系数与写 F 方式
            }
            else if (it.Kind == TowerItemKind.Travel)
            {
                var pts = new Point2[it.Travel.Length];
                for (int k = 0; k < pts.Length; k++)
                {
                    pts[k] = MirrorX(it.Travel[k], sum);
                }

                o[i] = it.WithGeometry(null, pts);
            }
            else
            {
                o[i] = it;
            }
        }

        return o;
    }

    /// <summary>写一段直线挤出（长度 0 不写），并把它的内核 E（P8 同一函数）计入 <paramref name="sum"/>。</summary>
    private static void Extrude(
        List<TowerItem> items, TowerMotionFamily family, ref Point2 pos, Point2 end, long w, long h, bool first,
        FilamentSettings fil, double k, int feed, ref long sum, double flowScale = 1.0)
    {
        if (end == pos)
        {
            return;
        }

        TowerItem item = TowerItem.Extrude(family, TowerPath(pos, end, w, h, first), feed);
        items.Add(flowScale == 1.0 ? item : item.WithFlowScale(flowScale));
        sum = checked(sum + ExtrusionMath.FilamentLengthNm(pos, end, w, h, fil, k));
        pos = end;
    }

    private static ExtrusionPath TowerPath(Point2 a, Point2 b, long w, long h, bool first) =>
        new([a, b], closed: false, w, h, ExtrusionRole.PrimeTower, first, default, source: null);

    private static ExtrusionPath TowerLoop(RectNm r, long w, long h, bool first) =>
        new([new(r.MinX, r.MinY), new(r.MaxX, r.MinY), new(r.MaxX, r.MaxY), new(r.MinX, r.MaxY)],
            closed: true, w, h, ExtrusionRole.PrimeTower, first, default, source: null);

    /// <summary>输出层号 j（从 1 起）为奇数时自内区 Y 最大一侧向 −Y 推进，偶数时自 Y 最小一侧向 +Y。</summary>
    internal static sbyte DirectionOfOutputLayer(int outputLayer) => (sbyte)((outputLayer + 1) % 2 == 1 ? -1 : 1);

    /// <summary>本层塔外形：肋按全塔 R，矩形按本层 R_j；局部外形平移到 R 左下角。</summary>
    private static Point2[] LayerOutline(RectNm outer, RectNm layerR, ToolChangeSettings s, long heightNm, long zNm)
    {
        Point2[] local = TowerOutline.Build(outer.Width, outer.Depth, s.Outline, heightNm, zNm, layerR.MinY - outer.MinY, layerR.Depth);
        var o = new Point2[local.Length];
        for (int i = 0; i < local.Length; i++)
        {
            o[i] = new Point2(local[i].X + outer.MinX, local[i].Y + outer.MinY);
        }

        return o;
    }

    /// <summary>
    /// 开缺口的墙〔Lix generate_path〕：各段折线拆成段，起点为各段起点中离 <paramref name="here"/> 最近者，按段序循环走完一圈；
    /// 下一段起点离当前位置超过 <see cref="GeneratorEpsilonNm"/> 时回抽 → 空移 F600 → 回填（都用回抽速度）。
    /// <paramref name="arcFitting"/> 时各折线先按 <see cref="WallArcToleranceNm"/> 圆弧拟合并简化〔Lix simplify_by_fitting_arc〕：每条圆弧整条一段，挤出项带圆弧表，写出器按链写 G2 / G3。
    /// </summary>
    private static void WriteGappedWall(List<TowerItem> walls, List<Point2[]> pieces, Point2? here, long w, long h, bool first, int feed, FilamentSettings fil, bool arcFitting, int? startSegment = null)
    {
        // 段：所在折线、起止点下标（圆弧段跨整条链）。
        var pts = new List<Point2[]>(pieces.Count);
        var arcsOf = new List<PathArcs?>(pieces.Count);
        var segs = new List<(int Piece, int From, int To)>();
        for (int pi = 0; pi < pieces.Count; pi++)
        {
            Point2[] q = pieces[pi];
            PathArcs? arcs = null;
            List<PathFittingData>? fit = null;
            if (arcFitting)
            {
                var fp = new FittedPolyline(q);
                fp.SimplifyByFittingArc(WallArcToleranceNm);
                q = [.. fp.Points];
                arcs = PathArcs.FromFitted(fp);
                fit = fp.FittingResult;
            }

            pts.Add(q);
            arcsOf.Add(arcs);
            if (q.Length < 2)
            {
                continue;
            }

            if (fit is null)
            {
                for (int i = 0; i + 1 < q.Length; i++)
                {
                    segs.Add((pi, i, i + 1));
                }

                continue;
            }

            foreach (PathFittingData d in fit)
            {
                if (d.IsArcMove)
                {
                    segs.Add((pi, d.StartPointIndex, d.EndPointIndex));
                    continue;
                }

                for (int i = d.StartPointIndex; i < d.EndPointIndex; i++)
                {
                    segs.Add((pi, i, i + 1));
                }
            }
        }

        if (segs.Count == 0)
        {
            return;
        }

        int best = 0;
        if (startSegment is int ss && ss >= 0 && ss < segs.Count)
        {
            best = ss;   // 官方 2.4.1 生成器按局部 float 坐标选起段
        }
        else if (here is Point2 f)
        {
            Int128 bestD = Int128.MaxValue;
            for (int k = 0; k < segs.Count; k++)
            {
                Point2 a = pts[segs[k].Piece][segs[k].From];
                Int128 dx = a.X - f.X, dy = a.Y - f.Y;
                Int128 d = (dx * dx) + (dy * dy);
                if (d < bestD)
                {
                    (bestD, best) = (d, k);
                }
            }
        }

        // 循环走段，首尾相接的段并成一条挤出（同一折线内连续的段）；接不上处回抽 → 空移 → 回填。
        int start = walls.Count;
        int retractFeed = Feed(ExactRational.FromDouble(fil.RetractSpeed));
        var run = new List<Point2>();
        int runPiece = -1;
        for (int c = 0; c < segs.Count; c++)
        {
            (int pi, int from, int to) = segs[(best + c) % segs.Count];
            Point2[] q = pts[pi];
            if (run.Count > 0)
            {
                Point2 cur = run[^1];
                long gx = q[from].X - cur.X, gy = q[from].Y - cur.Y;
                if ((gx * gx) + (gy * gy) > GeneratorEpsilonNm * GeneratorEpsilonNm)
                {
                    walls.Add(GappedRun(run, runPiece, arcsOf, w, h, first, feed));
                    run.Clear();
                    if (fil.RetractLengthNm > 0)
                    {
                        walls.Add(TowerItem.EOnly(TowerItemKind.Retract, TowerMotionFamily.Wall, fil.RetractLengthNm, retractFeed));
                    }

                    walls.Add(TowerItem.Move(TowerMotionFamily.Wall, [q[from]], WallGapTravelFeed));
                    if (fil.RetractLengthNm > 0)
                    {
                        walls.Add(TowerItem.EOnly(TowerItemKind.Deretract, TowerMotionFamily.Wall, fil.RetractLengthNm, retractFeed));
                    }
                }
                else if (pi != runPiece)
                {
                    // 相接但换了折线（锥底填充线首尾相接等）：另起一条挤出，圆弧表按折线分开。
                    walls.Add(GappedRun(run, runPiece, arcsOf, w, h, first, feed));
                    run.Clear();
                }
            }

            if (run.Count == 0)
            {
                run.Add(q[from]);
                runPiece = pi;
            }

            for (int i = from + 1; i <= to; i++)
            {
                run.Add(q[i]);
            }
        }

        // 一条不断的整圈（闭合墙圆弧拟合时）按闭合路径登记，墙仍为一个闭合环。
        walls.Add(GappedRun(run, runPiece, arcsOf, w, h, first, feed, closed: walls.Count == start && run.Count > 3 && run[0] == run[^1]));
    }

    private static TowerItem GappedRun(List<Point2> run, int piece, List<PathArcs?> arcsOf, long w, long h, bool first, int feed, bool closed = false) =>
        TowerItem.Extrude(TowerMotionFamily.Wall, new ExtrusionPath(closed ? [.. run[..^1]] : [.. run], closed, w, h, ExtrusionRole.PrimeTower, first, default, source: null) { Arcs = arcsOf[piece] }, feed);

    /// <summary>塔墙圆弧拟合的容差（nm）〔Lix WipeTower2.cpp SCALED_WIPE_TOWER_RESOLUTION = scaled(0.1)〕。</summary>
    private const long WallArcToleranceNm = 100_000;

    /// <summary>原版生成器的 EPSILON（1e-4 mm）：缺口墙下一段起点离当前位置超过它才回抽、空移〔Lix WipeTower2.cpp〕。</summary>
    private const long GeneratorEpsilonNm = 100;

    /// <summary>
    /// 锥形墙首层的锥底填充〔Lix WipeTower2.cpp〕：塔宽、塔深都 &gt; 2p 时，区域 = (外形 ⊖ p/2) − (R_j ⊖ p/2)（miter，斜接限 3）；
    /// 恰为两块时取下面一块，按满密度 monotonicline、45°、线距 p 出线；首条线起点 x 大于末条线终点 x 时整体倒序、各线反向；再接上全部线关于 R_j 中心的点对称像。不出线时为空。
    /// </summary>
    private static List<Point2[]> ConeInfill(Point2[] outline, RectNm body, long p)
    {
        var lines = new List<Point2[]>();
        if (!(body.Width > 2 * p && body.Depth > 2 * p))
        {
            return lines;
        }

        var geo = new SlicerNet.Core.Infill.InfillGeometry(null, System.Threading.CancellationToken.None);
        Point2[] rect = [new(body.MinX, body.MinY), new(body.MaxX, body.MinY), new(body.MaxX, body.MaxY), new(body.MinX, body.MaxY)];
        PolygonSet contour = geo.OffsetMiter(RegionOps.Union(RingInput.FromRings([outline]), FillRule.NonZero, geo.RawOptions), -HalfOf(p));
        PolygonSet box = geo.OffsetMiter(RegionOps.Union(RingInput.FromRings([rect]), FillRule.NonZero, geo.RawOptions), -HalfOf(p));
        PolygonSet areas = geo.Diff(contour, box);
        if (areas.Count != 2)
        {
            return lines;
        }

        // 两块分在 R_j 上下两侧（中间隔着 R_j ⊖ p/2），下面一块 = 区域 ∩ {y ≤ 中心}。
        RectNm all = TowerOutline.Bounds(outline);
        long cy = HalfOf(body.MinY + body.MaxY);
        Point2[] lower = [new(all.MinX - p, all.MinY - p), new(all.MaxX + p, all.MinY - p), new(all.MaxX + p, cy), new(all.MinX - p, cy)];
        PolygonSet bottom = geo.Inter(areas, RegionOps.Union(RingInput.FromRings([lower]), FillRule.NonZero, geo.RawOptions));
        // 参考点 = 这一块的包围盒中心（原版 filler->bounding_box = get_extents(bottom_expoly)，BoundingBox::center 取整除）。
        RectNm bb = TowerOutline.Bounds(bottom[0].Outer);
        var anchor = new Point2((bb.MinX + bb.MaxX) / 2, (bb.MinY + bb.MaxY) / 2);
        List<Point2[]> fill = SlicerNet.Core.Infill.InfillGenerator.SolidMonotonicLines(geo, bottom, 45.0, p, anchor);
        if (fill.Count == 0)
        {
            return lines;
        }

        if (fill[0][0].X > fill[^1][^1].X)
        {
            fill.Reverse();
            foreach (Point2[] line in fill)
            {
                Array.Reverse(line);
            }
        }

        long sx = body.MinX + body.MaxX, sy = body.MinY + body.MaxY;
        lines.AddRange(fill);
        foreach (Point2[] line in fill)
        {
            var m = new Point2[line.Length];
            for (int i = 0; i < line.Length; i++)
            {
                m[i] = new Point2(sx - line[i].X, sy - line[i].Y);
            }

            lines.Add(m);
        }

        return lines;
    }

    /// <summary>跨墙缺口空移速度 F600〔Lix〕。</summary>
    private const int WallGapTravelFeed = 600;

    /// <summary>闭合环从离 <paramref name="from"/> 最近的顶点起（并列取序号小者），方向不变（逆时针）。</summary>
    private static Point2[] StartNearest(Point2[] ring, Point2? from)
    {
        if (from is not Point2 f)
        {
            return ring;
        }

        int best = 0;
        Int128 bestD = Int128.MaxValue;
        for (int i = 0; i < ring.Length; i++)
        {
            Int128 dx = ring[i].X - f.X, dy = ring[i].Y - f.Y;
            Int128 d = (dx * dx) + (dy * dy);
            if (d < bestD)
            {
                (best, bestD) = (i, d);
            }
        }

        var r = new Point2[ring.Length];
        for (int i = 0; i < ring.Length; i++)
        {
            r[i] = ring[(best + i) % ring.Length];
        }

        return r;
    }

    /// <summary>换刀块与收尾段之间的空移 F7200〔Lix WipeTower2.cpp merge_tcr〕。</summary>
    private const int MergeTravelFeed = 7200;

    /// <summary>塔几何比较的容差 ε = 0.001 mm（Lix WipeTower2.hpp WT_EPSILON = 1e-3）。</summary>
    private const long TowerEpsilonNm = 1_000;

    /// <summary>
    /// 非首层稀疏区〔Lix finish_layer 与 rectangle()，读码后自行实现〕。在带的本地坐标（未镜像）中求，<paramref name="dir"/> &lt; 0 的层在 X 方向镜像。
    /// 定位一律用全塔统一的 <paramref name="wPos"/> = w_max，挤出线宽用本层收尾头的 <paramref name="w"/>。
    /// B = [x_l + ½w_max, x_r − ½w_max] × [P_j + ½w_max, 内区深 − ½w_max]，深度 d = max(0, 内区深 − 带深 − w_max)：d &gt; w_max − ε 时写外框
    /// （起角 ru / lu，逆时针一圈）再空移到 ld；d − w_max &gt; w_max 时写"倒 U"左线与 n = 1 + ⌊(x_n − x_0) ÷ bridging⌋ 条竖线（奇数条向下、偶数条向上）。
    /// 返回写完后的当前位置（不写外框时为 ld，用于选墙起点）。
    /// </summary>
    internal static Point2 BuildSparseGrid(
        List<TowerItem> sparse, RectNm inner, long offset, Func<long, long> y, int dir, long wPos, long w, long h, int feed, ToolChangeSettings s, bool leftToRight) =>
        BuildSparseGrid(sparse, inner, offset, y, dir, wPos, w, h, feed, s, leftToRight, SparseFill.Sparse, false, null, new FilamentId(0), out _);

    /// <summary>同上，带填法、首层标志、前一段终点；<paramref name="markerAt"/> 为空格区标记的插入位置（−1 不写）。</summary>
    internal static Point2 BuildSparseGrid(
        List<TowerItem> sparse, RectNm inner, long offset, Func<long, long> y, int dir, long wPos, long w, long h, int feed, ToolChangeSettings s, bool leftToRight,
        SparseFill fill, bool firstLayer, Point2? from, FilamentId tool, out int markerAt)
    {
        int travel = TravelFeed(s, tool); // 收尾段为当前耗材所在头的空移速度
        markerAt = -1;
        long half = HalfOf(wPos);
        long remaining = inner.Depth - offset;
        long depthB = Math.Max(0, remaining - wPos);
        long minX = inner.MinX + half, maxX = inner.MaxX - half;
        long yLo = y(inner.Depth - half - depthB), yHi = y(inner.Depth - half);
        long sum = inner.MinX + inner.MaxX;
        Point2 M(Point2 p) => dir < 0 ? MirrorX(p, sum) : p;
        Point2 ld = new(minX, yLo), rd = new(maxX, yLo), ru = new(maxX, yHi), lu = new(minX, yHi);

        // 收尾段起点：起角 ru / lu〔Lix finish_layer set_initial_position〕。换刀之后接收尾段时，原版在两段之间插一条 F7200 空移到起角
        // 〔Lix WipeTower2.cpp merge_tcr〕。
        Point2 startCorner = leftToRight ? ru : lu;
        if (from is Point2 f && f != M(startCorner))
        {
            sparse.Add(TowerItem.Move(TowerMotionFamily.Sparse, [M(startCorner)], MergeTravelFeed));
        }

        if (depthB <= wPos - TowerEpsilonNm)
        {
            // 不写外框：仍沿框先 X 后 Y 空移到 ld〔Lix WipeTower2.cpp〕，墙从离 ld 最近的顶点起。没有前一段时以起角作塔入口。
            Point2 c = startCorner;
            if (from is null && (c.X != ld.X || c.Y != ld.Y))
            {
                sparse.Add(TowerItem.MoveInherit(TowerMotionFamily.Sparse, [M(c)], travel));
            }

            if (c.X != ld.X)
            {
                c = new Point2(ld.X, c.Y);
                sparse.Add(TowerItem.MoveInherit(TowerMotionFamily.Sparse, [M(c)], travel));
            }

            if (c.Y != ld.Y)
            {
                sparse.Add(TowerItem.MoveInherit(TowerMotionFamily.Sparse, [M(ld)], travel));
            }

            return M(ld);
        }

        Point2[] ring = leftToRight ? [ru, lu, ld, rd] : [lu, ld, rd, ru];
        sparse.Add(TowerItem.Extrude(TowerMotionFamily.Sparse, new ExtrusionPath(Array.ConvertAll(ring, M), closed: true, w, h, ExtrusionRole.PrimeTower, firstLayer, default, source: null), feed));

        // 画完回到起角，沿框空移到 ld（先 X 后 Y，不走对角线）。
        Point2 cur = ring[0];
        if (cur.X != ld.X)
        {
            cur = new Point2(ld.X, cur.Y);
            sparse.Add(TowerItem.MoveInherit(TowerMotionFamily.Sparse, [M(cur)], travel));
        }

        if (cur.Y != ld.Y)
        {
            sparse.Add(TowerItem.MoveInherit(TowerMotionFamily.Sparse, [M(ld)], travel));
        }

        if (depthB - wPos <= wPos)
        {
            return M(ld);
        }

        long x0 = minX + (2 * wPos), xn = maxX - (2 * wPos);
        if (fill != SparseFill.Sparse)
        {
            Point2 r = SolidRows(sparse, M, y, inner.Depth - half - depthB, depthB, minX, maxX, x0, wPos, w, h, feed, travel, fill, firstLayer, out int solidMarker);
            markerAt = solidMarker;
            return r;
        }

        if (xn <= x0)
        {
            throw new InvalidOperationException("tower sparse box narrower than 4·w_max (S-TC-001 3.7.6)");
        }

        long span = xn - x0;
        long n = 1 + (span / s.WipeTowerBridgingNm);
        Point2 p = new(x0, yLo);
        sparse.Add(TowerItem.MoveInherit(TowerMotionFamily.Sparse, [M(p)], travel));
        markerAt = sparse.Count; // 原版在空移到 ld + (2·w_max, 0) 之后写 `; CP EMPTY GRID START`〔Lix WipeTower2.cpp〕
        Point2 q = new(x0, yHi);
        sparse.Add(TowerItem.Extrude(TowerMotionFamily.Sparse, TowerPath(M(p), M(q), w, h, false), feed));
        for (long i = 1; i <= n; i++)
        {
            long x = x0 + (long)Rounding.HalfUp(i * (Int128)span, n);
            p = new Point2(x, q.Y);
            q = new Point2(x, i % 2 == 1 ? yLo : yHi);
            sparse.Add(TowerItem.MoveInherit(TowerMotionFamily.Sparse, [M(p)], travel));
            sparse.Add(TowerItem.Extrude(TowerMotionFamily.Sparse, TowerPath(M(p), M(q), w, h, false), feed));
        }

        return M(q);
    }

    /// <summary>
    /// 稀疏区的实心填充〔Lix finish_layer 的 solid_infill 一支，读码后自行实现〕：先空移到 (x_0, B 下边)。行宽系数首层 1、可溶 1.5；
    /// 首层左右界各外扩 w_max 贴住外框，否则为 B 左 + 2·w_max、B 右 − 2·w_max。dy = B 深 − w_max；n = ⌊dy ÷ (w·系数)⌋；第 i 行在 B 下边 + w_max + i·(dy − w_max) ÷ (n − 1)。
    /// 每行先沿 Y 挤到该行、再沿 X 挤到右界（偶数行）或左界（奇数行）；最后沿 Y 挤到 B 上边。
    /// </summary>
    private static Point2 SolidRows(
        List<TowerItem> sparse, Func<Point2, Point2> m, Func<long, long> y, long bottomOffset, long depthB, long minX, long maxX, long x0,
        long wPos, long w, long h, int feed, int travel, SparseFill fill, bool firstLayer, out int markerAt)
    {
        bool first = fill == SparseFill.FirstLayerSolid;
        long left = first ? minX + wPos : minX + (2 * wPos);
        long right = first ? maxX - wPos : maxX - (2 * wPos);
        long dy = depthB - wPos;
        long pitch = first ? w : (3 * w) / 2;
        long n = pitch > 0 ? dy / pitch : 0;
        Point2 cur = new(x0, y(bottomOffset));
        sparse.Add(TowerItem.MoveInherit(TowerMotionFamily.Sparse, [m(cur)], travel)); // 空移到 ld + (2·w_max, 0)
        markerAt = sparse.Count;
        for (long i = 0; i < n; i++)
        {
            long off = bottomOffset + wPos + (n > 1 ? (long)Rounding.HalfUp(i * (Int128)(dy - wPos), n - 1) : 0);
            Point2 a = new(cur.X, y(off));
            sparse.Add(TowerItem.Extrude(TowerMotionFamily.Sparse, TowerPath(m(cur), m(a), w, h, firstLayer), feed));
            Point2 b = new(i % 2 == 1 ? left : right, a.Y);
            sparse.Add(TowerItem.Extrude(TowerMotionFamily.Sparse, TowerPath(m(a), m(b), w, h, firstLayer), feed));
            cur = b;
        }

        Point2 top = new(cur.X, y(bottomOffset + depthB));
        sparse.Add(TowerItem.Extrude(TowerMotionFamily.Sparse, TowerPath(m(cur), m(top), w, h, firstLayer), feed));
        return m(top);
    }

    /// <summary>带内最后一条冲刷行在带本地坐标（未镜像）中的方向：向 +X 为真（Lix <c>m_left_to_right</c> 写完冲刷后的值）。没有冲刷行时为 null。</summary>
    private static bool? LastWipeLeftToRight(TowerBand band, int dir)
    {
        for (int i = band.Wipe.Length - 1; i >= 0; i--)
        {
            if (band.Wipe[i].Path is ExtrusionPath p && p.Points.Length >= 2)
            {
                Point2 a = p.Points[^2], b = p.Points[^1];
                if (a.Y == b.Y && a.X != b.X)
                {
                    return (b.X > a.X) ^ (dir < 0);
                }
            }
        }

        return null;
    }

    /// <summary>外扩 <paramref name="delta"/>（Miter 连接，miter limit 3，同原版 offset() 的缺省）后的外环，逆时针（brim 圈）。</summary>
    private static Point2[] OffsetRingMiter(Point2[] ring, long delta)
    {
        PolygonSet set = RegionOps.Offset(RingInput.FromRings([ring]), delta, new OffsetOptions { Join = JoinKind.Miter, MiterLimit = 3.0 });
        if (set.Count != 1)
        {
            throw new InvalidOperationException("tower brim ring must be a single polygon");
        }

        return set[0].Outer.ToArray();
    }

    /// <summary>外形外扩 <paramref name="delta"/>（圆角连接）后的外环，逆时针（brim 圈）。</summary>
    private static Point2[] OffsetRing(Point2[] ring, long delta)
    {
        PolygonSet set = RegionOps.Offset(RingInput.FromRings([ring]), delta, new OffsetOptions { Join = JoinKind.Round });
        if (set.Count != 1)
        {
            throw new InvalidOperationException("tower brim ring must be a single polygon");
        }

        return set[0].Outer.ToArray();
    }

    /// <summary>项列表最后一点（收尾段内的当前位置，用于选墙与 brim 的起点）。</summary>
    private static Point2? LastPoint(List<TowerItem> items, Point2? fallback)
    {
        for (int i = items.Count - 1; i >= 0; i--)
        {
            if (items[i].Path is ExtrusionPath p)
            {
                return p.Closed ? p.Points[0] : p.Points[^1];
            }

            if (items[i].Travel.Length > 0)
            {
                return items[i].Travel[^1];
            }
        }

        return fallback;
    }

    private static TowerLayer BuildTowerLayer(
        int j, int outputLayer, long z, long h, List<int> evs, List<EventDraft> drafts, FilamentId fc, RectNm inner, RectNm body, long wMax,
        TowerWidths[] widths, ToolChangeSettings s, Point2[] outline, long firstBrimExtentCenterNm, long planWidth, bool depthChanged, bool solubleNext,
        int closureAfter, ref bool sparseLeftToRight, ref long prevBandsDepth, int toolchangesBefore = int.MaxValue, bool prevInterface = false,
        TowerBlockLayout? blocks = null, TowerSizingInputs? sizingInputs = null)
    {
        int q = j + 1;
        bool first = j == 0;
        // 跳过稀疏层时收尾段按首层打的条件：此前已做换刀 ≤ 1 次〔Lix WipeTower2.cpp〕；只影响收尾段（填充、墙、brim、速度），不改线宽与流量。
        bool closureFirst = first || (long)toolchangesBefore + closureAfter + 1 <= 1;
        // 分块模式：整层不转，方向恒为 +1〔2.4.1：generate_new 不改 m_internal_rotation〕。
        sbyte dir = blocks is null ? DirectionOfOutputLayer(j) : (sbyte)1;
        var bands = new TowerBand[evs.Count];
        long offset = 0;
        long[]? cursor = null;
        if (blocks is null)
        {
            for (int b = 0; b < evs.Count; b++)
            {
                EventDraft e = drafts[evs[b]];
                TowerBand band = BuildBand(e, evs[b], j, h, inner, body, dir, offset, widths, wMax, planWidth, s, prevBandsDepth, (long)toolchangesBefore + b <= 1, solubleNext);
                bands[b] = band;
                offset = checked(offset + band.DepthNm);
                e.Band = b;
                e.BandStart = band.Start;
            }

            if (offset > inner.Depth)
            {
                throw new InvalidOperationException("tower bands exceed the inner depth (D-TC-001 2.8)");
            }

            prevBandsDepth = offset;
        }
        else
        {
            TowerSizingInputs si = sizingInputs ?? throw new ArgumentNullException(nameof(sizingInputs));
            cursor = PlaceBlockBands(bands, blocks, si, j, h, evs, drafts, inner, body, widths, wMax, planWidth, s, prevBandsDepth, toolchangesBefore, solubleNext);
            prevBandsDepth = inner.Depth;   // 经典一支的卸料端对齐不用于分块模式
        }

        TowerWidths wc = widths[fc.Value];
        // 非首层时稀疏区再取 ≤ 收尾耗材的 sparse_infill_speed，墙与 brim（倒角层）取 ≤ inner_wall_speed（≤ 0 按 80）〔Lix WipeTower2.cpp〕。
        ExactRational closure = closureFirst && !first
            ? ExactRational.Min(ClosureSpeed(s, fc, wc.W, h, false), ExactRational.FromDouble(s.InitialLayerSpeedOf(fc)))
            : ClosureSpeed(s, fc, wc.W, h, first);
        int feed = Feed(closureFirst ? closure : ExactRational.Min(closure, ExactRational.FromDouble(s.SparseInfillSpeedOf(fc) is var sv && sv > 0 ? sv : 80)));
        if (prevInterface)
        {
            // 上一塔层是接口层：稀疏区再取 ≤ 20 mm/s（墙与 brim 不变）〔Lix 3bd21e04 WipeTower2.cpp〕。
            feed = Math.Min(feed, Feed(ExactRational.FromInt(20)));
        }

        int wallFeed = Feed(closureFirst ? closure : ExactRational.Min(closure, ExactRational.FromDouble(s.InnerWallSpeedOf(fc) is var iw && iw > 0 ? iw : 80)));
        long edge = dir < 0 ? inner.MaxY : inner.MinY;
        long Y(long off) => edge + (dir * off);
        var sparse = new List<TowerItem>();
        Point2? sparseEnd = null;

        // 收尾段接在第 closureAfter 次换刀之后（−1：在全部换刀之前，方向沿用上一层）；起角方向与前一段终点按那一次换刀的冲刷取。
        // 下一层沿用的方向按本层最后一次换刀取（原版的状态在收尾段之后仍随其余换刀改变）。
        bool closureLeftToRight = sparseLeftToRight;
        if (closureAfter >= 0 && LastWipeLeftToRight(bands[closureAfter], dir) is bool ltrC)
        {
            // 冲刷写完后，换入耗材不是本层最后一次换刀的换入耗材时方向再翻一次〔Lix WipeTower2.cpp〕。
            closureLeftToRight = ltrC ^ (drafts[evs[closureAfter]].To != drafts[evs[^1]].To);
        }

        if (bands.Length > 0 && LastWipeLeftToRight(bands[^1], dir) is bool ltr)
        {
            sparseLeftToRight = ltr;
        }

        // 首层与"下一层有可溶换刀"的层实心填充，其余倒 U 加竖线（照原版 finish_layer）。收尾段一律从稀疏区起角开始、
        // 区深不足时空移到 ld（墙起点按原版的当前位置取）。
        int markerAt = -1;
        int[]? regions = null;
        Point2? here;
        if (blocks is null)
        {
            SparseFill fill = closureFirst ? SparseFill.FirstLayerSolid : solubleNext ? SparseFill.Solid : SparseFill.Sparse;
            Point2? lastWipe = closureAfter >= 0 && bands[closureAfter].Wipe.Length > 0 ? LastPoint([.. bands[closureAfter].Wipe.ToArray()], null) : null;
            sparseEnd = BuildSparseGrid(sparse, inner, offset, Y, dir, wMax, wc.W, h, feed, s, closureLeftToRight, fill, first, lastWipe, fc, out markerAt);

            // 墙：沿本层外形（R ∪ 肋，圆角）走 1 圈，起点为离当前位置最近的顶点，逆时针。
            here = sparseEnd ?? LastPoint(sparse, bands.Length > 0 && bands[^1].Wipe.Length > 0 ? LastPoint([.. bands[^1].Wipe.ToArray()], null) : null);
        }
        else
        {
            // 块填充：接到带上的填充写进带，其余并入收尾段（本列表），每块一段空格区标记。
            (bands, regions, here) = BlockFills(bands, cursor!, blocks, sizingInputs!, j, h, evs, drafts, inner, Y, widths, wMax, s, first, closureFirst,
                solubleNext, prevInterface, fc, closureAfter, closureLeftToRight, sparse);
        }
        var walls = new List<TowerItem>();
        List<Point2[]>? pieces = null;
        bool cone = s.Outline.WallType == TowerWallType.Cone;
        if (s.WallGap && bands.Length > 0)
        {
            // 墙缺口：缺口点 = 各带入塔点，射线向塔外（镜像层 +X，否则 −X），沿外形前后各 2.5·w_max。
            var gaps = new TowerWallGap.GapPoint[bands.Length];
            for (int b = 0; b < bands.Length; b++)
            {
                gaps[b] = new TowerWallGap.GapPoint(bands[b].Entry, dir < 0 ? 1 : -1);
            }

            pieces = TowerWallGap.Cut(outline, gaps, HalfOf(5 * wMax), mirrored: dir < 0);
        }

        if (cone && closureFirst && ConeInfill(outline, body, TowerFootprint.BrimPitch(wc.W, h)) is { Count: > 0 } coneLines)
        {
            // 锥形墙首层：墙环（闭合）与锥底填充线一起按缺口墙的走法出线〔Lix WipeTower2.cpp：result_wall = 墙 + 填充 + 镜像，generate_path〕。
            pieces = [[.. outline, outline[0]], .. coneLines];
        }

        if (pieces is null && s.ArcFitting)
        {
            // 圆弧拟合时闭合墙同样按 generate_path 出线（Lix to_polyline 首点收尾的一条折线）。
            pieces = [[.. outline, outline[0]]];
        }

        if (pieces is null)
        {
            Point2[] wallRing = StartNearest(outline, here);
            walls.Add(TowerItem.Extrude(TowerMotionFamily.Wall, new ExtrusionPath(wallRing, closed: true, wc.W, h, ExtrusionRole.PrimeTower, first, default, source: null), wallFeed));
        }
        else
        {
            WriteGappedWall(walls, pieces, here, wc.W, h, first, wallFeed, s.Filament(fc), s.ArcFitting);
        }

        // brim（首层；倒角层，本层内区深与首层不同时不打〔Lix WipeTower2.cpp〕）：圈距 p = w − h·γ；首层 n_1 = ⌊(b + p/2) ÷ p⌋；倒角层 k ≥ 1：
        // n_k = min(max(0, min(⌊(b + p_k/2) ÷ p_k⌋, ⌊c ÷ p_k⌋) − k), ⌊n_1·p_1 ÷ p_k⌋)（显式截断）；第 i 圈 = 外形外扩 i·p，由内向外。
        var brim = new List<TowerItem>();
        long pitch = TowerFootprint.BrimPitch(wc.W, h);
        int nb;
        if (closureFirst)
        {
            // 首层；跳过稀疏层时按首层打的后续塔层同样打满圈 brim〔Lix WipeTower2.cpp〕。层厚不同时圈距变大、可越出首层 brim，
            // 塔占地（FootprintEdge）并上各层 brim，硬件判定按并后的外缘查。
            nb = TowerFootprint.BrimLoops(s.PrimeTowerBrimWidthNm, pitch);
        }
        else if (s.BrimChamfer && s.PrimeTowerBrimWidthNm > 0 && pitch > 0 && !depthChanged)
        {
            int byWidth = TowerFootprint.BrimLoops(s.PrimeTowerBrimWidthNm, pitch);
            int byChamfer = checked((int)(s.BrimChamferMaxWidthNm / pitch));
            int raw = Math.Max(0, Math.Min(byWidth, byChamfer) - j);
            int cap = checked((int)(firstBrimExtentCenterNm / pitch));
            nb = Math.Min(raw, cap);
            if ((long)nb * pitch > firstBrimExtentCenterNm)
            {
                throw new InvalidOperationException("chamfer brim exceeds the first-layer brim (S-TC-001 3.12.4a item 2)");
            }
        }
        else
        {
            nb = 0;
        }

        // 每圈在上一圈的基础上外扩 p，连接方式为原版 offset() 的缺省 Miter（miter limit 3）〔Lix WipeTower2.cpp offset(poly, scale_(spacing))；
        // ClipperUtils.hpp DefaultJoinType / DefaultMiterLimit〕。
        Point2? brimHere = LastPoint(walls, here);
        Point2[] prevRing = outline;
        for (int i = 1; i <= nb; i++)
        {
            prevRing = OffsetRingMiter(prevRing, pitch);
            Point2[] ring = StartNearest(prevRing, brimHere);
            brim.Add(TowerItem.MoveInherit(TowerMotionFamily.Brim, [ring[0]], TravelFeed(s, fc)));
            brim.Add(TowerItem.Extrude(TowerMotionFamily.Brim, new ExtrusionPath(ring, closed: true, wc.W, h, ExtrusionRole.PrimeTower, first, default, source: null), wallFeed));
            brimHere = ring[0];
        }

        return new TowerLayer(
            q, outputLayer, z, h, evs.Count > 0 ? TowerLayerKind.Toolchange : TowerLayerKind.Sparse, dir, fc, wc.W, nb,
            bands, sparse.ToArray(), walls.ToArray(), brim.ToArray()) { Body = body, SparseMarkerIndex = markerAt, SparseRegions = regions };
    }

    /// <summary>
    /// 分块模式的排带〔2.4.1 WipeTower2.cpp〕：卸料段放在换出类别块的当前位置，
    /// 冲刷段放在换入类别块的当前位置，各自推进。返回各块本层写完换刀后的当前位置。
    /// </summary>
    private static long[] PlaceBlockBands(
        TowerBand[] bands, TowerBlockLayout blocks, TowerSizingInputs si, int j, long h, List<int> evs, List<EventDraft> drafts, RectNm inner, RectNm body,
        TowerWidths[] widths, long wMax, long planWidth, ToolChangeSettings s, long prevBandsDepth, int toolchangesBefore, bool solubleNext)
    {
        var cursor = (long[])blocks.StartNm.Clone();
        ExactRational fx = ExactRational.FromDouble(si.ExtraFlow);
        for (int b = 0; b < evs.Count; b++)
        {
            EventDraft e = drafts[evs[b]];
            int ka = blocks.BlockOf(si.CategoryOf(e.From)), kc = blocks.BlockOf(si.CategoryOf(e.To));
            if (ka < 0 || kc < 0)
            {
                throw new InvalidOperationException("tower category block missing for a tool change (D-TCO-032)");
            }

            (long du, long dw, _) = TowerCategoryBlocks.Parts(Ev(e), planWidth, h, j == 0, widths, wMax, fx, s.PurgeExact)
                ?? throw new InvalidOperationException("band plan must exist once the tower is sized");
            long uOff = cursor[ka];
            cursor[ka] = checked(cursor[ka] + du);
            long wOff = cursor[kc];
            cursor[kc] = checked(cursor[kc] + dw);
            TowerBand band = BuildBand(e, evs[b], j, h, inner, body, 1, uOff, widths, wMax, planWidth, s, prevBandsDepth, (long)toolchangesBefore + b <= 1, solubleNext,
                wOff, fullUnload: blocks.Types[ka][j] == TowerBlockLayerType.Contact, contactWipe: blocks.Types[kc][j] == TowerBlockLayerType.Contact);
            if (band.DepthNm != checked(du + dw))
            {
                throw new InvalidOperationException("tower band depth differs from its block segments (D-TCO-032)");
            }

            bands[b] = band;
            e.Band = b;
            e.BandStart = band.Start;
        }

        for (int k = 0; k < cursor.Length; k++)
        {
            if (cursor[k] > checked(blocks.StartNm[k] + blocks.LayerDepthNm[k][j]))
            {
                throw new InvalidOperationException("tower block segments exceed the block's layer depth (D-TCO-032)");
            }
        }

        return cursor;
    }

    /// <summary>分块的块填充判"免填"的余量：原版 EPSILON = 1e-4 mm〔2.4.1 WipeTower2.cpp〕。</summary>
    private const long BlockEpsilonNm = 100;

    private enum FillSite : byte
    {
        AfterWipe = 0,
        AfterUnload = 1,
        Closure = 2,
    }

    /// <summary>
    /// 块填充〔2.4.1 WipeTower2.cpp〕。返回带上填充后的带、收尾段空格区区段与收尾段填充写完后的位置（墙的起点选取用）。
    /// </summary>
    private static (TowerBand[] Bands, int[] Regions, Point2? Here) BlockFills(
        TowerBand[] bands, long[] cursor, TowerBlockLayout blocks, TowerSizingInputs si, int j, long h, List<int> evs, List<EventDraft> drafts,
        RectNm inner, Func<long, long> y, TowerWidths[] widths, long wMax, ToolChangeSettings s, bool first, bool closureFirst, bool solubleNext, bool prevInterface,
        FilamentId fc, int closureAfter, bool closureLeftToRight, List<TowerItem> sparse)
    {
        int m = blocks.Categories.Length;
        var regions = new List<int>();
        Point2? closureEnd = null;
        void ToClosure(int k, long cur, bool fillFirst)
        {
            TowerBlockLayerType type = blocks.Types[k][j];
            SparseFill kind = fillFirst ? SparseFill.FirstLayerSolid : solubleNext ? SparseFill.Solid : SparseFill.Sparse;
            int feed = BlockFillFeed(s, fc, widths[fc.Value].W, h, first, fillFirst, prevInterface);
            (TowerItem[] items, int markerAt, Point2 end) = BuildBlockFill(inner, y, cur, blocks.StartNm[k] + blocks.LayerDepthNm[k][j], wMax, widths[fc.Value].W, h,
                feed, s, closureLeftToRight, type, j, kind, first, closureEnd ?? (sparse.Count > 0 ? LastPoint(sparse, null) : null), fc);
            int at = sparse.Count;
            sparse.AddRange(items);
            if (markerAt >= 0)
            {
                regions.Add(at + markerAt);
                regions.Add(sparse.Count);
            }

            closureEnd = end;
        }

        if (evs.Count == 0)
        {
            // 无换刀层：各块由当前耗材填。有非 Normal 的块时照 emit_finish_blocks（finish_block 从块起点起），否则照 finish_layer_new 的逐块填充框
            // （从块起点 + 线宽起，首层判定含跳过稀疏层的一支）〔2.4.1 WipeTower2.cpp〕。
            bool anyTyped = false;
            for (int k = 0; k < m; k++)
            {
                anyTyped |= blocks.Types[k][j] != TowerBlockLayerType.Normal;
            }

            for (int k = 0; k < m; k++)
            {
                long cur = anyTyped ? blocks.StartNm[k] : checked(blocks.StartNm[k] + wMax);
                if (checked(cur + BlockEpsilonNm) >= blocks.StartNm[k] + blocks.LayerDepthNm[k][j] - wMax)
                {
                    continue;
                }

                ToClosure(k, cur, anyTyped ? first : closureFirst);
            }

            return (bands, [.. regions], closureEnd);
        }

        // 每块本层最后一次换入的耗材、最后一次有卸料行的换出耗材〔2.4.1 WipeTower2.cpp last_filament_change_id、last_nozzle_change_id〕。
        var lastTo = new FilamentId?[m];
        var lastFrom = new FilamentId?[m];
        for (int b = 0; b < evs.Count; b++)
        {
            EventDraft e = drafts[evs[b]];
            if (bands[b].UnloadRows > 0)
            {
                lastFrom[blocks.BlockOf(si.CategoryOf(e.From))] = e.From;
            }

            lastTo[blocks.BlockOf(si.CategoryOf(e.To))] = e.To;
        }

        FilamentId firstFrom = drafts[evs[0]].From;
        int kFirst = blocks.BlockOf(si.CategoryOf(firstFrom));
        FilamentId wallIdx = s.ToolOrder.TowerFilament is int tw ? new FilamentId(tw) : drafts[evs[0]].To;   // 〔2.4.1 get_wall_filament_for_layer〕

        var site = new (FillSite Site, int Band, FilamentId Fil)?[m];
        for (int k = 0; k < m; k++)
        {
            if (checked(cursor[k] + BlockEpsilonNm) >= blocks.StartNm[k] + blocks.LayerDepthNm[k][j] - wMax)
            {
                continue;
            }

            FilamentId f = lastTo[k] ?? lastFrom[k] ?? (k == kFirst ? firstFrom : wallIdx);
            int bi = evs.FindIndex(ei => drafts[ei].To == f);
            if (bi >= 0)
            {
                site[k] = (FillSite.AfterWipe, bi, f);
                continue;
            }

            bi = lastTo[k] is null ? evs.FindIndex(ei => drafts[ei].From == f) : -1;
            site[k] = bi >= 0 ? (FillSite.AfterUnload, bi, f) : (FillSite.Closure, -1, fc);
        }

        var outBands = (TowerBand[])bands.Clone();
        for (int b = 0; b < bands.Length; b++)
        {
            TowerBand band = bands[b];

            // 卸料之后：同一带上多块时后建的在前〔merge_tcr(填充, 换刀)〕；起点为卸料末的换料点。
            var uItems = new List<TowerItem>();
            var uMarks = new List<int>();
            Point2? pos = LastPoint([.. band.Unload.ToArray()], band.Entry);
            for (int k = m - 1; k >= 0; k--)
            {
                if (site[k] is (FillSite.AfterUnload, int sb, FilamentId uf) && sb == b)
                {
                    (TowerItem[] items, _, Point2 end) = BuildBlockFill(inner, y, cursor[k], blocks.StartNm[k] + blocks.LayerDepthNm[k][j], wMax, widths[uf.Value].W, h,
                        BlockFillFeed(s, uf, widths[uf.Value].W, h, first, first, prevInterface), s, true, blocks.Types[k][j], j,
                        first ? SparseFill.FirstLayerSolid : solubleNext ? SparseFill.Solid : SparseFill.Sparse, first, pos, uf);
                    uMarks.Add(uItems.Count);       // 卸料后填充整段写在空格区标记之内（已知差异）
                    uItems.AddRange(items);
                    uMarks.Add(uItems.Count);
                    pos = end;
                }
            }

            // 冲刷之后：块序递增〔merge_tcr(换刀, 填充)〕；起点为冲刷末点。
            var wItems = new List<TowerItem>();
            var wMarks = new List<int>();
            pos = LastPoint([.. band.Wipe.ToArray()], band.Start);
            bool ltr = LastWipeLeftToRight(band, 1) ?? true;
            for (int k = 0; k < m; k++)
            {
                if (site[k] is (FillSite.AfterWipe, int sb, FilamentId wf) && sb == b)
                {
                    (TowerItem[] items, int markerAt, Point2 end) = BuildBlockFill(inner, y, cursor[k], blocks.StartNm[k] + blocks.LayerDepthNm[k][j], wMax, widths[wf.Value].W, h,
                        BlockFillFeed(s, wf, widths[wf.Value].W, h, first, first, prevInterface), s, ltr, blocks.Types[k][j], j,
                        first ? SparseFill.FirstLayerSolid : solubleNext ? SparseFill.Solid : SparseFill.Sparse, first, pos, wf);
                    int at = wItems.Count;
                    wItems.AddRange(items);
                    if (markerAt >= 0)
                    {
                        wMarks.Add(at + markerAt);
                        wMarks.Add(wItems.Count);
                    }

                    pos = end;
                }
            }

            if (uItems.Count > 0 || wItems.Count > 0)
            {
                outBands[b] = band.WithBlockFills([.. uItems], [.. uMarks], [.. wItems], [.. wMarks], wItems.Count > 0 ? FillExitWipe(wItems) : null);
            }
        }

        // 并入收尾段的块（只在指定的 wipe_tower_filament 本层不用时出现；已知差异）：由收尾耗材从收尾段的起点打。
        if (closureAfter >= 0)
        {
            TowerBand cb = outBands[closureAfter];
            closureEnd = cb.PostWipeFill.Length > 0 ? LastPoint([.. cb.PostWipeFill], null) : LastPoint([.. cb.Wipe.ToArray()], null);
        }

        Point2? before = closureEnd;
        closureEnd = null;
        bool any = false;
        for (int k = 0; k < m; k++)
        {
            if (site[k] is (FillSite.Closure, _, _))
            {
                closureEnd ??= before;
                ToClosure(k, cursor[k], first);
                any = true;
            }
        }

        return (outBands, [.. regions], any ? closureEnd : before);
    }

    /// <summary>块填充的速度：同收尾段稀疏区的取法（按填充耗材的头与速度键；<paramref name="fillFirst"/> 时按首层）。</summary>
    private static int BlockFillFeed(ToolChangeSettings s, FilamentId f, long w, long h, bool first, bool fillFirst, bool prevInterface)
    {
        ExactRational closure = fillFirst && !first
            ? ExactRational.Min(ClosureSpeed(s, f, w, h, false), ExactRational.FromDouble(s.InitialLayerSpeedOf(f)))
            : ClosureSpeed(s, f, w, h, first);
        int feed = Feed(fillFirst ? closure : ExactRational.Min(closure, ExactRational.FromDouble(s.SparseInfillSpeedOf(f) is var sv && sv > 0 ? sv : 80)));
        return prevInterface ? Math.Min(feed, Feed(ExactRational.FromInt(20))) : feed;
    }

    /// <summary>
    /// 一块的填充：框 Y ∈ [<paramref name="cursor"/>, <paramref name="top"/> − w_max]（中心线，偏移量）、X 同稀疏区。
    /// Normal 用现有稀疏区写法；其余层型用实心往返行（<see cref="SolidBlockRows"/>）。
    /// </summary>
    private static (TowerItem[] Items, int MarkerAt, Point2 End) BuildBlockFill(
        RectNm inner, Func<long, long> y, long cursor, long top, long wMax, long w, long h, int feed, ToolChangeSettings s, bool leftToRight,
        TowerBlockLayerType type, int t, SparseFill kind, bool first, Point2? from, FilamentId f)
    {
        var items = new List<TowerItem>();
        if (type == TowerBlockLayerType.Normal)
        {
            // BuildSparseGrid 的框 = [offset + ½w_max, 深 − ½w_max]：取 offset = cursor − ½w_max、深 = top − w_max + ½w_max。
            long half = HalfOf(wMax);
            var sub = new RectNm(inner.MinX, 0, inner.MaxX, checked(top - wMax + half));
            Point2 end = BuildSparseGrid(items, sub, cursor - half, y, 1, wMax, w, h, feed, s, leftToRight, kind, first, from, f, out int markerAt);
            return ([.. items], markerAt, end);
        }

        // Contact / ContactUp 不高于原版 m_contact_speed 20 mm/s，且不超过按耗材求出的安全速度（流量、软料、首层封顶）（已知差异）。
        int rowFeed = type is TowerBlockLayerType.Contact or TowerBlockLayerType.ContactUp ? Math.Min(feed, ContactFeed) : feed;
        Point2 e = SolidBlockRows(items, inner, y, cursor, top, wMax, w, h, rowFeed, t, first, from, out int m);
        return ([.. items], m, e);
    }

    /// <summary>
    /// 实心块（〔2.4.1〕WipeTower2.cpp <c>finish_block_solid</c>，Contact 预挤出一支除外）：行距 w_max，行数 ⌊框高 ÷ w_max⌋ + 1（已知差异），
    /// 起角按塔层号 mod 4（0：左下向上，1：右上向下，2：右下向上，3：左上向下），每行沿 X 写满，行间沿 Y 挤出推进。
    /// </summary>
    private static Point2 SolidBlockRows(
        List<TowerItem> items, RectNm inner, Func<long, long> y, long cursor, long top, long wMax, long w, long h, int feed, int t, bool first, Point2? from, out int markerAt)
    {
        long half = HalfOf(wMax);
        long left = inner.MinX + half, right = inner.MaxX - half;
        long dy = top - wMax - cursor;
        long n = (dy / wMax) + 1;
        long grid = (n - 1) * wMax;
        (long x0, long o0, bool ltr, bool down) = (t % 4) switch
        {
            0 => (left, cursor, true, false),
            1 => (right, cursor + grid, false, true),
            2 => (right, cursor, false, false),
            _ => (left, cursor + grid, true, true),
        };

        var cur = new Point2(x0, y(o0));
        if (from is Point2 f0 && f0 != cur)
        {
            items.Add(TowerItem.Move(TowerMotionFamily.Sparse, [cur], MergeTravelFeed));
        }

        markerAt = items.Count;
        long off = o0;
        for (long i = 0; i < n; i++)
        {
            var e = new Point2(ltr ? right : left, cur.Y);
            items.Add(TowerItem.Extrude(TowerMotionFamily.Sparse, TowerPath(cur, e, w, h, first), feed));
            cur = e;
            if (i == n - 1)
            {
                break;
            }

            ltr = !ltr;
            off += down ? -wMax : wMax;
            var v = new Point2(cur.X, y(off));
            items.Add(TowerItem.Extrude(TowerMotionFamily.Sparse, TowerPath(cur, v, w, h, first), feed));
            cur = v;
        }

        return cur;
    }

    /// <summary>
    /// 冲刷后有块填充时的离塔擦嘴路径：填充最后一条挤出线的末段反向（同收尾段的取法）。填充以空移结束（外框之后空移到框角、
    /// 或只有空移）时喷嘴不在挤出线上，不给路径（空数组，写出器原地回抽）。
    /// </summary>
    private static Point2[] FillExitWipe(List<TowerItem> items) => FillExitWipe(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(items));

    /// <summary>同上，按项序列（官方 2.4.1 一支的收尾段后块填充也用）。</summary>
    internal static Point2[] FillExitWipe(ReadOnlySpan<TowerItem> items)
    {
        if (items.Length == 0 || items[^1].Kind != TowerItemKind.Extrude || items[^1].Path is not ExtrusionPath p || p.Points.Length < 2)
        {
            return [];
        }

        return p.Closed ? [p.Points[0], p.Points[^1]] : [p.Points[^1], p.Points[^2]];
    }

    /// <summary>
    /// 末层空 CP 块位于本层（最后输出层 j = L）第一带的带起点，方向按 j = L 的奇偶；
    /// 取无卸料形式：P = (X_min + ½w, 起始边 ∓ ½w)。Z = H + layer_height。
    /// TODO：P 取无卸料形式（起始边 ∓ ½w）；"第一带起点"的含义待方案侧答复。
    /// </summary>
    private static FinalCpBlock FinalCp(TowerPlan tower, RectNm inner, FilamentId current, ToolChangeSettings s, int l0)
    {
        TowerSizingInputs sizing = s.SizingInputs;
        TowerWidths w = TowerSizer.WidthsOf(sizing, current, TowerSizer.Spacing(sizing));
        sbyte dir = tower.CategoryBlocks ? (sbyte)1 : DirectionOfOutputLayer(l0);   // 分块各层方向恒为 +1
        // 块起点 = 冲刷框角（原版 toolchange_entry_pos：塔局部 (w_max/2, w_max/2 + 已用带深)，末层已用带深为 0）〔Lix WipeTower2.hpp〕。
        long y = dir < 0 ? inner.MaxY : inner.MinY;
        long x = dir < 0 ? inner.MaxX : inner.MinX;   // X 镜像同塔带

        // 块在塔体内：块内各点 P、P + σ(w, 0)、P + σ(w, s)、P + σ(w, s + 1.5w)（写出器同一偏移）都须在本层冲刷框内，否则为内部错误。
        foreach ((long ox, long oy) in new[] { (0L, 0L), (w.W, 0L), (w.W, w.S), (w.W, w.S + (3 * w.W / 2)) })
        {
            if (!inner.Contains(new Point2(x + (dir * ox), y + (dir * oy))))
            {
                throw new InvalidOperationException("P7t invariant violated: the final empty CP block leaves the tower's cleaning box (S-TC-001 3.8.4)");
            }
        }
        // 塔旋转（MC-4）：起点按塔的旋转变换；块内按轴向偏移合成的点由写出器按同一角度旋转偏移向量。
        return new FinalCpBlock(tower.Rotation.Apply(new Point2(x, y)), tower.HeightNm + s.LayerHeightNm, w.W, w.S, dir, tower.Rotation.Degrees);
    }

    private static int Feed(ExactRational mmPerS)
    {
        long f = (mmPerS * ExactRational.FromInt(60)).HalfUpToInt64();
        return f > 0 ? checked((int)f) : throw new ArgumentException("tower speed must be positive");
    }

    private static int TravelFeed(ToolChangeSettings s, FilamentId f) => Feed(ExactRational.FromDouble(s.TravelSpeedOf(f))); // 按耗材所在头

    /// <summary>
    /// 收尾段速度：v_c = min(max_purge_speed, 1.0 × mvs[f] ÷ (k_j·A(w, h)))；软料再取 ≤ 0.9 × mvs[f] ÷ (k_j·A)；
    /// 首层再取 min(·, initial_layer_speed)。稀疏区、墙、brim 与未配置卸料流量的卸料共用。
    /// </summary>
    private static ExactRational ClosureSpeed(ToolChangeSettings s, FilamentId f, long w, long h, bool first)
    {
        ExactRational v = ExactRational.Min(ExactRational.FromDouble(s.WipeTowerMaxPurgeSpeed), SoftCap(s, f, ExactRational.FromInt(1), w, h, first));
        if (IsSoft(s, f))
        {
            v = ExactRational.Min(v, SoftCap(s, f, new ExactRational(9, 10), w, h, first));
        }

        return first ? ExactRational.Min(v, ExactRational.FromDouble(s.InitialLayerSpeedOf(f))) : v;
    }

    /// <summary>
    /// 冲刷目标速度 T（mm/s）：首层 T = v_max；其余 T = min(v_max, sparse_infill_speed)，
    /// sparse_infill_speed ≤ 0 时按 80〔Lix WipeTower2.cpp〕。跳过稀疏层时此前已做换刀 ≤ 1 次的冲刷 <paramref name="slowFirst"/>：
    /// T = min(v_max, initial_layer_speed)〔Lix WipeTower2.cpp〕。
    /// </summary>
    internal static ExactRational PurgeTarget(ToolChangeSettings s, FilamentId to, long w, long h, bool first, double fx = 1.0, bool slowFirst = false)
    {
        ExactRational vmax = PurgeSpeed(s, to, w, h, first, fx);
        if (first)
        {
            return vmax;
        }

        if (slowFirst && s.SparseLayersSkipped)
        {
            return ExactRational.Min(vmax, ExactRational.FromDouble(s.InitialLayerSpeedOf(to)));
        }

        if (FlowOnlyTarget(s, to, first))
        {
            return vmax;   // 塔宽线快起步：不再与稀疏填充速度取小
        }

        double sparse = s.SparseInfillSpeedOf(to) is var sv && sv > 0 ? sv : 80;
        return ExactRational.Min(vmax, ExactRational.FromDouble(sparse));
    }

    /// <summary>
    /// 塔宽线快起步：非首层冲刷目标只受流量上限与机器最高速限制〔Bambu Studio <c>WipeTower.hpp</c> <c>calc_tower_feedrate</c>，
    /// <c>handle_hotend_as_extruder</c> 一支〕。耗材最大流量未知（≤ 0）时不放开，照原版目标。
    /// </summary>
    private static bool FlowOnlyTarget(ToolChangeSettings s, FilamentId to, bool first) =>
        s.WideFastPurge && !first && s.Filament(to).MaxVolumetricSpeed > 0;

    /// <summary>
    /// 冲刷行逐行 F（mm/min）：S2（<c>u1tco_prime_flow</c> &gt; 0）生效时第 0 行按首行速度、其余行按冲刷体积流量（<see cref="TowerPrime.Speeds"/>）；
    /// 否则按 <see cref="PurgeFeeds"/> 的逐行加速。每 mm 体积 = k·f·A(w, h)。
    /// </summary>
    private static int[] WipeFeeds(ToolChangeSettings s, FilamentId to, long w, long h, bool first, double fx, double k, bool slowFirst, int rows)
    {
        bool firstLike = first || (slowFirst && s.SparseLayersSkipped);
        if (TowerPrime.Speeds(s, to, TowerSizer.CrossSection(w, h) * ExactRational.FromDouble(k * fx), firstLike) is not { } s2)
        {
            return PurgeFeeds(PurgeTarget(s, to, w, h, first, fx, slowFirst), rows, s.WideFastPurge);
        }

        var feeds = new int[rows];
        for (int i = 0; i < rows; i++)
        {
            // 极小的 u1tco_prime_flow 会使 F 取整为 0（原版写小数 F）：至少写 F1，只会更快一点、流量仍远低于上限。
            long f = ((i == 0 ? s2.First : s2.Others) * ExactRational.FromInt(60)).HalfUpToInt64();
            feeds[i] = checked((int)Math.Max(1, f));
        }

        return feeds;
    }

    /// <summary>
    /// 冲刷行逐行 F（mm/min）〔Lix WipeTower2.cpp〕：v₀ = 0.33·T₆₀；之后 v &lt; 0.34·T₆₀ → 0.375·T₆₀，
    /// v &lt; 0.377·T₆₀ → 0.458·T₆₀，v &lt; 0.46·T₆₀ → 0.875·T₆₀，否则 min(T₆₀, v + 50)。精确有理数，F = RoundHalfUp。
    /// </summary>
    /// <param name="targetMmPerS">目标速度 T（mm/s）。</param>
    /// <param name="rows">行数。</param>
    /// <param name="fastRamp">
    /// 塔宽线快起步（试验开关）：起步曲线 "0.5,1"——第 0 行 0.5·T₆₀，其后各行 T₆₀〔Bambu Studio <c>WipeTower.cpp</c>；
    /// H3C 耗材预设 <c>filament_prime_tower_speed_factor_curve</c> = "0.5,1"〕。
    /// </param>
    internal static int[] PurgeFeeds(ExactRational targetMmPerS, int rows, bool fastRamp = false)
    {
        ExactRational t = targetMmPerS * ExactRational.FromInt(60);
        ExactRational Frac(int thousandths) => t * new ExactRational(thousandths, 1000);
        var feeds = new int[rows];
        if (fastRamp)
        {
            for (int i = 0; i < rows; i++)
            {
                long ff = (i == 0 ? Frac(500) : t).HalfUpToInt64();
                feeds[i] = ff > 0 ? checked((int)ff) : throw new ArgumentException("tower speed must be positive");
            }

            return feeds;
        }

        ExactRational v = Frac(330);
        for (int i = 0; i < rows; i++)
        {
            if (i > 0)
            {
                v = v < Frac(340) ? Frac(375)
                    : v < Frac(377) ? Frac(458)
                    : v < Frac(460) ? Frac(875)
                    : ExactRational.Min(t, v + ExactRational.FromInt(50));
            }

            long f = v.HalfUpToInt64();
            feeds[i] = f > 0 ? checked((int)f) : throw new ArgumentException("tower speed must be positive");
        }

        return feeds;
    }

    /// <summary>
    /// v_max = min(max_purge_speed, 1.0 · mvs[to] ÷ (w·h))；首层再取 min(·, initial_layer_speed)。
    /// 塔宽线快起步且非首层：max_purge_speed 换成机器 XY 最高速。
    /// BigInteger：Min 的交叉积约 142 位（登记例外）。
    /// </summary>
    private static ExactRational PurgeSpeed(ToolChangeSettings s, FilamentId to, long w, long h, bool first, double fx = 1.0)
    {
        // 体积流量封顶按含 f 的实际每 mm 体积（安全前提：f > 1 只降 F，不超出熔化能力）。
        ExactRational f = ExactRational.FromDouble(fx);
        // 1.0 × mvs 照原版〔Snapmaker Orca 2.4.1 WipeTower2.cpp 673–677〕（D-TCO-038 第 1 节，负责人 11-30 批准；此前 0.7，U1-TCO TCO-104）。
        ExactRational flow = ExactRational.FromDouble(s.Filament(to).MaxVolumetricSpeed);
        ExactRational byFlow = flow * ExactRational.FromInt(BigInteger.Pow(10, 12)) / (ExactRational.FromInt((BigInteger)w * h) * f);
        double speedCap = FlowOnlyTarget(s, to, first) ? s.MachineMaxSpeedMmS : s.WipeTowerMaxPurgeSpeed;
        ExactRational v = ExactRational.Min(ExactRational.FromDouble(speedCap), byFlow);
        if (IsSoft(s, to))
        {
            // E-2（S-TC-001 v0.1n 3.7.4 第 4 条）：软料冲刷体积流量 ≤ 0.9 × mvs[to]，按实际截面 k_j·f·A(w_to, h_j) 换算；只降 F。
            v = ExactRational.Min(v, SoftCap(s, to, new ExactRational(9, 10), w, h, first) / f);
        }

        return first ? ExactRational.Min(v, ExactRational.FromDouble(s.InitialLayerSpeedOf(to))) : v;
    }

    /// <summary>软料判定；未知类型按软料。</summary>
    private static bool IsSoft(ToolChangeSettings s, FilamentId f) => MaterialFamilies.Register(s.Filament(f).FilamentType).IsSoft;

    /// <summary>软料速度上限 v ≤ ratio × mvs[f] ÷ (k_j · A(w, h))（mm/s；A 为实际截面）。</summary>
    private static ExactRational SoftCap(ToolChangeSettings s, FilamentId f, ExactRational ratio, long w, long h, bool first)
    {
        ExactRational k = ExactRational.FromDouble(first ? s.TowerFlowFactorFirstLayer : s.TowerFlowFactor);
        ExactRational mvs = ExactRational.FromDouble(s.Filament(f).MaxVolumetricSpeed);
        return ratio * mvs * ExactRational.FromInt(BigInteger.Pow(10, 12)) / (k * TowerSizer.CrossSection(w, h));
    }

    /// <summary>
    /// 卸料速度：v_u = ramming_flow[from] ÷ A(ρ·w_from, h_j)，A 为实际截面；不设首层上限、不按耗材体积流量封顶；
    /// 换出耗材为软料时 v_u ≤ 1.0 × mvs[from] ÷ (k_j·A)（只降 F）。
    /// 流量 ≤ 0 时不卸料（n_u = 0），不会调用本函数。BigInteger：登记例外（同上）。
    /// </summary>
    private static int UnloadFeed(ToolChangeSettings s, FilamentId from, long wu, long h, bool first)
    {
        ExactRational flow = ExactRational.FromDouble(s.Tower(from).MultitoolRammingFlowMm3S);
        if (!flow.IsPositive)
        {
            throw new InvalidOperationException("unload rows planned for a filament without ramming flow (S-TC-001 0.1x 3.6.5 item 3)");
        }

        ExactRational v = flow * ExactRational.FromInt(BigInteger.Pow(10, 12)) / TowerSizer.CrossSection(wu, h);
        v = TowerPrime.UnloadCap(s, from, v, TowerSizer.CrossSection(wu, h));   // u1tco_unload_flow_cap
        if (IsSoft(s, from))
        {
            v = ExactRational.Min(v, SoftCap(s, from, ExactRational.FromInt(1), wu, h, first));
        }

        return Feed(v);
    }

    // ---- 检查 ----

    /// <summary>挤出外缘并上首层塔 brim 外缘（最外圈中心线 + ½w_c）：E-TC-001/002/003 与 W-TC-004 共用。</summary>
    /// <summary>
    /// 首层最外一圈的中心线包围盒〔Lix WipeTower2.cpp m_first_layer_bbx，hpp get_bbx〕：有 brim 取最外圈 brim，否则取墙。
    /// </summary>
    private static RectNm FirstOuterRingBounds(TowerPlan t)
    {
        TowerLayer l0 = t.Layers[0];
        for (int i = l0.Brim.Length - 1; i >= 0; i--)
        {
            if (l0.Brim[i].Path is ExtrusionPath p)
            {
                return TowerOutline.Bounds(p.Points);
            }
        }

        return ToolchangeInvariants.WallBounds(l0);
    }

    internal static RectNm FootprintEdge(TowerPlan t)
    {
        if (t.Official241)
        {
            return FootprintEdge241(t);   // 全部塔层的实际挤出外缘
        }

        TowerLayer l0 = t.Layers[0];
        RectNm outline = ToolchangeInvariants.WallBounds(l0); // 开墙缺口时取全部墙段（原只取第一段，外缘偏小）
        long pitch = TowerFootprint.BrimPitch(l0.ClosureWidthNm, l0.ThicknessNm);
        RectNm edge = TowerFootprint.EdgeOfOutline(outline, t.WallPitchNm, TowerFootprint.BrimExtent(l0.BrimLoops, pitch, l0.ClosureWidthNm));

        // brim 圈按 Miter 逐圈外扩，包围盒可略大于圆角外扩同量：并上实际首层 brim 挤出外缘（只会更大，硬件判定不放宽）。
        // 跳过稀疏层时按首层打的后续塔层打满圈 brim，可越出首层 brim：一并计入（不跳时倒角层都在首层 brim 之内，外缘不变）。
        foreach (TowerLayer l in t.Layers)
        {
            long half = HalfOf(l.ClosureWidthNm);
            foreach (TowerItem i in l.Brim)
            {
                if (i.Path is ExtrusionPath p)
                {
                    foreach (Point2 q in p.Points)
                    {
                        edge = edge.Union(new RectNm(q.X - half, q.Y - half, q.X + half, q.Y + half));
                    }
                }
            }
        }

        return edge;
    }

    /// <summary>W-TC-005（无塔）：每一次换入已用过的耗材；按换入耗材汇总，每耗材一条（FilamentId 升序）。</summary>
    private static void WarnReturnWithoutTower(List<EventDraft> drafts, List<TcIssue> issues)
    {
        var count = new int[FilamentId.MaxCount];
        var firstAt = new int[FilamentId.MaxCount];
        foreach (EventDraft e in drafts)
        {
            if (!e.FirstUse && e.DockPrimeNm is null)
            {
                if (count[e.To.Value]++ == 0)
                {
                    firstAt[e.To.Value] = e.Index;
                }
            }
        }

        for (int f = 0; f < FilamentId.MaxCount; f++)
        {
            if (count[f] > 0)
            {
                EventDraft e = drafts[firstAt[f]];
                issues.Add(new TcIssue(TcCodes.WTc005, TcIssueLevel.Warning, Messages.MessageTable.Text(
                    "W-TC-005",
                    ("tool", FormattableString.Invariant($"{f}")),
                    ("count", FormattableString.Invariant($"{count[f]}")),
                    ("layer", FormattableString.Invariant($"{e.Layer + 1}")),
                    ("toolchange", FormattableString.Invariant($"{e.Index + 1}")))));
            }
        }
    }

    // ---- 坐标与数值 ----

    internal static long HalfOf(long v) => (long)Rounding.HalfUp(v, 2);
}
