using System;

namespace SlicerNet.Core.Macro;

/// <summary>作业级模板事实（表 3-1 的 J 类）：盘名、输入文件名主干与首层包围盒一组，由写出阶段建好后放进 <see cref="MacroJobState.Facts"/>；没有时这些变量按"本引擎不提供"处理，执行到才失败。</summary>
public sealed class MacroJobFacts
{
    private readonly Lazy<FirstLayerMacroFacts>? _firstLayer;

    /// <param name="plateName">原版 <c>print.get_plate_name()</c>：3MF 盘的 <c>plater_name</c>，没有为空串。</param>
    /// <param name="inputFilenameBase">
    /// 原版 <c>update_object_placeholders</c>：第一个有可打印实例的物体名去掉最后一个点之后的部分；没有时为 null（原版不设该变量，引用即失败）。
    /// </param>
    /// <param name="firstLayer">首层一组的求值（只在模板引用到时求一次，求不出时给出原因）；null 表示本作业没有（同不提供）。</param>
    public MacroJobFacts(string plateName, string? inputFilenameBase, Func<FirstLayerMacroFacts>? firstLayer)
    {
        PlateName = plateName ?? throw new ArgumentNullException(nameof(plateName));
        InputFilenameBase = inputFilenameBase;
        _firstLayer = firstLayer is null ? null : new Lazy<FirstLayerMacroFacts>(firstLayer, System.Threading.LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public string PlateName { get; }

    public string? InputFilenameBase { get; }

    /// <summary>首层一组；没有时 null。</summary>
    public FirstLayerMacroFacts? FirstLayer => _firstLayer?.Value;
}

/// <summary>
/// 首层包围盒与自适应床网一组变量（原版 <c>_do_export</c> 开打前设定）。坐标为打印坐标 mm（binary64）。
/// <see cref="Unsupported"/> 非空时这组变量不能照原版算准，引用即按"本引擎不提供"失败，不给近似值。
/// </summary>
public sealed record FirstLayerMacroFacts
{
    /// <summary>不能照原版算准的原因（英文诊断）；null 表示各值可用。</summary>
    public string? Unsupported { get; init; }

    public double MinX { get; init; }

    public double MinY { get; init; }

    public double MaxX { get; init; }

    public double MaxY { get; init; }

    public double MeshMinX { get; init; }

    public double MeshMinY { get; init; }

    public double MeshMaxX { get; init; }

    public double MeshMaxY { get; init; }

    public int ProbeCountX { get; init; }

    public int ProbeCountY { get; init; }

    public string MeshAlgo { get; init; } = "bicubic";

    /// <summary>不含塔的首层中心；不能照原版算准时为 null（只这一个变量不提供）。</summary>
    public (double X, double Y)? CenterNoWipeTower { get; init; }

    public static FirstLayerMacroFacts NotProvided(string reason) => new() { Unsupported = reason };

    /// <summary>由首层凸包的包围盒照 OrcaSlicer GCode.cpp 求床网一组：范围取 <c>bed_mesh_min/max</c> 与包围盒外扩 margin 的交，每轴探测点数 max(3, ceil(尺寸 / max(1,
    /// 探测间距)) + 1)，总点数 ≤ 6 用 lagrange，否则 bicubic，Klipper 方言下每轴至少 4 点。</summary>
    public static FirstLayerMacroFacts FromBox(double minX, double minY, double maxX, double maxY, (double X, double Y) bedMeshMin, (double X, double Y) bedMeshMax,
        double margin, (double X, double Y) probeDistance, bool klipper, (double X, double Y)? centerNoWipeTower)
    {
        // BoundingBoxf(bed_mesh_min, bed_mesh_max)：两点的逐轴最小 / 最大。
        double mMinX = Math.Min(bedMeshMin.X, bedMeshMax.X), mMinY = Math.Min(bedMeshMin.Y, bedMeshMax.Y);
        double mMaxX = Math.Max(bedMeshMin.X, bedMeshMax.X), mMaxY = Math.Max(bedMeshMin.Y, bedMeshMax.Y);
        mMinX = Math.Max(mMinX, minX - margin);
        mMinY = Math.Max(mMinY, minY - margin);
        mMaxX = Math.Min(mMaxX, maxX + margin);
        mMaxY = Math.Min(mMaxY, maxY + margin);
        double dx = Math.Max(1.0, probeDistance.X), dy = Math.Max(1.0, probeDistance.Y);
        int cx = Math.Max(3, (int)Math.Ceiling((mMaxX - mMinX) / dx) + 1);
        int cy = Math.Max(3, (int)Math.Ceiling((mMaxY - mMinY) / dy) + 1);
        string algo = "bicubic";
        if (cx * cy <= 6)
        {
            algo = "lagrange";
        }
        else if (klipper)
        {
            cx = Math.Max(cx, 4);
            cy = Math.Max(cy, 4);
        }

        return new FirstLayerMacroFacts
        {
            MinX = minX, MinY = minY, MaxX = maxX, MaxY = maxY,
            MeshMinX = mMinX, MeshMinY = mMinY, MeshMaxX = mMaxX, MeshMaxY = mMaxY,
            ProbeCountX = cx, ProbeCountY = cy, MeshAlgo = algo, CenterNoWipeTower = centerNoWipeTower,
        };
    }
}
