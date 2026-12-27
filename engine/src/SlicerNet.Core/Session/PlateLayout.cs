using System;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Session;

/// <summary>
/// 模型模式的盘布局（场景摘要 <c>plates</c>；〔Lix〕PartPlateList 的网格与按位置归盘规则）。盘数 = max(1, 盘记录数) 截到 36；列数 = ceil(sqrt(盘数))；步距 = int(床宽/深) × 1.2（先
/// 截整再乘）；盘 i 原点 = ((i mod 列)·步距X, −(i div 列)·步距Y, 0)。床形无效时不建布局（摘要不输出 <c>plates</c>）。
/// </summary>
internal sealed class PlateLayout
{
    /// <summary>原版 MAX_PLATE_COUNT；文件盘数更多时只保留前 36 盘。</summary>
    internal const int MaxPlates = 36;

    /// <summary>盘盒外扩量：原版 BuildVolume::SceneEpsilon = EPSILON = 1e-4。</summary>
    internal const double SceneEpsilon = 1e-4;

    private readonly double _height;

    private PlateLayout(int fileCount, int count, int columns, double strideX, double strideY, (double X, double Y) bedMin, (double X, double Y) bedMax, double height)
    {
        FileCount = fileCount;
        PlateCount = count;
        Columns = columns;
        StrideX = strideX;
        StrideY = strideY;
        BedMin = bedMin;
        BedMax = bedMax;
        _height = height;
    }

    /// <summary>max(1, 盘记录数)，未截断。</summary>
    public int FileCount { get; }

    public int PlateCount { get; }

    public int Columns { get; }

    public double StrideX { get; }

    public double StrideY { get; }

    public (double X, double Y) BedMin { get; }

    public (double X, double Y) BedMax { get; }

    /// <summary>截断时为原盘数，否则 null（摘要 <c>truncatedFrom</c>）。</summary>
    public int? TruncatedFrom => FileCount > PlateCount ? FileCount : null;

    /// <summary>
    /// 由配置与盘记录数建布局。<c>printable_area</c> 缺失、少于 3 点、含非有限值，或截整后的宽/深 ≤ 0 时返回 null。
    /// <c>printable_height</c> 缺失时按 0（盘盒高只剩外扩量）。
    /// </summary>
    public static PlateLayout? TryCreate(SessionConfig config, int plateRecords) => TryCreate(config, plateRecords, out _);

    /// <summary>同 <see cref="TryCreate(SessionConfig, int)"/>；建不成时 <paramref name="error"/> 为原版的消息（三种 invalid_argument，盘编辑回
    /// ConfigurationInvalid）。</summary>
    public static PlateLayout? TryCreate(SessionConfig config, int plateRecords, out string? error)
    {
        ArgumentNullException.ThrowIfNull(config);
        error = "Printer has no valid bed polygon";
        if (!config.TryGetPoints("printable_area", out (double X, double Y)[] pts) || pts is null || pts.Length < 3)
        {
            return null;
        }

        error = "Nonfinite printable area";

        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach ((double x, double y) in pts)
        {
            if (!double.IsFinite(x) || !double.IsFinite(y))
            {
                return null;
            }

            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
        }

        // 原版 int(size)：向零截整；超出 int 范围的床形视为无效（原版此处为未定义行为）。
        double sizeX = maxX - minX, sizeY = maxY - minY;
        error = "Invalid plate dimensions";
        if (!(sizeX < int.MaxValue) || !(sizeY < int.MaxValue))
        {
            return null;
        }

        int width = (int)sizeX, depth = (int)sizeY;
        if (width <= 0 || depth <= 0)
        {
            return null;
        }

        double height = config.TryGetDouble("printable_height", out double h) ? h : 0;
        int fileCount = Math.Max(1, plateRecords);
        int count = Math.Min(fileCount, MaxPlates);
        int columns = (int)Math.Ceiling(Math.Sqrt(count));
        error = null;
        return new PlateLayout(fileCount, count, columns, width * 1.2, depth * 1.2, (minX, minY), (maxX, maxY), height);
    }

    /// <summary>盘 <paramref name="i"/> 的原点。</summary>
    public (double X, double Y, double Z) Origin(int i)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(i);
        return ((i % Columns) * StrideX, -(double)(i / Columns) * StrideY, 0);
    }

    /// <summary>
    /// 停放格的原点：删掉的盘上的物体放在这里，不属于任何盘〔Bambu Studio 2.9.2.62 PartPlate.cpp <c>compute_origin_for_unprintable</c>〕。盘网格的下一个空格；
    /// 盘数恰为列数的平方时下一块盘会多出一列，停放格取右侧新列的末行（列 <c>cols</c>、行 <c>cols − 1</c>）。
    /// </summary>
    public (double X, double Y) Parking
    {
        get
        {
            if (PlateCount == Columns * Columns)
            {
                return (Columns * StrideX, -(double)(Columns - 1) * StrideY);
            }

            (double x, double y, _) = Origin(PlateCount);
            return (x, y);
        }
    }

    /// <summary>实例与停放格的盒子是否严格相交（同归盘的判定）。</summary>
    public bool InParking(DocumentObject o, DocumentInstance i) => Intersects(Parking, WorldBounds(o, i) ?? (0, 0, 0, 0, 0, 0));

    /// <summary>
    /// 实例所在盘：第一个盘盒（床 + 原点，外扩 <see cref="SceneEpsilon"/>，z 到 printable_height）与实例世界包围盒严格相交的盘；
    /// 都不相交为 null。原版用凸包包围盒，凸包顶点是网格顶点的子集且极值相同，故用全部模型部件顶点的包围盒等价。
    /// 无模型部件顶点时按原版空包围盒（原点处的点）判断。
    /// </summary>
    public int? PlateOf(DocumentObject o, DocumentInstance i)
    {
        (double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ) b = WorldBounds(o, i) ?? (0, 0, 0, 0, 0, 0);
        for (int k = 0; k < PlateCount; k++)
        {
            if (Intersects(k, b))
            {
                return k;
            }
        }

        return null;
    }

    /// <summary>实例与盘 <paramref name="k"/> 的盘盒是否严格相交（同 <see cref="PlateOf"/> 的判定；原版 <c>PartPlate::intersect_instance</c>）。</summary>
    public bool Intersects(int k, DocumentObject o, DocumentInstance i) =>
        k >= 0 && k < PlateCount && Intersects(k, WorldBounds(o, i) ?? (0, 0, 0, 0, 0, 0));

    private bool Intersects(int k, (double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ) b)
    {
        (double ox, double oy, _) = Origin(k);
        return Intersects((ox, oy), b);
    }

    private bool Intersects((double X, double Y) origin, (double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ) b)
    {
        (double ox, double oy) = origin;
        double bx0 = BedMin.X + ox - SceneEpsilon, by0 = BedMin.Y + oy - SceneEpsilon, bz0 = -SceneEpsilon;
        double bx1 = BedMax.X + ox + SceneEpsilon, by1 = BedMax.Y + oy + SceneEpsilon, bz1 = _height + SceneEpsilon;
        return bx0 < b.MaxX && bx1 > b.MinX && by0 < b.MaxY && by1 > b.MinY && bz0 < b.MaxZ && bz1 > b.MinZ;
    }

    /// <summary>
    /// 实例世界包围盒：各部件顶点经 实例 × 部件 变换后的包围盒。<paramref name="modelPartsOnly"/> 时只计模型部件（原版归盘口径）。
    /// 没有任何顶点时为 null。
    /// </summary>
    public static (double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ)? WorldBounds(DocumentObject o, DocumentInstance i, bool modelPartsOnly = true)
    {
        ArgumentNullException.ThrowIfNull(o);
        ArgumentNullException.ThrowIfNull(i);
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = double.NegativeInfinity;
        bool any = false;
        foreach (DocumentVolume v in o.Volumes)
        {
            if (modelPartsOnly && v.Type != DocumentVolumeType.ModelPart)
            {
                continue;
            }

            // 逐部件包围盒按（网格, 矩阵）记忆（MeshBounds），合并取极值与逐顶点现算相同。
            if (MeshBounds.Of(v.Mesh, i.Transform.Then(v.Transform)) is not { } b)
            {
                continue;
            }

            minX = Math.Min(minX, b.MinX);
            minY = Math.Min(minY, b.MinY);
            minZ = Math.Min(minZ, b.MinZ);
            maxX = Math.Max(maxX, b.MaxX);
            maxY = Math.Max(maxY, b.MaxY);
            maxZ = Math.Max(maxZ, b.MaxZ);
            any = true;
        }

        return any ? (minX, minY, minZ, maxX, maxY, maxZ) : null;
    }
}
