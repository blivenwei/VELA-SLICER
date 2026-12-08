using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Config;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Pipeline;

/// <summary>
/// 引擎各阶段的原版进度：照原版 <c>Print::process</c> 的步骤次序，每步对每个 PrintObject 逐个报一次〔RC1 84406f5be6 / Lix 3bd21e04
/// Print.cpp、PrintObjectSlice.cpp、PrintObject.cpp〕：
/// 切片 5 → 墙 15 → 每个物体"填充区域 25"、出线开始时每个物体"填充路径 35" → Z 抗锯齿（开着的物体：40 加逐层 "Z contoured layer k/L (p%)"）→
/// 支撑（没开支撑："Checking support necessity" 50；开了支撑且多于一层或有筏："Generating support" 50，其后支撑生成器内部的进度：
/// 经典树 55 / 56 "Support: generate contact points" / 60 / 65 / 70，有机树长树时 60 / 69、不长树而有筏时
/// 69〔TreeSupport.cpp、TreeSupport3D.cpp〕，普通支撑无）→ 悬垂抬升检测 71 →
/// 裙边与 brim 70（全局一次）→ 每个物体三次 "Optimizing toolpath" 75。之后的 "Generating G-code" 80 与逐层由写出器报，定稿装配开始 85、预览开始 87。
/// 阶段内的推进（区间见 <see cref="SliceProgress.StageBand"/>）由并行执行器与 P6、写出器按单元报，不在这里。
/// 报出点在流水线的顺序阶段循环里（<see cref="PipelineRun.StageStarting"/>），不在阶段体内：支撑可提前起跑，放在阶段体里次序会乱。
/// 支撑生成器内部的进度取决于生成结果（有机树长不长树），在下一阶段（brim）开始时按发布的支撑计划补报，紧接在 71 之前，单个物体与原版逐帧同。
/// 与原版的差别（已知）：原版把与另一物体网格同指针、变换与设置全同的物体当共享物体，不重复切、不报；本库没有网格同指针的概念，每个 PrintObject 都报。
/// 原版支撑按物体并行（tbb），多个物体时各物体的支撑帧交错、次序不定；本库先报全部物体的 50，再按物体次序报各自的生成器内部帧。
/// </summary>
public sealed class NativeStatus
{
    private readonly Entry[] _objects;
    private readonly ExcludeLabels _labels;

    private NativeStatus(Entry[] objects, ExcludeLabels labels)
    {
        _objects = objects;
        _labels = labels;
    }

    private readonly record struct Entry(int Id, ObjectIndex Object, bool HasSupport, bool HasRaft, bool Contour);

    /// <summary>
    /// 按原版 PrintObject 划分（<see cref="ExcludeLabels"/>：同一物体的可打印实例按去掉 XY 平移的变换分组，组按变换升序）列出各 PrintObject 与其开关：
    /// <c>has_support</c> = <c>enable_support</c> 或 <c>enforce_support_layers</c> &gt; 0，<c>has_raft</c> = <c>raft_layers</c> &gt; 0，
    /// 物体上写了的取物体值、否则取工艺层；Z 抗锯齿看各打印区域的生效值（零件 / 修改器上写的值，否则物体值，否则工艺层），任一开着即算〔PrintObject.cpp need_z_contouring〕。
    /// </summary>
    internal static NativeStatus FromScene(Scene scene, EffectiveConfig effective)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(effective);
        ExcludeLabels labels = ExcludeLabels.FromScene(scene);
        var objects = new List<Entry>();
        int last = -1;
        foreach ((ObjectIndex obj, InstanceIndex inst) in labels.Order)
        {
            if (!labels.TryGet(obj, inst, out int id, out _) || id == last)
            {
                continue;
            }

            last = id;
            ModelObject o = scene.Objects[obj.Value];
            string? Own(string key) => SupportFilamentSets.Setting(o.Settings, key) ?? SupportFilamentSets.Scalar(effective, key);
            // 区域配置 = 零件（或修改器）上写的值，否则物体值，否则工艺层；任一打印区域开着即算。
            bool contour = false;
            foreach (Part part in o.Parts)
            {
                if (part.Kind is PartKind.Printable or PartKind.Modifier)
                {
                    contour |= SupportFilamentSets.IsTrue(SupportFilamentSets.Setting(part.Settings, "zaa_enabled") ?? Own("zaa_enabled"));
                }
            }

            objects.Add(new Entry(id, obj, SupportFilamentSets.IsTrue(Own("enable_support")) || Positive(Own("enforce_support_layers")),
                Positive(Own("raft_layers")), contour));
        }

        return new NativeStatus([.. objects], labels);
    }

    internal void Announce(int stageId, PipelineRun run)
    {
        if (SliceProgress.Sink.Value is null)
        {
            return;
        }

        switch (stageId)
        {
            case StageIds.Slice:
                Each(5, SliceProgress.SlicingMesh);
                break;
            case StageIds.Walls:
                Each(15, SliceProgress.GeneratingWalls);
                break;
            case StageIds.Infill:
                // 原版每物体 prepare_infill（25）后出线（35）；本库 P6 的 (0)(A)(B) 相当于 prepare_infill，35 在 (C) 出线开始时报。
                Each(25, SliceProgress.GeneratingInfillRegions);
                break;
            case InfillToolpathPhase:
                Each(35, SliceProgress.GeneratingInfillToolpath);
                break;
            case StageIds.Support:
                AnnounceSupport(run);
                break;
            case StageIds.Brim:
                AnnounceSupportGenerator(run);
                Each(71, SliceProgress.DetectOverhangsForAutoLift);
                SliceProgress.Report(70, SliceProgress.GeneratingSkirtBrim);
                break;
            case StageIds.PathOrder:
                foreach (Entry _ in _objects)
                {
                    SliceProgress.Report(75, SliceProgress.OptimizingToolpath);
                    SliceProgress.Report(75, SliceProgress.OptimizingToolpath);
                    SliceProgress.Report(75, SliceProgress.OptimizingToolpath);
                }

                break;
            case StageIds.Estimate:
                // P9 插 M73、写成定稿字节：Bambu 写最终文件时报 "Exporting G-code"；预览照 Worker 的文字（原版在界面里装载，没有帧）。
                SliceProgress.Report(SliceProgress.EstimatePercent, SliceProgress.ExportingGcode);
                break;
            case StageIds.Preview:
                SliceProgress.Report(SliceProgress.PreviewPercent, SliceProgress.ExportingPreview);
                break;
        }
    }

    internal const int InfillToolpathPhase = StageIds.Infill + 1;

    private void AnnounceSupport(PipelineRun run)
    {
        Dictionary<int, int> layers = LayerCounts(run);
        foreach (Entry e in _objects)
        {
            if (!e.Contour)
            {
                continue;
            }

            SliceProgress.Report(40, SliceProgress.ZContouring);
            int count = layers.GetValueOrDefault(e.Object.Value);
            for (int k = 1; k < count; k++)
            {
                SliceProgress.Report(40, string.Create(CultureInfo.InvariantCulture,
                    $"Z contoured layer {k}/{count} ({(int)((double)k / count * 100)}%)"));
            }
        }

        foreach (Entry e in _objects)
        {
            if (!e.HasSupport)
            {
                SliceProgress.Report(50, SliceProgress.CheckingSupportNecessity);
            }

            if (Generates(e, layers))
            {
                SliceProgress.Report(50, SliceProgress.GeneratingSupport);
            }
        }
    }

    private static bool Generates(Entry e, Dictionary<int, int> layers)
    {
        int count = layers.GetValueOrDefault(e.Object.Value);
        return (e.HasSupport && count > 1) || (e.HasRaft && count > 0);
    }

    /// <summary>各物体支撑生成器内部的进度（见类注释），按发布的支撑计划；没有支撑计划（支撑阶段未跑）时不报。</summary>
    private void AnnounceSupportGenerator(PipelineRun run)
    {
        if (!run.TryUpstream(StageIds.Support, out Support.SupportPlan? plan))
        {
            return;
        }

        var trees = new HashSet<int>();
        foreach ((ObjectIndex obj, InstanceIndex reference) in plan.OrganicTreeGroups)
        {
            if (_labels.TryGet(obj, reference, out int id, out _))
            {
                trees.Add(id);
            }
        }

        Dictionary<int, int> layers = LayerCounts(run);
        foreach (Entry e in _objects)
        {
            Support.SupportGenerator generator = plan.GeneratorOf(e.Object);
            if (!Generates(e, layers) || generator == Support.SupportGenerator.Normal)
            {
                continue;
            }

            if (generator == Support.SupportGenerator.ClassicTree)
            {
                SliceProgress.Report(55, SliceProgress.GeneratingSupport);
                SliceProgress.Report(56, SliceProgress.SupportContactPoints);
                SliceProgress.Report(60, SliceProgress.GeneratingSupport);
                SliceProgress.Report(65, SliceProgress.GeneratingSupport);
                SliceProgress.Report(70, SliceProgress.GeneratingSupport);
            }
            else if (trees.Contains(e.Id))
            {
                SliceProgress.Report(60, SliceProgress.GeneratingSupport);
                SliceProgress.Report(69, SliceProgress.GeneratingSupport);
            }
            else if (e.HasRaft)
            {
                SliceProgress.Report(69, SliceProgress.GeneratingSupport);
            }
        }
    }

    /// <summary>各物体的层数（P3 层规划里该物体各区域组层集合的最大层数）；切片输出不可读时为空。</summary>
    private static Dictionary<int, int> LayerCounts(PipelineRun run)
    {
        var counts = new Dictionary<int, int>();
        if (!run.TryUpstream(StageIds.Slice, out SliceStageOutput? sliced))
        {
            return counts;
        }

        LayerPlan plan = sliced.Plan.Layers;
        for (int g = 0; g < plan.GroupCount; g++)
        {
            var id = new RegionGroupId(g);
            int obj = plan.GroupKey(id).ObjectIndex.Value;
            counts[obj] = Math.Max(counts.GetValueOrDefault(obj), plan.LayerSet(id).Count);
        }

        return counts;
    }

    private void Each(int percent, string text)
    {
        foreach (Entry _ in _objects)
        {
            SliceProgress.Report(percent, text);
        }
    }

    private static bool Positive(string? text) =>
        text is not null && long.TryParse(text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long v) && v > 0;
}
