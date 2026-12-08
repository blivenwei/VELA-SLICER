using System;
using System.Collections.Generic;
using SlicerNet.Core.Mixed;
using SlicerNet.Core.Model;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Slicing;

public readonly record struct RangeLayerHeight(long LoNm, long HiNm, long HeightNm);

/// <summary>
/// 物体的层高曲线与层序列。曲线为 (z, h) 点列，按 z₀, h₀, z₁, h₁ … 平铺存放，z 为物体坐标（nm）。
/// 〔照 Lix Slicing.cpp <c>layer_height_profile_from_ranges</c>、<c>generate_object_layers</c>〕
/// </summary>
public static class ObjectLayering
{
    public const long EpsilonNm = 100;

    /// <summary>原版的 <c>MIN_LAYER_HEIGHT</c>（0.01 mm）：<c>min_layer_height</c> 的下限，也是范围层高与曲线层高的下限。</summary>
    public const long MinLayerNm = 10_000;

    /// <summary>原版 <c>min_layer_height</c> 键为 0 时的取值（<c>MIN_LAYER_HEIGHT_DEFAULT</c> = 0.07 mm）。</summary>
    public const long MinLayerDefaultNm = 70_000;

    /// <summary>存下的曲线末点 z 与物体高度之差的容许值（原版 1×10⁻³ mm，超过即丢弃曲线）。</summary>
    public const long ProfileTopToleranceNm = 1_000;

    /// <summary>
    /// 由高度范围求曲线：首层段 [0, H₀) 层高 H₀；范围按 (lo, hi) 升序（调用方已去重），hi 截到物体高度、lo 不低于上一段的 hi，lo + ε &lt; hi 才成段；段间空隙与顶部补物体层高 H。
    /// 追加点时按原版压缩（与上一点 z、h 都相同不加；同一 h 第三次连续出现时只改上一点的 z；相差小于 ε 即算相同）。
    /// </summary>
    /// <paramref name="firstFixed"/> 为假（有筏，原版 <c>first_object_layer_height_fixed()</c> 为假）时不插首层段，曲线从第一个范围起。
    public static long[] ProfileFromRanges(long firstLayerNm, long layerNm, long objectHeightNm, IReadOnlyList<RangeLayerHeight> sortedRanges, bool firstFixed = true)
    {
        ArgumentNullException.ThrowIfNull(sortedRanges);
        var segments = firstFixed ? new List<RangeLayerHeight> { new(0, firstLayerNm, firstLayerNm) } : [];
        foreach (RangeLayerHeight r in sortedRanges)
        {
            long lo = segments.Count == 0 ? r.LoNm : Math.Max(r.LoNm, segments[^1].HiNm);
            long hi = Math.Min(r.HiNm, objectHeightNm);
            if (lo + EpsilonNm < hi)
            {
                segments.Add(new RangeLayerHeight(lo, hi, r.HeightNm));
            }
        }

        var profile = new List<long>();
        foreach (RangeLayerHeight s in segments)
        {
            long z = LastZ(profile);
            if (s.LoNm > z + EpsilonNm)
            {
                Append(profile, z, layerNm);
                Append(profile, s.LoNm, layerNm);
            }

            Append(profile, s.LoNm, s.HeightNm);
            Append(profile, s.HiNm, s.HeightNm);
        }

        long top = LastZ(profile);
        if (top < objectHeightNm)
        {
            Append(profile, top, layerNm);
            Append(profile, objectHeightNm, layerNm);
        }

        return [.. profile];
    }

    /// <summary>
    /// 由曲线求层顶序列：首层 [0, H₀]；其后在探测高度 z_p = 层底 + h_min/2 处取层高（z_p 所在点对有后继点时线性插值，精确有理数一次取整），层中高度 ≥ Z_top 时停。首层存在条件同统一层高。
    /// h_min 为物体的 <c>min_layer_height</c>（<paramref name="minLayerNm"/>，见 <c>RegionConfigTable.ProbeMinLayers</c>）。
    /// </summary>
    /// <paramref name="firstFixed"/> 为假（有筏，原版首层不固定）时没有固定首层：从 0 起，第一层的层高同样按曲线求。
    public static LayerGrid Generate(long firstLayerNm, ReadOnlySpan<long> profile, long zTopNm, long minLayerNm = MinLayerNm, bool firstFixed = true)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minLayerNm);
        if (firstLayerNm <= 0)
        {
            throw SlicingException.Of("E-SLC-INPUT.layer_height");
        }

        if (profile.Length < 2 || (profile.Length & 1) != 0)
        {
            throw new ArgumentException("a layer height profile has (z, h) pairs", nameof(profile));
        }

        var tops = new List<long>();
        long printZ = 0;
        if (firstFixed)
        {
            if (Mid(0, firstLayerNm) >= zTopNm)
            {
                return LayerGrid.FromTops([]);
            }

            tops.Add(firstLayerNm);
            printZ = firstLayerNm;
        }

        int idx = 0;
        // 探测高度按两倍存放（2·z_p = 2·层底 + h_min），h_min 为奇数 nm 时也精确；Int128 防倍增溢出。
        Int128 probe2 = ((Int128)printZ * 2) + minLayerNm;
        while (probe2 < (Int128)zTopNm * 2)
        {
            int next = idx + 2;
            while (next < profile.Length && probe2 >= (Int128)profile[next] * 2)
            {
                idx = next;
                next += 2;
            }

            long z1 = profile[idx], h1 = profile[idx + 1];
            long height = h1;
            if (next < profile.Length)
            {
                long z2 = profile[next], h2 = profile[next + 1];
                height = (long)Rounding.HalfUp(((Int128)h1 * 2 * (z2 - z1)) + ((Int128)(h2 - h1) * (probe2 - ((Int128)z1 * 2))), (Int128)2 * (z2 - z1));
            }

            if (height <= 0)
            {
                throw SlicingException.Of("E-SLC-INPUT.profile_height");
            }

            if (Rounding.HalfUp((Int128)printZ + printZ + height, 2) >= zTopNm) // 层中高度；Int128 防 printZ + height 溢出
            {
                break;
            }

            printZ += height;
            tops.Add(printZ);
            probe2 = ((Int128)printZ * 2) + minLayerNm;
        }

        return LayerGrid.FromTops([.. tops]);
    }

    /// <summary>
    /// 混色层高改写的曲线：照原版在 double（mm）里由改写后的范围求，步骤与浮点次序同 <c>layer_height_profile_from_ranges</c>；追加点按 <c>is_approx</c>（差 &lt; ε）压缩。
    /// 收缩补偿 Z 取 1（本库层高路径不做 Z 收缩）。只用于混色改写的物体；其余路径仍为 <see cref="ProfileFromRanges"/> 的整数精确求法。
    /// </summary>
    /// <paramref name="firstFixed"/> 为假（有筏）时不插首层段，同 <see cref="ProfileFromRanges"/>。
    internal static double[] ProfileFromRangesMm(long firstLayerNm, long layerNm, long objectHeightNm, IReadOnlyList<(double Lo, double Hi, double Height)> sortedRanges, bool firstFixed = true)
    {
        ArgumentNullException.ThrowIfNull(sortedRanges);
        const double Eps = 1e-4;
        double first = firstLayerNm / 1e6, layer = layerNm / 1e6, height = objectHeightNm / 1e6;

        // 1) 首层段，再逐个范围裁成不重叠的段。
        var segments = new List<(double Lo, double Hi, double Height)>(sortedRanges.Count + 1);
        if (firstFixed)
        {
            segments.Add((0.0, first, first));
        }

        foreach ((double rLo, double rHi, double rHeight) in sortedRanges)
        {
            double lo = rLo;
            double hi = Math.Min(rHi, height);
            if (segments.Count > 0)
            {
                lo = Math.Max(lo, segments[^1].Hi);
            }

            if (lo + Eps < hi)
            {
                segments.Add((lo, hi, rHeight));
            }
        }

        // 2) 段转曲线，空隙与顶部补物体层高。
        var profile = new List<double>();
        foreach ((double lo, double hi, double h) in segments)
        {
            double z = profile.Count == 0 ? 0.0 : profile[^2];
            if (lo > z + Eps)
            {
                AppendMm(profile, z, layer);
                AppendMm(profile, lo, layer);
            }

            AppendMm(profile, lo, h);
            AppendMm(profile, hi, h);
        }

        double top = profile.Count == 0 ? 0.0 : profile[^2];
        if (top < height)
        {
            AppendMm(profile, top, layer);
            AppendMm(profile, height, layer);
        }

        return [.. profile];
    }

    // lh_append；is_approx：|a − b| < ε。
    private static void AppendMm(List<double> profile, double z, double h)
    {
        const double Eps = 1e-4;
        if (profile.Count > 0 && Math.Abs(profile[^1] - h) < Eps)
        {
            if (Math.Abs(profile[^2] - z) < Eps)
            {
                return;
            }

            if (profile.Count >= 4 && Math.Abs(profile[^3] - h) < Eps)
            {
                profile[^2] = z;
                return;
            }
        }

        profile.Add(z);
        profile.Add(h);
    }

    /// <summary>
    /// 混色层高改写的层：照原版 <c>generate_object_layers</c> 在 double 里累加 print_z、在曲线上线性插值（<c>lerp</c> = (1 − t)·h₁ + t·h₂），
    /// 探测高度落在曲线分界上时取哪一侧由末位误差决定，同原版。
    /// 求完把各层顶四舍五入到 nm（远离 0；相邻层共用分界，所以上下沿同此）。首层的存在条件同 <see cref="Generate"/>；
    /// 不做 <c>precise_z_height</c> 调整（本库此键另行处理，同 <see cref="Generate"/>）。只用于混色改写的物体。
    /// </summary>
    /// <paramref name="firstFixed"/> 为假（有筏）时没有固定首层：从 0 起，第一层的层高同样按曲线求。
    internal static LayerGrid GenerateMm(long firstLayerNm, double[] profile, long zTopNm, long minLayerNm, bool firstFixed = true)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(minLayerNm);
        if (firstLayerNm <= 0)
        {
            throw SlicingException.Of("E-SLC-INPUT.layer_height");
        }

        if (profile.Length < 2 || (profile.Length & 1) != 0)
        {
            throw new ArgumentException("a layer height profile has (z, h) pairs", nameof(profile));
        }

        if (firstFixed && Mid(0, firstLayerNm) >= zTopNm)
        {
            return LayerGrid.FromTops([]);
        }

        double zTop = zTopNm / 1e6, minLayer = minLayerNm / 1e6;
        var tops = new List<long>();
        double printZ = 0;
        if (firstFixed)
        {
            printZ = firstLayerNm / 1e6;
            tops.Add(firstLayerNm);
        }

        int idx = 0;
        double sliceZ = printZ + (0.5 * minLayer);
        while (sliceZ < zTop)
        {
            double height = minLayer;
            if (idx < profile.Length)
            {
                int next = idx + 2;
                for (; ; )
                {
                    if (next >= profile.Length || sliceZ < profile[next])
                    {
                        break;
                    }

                    idx = next;
                    next += 2;
                }

                double z1 = profile[idx];
                double h1 = profile[idx + 1];
                height = h1;
                if (next < profile.Length)
                {
                    double z2 = profile[next];
                    double h2 = profile[next + 1];
                    double t = (sliceZ - z1) / (z2 - z1);
                    height = ((1.0 - t) * h1) + (t * h2);
                }
            }

            if (height <= 0)
            {
                throw SlicingException.Of("E-SLC-INPUT.profile_height");
            }

            sliceZ = printZ + (0.5 * height);
            if (sliceZ >= zTop)
            {
                break;
            }

            printZ += height;
            sliceZ = printZ + (0.5 * minLayer);
            tops.Add((long)CText.RoundHalfAway(printZ * 1e6));
        }

        return LayerGrid.FromTops([.. tops]);
    }

    /// <summary>层集合是否与统一层高（H₀、H）的结果逐层相同。</summary>
    public static bool IsUniform(LayerGrid grid, long firstLayerNm, long layerNm, long zTopNm)
    {
        ArgumentNullException.ThrowIfNull(grid);
        return grid.Tops.SequenceEqual(LayerGrid.Uniform(firstLayerNm, layerNm, zTopNm).Tops);
    }

    private static long LastZ(List<long> profile) => profile.Count == 0 ? 0 : profile[^2];

    private static void Append(List<long> profile, long z, long h)
    {
        if (profile.Count > 0 && Approx(profile[^1], h))
        {
            if (Approx(profile[^2], z))
            {
                return;
            }

            if (profile.Count >= 4 && Approx(profile[^3], h))
            {
                profile[^2] = z;
                return;
            }
        }

        profile.Add(z);
        profile.Add(h);
    }

    private static bool Approx(long a, long b) => Math.Abs(a - b) < EpsilonNm;

    private static long Mid(long bottom, long top) => (long)Rounding.HalfUp((Int128)bottom + top, 2);
}

/// <summary>
/// 按物体的层高曲线或高度范围改层高：有可用层高曲线或改层高范围的物体按 <see cref="ObjectLayering"/> 求层，其余为统一层高。<paramref name="objectLayerByObject"/> 中的物体以 H_o 代替工艺层高
/// <paramref name="layerNm"/>。
/// 同一实例的各组共用实例的 Z_top，所以层集合相同。纯函数。
/// 抖动 Z 步长：<paramref name="ditherStepNm"/> &gt; 0 时每个物体都按 [0, Z_top] 一段、层高为步长的范围重求曲线，存下的曲线与范围层高都不用。
/// 混色层高改写：<paramref name="mixedLayers"/> 给出实例所在 PrintObject 组改写后的范围时，由它重求曲线（存下的不用；范围已含物体自己的范围）〔Lix PrintObject.cpp〕；层表按实例所在组求，曲线与层在 double 里求。
/// </summary>
public sealed class ObjectLayerHeights(long firstLayerNm, long layerNm, IReadOnlyDictionary<int, RangeLayerHeight[]> rangesByObject,
    IReadOnlyDictionary<int, long[]>? profilesByObject = null, IReadOnlyDictionary<int, long>? minLayerByObject = null,
    IReadOnlyDictionary<int, long>? objectLayerByObject = null, long ditherStepNm = 0, MixedLayerHeights? mixedLayers = null) : ILayerHeightPolicy
{
    private readonly IReadOnlyDictionary<int, long[]> _profiles = profilesByObject ?? new Dictionary<int, long[]>();
    private readonly IReadOnlyDictionary<int, long> _minLayers = minLayerByObject ?? new Dictionary<int, long>();
    private readonly IReadOnlyDictionary<int, long> _objectLayers = objectLayerByObject ?? new Dictionary<int, long>();

    /// <summary>物体层高 H_o：登记了的取它，否则为工艺层高。</summary>
    public long LayerOf(int objectIndex) => _objectLayers.TryGetValue(objectIndex, out long h) ? h : layerNm;

    public LayerGrid Plan(RegionGroupKey key, ToolId tool, long zTopNm) => PlanObject(key.ObjectIndex.Value, zTopNm, key.Instance.Value);

    /// <summary>
    /// 物体（按物体序号）在 <paramref name="zTopNm"/> 下的层集合：按曲线求出的层与统一层高不同时用它，否则为统一层高。
    /// <paramref name="instanceIndex"/> 只在混色层高改写时起作用（按实例所在 PrintObject 组求，为负时取首个组，见 <see cref="MixedLayerHeights.GroupOf"/>）。
    /// </summary>
    public LayerGrid PlanObject(int objectIndex, long zTopNm, int instanceIndex = -1) => CustomGrid(objectIndex, zTopNm, instanceIndex) ?? LayerGrid.Uniform(firstLayerNm, LayerOf(objectIndex), zTopNm);

    /// <summary>
    /// 有筏的物体按曲线求层：物体层从 0 起，首层不固定、层高同样按曲线（原版有筏时 <c>first_object_layer_height_fixed()</c> 为假）；曲线见 <see cref="RaftProfile"/>。
    /// 物体没有高度范围、层高曲线、混色改写也没有起作用的抖动步长时为 null（统一层高）。混色改写的物体由改写后的范围在 double 里求，按 <paramref name="instanceIndex"/> 所在组求（为负取首个组）。
    /// </summary>
    public LayerGrid? PlanRaft(int objectIndex, long zTopNm, int instanceIndex = -1)
    {
        RangeLayerHeight[]? dither = DitherRanges(objectIndex, zTopNm);
        if (dither is { Length: 0 })
        {
            return null;
        }

        if (dither is not null)
        {
            return DitherGrid(objectIndex, zTopNm, raft: true); // 无首层段，层高恒为步长；收尾同无筏的双精度判定
        }

        long minLayer = _minLayers.TryGetValue(objectIndex, out long m) ? m : ObjectLayering.MinLayerNm;
        if (MixedRanges(objectIndex, zTopNm, instanceIndex) is { } mixedRanges)
        {
            long h = LayerOf(objectIndex);
            return ObjectLayering.GenerateMm(h, ObjectLayering.ProfileFromRangesMm(h, h, zTopNm, mixedRanges, firstFixed: false), zTopNm, minLayer, firstFixed: false);
        }

        if (!HasCustomLayering(objectIndex))
        {
            return null;
        }

        return ObjectLayering.Generate(LayerOf(objectIndex), RaftProfile(objectIndex, zTopNm, instanceIndex), zTopNm, minLayer, firstFixed: false);
    }

    public bool IsRaftCustom(int objectIndex, long zTopNm, int instanceIndex = -1) =>
        PlanRaft(objectIndex, zTopNm, instanceIndex) is LayerGrid g && !ObjectLayering.IsUniform(g, LayerOf(objectIndex), LayerOf(objectIndex), zTopNm);

    /// <summary>
    /// 有筏的物体的层高曲线（同 <see cref="Profile"/> 的取用次序：抖动范围优先，其次存下的可用曲线，否则由高度范围求），首层不固定、不插首层段。
    /// 塔在用时多物体的曲线比较（<c>TOWER_LAYERING_REFUSED</c>）对有筏的物体用它，同原版按切片参数求的曲线比较〔Lix Print.cpp〕。
    /// </summary>
    public long[] RaftProfile(int objectIndex, long zTopNm, int instanceIndex = -1)
    {
        long h = LayerOf(objectIndex);
        return DitherRanges(objectIndex, zTopNm) is RangeLayerHeight[] dither
            ? ObjectLayering.ProfileFromRanges(h, h, zTopNm, dither, firstFixed: false)
            : MixedRanges(objectIndex, zTopNm, instanceIndex) is { } mixedRanges
            ? RoundNm(ObjectLayering.ProfileFromRangesMm(h, h, zTopNm, mixedRanges, firstFixed: false))
            : StoredProfile(objectIndex, zTopNm)
                ?? ObjectLayering.ProfileFromRanges(h, h, zTopNm, rangesByObject.TryGetValue(objectIndex, out RangeLayerHeight[]? ranges) ? ranges : [], firstFixed: false);
    }

    /// <summary>物体有高度范围或层高曲线（原版 <c>has_custom_layering</c>；范围层高是否等于物体层高、曲线是否可用都不论；抖动步长不算，同原版）。</summary>
    public bool HasCustomLayering(int objectIndex) => rangesByObject.ContainsKey(objectIndex) || _profiles.ContainsKey(objectIndex);

    public bool IsCustom(int objectIndex, long zTopNm, int instanceIndex = -1) => CustomGrid(objectIndex, zTopNm, instanceIndex) is not null;

    private LayerGrid? CustomGrid(int objectIndex, long zTopNm, int instanceIndex)
    {
        if (DitherRanges(objectIndex, zTopNm) is RangeLayerHeight[] ditherRanges)
        {
            if (ditherRanges.Length == 0)
            {
                return null; // 步长等于物体层高：原版由空范围求出统一曲线，层高恒定，双精度判定与统一层高相同（存下的曲线也不用）
            }

            LayerGrid dither = DitherGrid(objectIndex, zTopNm);
            return ObjectLayering.IsUniform(dither, firstLayerNm, LayerOf(objectIndex), zTopNm) ? null : dither;
        }

        if (MixedRanges(objectIndex, zTopNm, instanceIndex) is { } mixedRanges)
        {
            // 照原版在 double 里求曲线与层，层顶求完再四舍五入到 nm。
            long minLayerMixed = _minLayers.TryGetValue(objectIndex, out long mm) ? mm : ObjectLayering.MinLayerNm;
            LayerGrid mixedGrid = ObjectLayering.GenerateMm(firstLayerNm, ObjectLayering.ProfileFromRangesMm(firstLayerNm, LayerOf(objectIndex), zTopNm, mixedRanges), zTopNm, minLayerMixed);
            return ObjectLayering.IsUniform(mixedGrid, firstLayerNm, LayerOf(objectIndex), zTopNm) ? null : mixedGrid;
        }

        if (DitherRanges(objectIndex, zTopNm) is null
            && StoredProfile(objectIndex, zTopNm) is null
            && (!rangesByObject.TryGetValue(objectIndex, out RangeLayerHeight[]? ranges) || !HasCustomHeight(ranges, LayerOf(objectIndex))))
        {
            return null;
        }

        long minLayer = _minLayers.TryGetValue(objectIndex, out long m) ? m : ObjectLayering.MinLayerNm;
        LayerGrid grid = ObjectLayering.Generate(firstLayerNm, Profile(objectIndex, zTopNm), zTopNm, minLayer);
        return ObjectLayering.IsUniform(grid, firstLayerNm, LayerOf(objectIndex), zTopNm) ? null : grid;
    }

    /// <summary>
    /// 物体的层高曲线：存下的曲线可用时用它，否则由高度范围求（没有范围时由空范围求，同原版）〔Lix PrintObject.cpp <c>update_layer_height_profile</c>〕。
    /// 混色改写的物体按实例所在组（<paramref name="instanceIndex"/>）在 double 里求，各点四舍五入到 nm。
    /// </summary>
    public long[] Profile(int objectIndex, long zTopNm, int instanceIndex = -1) => DitherRanges(objectIndex, zTopNm) is RangeLayerHeight[] dither
        ? ObjectLayering.ProfileFromRanges(firstLayerNm, LayerOf(objectIndex), zTopNm, dither)
        : MixedRanges(objectIndex, zTopNm, instanceIndex) is { } mixedRanges
        ? RoundNm(ObjectLayering.ProfileFromRangesMm(firstLayerNm, LayerOf(objectIndex), zTopNm, mixedRanges))
        : StoredProfile(objectIndex, zTopNm)
            ?? ObjectLayering.ProfileFromRanges(firstLayerNm, LayerOf(objectIndex), zTopNm, rangesByObject.TryGetValue(objectIndex, out RangeLayerHeight[]? ranges) ? ranges : []);

    /// <summary>
    /// 按抖动步长求层（曲线为首层段之后层高恒为步长 s）：照原版 <c>generate_object_layers</c> 的双精度累加判定，同 <see cref="LayerGrid.Uniform"/>：
    /// z = H₀，逐层先判 z + h_min/2 ≥ Ẑ、再判 z + s/2 ≥ Ẑ 即止，否则成层、z += s；层顶取精确值 H₀ + k·s。
    /// 不按 <see cref="ObjectLayering.Generate"/> 的整数精确判定，是为免末层差（层中恰等于物体高很常见，如 10 mm 高、步长 0.1）。
    /// </summary>
    /// <param name="raft">有筏：首层不固定、没有首层段，H₀ 取步长。</param>
    private LayerGrid DitherGrid(int objectIndex, long zTopNm, bool raft = false)
    {
        // 原版追加曲线点时与上一点层高相差小于 ε 即算相同（is_approx），步长与首层层高相差小于 ε 时并入首层段，层高恒为 H₀。
        long first = raft ? ditherStepNm : firstLayerNm;
        long step = Math.Abs(ditherStepNm - first) < ObjectLayering.EpsilonNm ? first : ditherStepNm;
        LayerGrid uniform = LayerGrid.Uniform(first, step, zTopNm);
        long minLayer = _minLayers.TryGetValue(objectIndex, out long m) ? m : ObjectLayering.MinLayerNm;
        if (raft && 0.5 * (minLayer / 1e6) >= (float)(zTopNm / 1e6))
        {
            return LayerGrid.FromTops([]); // 无固定首层：第一层之前同样先判 0 + h_min/2 ≥ Ẑ（Generate 的 firstFixed = false 一支）
        }

        if (minLayer <= step || uniform.Tops.Length <= 1)
        {
            return uniform; // h_min ≤ s 时先一个判定不会更早停
        }

        double zTop = (float)(zTopNm / 1e6);
        double printZ = first / 1e6, s = step / 1e6, hMin = minLayer / 1e6;
        int count = 1;
        while (count < uniform.Tops.Length && printZ + (0.5 * hMin) < zTop)
        {
            count++;
            printZ += s;
        }

        return LayerGrid.FromTops(uniform.Tops[..count]);
    }

    /// <summary>
    /// 抖动范围（原版 <c>layer_ranges_with_dithering</c>，混色范围为 [0, 物体高度]）：各分界之间的段中点都落在混色范围里，层高都取步长，相邻同高的段并成一段，
    /// 所以为 [0, Z_top] 一段；步长与物体层高相差不超过 ε 时一段也不留（空范围，曲线为统一层高）。不起作用（步长为 0、物体高度不超过 ε）时为 null。
    /// </summary>
    private RangeLayerHeight[]? DitherRanges(int objectIndex, long zTopNm) =>
        ditherStepNm <= 0 || zTopNm <= ObjectLayering.EpsilonNm ? null
        : Math.Abs(ditherStepNm - LayerOf(objectIndex)) <= ObjectLayering.EpsilonNm ? []
        : [new RangeLayerHeight(0, zTopNm, ditherStepNm)];

    /// <summary>
    /// 混色层高改写后的范围（<see cref="MixedLayerHeights.Ranges"/>）：高度加权或只限涂色区的抖动步长、物体有虚拟状态的涂色面片时给出；
    /// 否则为 null（照旧用存下的曲线或物体自己的范围）。与整物体抖动（<see cref="DitherRanges"/>）互斥：后者只在非高度加权、不只限涂色区时起作用。
    /// </summary>
    private IReadOnlyList<(double Lo, double Hi, double Height)>? MixedRanges(int objectIndex, long zTopNm, int instanceIndex) =>
        mixedLayers is null || zTopNm <= ObjectLayering.EpsilonNm ? null
        : mixedLayers.Ranges(objectIndex, instanceIndex, zTopNm, rangesByObject.TryGetValue(objectIndex, out RangeLayerHeight[]? ranges) ? ranges : [], LayerOf(objectIndex));

    public int MixedGroupOf(int objectIndex, int instanceIndex) => mixedLayers is null ? -1 : mixedLayers.GroupOf(objectIndex, instanceIndex);

    private static long[] RoundNm(double[] profile)
    {
        var output = new long[profile.Length];
        for (int i = 0; i < profile.Length; i++)
        {
            output[i] = (long)CText.RoundHalfAway(profile[i] * 1e6);
        }

        return output;
    }

    /// <summary>物体的层高由混色改写（有筏时照原版首层不固定）。</summary>
    public bool HasMixedLayering(int objectIndex) => mixedLayers is not null && mixedLayers.Applies(objectIndex);

    private long[]? StoredProfile(int objectIndex, long zTopNm) =>
        _profiles.TryGetValue(objectIndex, out long[]? p) && p.Length >= 2 && Math.Abs(p[^2] - zTopNm) <= ObjectLayering.ProfileTopToleranceNm ? p : null;

    /// <summary>是否有范围的层高不等于物体层高（全等时走统一层高，结果与改前相同）。</summary>
    public static bool HasCustomHeight(IReadOnlyList<RangeLayerHeight> ranges, long layerNm)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        foreach (RangeLayerHeight r in ranges)
        {
            if (Math.Abs(r.HeightNm - layerNm) >= ObjectLayering.EpsilonNm)
            {
                return true;
            }
        }

        return false;
    }
}
