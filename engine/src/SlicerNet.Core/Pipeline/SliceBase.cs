using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline.Stages;
using SlicerNet.Core.Session;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Pipeline;

/// <summary>
/// 一次切片的底子（D-PERF-012 3.3 第一步）：P3–P7 不经 <see cref="Config.ConfigView"/> 读到的全部输入——P0 场景、P1 由配置推出的数据、P2 输出。
/// 两次的底子相同，各阶段的输出就只由它读过的键与上游输出决定。
/// 比较逐字段手写（发布版裁剪元数据，不能在运行时反射）；测试 <c>SliceBaseTests</c> 用反射逐字段改值，漏比的字段会使测试失败。
/// </summary>
internal sealed record SliceBase(PreparedScene Scene, M4ConfigOutput Config, SupportCheckResult Checks)
{
    /// <summary>第一处不同的名字；完全相同时为 null。名字只用于诊断与测试。</summary>
    public static string? Difference(SliceBase a, SliceBase b) =>
        ConfigOf(a.Config, b.Config) ?? ChecksOf(a.Checks, b.Checks) ?? SceneOf(a.Scene, b.Scene) ?? FilamentsOf(a, b);

    // ------------------------------------------------------------------ P1 输出

    private static string? ConfigOf(M4ConfigOutput a, M4ConfigOutput b)
    {
        if (!ReferenceEquals(a.Dimensions, b.Dimensions))
        {
            return "Dimensions";
        }

        if (a.Task.RunMode != b.Task.RunMode)
        {
            return "RunMode";
        }

        if (a.Plate != b.Plate)
        {
            return "Plate";
        }

        if (!a.Config.SameLayout(b.Config))
        {
            return "Config layout";
        }

        if (!a.Filaments.SameAs(b.Filaments))
        {
            return "Filaments";
        }

        if (!SameOrNull(a.ToolChanges, b.ToolChanges, static (x, y) => x.SameAs(y)))
        {
            return "ToolChanges";
        }

        if (!SameOrNull(a.MixedSlots, b.MixedSlots, static (x, y) => x.SameAs(y)))
        {
            return "MixedSlots";
        }

        if ((a.RegionConfigs is null) != (b.RegionConfigs is null))
        {
            return "RegionConfigs";
        }

        if (a.RegionConfigs is { } ra && b.RegionConfigs is { } rb && RegionConfigTable.Difference(ra, rb) is { } region)
        {
            return "RegionConfigs." + region;
        }

        if (!SameOrNull(a.Mixed, b.Mixed, (x, y) => x.SameAs(y, Math.Max(a.RegionConfigs?.Entries.Count ?? 0, 1))))
        {
            return "Mixed";
        }

        return InputsOf(a.Support, b.Support) is { } support ? "Support." + support : null;
    }

    /// <summary>
    /// <see cref="SupportInputs"/> 逐字段。不比的：<see cref="SupportInputs.ObjectRegionPitch"/> 只有 P2 读（合层判定），且随填充密度变；
    /// 塔位、挪塔、塔高与出床判定的各项（<c>Tower*</c>、<see cref="SupportInputs.BedFit"/>）只有 P2 与 P7t 读，支撑避让的塔由 <see cref="StageBody.ValueReads"/> 比；
    /// <see cref="SupportInputs.MixedSlots"/> 与 <see cref="M4ConfigOutput.MixedSlots"/> 是同一份，已比。
    /// </summary>
    private static string? InputsOf(SupportInputs a, SupportInputs b)
    {
        if (!SameReasons(a.ConfigReasons, b.ConfigReasons))
        {
            return nameof(a.ConfigReasons);
        }

        if (!Items(a.MissingReadKeys, b.MissingReadKeys))
        {
            return nameof(a.MissingReadKeys);
        }

        if (!Items(a.UsedFilaments, b.UsedFilaments))
        {
            return nameof(a.UsedFilaments);
        }

        if (!Items(a.FilamentHeads, b.FilamentHeads))
        {
            return nameof(a.FilamentHeads);
        }

        if (!Items(a.UsedFilamentsAll, b.UsedFilamentsAll))
        {
            return nameof(a.UsedFilamentsAll);
        }

        if (!SameOrNull(a.EffectiveFilamentMap, b.EffectiveFilamentMap, static (x, y) => x.SameAs(y)))
        {
            return nameof(a.EffectiveFilamentMap);
        }

        if (!Lists(a.ObjectHeads, b.ObjectHeads))
        {
            return nameof(a.ObjectHeads);
        }

        if (!SameOrNull(a.ObjectPrintableHeads, b.ObjectPrintableHeads, Lists))
        {
            return nameof(a.ObjectPrintableHeads);
        }

        if (!SameOrNull(a.ObjectFilaments, b.ObjectFilaments, Lists))
        {
            return nameof(a.ObjectFilaments);
        }

        if (!SameOrNull(a.ManualMapBeforeRegroup, b.ManualMapBeforeRegroup, Items))
        {
            return nameof(a.ManualMapBeforeRegroup);
        }

        if (!Items(a.KeysDifferingAcrossParts, b.KeysDifferingAcrossParts))
        {
            return nameof(a.KeysDifferingAcrossParts);
        }

        if (!Items(a.ModifierBlockers, b.ModifierBlockers))
        {
            return nameof(a.ModifierBlockers);
        }

        if (!Items(a.SpiralMultiMaterial, b.SpiralMultiMaterial))
        {
            return nameof(a.SpiralMultiMaterial);
        }

        if (!Items(a.FeatureEvidence, b.FeatureEvidence))
        {
            return nameof(a.FeatureEvidence);
        }

        if (!Pairs(a.LayerProfiles, b.LayerProfiles, Items))
        {
            return nameof(a.LayerProfiles);
        }

        if (!Pairs(a.ProbeMinLayers, b.ProbeMinLayers, static (x, y) => x == y))
        {
            return nameof(a.ProbeMinLayers);
        }

        if (!Pairs(a.ObjectLayers, b.ObjectLayers, static (x, y) => x == y))
        {
            return nameof(a.ObjectLayers);
        }

        if (!Pairs(a.RangeHeights, b.RangeHeights, Items))
        {
            return nameof(a.RangeHeights);
        }

        if (!Lists(a.InstancePrintable, b.InstancePrintable))
        {
            return nameof(a.InstancePrintable);
        }

        if (a.ShrinkDecided != b.ShrinkDecided || a.ShrinkApplied != b.ShrinkApplied || !SameOrNull(a.ShrinkUnscaledHeightsNm, b.ShrinkUnscaledHeightsNm, Rows))
        {
            return nameof(a.ShrinkApplied);
        }

        if (a.MachineDockZoneYMinNm != b.MachineDockZoneYMinNm || a.MachineMaxAccel != b.MachineMaxAccel)
        {
            return nameof(a.MachineDockZoneYMinNm);
        }

        if (a.InstanceCount != b.InstanceCount || a.PrintableInstanceCount != b.PrintableInstanceCount)
        {
            return nameof(a.InstanceCount);
        }

        bool flags = a.HasLayerHeightProfile == b.HasLayerHeightProfile && a.HasUnusableLayerHeightProfile == b.HasUnusableLayerHeightProfile
            && a.HasInstanceWithoutPrintablePart == b.HasInstanceWithoutPrintablePart && a.HasObjectWithOnlyNegativeVolumes == b.HasObjectWithOnlyNegativeVolumes
            && a.HasModifiers == b.HasModifiers && a.HasLayerConfigRanges == b.HasLayerConfigRanges && a.HasUnusableLayerRanges == b.HasUnusableLayerRanges
            && a.HasPainting == b.HasPainting && a.HasSupportPainting == b.HasSupportPainting && a.HasFuzzyPainting == b.HasFuzzyPainting
            && a.HasSeamFeatures == b.HasSeamFeatures && a.HasSupportBlockers == b.HasSupportBlockers && a.HasSupportEnforcers == b.HasSupportEnforcers
            && a.HasUnknownPartTypes == b.HasUnknownPartTypes && a.HasPauseEvents == b.HasPauseEvents && a.HasCustomGcodeEvents == b.HasCustomGcodeEvents;
        return flags ? null : "flags";
    }

    // ------------------------------------------------------------------ P2 输出

    private static string? ChecksOf(SupportCheckResult a, SupportCheckResult b)
    {
        // 多头独立层高的网格规划（GridPlan）不逐项比：有它就当作不同（D-PERF-012 第 6 节）。
        if (a.Supported != b.Supported || a.GridPlanned != b.GridPlanned || a.GridPlan is not null || b.GridPlan is not null)
        {
            return "Checks";
        }

        return SameOrNull(a.Rafts, b.Rafts, static (x, y) => Pairs(x, y, static (p, q) =>
            p.Layers == q.Layers && p.BaseLayers == q.BaseLayers && p.InterfaceLayers == q.InterfaceLayers && p.GapNm == q.GapNm
            && p.InterfaceHeightNm == q.InterfaceHeightNm && p.ObjectLayerNm == q.ObjectLayerNm && Items(p.Tops, q.Tops))) ? null : "Checks.Rafts";
    }

    // ------------------------------------------------------------------ P0 输出

    private static string? SceneOf(PreparedScene a, PreparedScene b)
    {
        if (ReferenceEquals(a, b))
        {
            return null;
        }

        if (a.TaskOffset != b.TaskOffset || a.SunkFromBed != b.SunkFromBed || a.Parts.Count != b.Parts.Count)
        {
            return "Scene";
        }

        if (!SameObjects(a.Objects, b.Objects))
        {
            return "Scene.Objects";
        }

        if (!SameOrNull(a.PaintedEars, b.PaintedEars, static (x, y) => Pairs(x, y, Items)))
        {
            return "Scene.PaintedEars";
        }

        if (!SameOrNull(a.Copies?.Sources, b.Copies?.Sources, static (x, y) => Pairs(x, y, static (p, q) => p == q)))
        {
            return "Scene.Copies";
        }

        for (int k = 0; k < a.Parts.Count; k++)
        {
            if (!SamePrepared(a.Parts[k], b.Parts[k]))
            {
                return "Scene.Parts";
            }
        }

        // 源零件：只有 3MF 场景给出；没有时不能确认 MultiBodyObject（按源网格求）相同，当作不同。
        // PaintSources、OtherPaintSources 的零件都在 PartSources 之中（同一批引用），只比键；MultiBodyObject 由源零件的网格求出，不另比。
        if (a.PartSources is null || b.PartSources is null || !Pairs(a.PartSources, b.PartSources, SameSource))
        {
            return "Scene.PartSources";
        }

        return SameSubset(a.PaintSources, b.PaintSources, a.PartSources, b.PartSources) && SameSubset(a.OtherPaintSources, b.OtherPaintSources, a.PartSources, b.PartSources)
            ? null : "Scene.PaintSources";
    }

    private static bool SamePrepared(PreparedPart a, PreparedPart b) =>
        a.ObjectIndex == b.ObjectIndex && a.InstanceIndex == b.InstanceIndex && a.PartIndex == b.PartIndex && a.ObjectName == b.ObjectName && a.PartName == b.PartName
        && a.Kind == b.Kind && a.InstancePrintable == b.InstancePrintable && a.Filament == b.Filament && SameNormalized(a.Mesh, b.Mesh);

    // CoplanarEdges 由其余字段求出（用到时才求），不比。
    private static bool SameNormalized(NormalizedMesh a, NormalizedMesh b) =>
        ReferenceEquals(a, b)
        || (Array(a.Vertices, b.Vertices) && Array(a.Triangles, b.Triangles) && Array(a.Ordinals, b.Ordinals) && Array(a.Component, b.Component) && Array(a.Components, b.Components)
            && Array(a.EdgeKinds, b.EdgeKinds) && Array(a.VertexOrigins, b.VertexOrigins) && a.Report == b.Report && SameOrNull(a.Frame, b.Frame, SameFrame));

    private static bool SameFrame(CentredSliceFrame a, CentredSliceFrame b) =>
        a.ShiftX == b.ShiftX && a.ShiftY == b.ShiftY && a.ZBaseNm == b.ZBaseNm && a.SizeX == b.SizeX && a.SizeY == b.SizeY
        && Bits(a.X, b.X) && Bits(a.Y, b.Y) && Bits(a.Z, b.Z) && Array(a.Ids, b.Ids);

    private static bool SameObjects(ObjectTable a, ObjectTable b)
    {
        if (a.Translation != b.Translation || a.Objects.Length != b.Objects.Length || !SameOrNull(a.Labels, b.Labels, static (x, y) => x.SameAs(y)))
        {
            return false;
        }

        for (int o = 0; o < a.Objects.Length; o++)
        {
            ObjectInfo x = a.Objects[o], y = b.Objects[o];
            if (x.Index != y.Index || x.Name != y.Name || x.Instances.Length != y.Instances.Length)
            {
                return false;
            }

            for (int i = 0; i < x.Instances.Length; i++)
            {
                if (!SameInstance(x.Instances[i], y.Instances[i]))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool SameInstance(ObjectInstanceInfo a, ObjectInstanceInfo b) =>
        a.Instance == b.Instance && a.Printable == b.Printable && a.HeightNm == b.HeightNm && a.BelowBedNm == b.BelowBedNm && a.PlanHeightNm == b.PlanHeightNm
        && a.Bounds.Min == b.Bounds.Min && a.Bounds.Max == b.Bounds.Max && a.ConvexHull.SequenceEqual(b.ConvexHull)
        && Bits(a.ModelRotation, b.ModelRotation) && Bits(a.OriginalCenterMm, b.OriginalCenterMm);

    private static bool SameSource((Part Part, Instance Instance) a, (Part Part, Instance Instance) b) => a.Instance == b.Instance && SamePart(a.Part, b.Part);

    private static bool SamePart(Part a, Part b) =>
        ReferenceEquals(a, b)
        || (a.Id == b.Id && a.Name == b.Name && a.Kind == b.Kind && a.KindText == b.KindText && a.SurfaceEmboss == b.SurfaceEmboss
            && Bits(a.SurfaceEmbossDepthMm, b.SurfaceEmbossDepthMm) && Items(a.Settings, b.Settings) && a.ComponentChain().AsSpan().SequenceEqual(b.ComponentChain())
            && a.Subset.SameAs(b.Subset) && SameMesh(a.Mesh, b.Mesh) && SameOrNull(a.Emboss, b.Emboss, SameEmboss));

    private static bool SameEmboss(EmbossPassthrough a, EmbossPassthrough b)
    {
        if (!a.Elements.AsSpan().SequenceEqual(b.Elements.AsSpan()) || a.Files.Length != b.Files.Length)
        {
            return false;
        }

        for (int k = 0; k < a.Files.Length; k++)
        {
            if (a.Files[k].Path != b.Files[k].Path || !a.Files[k].Bytes.AsSpan().SequenceEqual(b.Files[k].Bytes.AsSpan()))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameMesh(MeshSource a, MeshSource b) =>
        ReferenceEquals(a, b)
        || (a.NmPerUnit == b.NmPerUnit && a.TranslationInMm == b.TranslationInMm && a.Precision == b.Precision && a.PartPath == b.PartPath && a.ObjectId == b.ObjectId
            && Array(a.Triangles, b.Triangles) && Bits(a.Coordinates, b.Coordinates) && SameOrNull(a.PaintColor, b.PaintColor, Items)
            && SameOrNull(a.OtherPaint, b.OtherPaint, SamePaint) && SameOrNull(a.PrusaPaint, b.PrusaPaint, SamePaint));

    private static bool SamePaint(SortedDictionary<string, string?[]> a, SortedDictionary<string, string?[]> b) => Pairs(a, b, Items);

    // 两份子集的键相同，且各自的值就是全集里的那一对引用（全集已逐项比过）。
    private static bool SameSubset<TKey>(IReadOnlyDictionary<TKey, (Part Part, Instance Instance)>? a, IReadOnlyDictionary<TKey, (Part Part, Instance Instance)>? b,
        IReadOnlyDictionary<TKey, (Part Part, Instance Instance)> allA, IReadOnlyDictionary<TKey, (Part Part, Instance Instance)> allB)
        where TKey : notnull
    {
        static bool Within(IReadOnlyDictionary<TKey, (Part Part, Instance Instance)> part, IReadOnlyDictionary<TKey, (Part Part, Instance Instance)> all)
        {
            foreach (KeyValuePair<TKey, (Part Part, Instance Instance)> kv in part)
            {
                if (!all.TryGetValue(kv.Key, out (Part Part, Instance Instance) v) || !SameSource(v, kv.Value))
                {
                    return false;
                }
            }

            return true;
        }

        return SameOrNull(a, b, static (x, y) => Pairs(x, y, static (_, _) => true)) && (a is null || Within(a, allA)) && (b is null || Within(b, allB));
    }

    // ------------------------------------------------------------------ 零件耗材

    /// <summary>
    /// 零件耗材按 P0 的（物体，零件）逐个求值比较：实现只读场景里零件与物体的 <c>extruder</c>。不打印的零件也比：自动 brim 的材料系数
    /// 取物体里最后一个匹配的零件，负体积与修饰体在内。求值抛出时当作不同。
    /// </summary>
    private static string? FilamentsOf(SliceBase a, SliceBase b)
    {
        try
        {
            foreach (PreparedPart p in a.Scene.Parts)
            {
                if (a.Config.PartFilaments.UsesDefault(p.ObjectIndex, p.PartIndex) != b.Config.PartFilaments.UsesDefault(p.ObjectIndex, p.PartIndex)
                    || a.Config.PartFilaments.FilamentOf(p.ObjectIndex, p.PartIndex) != b.Config.PartFilaments.FilamentOf(p.ObjectIndex, p.PartIndex))
                {
                    return "PartFilaments";
                }
            }

            return null;
        }
        catch (PipelineFailureException)
        {
            return "PartFilaments";
        }
    }

    // ------------------------------------------------------------------ 小工具

    internal static bool SameOrNull<T>(T? a, T? b, Func<T, T, bool> same)
        where T : class => ReferenceEquals(a, b) || (a is not null && b is not null && same(a, b));

    /// <summary>逐项相等，次序相同。元素为双精度时用 <see cref="Bits(double, double)"/>。</summary>
    internal static bool Items<T>(IReadOnlyList<T> a, IReadOnlyList<T> b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a.Count != b.Count)
        {
            return false;
        }

        for (int k = 0; k < a.Count; k++)
        {
            if (!EqualityComparer<T>.Default.Equals(a[k], b[k]))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool Lists<T>(IReadOnlyList<IReadOnlyList<T>> a, IReadOnlyList<IReadOnlyList<T>> b) => Each(a, b, Items);

    private static bool Rows(long?[][] a, long?[][] b) => Each(a, b, Items);

    internal static bool Each<T>(IReadOnlyList<T> a, IReadOnlyList<T> b, Func<T, T, bool> same)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (int k = 0; k < a.Count; k++)
        {
            if (!same(a[k], b[k]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>键相同、各值相同；不看枚举次序。</summary>
    internal static bool Pairs<TKey, T>(IReadOnlyDictionary<TKey, T> a, IReadOnlyDictionary<TKey, T> b, Func<T, T, bool> same)
        where TKey : notnull
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        foreach (KeyValuePair<TKey, T> kv in a)
        {
            if (!b.TryGetValue(kv.Key, out T? other) || !same(kv.Value, other))
            {
                return false;
            }
        }

        return true;
    }

    internal static bool SameReasons(IReadOnlyList<SupportReason> a, IReadOnlyList<SupportReason> b) =>
        Each(a, b, static (x, y) => x.Category == y.Category && x.Key == y.Key && x.Value == y.Value && x.Text.Code == y.Text.Code && x.Text.Text == y.Text.Text);

    private static bool Array<T>(T[] a, T[] b)
        where T : IEquatable<T>? => ReferenceEquals(a, b) || a.AsSpan().SequenceEqual(b);

    private static bool Array(MeshEdgeKind[] a, MeshEdgeKind[] b) => ReferenceEquals(a, b) || MemoryMarshal.AsBytes(a.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(b.AsSpan()));

    // 浮点按位比较：+0 与 −0、不同的 NaN 都算不同，输出可能随之不同。
    internal static bool Bits(double a, double b) => BitConverter.DoubleToInt64Bits(a) == BitConverter.DoubleToInt64Bits(b);

    private static bool Bits((double, double)? a, (double, double)? b) =>
        a is { } x ? b is { } y && Bits(x.Item1, y.Item1) && Bits(x.Item2, y.Item2) : b is null;

    private static bool Bits(double[] a, double[] b) => ReferenceEquals(a, b) || MemoryMarshal.AsBytes(a.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(b.AsSpan()));

    private static bool Bits(float[] a, float[] b) => ReferenceEquals(a, b) || MemoryMarshal.AsBytes(a.AsSpan()).SequenceEqual(MemoryMarshal.AsBytes(b.AsSpan()));
}
