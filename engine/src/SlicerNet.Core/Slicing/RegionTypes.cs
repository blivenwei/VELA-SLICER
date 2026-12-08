using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Slicing;

/// <summary>
/// 区域生效配置的句柄：指向本次运行配置表中的一项（层级栈求得的区域生效配置，按贡献零件可查来源层级）。
/// 阶段读配置一律经声明键的 <c>ConfigView</c>，不经本句柄直接取值。
/// </summary>
public readonly record struct RegionConfigRef(int Index);

public readonly record struct CompensationRecord(
    long ElephantFootNm,
    long XyContourNm,
    long XyHoleNm,
    int ProtectedComponents,
    int VanishedComponents);

/// <summary>区域描述。下游层厚一律取 <see cref="Layer"/> 的 t − b。</summary>
public sealed class RegionDescriptor : ICanonicalWritable
{
    private readonly PartIndex[] _parts;

    public RegionDescriptor(
        ObjectIndex obj,
        InstanceIndex instance,
        RegionGroupId group,
        LayerSpec layer,
        FilamentId filament,
        ToolId tool,
        IReadOnlyList<PartIndex> parts,
        RegionConfigRef config,
        CompensationRecord compensation)
    {
        ArgumentNullException.ThrowIfNull(parts);
        if (parts.Count == 0)
        {
            throw new ArgumentException("region must have at least one contributing part", nameof(parts));
        }

        var copy = new PartIndex[parts.Count];
        for (int i = 0; i < copy.Length; i++)
        {
            copy[i] = parts[i];
            if (i > 0 && copy[i - 1].CompareTo(copy[i]) >= 0)
            {
                throw new ArgumentException("contributing parts must be strictly ascending", nameof(parts));
            }
        }

        ObjectIndex = obj;
        Instance = instance;
        Group = group;
        Layer = layer;
        Filament = filament;
        Tool = tool;
        _parts = copy;
        Config = config;
        Compensation = compensation;
    }

    public ObjectIndex ObjectIndex { get; }

    public InstanceIndex Instance { get; }

    public RegionGroupId Group { get; }

    public LayerSpec Layer { get; }

    public FilamentId Filament { get; }

    public ToolId Tool { get; }

    /// <summary>贡献零件，严格升序。</summary>
    public ReadOnlySpan<PartIndex> Parts => _parts;

    public RegionConfigRef Config { get; }

    public CompensationRecord Compensation { get; }

    /// <summary>六个用途的耗材与头；null 为六个用途都是 <see cref="Filament"/> / <see cref="Tool"/>。</summary>
    public RegionRoles? Roles { get; init; }

    /// <summary>只合墙段；null 为不在段内（墙按本层层厚逐层出）。</summary>
    public WallRun? WallRun { get; init; }

    /// <summary>只合墙段顶的段底（段下一层取层顶 ≤ 它的层，作悬垂参照）；不是段顶时为 null。</summary>
    public long? WallRunBottomNm => WallRun is { Count: > 1 } w ? Layer.TopNm - w.HeightNm : null;

    /// <summary>分割墙粗段；null 为不在粗段内（粗类随细节奏）。</summary>
    public WallSplit? WallSplit { get; init; }

    /// <summary>粗段顶的粗段底（粗类墙的悬垂参照取层顶 ≤ 它的层）；不是粗段顶时为 null。</summary>
    public long? WallSplitBottomNm => WallSplit is { Count: > 1 } s ? Layer.TopNm - s.HeightNm : null;

    /// <summary>按用途合并顶面 / 内部实心 / 稀疏的倍数；null 为都不合并。</summary>
    public SurfaceCombine? SurfaceCombine { get; init; }

    /// <summary>
    /// 混色虚拟号逐层解析之前的区域耗材与六用途耗材：原版的打印区域与合层倍数按未解析的区域配置求〔Lix PrintObject.cpp collect_region_pitch_filaments 见虚拟号即不合层〕，按区域合层的区域身份按它分。
    /// 没有虚拟号时为 null。不写入规范字节。
    /// </summary>
    internal (FilamentId Filament, RoleFilaments Roles)? Configured { get; init; }

    /// <summary>区域身份的耗材：解析前的（<see cref="Configured"/>），否则为 <see cref="Filament"/>。</summary>
    internal FilamentId IdentityFilament => Configured?.Filament ?? Filament;

    /// <summary>区域身份的六用途耗材：解析前的（<see cref="Configured"/>），否则为 <see cref="Roles"/>（null 时六个都是 <see cref="Filament"/>）。</summary>
    internal RoleFilaments IdentityRoles => Configured?.Roles ?? Roles?.Filaments ?? RoleFilaments.Uniform(Filament);

    /// <summary>区域合层单元（段长 &gt; 1）段顶细层的层厚（原版 <c>layer-&gt;height</c>，Arachne 填充按它）；null 为单元只占一个细层。</summary>
    public long? FineHeightNm { get; init; }

    /// <summary>
    /// 区域合层单元（多头按区域合层）段顶所在的物体细网格层号：区域组的 <see cref="LayerSpec.Index"/> 只数段顶与留空单元，原版生墙的
    /// <c>layer_id</c> 是细网格上的 <c>Layer::id()</c>〔Lix LayerRegion.cpp `g.layer_id = layer()->id()`〕。
    /// 交替额外墙与悬垂反向的奇偶按它；不在区域合层时为 null（组层号即物体层号）。由层顶与物体细网格确定，不写入规范字节。
    /// </summary>
    public int? FineLayerIndex { get; init; }

    internal int ObjectLayerIndex => FineLayerIndex ?? Layer.Index;

    /// <summary>同一区域换六用途耗材（其余字段照抄）；P7 有改派的层去掉墙圈分组用。</summary>
    internal RegionDescriptor WithRoles(RegionRoles? roles) =>
        new(ObjectIndex, Instance, Group, Layer, Filament, Tool, _parts, Config, Compensation)
        {
            Roles = roles,
            WallRun = WallRun,
            WallSplit = WallSplit,
            SurfaceCombine = SurfaceCombine,
            Configured = Configured,
            FineHeightNm = FineHeightNm,
            FineLayerIndex = FineLayerIndex,
        };

    /// <summary>用途 <paramref name="role"/> 的耗材。</summary>
    public FilamentId FilamentOf(FilamentRole role) => Roles?.Filaments.Of(role) ?? Filament;

    public ToolId ToolOf(FilamentRole role) => Roles?.Tools.Of(role) ?? Tool;

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteInt32(ObjectIndex.Value);
        writer.WriteInt32(Instance.Value);
        writer.WriteInt32(Group.Value);
        writer.WriteInt32(Layer.Index);
        writer.WriteInt64(Layer.BottomNm);
        writer.WriteInt64(Layer.TopNm);
        writer.WriteInt64(Layer.SliceZNm);
        writer.WriteInt32(Filament.Value);
        writer.WriteInt32(Tool.Value);
        writer.WriteCount(_parts.Length);
        foreach (PartIndex p in _parts)
        {
            writer.WriteInt32(p.Value);
        }

        writer.WriteInt32(Config.Index);
        writer.WriteInt64(Compensation.ElephantFootNm);
        writer.WriteInt64(Compensation.XyContourNm);
        writer.WriteInt64(Compensation.XyHoleNm);
        writer.WriteInt32(Compensation.ProtectedComponents);
        writer.WriteInt32(Compensation.VanishedComponents);
        Roles?.WriteCanonical(writer); // 只在有按用途耗材时追加（缺省作业的规范字节不变）
        if (WallRun is { } w)
        {
            writer.WriteInt32(w.Count); // 只在只合墙段内追加
            writer.WriteInt64(w.HeightNm);
        }

        if (WallSplit is { } s)
        {
            writer.WriteInt32(s.CoarseIsOuter ? -2 : -1); // 只在分割墙粗段内追加；负数与只合墙段长区分
            writer.WriteInt32(s.Count);
            writer.WriteInt64(s.HeightNm);
        }

        SurfaceCombine?.WriteCanonical(writer); // 只在按用途合并时追加
        if (FineHeightNm is { } fh)
        {
            writer.WriteInt32(-4); // 只在区域合层单元追加；负数与前几项标记区分
            writer.WriteInt64(fh);
        }
    }
}

/// <summary>
/// 只合墙段〔Lix Layer.hpp wall_combined_count / wall_combined_height〕：段内各层都按段高 <paramref name="HeightNm"/>
/// 生成墙（填充边界与段顶实际打印的墙对齐），段顶（<paramref name="Count"/> = 段长）挤出整段的墙、悬垂参照取段下一层，其余层（0）丢掉墙。
/// </summary>
public readonly record struct WallRun(int Count, long HeightNm);

/// <summary>
/// 分割墙粗段〔Lix Layer.hpp wall_split_count / wall_split_height；LayerRegion.cpp〕：粗段内各层的墙照细节奏生成后
/// 去掉粗类（<paramref name="CoarseIsOuter"/> 为外墙类）；粗段顶（<paramref name="Count"/> = 粗类倍数）另按粗段高 <paramref name="HeightNm"/>、以粗段下一层为悬垂参照
/// 重新生成墙，只取粗类并入。
/// </summary>
public readonly record struct WallSplit(int Count, long HeightNm, bool CoarseIsOuter);

/// <summary>
/// 按用途合并〔Lix PrintObject.cpp〕，只给区域倍数不 &gt; 1 的区域：<paramref name="TopMult"/> 顶面耗材倍数，<paramref name="SolidMult"/> / <paramref
/// name="SolidMinMult"/> 内部实心耗材倍数与最小层数，
/// <paramref name="SparsePreferred"/> 稀疏（100% 时为内部实心）耗材首选层高 &gt; 对象层高（此时不走固定分组），<paramref name="SparseMult"/> / <paramref
/// name="SparseMinMult"/> 其倍数与最小层数。倍数 ≤ 1 为不合并。
/// </summary>
public readonly record struct SurfaceCombine(int TopMult, int SolidMult, int SolidMinMult, bool SparsePreferred, int SparseMult, int SparseMinMult)
{
    internal void WriteCanonical(CanonicalWriter writer)
    {
        writer.WriteInt32(-3); // 负数标记，与只合墙段长、分割墙粗段标记区分
        writer.WriteInt32(TopMult);
        writer.WriteInt32(SolidMult);
        writer.WriteInt32(SolidMinMult);
        writer.WriteInt32(SparsePreferred ? SparseMult : -1);
        writer.WriteInt32(SparseMinMult);
    }
}

public sealed class LayerRegion : ICanonicalWritable
{
    public LayerRegion(RegionDescriptor descriptor, PolygonSet compensated, PolygonSet xyCompensated, PolygonSet uncompensated)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(compensated);
        ArgumentNullException.ThrowIfNull(xyCompensated);
        ArgumentNullException.ThrowIfNull(uncompensated);
        Descriptor = descriptor;
        Compensated = compensated;
        XyCompensated = xyCompensated;
        Uncompensated = uncompensated;
    }

    public RegionDescriptor Descriptor { get; }

    public PolygonSet Compensated { get; }

    /// <summary>
    /// R^xy：XY 补偿之后、象脚补偿之前的区域（顶底实心判定用）。
    /// 没有象脚补偿的层与 <see cref="Compensated"/> 相同（可共用同一对象）；XY 补偿为 0 时与 <see cref="Uncompensated"/> 相同。
    /// </summary>
    public PolygonSet XyCompensated { get; }

    public PolygonSet Uncompensated { get; }

    /// <summary>
    /// 墙组的填充切回：本区域是由几个墙兼容、生效配置不同的区域合并成的墙组时，按成员列出（表项，精确面）；
    /// 墙按本区域整体生成（<see cref="RegionDescriptor.Config"/> 为领头表项），P6 的各用途面按成员面切开、各按成员表项出填充。
    /// 只有一个成员（含全部无修饰体的情形）时为空。
    /// </summary>
    public IReadOnlyList<FillPart> FillParts { get; init; } = [];

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        Descriptor.WriteCanonical(writer);
        writer.WritePolygonSet(Compensated);
        writer.WritePolygonSet(XyCompensated);
        writer.WritePolygonSet(Uncompensated);
        if (FillParts.Count > 0)
        {
            // 只在有成员时追加（无修饰体的槽位规范字节不变）。
            writer.WriteCount(FillParts.Count);
            foreach (FillPart f in FillParts)
            {
                writer.WriteInt32(f.Config.Index);
                writer.WritePolygonSet(f.Area);
                f.Roles?.WriteCanonical(writer);
                f.SurfaceCombine?.WriteCanonical(writer);
            }
        }
    }
}

public sealed record FillPart(RegionConfigRef Config, PolygonSet Area)
{
    /// <summary>本成员六个用途的耗材与头（填充按成员的用途耗材）；null 为区域耗材。</summary>
    public RegionRoles? Roles { get; init; }

    /// <summary>本成员按用途合并的倍数（原版逐打印区域按自身用途耗材求）；null 为不合并。</summary>
    public SurfaceCombine? SurfaceCombine { get; init; }

    /// <summary>混色虚拟号解析之前的六用途耗材（同 <see cref="RegionDescriptor.Configured"/>）；没有虚拟号时为 null。不写入规范字节。</summary>
    internal RoleFilaments? ConfiguredRoles { get; init; }

    /// <summary>成员的区域身份六用途耗材：解析前的，否则为 <see cref="Roles"/>（null 时六个都是 <paramref name="filament"/>）。</summary>
    internal RoleFilaments IdentityRoles(FilamentId filament) => ConfiguredRoles ?? Roles?.Filaments ?? RoleFilaments.Uniform(filament);

    /// <summary>
    /// 本成员按原版打印区域单独补偿后的截面（R′ 与 R^xy）；只在按区域成段的影子 P4 中给出（成段输入为补偿后的各打印区域
    /// 〔Lix PrintObjectSlice.cpp 按区域补偿，早于合层〕），其余为 null。
    /// </summary>
    internal PolygonSet? MemberCompensated { get; init; }

    /// <inheritdoc cref="MemberCompensated"/>
    internal PolygonSet? MemberXyCompensated { get; init; }
}

/// <summary>
/// P4 槽位内容，每个工作单元 (r, i) 一个。区域按（最小贡献零件，逻辑耗材）升序。
/// </summary>
public sealed class SliceUnitResult : ICanonicalWritable
{
    private readonly LayerRegion[] _regions;
    private readonly MultiMaterial.YieldEdge[] _yieldSet;

    public SliceUnitResult(IReadOnlyList<LayerRegion> regions)
        : this(regions, [], PolygonSet.Empty)
    {
    }

    /// <param name="yieldSet">
    /// 本单元实际用到的让出集 Y(u)（只追加，M4 与非让出单元为空），按 v 的合并序升序；P5a 重算后逐项比较。
    /// </param>
    /// <param name="yieldedDomain">
    /// D(u) = R_u ∩ offset(⋃O_v, m)：跨组让出时实际被减去的部分，非让出单元为空；P5a 只读，先做独立核对再用。
    /// </param>
    public SliceUnitResult(IReadOnlyList<LayerRegion> regions, IReadOnlyList<MultiMaterial.YieldEdge> yieldSet, PolygonSet yieldedDomain)
    {
        ArgumentNullException.ThrowIfNull(regions);
        ArgumentNullException.ThrowIfNull(yieldSet);
        ArgumentNullException.ThrowIfNull(yieldedDomain);
        _yieldSet = [.. yieldSet];
        YieldedDomain = yieldedDomain;
        _regions = new LayerRegion[regions.Count];
        for (int i = 0; i < _regions.Length; i++)
        {
            _regions[i] = regions[i];
            if (i > 0 && CompareRegionOrder(_regions[i - 1], _regions[i]) >= 0)
            {
                throw new ArgumentException("regions must be ordered by (min contributing part, filament)", nameof(regions));
            }
        }
    }

    public bool NotOutput
    {
        get
        {
            foreach (LayerRegion r in _regions)
            {
                if (r.Uncompensated.Count > 0)
                {
                    return false;
                }
            }

            return true;
        }
    }

    public ReadOnlySpan<LayerRegion> Regions => _regions;

    public ReadOnlySpan<MultiMaterial.YieldEdge> YieldSet => _yieldSet;

    public PolygonSet YieldedDomain { get; }

    /// <summary>
    /// 象脚层多区域时本（实例，层）的原版 lslices：<c>offset_ex(merged(eps), −eps)</c>，eps = 1.5 × slice_closing_radius，取象脚之前的区域〔Lix PrintObjectSlice.cpp〕；
    /// 同（实例，层）各单元为同一份。其余为 null（由 <see cref="LayerSlices"/> 按区域求）。不进规范字节。
    /// </summary>
    public PolygonSet? ElephantFootLslices { get; init; }

    /// <summary>
    /// 本单元所在（实例，层）的 Local-Z 拆分（<see cref="Mixed.LocalZLayerPlan.Of"/>）：P4 单元体按实例计划挂上，不拆时为 null。
    /// 同一实例本层各组挂同一对象；P7 拆路径、P7t 排换刀、P8 写子 Z 用。不进规范字节（由计划确定地导出）。
    /// </summary>
    internal Mixed.LocalZLayerPlan? LocalZ { get; set; }

    /// <summary>规范字节：区域表，随后 <c>YieldedDomain</c> 与 <c>YieldSet</c>（长度 + 每边接收槽位、让出零件、接收零件）；空时也写长度（同一类型一种字节格式）。</summary>
    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteCount(_regions.Length);
        foreach (LayerRegion r in _regions)
        {
            r.WriteCanonical(writer);
        }

        writer.WritePolygonSet(YieldedDomain);
        writer.WriteCount(_yieldSet.Length);
        foreach (MultiMaterial.YieldEdge e in _yieldSet)
        {
            writer.WriteInt32(e.ReceiverSlot);
            writer.WriteInt32(e.YieldingPart);
            writer.WriteInt32(e.ReceivingPart);
        }
    }

    // 同一零件、同一耗材的多个墙组（修饰体改了墙键）再按组合键分先后（最小贡献零件、FilamentId、组合键；与 P4 墙组排序一致）。
    private static int CompareRegionOrder(LayerRegion a, LayerRegion b)
    {
        int c = a.Descriptor.Parts[0].CompareTo(b.Descriptor.Parts[0]);
        if (c != 0)
        {
            return c;
        }

        c = a.Descriptor.Filament.CompareTo(b.Descriptor.Filament);
        return c != 0 ? c : a.Descriptor.Config.Index.CompareTo(b.Descriptor.Config.Index);
    }
}

public sealed class ObjectInstanceInfo
{
    private readonly Point2[] _hull;

    public ObjectInstanceInfo(InstanceIndex instance, ReadOnlySpan<Point2> convexHull, BoundingBox2 bounds, long? heightNm = null, bool printable = true)
    {
        if (heightNm is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(heightNm), "height must be non-negative");
        }

        Instance = instance;
        _hull = convexHull.ToArray();
        Bounds = bounds;
        HeightNm = heightNm;
        Printable = printable;
    }

    /// <summary>
    /// 实例可打印（3MF <c>printable</c>）。不可打印的实例原版不建 PrintInstance：不出件，也不参加塔的避让检查
    /// （<see cref="ToolChange.TowerChecks.Run"/>、<see cref="ToolChange.CompactedTowerClearance.Check"/>）。
    /// </summary>
    public bool Printable { get; }

    /// <summary>
    /// 可打印零件的高度 Z_top = 最高 z − z_b（打印坐标，nm）。供 P2 的超高判定；由 P0 填写，为 null 时 P2 保守判为不支持。
    /// </summary>
    public long? HeightNm { get; }

    /// <summary>
    /// 床面以下的深度（nm，≥ 0）：3MF 沉入的实例 = 床面 − 最低 z，否则 0。HeightNm 只计床面以上；
    /// 全高（原版 instance 包围盒 z 尺寸）= HeightNm + BelowBedNm。
    /// </summary>
    public long BelowBedNm { get; init; }

    /// <summary>
    /// 实例全高（nm）= <see cref="HeightNm"/> + <see cref="BelowBedNm"/>（含沉入床面的部分；没有可打印几何时为 0）：原版 <c>PrintObject::height()</c>，逐层角度模板的 <c>%</c> 长度按它。
    /// </summary>
    public long FullHeightNm => (HeightNm ?? 0) + BelowBedNm;

    /// <summary>
    /// 实例矩阵的 (m₀₀, m₁₀)：3MF 构建项矩阵原值 <c>M00</c>、<c>M01</c>（行向量存储，<c>M01</c> 即列向量形式的 a₁₀）。
    /// 原版按模型对齐的旋转量 = atan2(m(1,0), m(0,0))，取实例变换（Print.hpp trafo()），零件自身的变换不计。由场景准备填写；null 为单位阵（旋转 0）。
    /// </summary>
    internal (double M00, double M10)? ModelRotation { get; set; }

    /// <summary>旋转量（弧度，double atan2）：原版熨烫、外部 / 内部桥固定角、沉孔桥检测方向的口径。</summary>
    internal double ModelRotationRad => ModelRotation is { } m ? Math.Atan2(m.M10, m.M00) : 0;

    /// <summary>旋转量（弧度，float atan2）：原版填充角的口径（atan2((float)m(1,0), (float)m(0,0))）。</summary>
    internal float ModelRotationRadF => ModelRotation is { } m ? MathF.Atan2((float)m.M10, (float)m.M00) : 0f;

    /// <summary>
    /// 层规划上界 Z_top（nm）：同物体各实例共用第一个实例的 <see cref="HeightNm"/>（照原版第一个实例的世界 max_z〔Lix Model.cpp〕；悬空实例我方落床），
    /// 与 <c>SlicingStages.PlanCore</c> 一致。供模拟层规划的检查读。
    /// </summary>
    public long? PlanHeightNm { get; init; }

    public InstanceIndex Instance { get; }

    public ReadOnlySpan<Point2> ConvexHull => _hull;

    /// <summary>XY 包围盒（任务坐标）。</summary>
    public BoundingBox2 Bounds { get; }

    /// <summary>
    /// 原版 EXCLUDE_OBJECT_DEFINE 的 CENTER（G-code 坐标，mm）：模型零件 float 顶点经实例 × 体积矩阵（double）后的包围盒中心〔Lix GCode.cpp、Model.cpp instance_bounding_box〕。
    /// 由 P0 填写；不能按原版求（非毫米网格、STL 落床平移、无模型的场景）时为 null，写出器按凸包包围盒求。
    /// </summary>
    internal (double X, double Y)? OriginalCenterMm { get; set; }
}

/// <summary>对象表中的一个物体。</summary>
public sealed class ObjectInfo
{
    private readonly ObjectInstanceInfo[] _instances;

    public ObjectInfo(ObjectIndex index, string name, IReadOnlyList<ObjectInstanceInfo> instances)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(instances);
        Index = index;
        Name = name;
        _instances = new ObjectInstanceInfo[instances.Count];
        for (int i = 0; i < _instances.Length; i++)
        {
            _instances[i] = instances[i];
            if (_instances[i].Instance.Value != i)
            {
                throw new ArgumentException("instances must be numbered 0..n-1 in order", nameof(instances));
            }
        }
    }

    public ObjectIndex Index { get; }

    public string Name { get; }

    public ReadOnlySpan<ObjectInstanceInfo> Instances => _instances;
}

/// <summary>
/// 任务级平移：按 <c>Translation.ChooseOffset</c> 的偏移原样存放，内部坐标 = 原始坐标 + 偏移；以原始坐标输出的量在格式化前**减去**偏移。
/// Z 偏移只用于以网格坐标输出的量（打印坐标的 Z 与之无关）。
/// </summary>
public readonly record struct TaskTranslation(long OffsetXNm, long OffsetYNm, long OffsetZNm)
{
    /// <summary>内部（任务）坐标 → 热床坐标：减去偏移。P2 床边界检查、P7t 塔超床判定、写出器与预览只经此函数转换。</summary>
    public Point2 ToBed(Point2 internalPoint) => new(internalPoint.X - OffsetXNm, internalPoint.Y - OffsetYNm);

    /// <summary>热床坐标 → 内部（任务）坐标：加上偏移。</summary>
    public Point2 ToInternal(Point2 bedPoint) => new(bedPoint.X + OffsetXNm, bedPoint.Y + OffsetYNm);

    /// <summary>三维点：内部 → 原始（三轴都减去偏移；只用于以网格坐标输出的量）。</summary>
    public Point3 ToBed(Point3 internalPoint) =>
        new(internalPoint.X - OffsetXNm, internalPoint.Y - OffsetYNm, internalPoint.Z - OffsetZNm);

    /// <summary>三维点：原始 → 内部。</summary>
    public Point3 ToInternal(Point3 bedPoint) => new(bedPoint.X + OffsetXNm, bedPoint.Y + OffsetYNm, bedPoint.Z + OffsetZNm);

    /// <summary>单独的网格坐标 Z：内部 → 原始。打印坐标的 Z（层高、G-code Z）与平移无关，不得经此函数。</summary>
    public long ZToBed(long internalZ) => internalZ - OffsetZNm;

    /// <summary>单独的网格坐标 Z：原始 → 内部。</summary>
    public long ZToInternal(long bedZ) => bedZ + OffsetZNm;
}

public sealed class ObjectTable : ICanonicalWritable
{
    private readonly ObjectInfo[] _objects;

    public ObjectTable(IReadOnlyList<ObjectInfo> objects, TaskTranslation translation)
    {
        ArgumentNullException.ThrowIfNull(objects);
        _objects = new ObjectInfo[objects.Count];
        for (int i = 0; i < _objects.Length; i++)
        {
            _objects[i] = objects[i];
            if (_objects[i].Index.Value != i)
            {
                throw new ArgumentException("objects must be numbered 0..n-1 in order", nameof(objects));
            }
        }

        Translation = translation;
    }

    public ReadOnlySpan<ObjectInfo> Objects => _objects;

    public ObjectInfo this[ObjectIndex index] => _objects[index.Value];

    public TaskTranslation Translation { get; }

    /// <summary>
    /// 对象标签编号（照原版按 PrintObject；<see cref="ExcludeLabels"/>）。由场景准备填写；为 null（不经场景准备的调用方）时
    /// 标签取物体序号与实例序号。
    /// </summary>
    public ExcludeLabels? Labels { get; internal set; }

    public void WriteCanonical(CanonicalWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteInt64(Translation.OffsetXNm);
        writer.WriteInt64(Translation.OffsetYNm);
        writer.WriteInt64(Translation.OffsetZNm);
        writer.WriteCount(_objects.Length);
        foreach (ObjectInfo o in _objects)
        {
            writer.WriteString(o.Name);
            writer.WriteCount(o.Instances.Length);
            foreach (ObjectInstanceInfo i in o.Instances)
            {
                writer.WritePoints(i.ConvexHull);
                writer.WriteInt64(i.Bounds.Min.X);
                writer.WriteInt64(i.Bounds.Min.Y);
                writer.WriteInt64(i.Bounds.Max.X);
                writer.WriteInt64(i.Bounds.Max.Y);
            }
        }

        if (Labels is not null)
        {
            writer.WriteCount(Labels.Order.Length);
            foreach ((ObjectIndex o, InstanceIndex i) in Labels.Order)
            {
                Labels.TryGet(o, i, out int id, out int copy);
                writer.WriteInt64(o.Value);
                writer.WriteInt64(i.Value);
                writer.WriteInt64(id);
                writer.WriteInt64(copy);
            }
        }
    }

    public (int Id, int Copy) Label(ObjectIndex obj, InstanceIndex inst)
    {
        if (Labels is null)
        {
            return (obj.Value, inst.Value);
        }

        return Labels.TryGet(obj, inst, out int id, out int copy)
            ? (id, copy)
            : throw new InvalidOperationException("object " + obj.Value + " instance " + inst.Value + " has no label (printable = 0 instances are not printed)");
    }
}
