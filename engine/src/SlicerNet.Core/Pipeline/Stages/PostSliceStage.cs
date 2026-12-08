using System;
using System.Collections.Generic;
using System.Text;
using SlicerNet.Core.Config;
using SlicerNet.Core.Model;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.Walls;

namespace SlicerNet.Core.Pipeline.Stages;

/// <summary>
/// P5a 切片后校验与输出层编排。全局屏障阶段：读取 P4、P5 的全部槽位；先做场景校验（错误项以 <see cref="SceneValidationException"/> 结束本阶段），
/// 再在末尾求出 <see cref="OutputLayerPlan"/>。未截到的薄片由 P3 的切片报告给出。
/// </summary>
public sealed class PostSliceStage : StageBody
{
    public const int RuleNoLayers = 1044;

    public const int RuleEmptyLayers = 1045;

    public const int RuleAllThin = 1046;

    private readonly RunMode _runMode;

    public PostSliceStage(RunMode runMode)
        : base(StageIds.PostSliceChecks) => _runMode = runMode;


    public override void Execute(PipelineRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        LayerPlan plan = run.Plan ?? throw new InvalidOperationException("layer plan not available");
        ObjectTable objects = run.Objects ?? throw new InvalidOperationException("object table not available");
        UnitSlot<SliceUnitResult>[] regions = run.Upstream<UnitSlot<SliceUnitResult>[]>(StageIds.Regions);
        UnitSlot<WallUnitResult>[] walls = run.Upstream<UnitSlot<WallUnitResult>[]>(StageIds.Walls);

        var notOutput = new bool[plan.UnitCount];
        for (int t = 0; t < notOutput.Length; t++)
        {
            notOutput[t] = (regions[t].Value ?? throw new InvalidOperationException("P4 slot missing")).NotOutput;
        }

        var errors = new List<SceneIssue>();
        var warnings = new List<SceneIssue>();
        foreach (ObjectInfo obj in objects.Objects)
        {
            CheckObject(plan, obj, notOutput, walls, errors, warnings);
        }

        if (errors.Count > 0)
        {
            throw new SceneValidationException(errors, warnings);
        }

        CheckMultiHead(run, objects, regions);

        run.AddSceneIssues(warnings);
        Slicing.SliceStageOutput sliced = run.Upstream<Slicing.SliceStageOutput>(StageIds.Slice);
        IReadOnlyDictionary<int, Slicing.RaftPlan>? rafts = sliced.Rafts;
        run.Layers = OutputLayerPlanner.Build(plan, notOutput, rafts, sliced.Plan.HeaderOnlyTopsNm, sliced.Plan.FineTopsByInstance);
        run.Publish(run.Layers);
    }

    /// <summary>
    /// 多头独立层高启用时的检查。层集合不同的组之间原始零件重叠不再判不支持（组合物体与其余物体都照原版在细层上先归属再成段）。
    /// 双检 <see cref="Slicing.MultiMaterial.MultiMaterialAssertions.CheckAll"/>：含层集合不同的单元不重叠，只读槽位，失败为内部错误 70（硬件红线：同一体积挤两次）。
    /// </summary>
    private static void CheckMultiHead(PipelineRun run, ObjectTable objects, UnitSlot<SliceUnitResult>[] regions)
    {
        SliceStageOutput p3 = run.Upstream<SliceStageOutput>(StageIds.Slice);
        if (p3.Plan.Settings.MultiHead is not { Enabled: true })
        {
            return;
        }

        var raw = new SliceRawResult[p3.Slots.Length];
        for (int t = 0; t < raw.Length; t++)
        {
            raw[t] = p3.Slots[t].Value ?? throw new InvalidOperationException("P3 slot missing");
        }

        var units = new SliceUnitResult[regions.Length];
        for (int t = 0; t < units.Length; t++)
        {
            units[t] = regions[t].Value ?? throw new InvalidOperationException("P4 slot missing");
        }

        var input = Slicing.MultiMaterial.MultiMaterialCheckInput.FromPipeline(p3.Plan, raw, units);
        _ = Slicing.MultiMaterial.MultiMaterialAssertions.CheckAll(input);
    }

    private void CheckObject(
        LayerPlan plan,
        ObjectInfo obj,
        bool[] notOutput,
        UnitSlot<WallUnitResult>[] walls,
        List<SceneIssue> errors,
        List<SceneIssue> warnings)
    {
        // 该物体全部组的层顶（按 Z 升序、去重）与每个层顶是否为空（全部组在该高度都"不输出"）。
        var tops = new SortedDictionary<long, (long Bottom, bool Empty)>();
        bool anyWall = false;
        bool planned = false;
        for (int r = 0; r < plan.GroupCount; r++)
        {
            var g = new RegionGroupId(r);
            if (plan.GroupKey(g).ObjectIndex != obj.Index)
            {
                continue;
            }

            planned = true;

            LayerSet set = plan.LayerSet(g);
            for (int i = 0; i < set.Count; i++)
            {
                int slot = plan.Slot(g, i);
                bool empty = notOutput[slot];
                tops[set[i].TopNm] = tops.TryGetValue(set[i].TopNm, out var prev)
                    ? (Math.Min(prev.Bottom, set[i].BottomNm), prev.Empty && empty)
                    : (set[i].BottomNm, empty);
                if (!empty && walls[slot].Value is WallUnitResult w)
                {
                    foreach (RegionWalls rw in w.Regions)
                    {
                        // wall_loops = 0 的区域（照原版）按设计不出墙，整片截面为填充区，不算"细小特征"：有非空填充边界即视同有墙。
                        anyWall |= rw.HasWalls;
                        foreach (Walls.IslandWalls isl in rw.Islands)
                        {
                            anyWall |= isl.EffectiveLoops == 0 && (isl.InnerBoundary.Count > 0 || isl.ArachneFill is { Count: > 0 });
                        }
                    }
                }
            }
        }

        var list = new List<(long Top, long Bottom, bool Empty)>();
        foreach (KeyValuePair<long, (long Bottom, bool Empty)> kv in tops)
        {
            list.Add((kv.Key, kv.Value.Bottom, kv.Value.Empty));
        }

        if (!planned)
        {
            return;
        }

        int last = list.Count - 1;
        while (last >= 0 && list[last].Empty)
        {
            last--;
        }

        if (last < 0)
        {
            errors.Add(new SceneIssue(obj.Index.Value, RuleNoLayers, Messages.MessageTable.Text("E-SLC-NO-LAYERS"), null, obj.Name));
            return;
        }

        // 开头与中间空层，每段连续空层给出起止 Z（mm），每个物体合成一条警告，
        // 照原版：最多写出 5 段，再接物体名一行与提示句〔Lix GCode.cpp〕。
        var ranges = new List<Messages.MessageArg[]>();
        int i0 = 0;
        while (i0 <= last)
        {
            if (!list[i0].Empty)
            {
                i0++;
                continue;
            }

            int i1 = i0;
            while (i1 + 1 <= last && list[i1 + 1].Empty)
            {
                i1++;
            }

            ranges.Add([("from", Mm(list[i0].Bottom)), ("to", Mm(list[i1].Top))]);
            i0 = i1 + 1;
        }

        if (ranges.Count > 0)
        {
            warnings.Add(new SceneIssue(
                obj.Index.Value,
                RuleEmptyLayers,
                Messages.MessageTable.Text("W-SLC-EMPTY-LAYERS", Messages.MessageArg.List("ranges", ranges), ("object", obj.Name)),
                null,
                obj.Name));
        }

        if (_runMode == RunMode.Cli && !anyWall)
        {
            errors.Add(new SceneIssue(obj.Index.Value, RuleAllThin, Messages.MessageTable.Text("E-WAL-ALL-THIN", ("object", obj.Name)), null, obj.Name));
        }
    }

    private static string Mm(long nm)
    {
        Span<byte> buf = stackalloc byte[NumberFormatter.MaxLength];
        int n = NumberFormatter.FormatLengthMm(nm, buf);
        return Encoding.ASCII.GetString(buf[..n]);
    }
}
