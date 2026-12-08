using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Warnings;

namespace SlicerNet.Core.Slicing;

/// <summary>P0 → P3 → P4 的一次运行结果（便捷入口）。</summary>
public sealed class SliceOutput
{
    internal SliceOutput(PreparedScene scene, SlicePlan plan, SliceRawResult[] p3, SliceUnitResult[] p4, IReadOnlyList<(WarningCode Code, WarningLocation Location, Messages.MessageText Message)> warnings)
    {
        Scene = scene;
        Plan = plan;
        SliceUnits = p3;
        RegionUnits = p4;
        Warnings = warnings;
        Groups = plan.GroupInfos;
        EmptyRuns = SlicingStages.EmptyRuns(plan, p4);
    }

    public PreparedScene Scene { get; }

    public SlicePlan Plan { get; }

    public IReadOnlyList<RegionGroupInfo> Groups { get; }

    public ObjectTable Objects => Scene.Objects;

    public int UnitCount => Plan.Layers.UnitCount;

    public IReadOnlyList<SliceRawResult> SliceUnits { get; }

    public IReadOnlyList<SliceUnitResult> RegionUnits { get; }

    /// <summary>本次运行发出的警告（登记表中的按单元键序，未登记的按槽位序附后）。</summary>
    public IReadOnlyList<(WarningCode Code, WarningLocation Location, Messages.MessageText Message)> Warnings { get; }

    public IReadOnlyList<EmptyLayerRun> EmptyRuns { get; }

    public SliceUnitResult Regions(RegionGroupId group, int layer) => RegionUnits[Plan.Layers.Slot(group, layer)];

    /// <summary>合并全序：第 m 个元素为槽位号。</summary>
    public int[] MergeOrder()
    {
        var m = new int[UnitCount];
        for (int k = 0; k < m.Length; k++)
        {
            m[k] = Plan.Layers.SlotAtRank(k);
        }

        return m;
    }
}

/// <summary>以已放置网格为输入的一次运行（测试与内部用例）。</summary>
public sealed record PlacedSliceRequest(SliceScene Scene, SliceSettings Settings, RegionParameters Region)
{
    public int MaxDegreeOfParallelism { get; init; } = 1;

    public ScheduleMode Schedule { get; init; } = ScheduleMode.Identity;
}

/// <summary>P0 → P3 → P4 的便捷入口。阶段之间是屏障；任一阶段失败抛 <see cref="SliceStageException"/>（最小键）或 <see cref="PipelineFailureException"/>（P3 规划的阶段级失败）。</summary>
public static class SlicingPipeline
{
    public static SliceOutput Run(PlacedSliceRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var run = new RunOptions(request.MaxDegreeOfParallelism, request.Schedule, cancellationToken);
        return RunFrom(SlicePreparation.FromParts(request.Scene, run), request.Settings, request.Region, run);
    }

    /// <summary>从导入的场景运行 P0 → P4。</summary>
    public static SliceOutput RunScene(Scene scene, SliceSettings settings, RegionParameters region, RunOptions run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return RunFrom(SlicePreparation.FromScene(scene, run), settings, region, run);
    }

    private static SliceOutput RunFrom(PreparedScene prepared, SliceSettings settings, RegionParameters region, RunOptions run)
    {
        SlicePlan plan = SlicingStages.Plan(prepared, settings);
        UnitSlot<SliceRawResult>[] s3 = SlicingStages.RunSlice(plan, run);
        SlicePreparation.ThrowMinFailure(s3);
        var p3 = new SliceRawResult[s3.Length];
        for (int t = 0; t < p3.Length; t++)
        {
            p3[t] = s3[t].Value!;
        }

        UnitSlot<SliceUnitResult>[] s4 = SlicingStages.RunRegions(plan, p3, _ => region, run);
        SlicePreparation.ThrowMinFailure(s4);
        var p4 = new SliceUnitResult[s4.Length];
        var warnings = new List<(WarningCode, WarningLocation, Messages.MessageText)>();
        var unregistered = new List<(WarningCode, WarningLocation, Messages.MessageText)>();
        for (int rank = 0; rank < p4.Length; rank++)
        {
            int t = plan.Layers.SlotAtRank(rank);
            p4[t] = s4[t].Value!;
            AddWarnings(warnings, s3[t].Warnings);
        }

        for (int rank = 0; rank < p4.Length; rank++)
        {
            int t = plan.Layers.SlotAtRank(rank);
            AddWarnings(warnings, s4[t].Warnings);
            if (plan.UnregisteredWarnings[t] is { } list)
            {
                unregistered.AddRange(list);
            }
        }

        warnings.AddRange(unregistered);
        return new SliceOutput(prepared, plan, p3, p4, warnings);
    }

    private static void AddWarnings(List<(WarningCode, WarningLocation, Messages.MessageText)> target, WarningRecord[]? records)
    {
        if (records is null)
        {
            return;
        }

        foreach (WarningRecord w in records)
        {
            target.Add((w.Code, w.Location, w.Message ?? throw new InvalidOperationException("warning without message text: " + w.Code.Code)));
        }
    }

    /// <summary>单个网格在一组 Z（网格坐标，平移前）上的切片：平移 → 规范化 → 切片 → 层截面。供网格验收与测试；不经层规划。</summary>
    internal static MeshSliceResult SliceMesh(SliceMesh mesh, IReadOnlyList<long> zs, SliceOptions options, IRegionBoolean boolean, SlicingMode mode = SlicingMode.Regular)
    {
        OffsetResult off = Translation.ChooseOffset(mesh.Bounds());
        if (!off.IsOk)
        {
            throw SlicingException.Of("E-MESH-PLACEMENT-SPAN.task", ("axis", off.RejectedAxis == 0 ? "x" : off.RejectedAxis == 1 ? "y" : "z"), ("span", off.RejectedSpan.ToString(CultureInfo.InvariantCulture)), ("max", Translation.MaxSpan.ToString(CultureInfo.InvariantCulture)));
        }

        Point3[] v = (Point3[])mesh.VertexArray.Clone();
        Translation.Translate(v, off.Offset);
        NormalizedMesh nm = MeshNormalizer.Normalize(v, mesh.TriangleArray, mesh.OrdinalArray, mesh.OriginArray);
        var shifted = new long[zs.Count];
        for (int k = 0; k < shifted.Length; k++)
        {
            shifted[k] = zs[k] + off.Offset.Z;
        }

        var slicer = new PlaneSlicer(nm, shifted);
        var layers = new MeshLayer[shifted.Length];
        for (int k = 0; k < shifted.Length; k++)
        {
            PlaneSlice slice = slicer.SliceAt(shifted[k], options.CloseDistanceNm, options.OpenChains);
            PolygonSet section = SectionBuilder.Build(slice.Rings, mode, boolean);
            layers[k] = new MeshLayer(slice.Rings, slice.Report with { Overlap = SectionBuilder.RawArea2(slice.Rings) != section.Area2() }, section);
        }

        return new MeshSliceResult(off.Offset, nm.Report, slicer.UnsectionedComponents().Count, layers);
    }
}

internal sealed record MeshLayer(RawRing[] Rings, LayerReport Report, PolygonSet Section);

internal sealed record MeshSliceResult(Point3 Offset, NormalizationReport Normalization, int Unsectioned, MeshLayer[] Layers);
