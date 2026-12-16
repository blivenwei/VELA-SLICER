using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Support;

/// <summary>支撑层上一块区域的用途（每块区域各带用途与逻辑耗材）。</summary>
public enum SupportAreaUse
{
    /// <summary>基体（树身；`;TYPE:Support`）。</summary>
    Base = 0,

    /// <summary>顶部接触与顶部界面（`;TYPE:Support interface`）。</summary>
    Interface = 1,

    Transition = 2,

    BottomContact = 3,
}

public sealed record SupportArea(SupportAreaUse Use, PolygonSet Region, FilamentId? Filament)
{
    /// <summary>按桥接截面出线（普通支撑的底部接触层，底部非零间距且 <c>thick_bridges</c> = 1；圆截面、直径 = 层厚，线距不变〔Lix：SupportMaterial.cpp、SupportCommon.cpp〕）。
    /// 有机树恒为 false。</summary>
    public bool Bridging { get; init; }

    /// <summary>本块的层厚（nm；0 = 用所在支撑层的 <see cref="SupportLayer.ThicknessNm"/>）。普通支撑自由层高时同一 print_z 的支撑层可由不同层厚的来源层合成，
    /// 各块按来源层的层厚出线〔Lix：SupportCommon.cpp〕。同步层高与有机树除有筏时物体之下插入的那一层外恒为 0。</summary>
    public long HeightNm { get; init; }

    /// <summary>筏层的块：决定出线的写法、角度、密度与线宽〔Lix：SupportCommon.cpp〕。非筏为 <see cref="SupportRaftKind.None"/>。</summary>
    public SupportRaftKind Raft { get; init; }

    /// <summary>过渡块按"界面角(序号 + 1) + 90°"出线（原版 <c>base_interface_layer->up</c>）：普通支撑顶部过渡层有 2 层时紧贴界面的那层；其余过渡块按"下一层基体角 +
    /// 90°"〔Lix：SupportCommon.cpp〕。非过渡块恒为 false。</summary>
    public bool TransitionUp { get; init; }

    /// <summary>不计入支撑岛（空程照常回抽判定）：有机树路径的筏层块（筏接触层除外）不在原版收岛的层缓存里，岛只含同层的树〔Lix：SupportCommon.cpp〕。</summary>
    public bool OutsideIslands { get; init; }

    /// <summary>普通支撑顶部接触层的接触环（<c>support_interface_loop_pattern</c>；<see cref="ContactLoops"/>）：界面流、本块层厚，
    /// 排在本块填充之前出线〔Lix 3bd21e04：SupportCommon.cpp〕。只用于 S6 出线，出线后的块不带。</summary>
    public IReadOnlyList<Point2[]> ContactLoops { get; init; } = [];

    /// <summary>
    /// 本块填充时扣去的区域（接触环 ⊕ 1.1 r 中不属于同层并入的界面 / 底部接触的部分；原版接触层的 polygons_to_extrude = 区域 − 扣除区，再与同层界面求并）。
    /// 只扣填充，不改支撑岛。只用于 S6 出线。
    /// </summary>
    public PolygonSet FillKeepout { get; init; } = PolygonSet.Empty;

    /// <summary>在本块 Z 范围内（层底 &lt; print_z &lt; 本层 print_z）的较低顶部接触层（底部接触块另含中间层），按 print_z 降序。出线后按这些层裁开路径、
    /// 降层厚〔Lix 3bd21e04：SupportCommon.cpp modulate_extrusion_by_overlapping_layers〕。只用于 S6 出线。</summary>
    public IReadOnlyList<SupportOverlap> Overlaps { get; init; } = [];
}

/// <summary>与支撑块 Z 范围重叠的较低支撑层：区域（未外扩）与 print_z（<see cref="SupportArea.Overlaps"/>）。</summary>
public sealed record SupportOverlap(PolygonSet Region, long PrintZNm);

/// <summary>筏块的种类（原版 RaftBase 第 0 层 / RaftBase / RaftInterface / 筏接触层）。</summary>
public enum SupportRaftKind
{
    None = 0,

    /// <summary>筏第 0 层：筏界面写法、<c>raft_angle_1st_layer</c>、首层流与 <c>raft_first_layer_density</c>，带护套、岛内不重排。</summary>
    FirstLayer = 1,

    /// <summary>筏基层与筏界面层里的柱子：基体写法、<c>raft_angle_base</c>、支撑密度。</summary>
    Base = 2,

    /// <summary>筏界面层：筏界面写法、<c>raft_interface_angle</c>、筏界面密度，不带护套。</summary>
    Interface = 3,

    /// <summary>筏接触层：顶部界面层数为 0 时用筏界面写法，否则用接触写法；筏界面角与密度，不出周边。</summary>
    Contact = 4,
}

/// <summary>
/// 一个支撑层：打印 Z（相对实例 z_b，与物体层同一网格）、层厚与各用途区域。有机树与同步层高的普通支撑都在物体层网格上，<see cref="ObjectLayer"/> 为同一实例第一个区域组中的层号。
/// 普通支撑自由层高时支撑层可以不在物体层网格上，<see cref="ObjectLayer"/> 为支撑层序号（只计非空层；最低层不在首层时从 1 起，使 0 只表示首层）；P7 按 <see cref="PrintZNm"/> 找输出层。
/// </summary>
public sealed record SupportLayer(int ObjectLayer, long PrintZNm, long ThicknessNm, IReadOnlyList<SupportArea> Areas)
{
    /// <summary>本层的出线单元（S6）：P6s 出线后填入，按输出列表顺序（规范序号即下标）。出线前为空。坐标为任务坐标（平移复用后为各实例自己的位置）。</summary>
    public IReadOnlyList<SupportPathUnit> Units { get; init; } = [];

    /// <summary>只有顶部接触的层（同层没有界面、过渡、底部接触）：该接触层的层底 Z（nm），否则 null。交错写法的界面序号照原版取托住它的层（层顶 = 此 Z）的序号 + 1，且不递增计数〔Lix：SupportCommon.cpp〕。
    /// 筏接触层另按 <see cref="SupportRaftKind.Contact"/> 判。</summary>
    public long? ContactOnlyBottomNm { get; init; }

    /// <summary>待熨烫的顶部接触区（原版 <c>polys_to_iron</c> = 本层顶部接触层的区域，在与同层界面合并之前取〔Lix 3bd21e04：SupportCommon.cpp〕）。只在开
    /// <c>support_ironing</c> 且有顶部界面层时填入，出线（<see cref="SupportPathPass"/>）时再与本层界面区求交；其余为空。</summary>
    public PolygonSet IronArea { get; init; } = PolygonSet.Empty;

    /// <summary>本层有不出线的接触类区域（有机树的底部接触：原版只作向上投影底部界面的种子，不在本层出线〔Lix：SupportCommon.cpp〕）。原版排界面序号时这样的层照样算作有界面的层，交错写法的奇偶因此要计入。</summary>
    public bool InterfaceSeed { get; init; }

    /// <summary>Bambu 版有机树中空树干里的闪电线（开折线，与 <see cref="Areas"/> 同一坐标）：组装时填入，出线（<see cref="SupportPathPass"/>）时扣去护套与接触类区域后按基体流出线并清空。
    /// Orca 版恒空。</summary>
    public IReadOnlyList<Point2[]> BambuLightning { get; init; } = [];

    /// <summary>本层之前（自上一个输出层起）只有底部接触种子、没有可出线区域而未输出的层数。原版这些层照样建成支撑层并计入界面序号，本引擎不输出空层，改由下一层带上，出线时先把计数推进这么多。</summary>
    public int SeedOnlyLayersBefore { get; init; }

    /// <summary>本层挤出所占的 Z 跨度：层厚与各块层厚（<see cref="SupportArea.HeightNm"/>）的最大者。安全检查按 (print_z − 跨度, print_z] 判 Z 重叠，偏严（自由层高合层后层厚取最小者，
    /// 较厚的块向下伸得更远）。</summary>
    public long ZSpanNm
    {
        get
        {
            long span = ThicknessNm;
            foreach (SupportArea a in Areas)
            {
                span = Math.Max(span, a.HeightNm);
            }

            return span;
        }
    }
}

/// <summary>支撑出线单元的种类：决定串接时的端点与能否反向（原版的实体与 can_reverse）。</summary>
public enum SupportUnitKind
{
    /// <summary>树身环（含锚点）：开放路径，从首点（锚点起点）进入，不得反向（原版 can_reverse = false）。</summary>
    TreeLoop = 0,

    /// <summary>双圈集合：先内圈（带锚点）后外圈，整体一个实体（原版 no_sort 集合），从第一条路径的首点进入，不重排、不反向。</summary>
    DoubleWall = 1,

    /// <summary>首层岛：周边与其后的填充整体一个实体（原版 no_sort 集合），从周边第 0 点进入，不重排、不反向。</summary>
    FirstLayerIsland = 2,

    /// <summary>界面 / 接触层的闭合周边：首末同点、从第 0 点进入，可反向（原版是闭合 ExtrusionPath、不是 loop）。</summary>
    ClosedPerimeter = 3,

    /// <summary>开放线（界面、过渡、非 default 基体的填充线与护套周边）：两端皆可进入、可反向。</summary>
    OpenLine = 4,

    /// <summary>经典树的挤出环（原版 ExtrusionLoop）：一条闭合路径（不重复首点）。串接端点首末皆为第 0 点、不反向；写出时从当前点在环上的最近点切开，末端剪去
    /// <see cref="SupportPathUnit.LoopClipNm"/>（seam_gap），按带间隙的环擦嘴。</summary>
    Loop = 5,

    /// <summary>经典树的不重排集合（原版 no_sort 的 ExtrusionEntityCollection）：从首条路径首点进入，按集合内次序原样输出、不反向；其中的闭合路径是挤出环，写出时照 <see cref="Loop"/>
    /// 从当前点切开、剪尾。</summary>
    Group = 6,
}

/// <summary>一个支撑出线单元（S6）：用途、逻辑耗材（null = 跟随当前，P7 按该层层内顺序解析）与路径（打印顺序，任务坐标）。</summary>
public sealed record SupportPathUnit(SupportUnitKind Kind, SupportAreaUse Use, FilamentId? Filament, IReadOnlyList<SlicerNet.Core.Paths.ExtrusionPath> Paths)
{
    /// <summary>挤出环（<see cref="SupportUnitKind.Loop"/>、<see cref="SupportUnitKind.Group"/> 中的闭合路径）写出时末端剪去的长度（nm；原版 seam_gap，开环剪尾时）。</summary>
    public long LoopClipNm { get; init; }

    /// <summary>单元已按原版层内次序排好（经典树：generate_toolpaths 末尾 chain_and_reorder）。写出时的串接不再按用途预排序，照原版 extrude_support 以输入次序作平局次序。</summary>
    public bool PreChained { get; init; }

    /// <summary>本单元所在块的层厚（nm；0 = 取第一条路径的层厚）：按重叠层降厚裁开后路径层厚各异，
    /// 层内次序仍按块的层厚排〔Lix 3bd21e04：SupportCommon.cpp add_nonempty_and_sort 在 modulate 之前按层厚排好〕。</summary>
    public long ItemHeightNm { get; init; }
}

/// <summary>一个物体的支撑界面规则：<c>support_interface_not_for_body</c> 与配置指定的界面耗材（null 为跟随当前），以及支撑耗材限定（null 为不限定；P7 解析跟随当前的支撑时只取通过限定的耗材）。
/// </summary>
/// <see cref="SmallByHead"/>：各头小支撑周边值不全相同时的按头表（null 为各头同值），P7 解析跟随当前的支撑后按解析出的头重判。
/// <see cref="BasePick"/>：基体跟随当前而本层没有可接手的耗材时补入本层的耗材（界面跟随当前时为 null）〔Lix 3bd21e04 ToolOrdering.cpp get_next_extruder〕。
public sealed record SupportInterfaceRule(bool NotForBody, FilamentId? InterfaceFilament, SupportRestriction? Restriction = null, SmallSupportHeads? SmallByHead = null,
    FilamentId? BasePick = null);

/// <summary>小支撑周边的按头表：头 h 的长度门限 2π·<c>small_support_perimeter_threshold</c>[h]（nm）、基体与界面的小周边速度（mm/s）；<see cref="BaseHead"/>、
/// <see cref="InterfaceHead"/> 为支撑阶段建路径时所用的头。原版在写出时按当前耗材所在头的工艺列判长度、取速度〔Lix 3bd21e04 GCode.cpp <c>NOZZLE_CONFIG</c>〕；只在各头值不全相同时建表。
/// </summary>
public sealed record SmallSupportHeads(double[] LengthNm, double[] BaseMmS, double[] InterfaceMmS, int BaseHead, int InterfaceHead)
{
    /// <summary>
    /// 跟随当前的支撑路径 <paramref name="path"/> 由头 <paramref name="head"/> 打印时的小周边速度：该头三项与建路径的头（界面类用途取 <see cref="InterfaceHead"/>，
    /// 其余取 <see cref="BaseHead"/>）全同时为路径原值；否则照原版按该头重判：长度 ≤ 门限时取速度（界面角色取界面速度，其余取基体速度；≤ 0 时不取），否则不取。
    /// </summary>
    public double? SpeedFor(Paths.ExtrusionPath path, int head, bool interfaceUse)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.Role == ExtrusionRole.Ironing)
        {
            return null; // 支撑熨烫不是支撑角色，原版不取小支撑周边速度〔Lix 3bd21e04：GCode.cpp !is_support(role)〕
        }

        int build = interfaceUse ? InterfaceHead : BaseHead;
        if (head < 0 || head >= LengthNm.Length || build < 0 || build >= LengthNm.Length
            || (LengthNm[head] == LengthNm[build] && BaseMmS[head] == BaseMmS[build] && InterfaceMmS[head] == InterfaceMmS[build]))
        {
            return path.SmallSupportSpeedMmS;
        }

        double v = path.Role == ExtrusionRole.SupportInterface ? InterfaceMmS[head] : BaseMmS[head];
        return LengthNm[head] > 0 && SupportToolpaths.Length(path.Points, path.Closed) <= LengthNm[head] && v > 0 ? v : null;
    }
}

/// <summary>一个实例的支撑层（按层号升序）。</summary>
/// <summary>支撑生成器（原版 PrintObjectSupportMaterial / TreeSupport 经典 / TreeSupport3D 有机）。</summary>
public enum SupportGenerator
{
    Normal,
    ClassicTree,
    OrganicTree,
}

public sealed record InstanceSupport(ObjectIndex ObjectIndex, InstanceIndex Instance, IReadOnlyList<SupportLayer> Layers);

/// <summary>P6s 的输出：按（物体，实例）升序的支撑层集合。支撑为空时 PB 等下游结果逐字节不变。</summary>
public sealed class SupportPlan
{
    private readonly InstanceSupport[] _instances;

    public SupportPlan(IReadOnlyList<InstanceSupport> instances)
    {
        ArgumentNullException.ThrowIfNull(instances);
        _instances = new InstanceSupport[instances.Count];
        for (int i = 0; i < _instances.Length; i++)
        {
            _instances[i] = instances[i] ?? throw new ArgumentException("null instance support", nameof(instances));
            if (i > 0)
            {
                InstanceSupport a = _instances[i - 1], b = _instances[i];
                int c = a.ObjectIndex.CompareTo(b.ObjectIndex);
                if (c > 0 || (c == 0 && a.Instance.CompareTo(b.Instance) >= 0))
                {
                    throw new ArgumentException("instance supports must be in ascending (object, instance) order (D-SUP-001 S1)", nameof(instances));
                }
            }
        }
    }

    /// <summary>没有任何支撑。</summary>
    public static SupportPlan Empty { get; } = new([]);

    /// <summary><c>support_interface_not_for_body</c>：界面耗材已指定、基体跟随当前时，基体不得用界面耗材。P7 解析跟随当前时读取。</summary>
    public bool InterfaceNotForBody { get; init; }

    /// <summary>配置指定的界面耗材（<c>support_interface_filament</c> &gt; 0 时；null 为跟随当前）。P7 解析跟随当前的基体时按它排除，不论本层有没有界面路径（从本层界面路径反推时，无界面的层排除失效）。
    /// </summary>
    public FilamentId? ConfiguredInterfaceFilament { get; init; }

    /// <summary>物体所在表项不是表项 0 而支撑生效的物体的界面规则（键为物体序号）：原版按本物体的配置解析〔Lix：PrintObject.cpp〕。不在其中的物体取 <see cref="InterfaceNotForBody"/> 与
    /// <see cref="ConfiguredInterfaceFilament"/>。</summary>
    public IReadOnlyDictionary<int, SupportInterfaceRule> ObjectInterfaceRules { get; init; } = new Dictionary<int, SupportInterfaceRule>();

    /// <summary>全局支撑设置的支撑耗材限定（null 为不限定；不在 <see cref="ObjectInterfaceRules"/> 中的物体取它）。</summary>
    public SupportRestriction? ConfiguredRestriction { get; init; }

    /// <summary>物体 <paramref name="obj"/> 的界面规则（见 <see cref="ObjectInterfaceRules"/>）。</summary>
    public SupportInterfaceRule InterfaceRuleOf(ObjectIndex obj) =>
        ObjectInterfaceRules.TryGetValue(obj.Value, out SupportInterfaceRule? r)
            ? r
            : new SupportInterfaceRule(InterfaceNotForBody, ConfiguredInterfaceFilament, ConfiguredRestriction, ConfiguredSmallByHead, ConfiguredBasePick);

    /// <summary>全局支撑设置的基体补入耗材（见 <see cref="SupportInterfaceRule.BasePick"/>）。</summary>
    public FilamentId? ConfiguredBasePick { get; init; }

    /// <summary>全局支撑设置的小支撑周边按头表（见 <see cref="SupportInterfaceRule.SmallByHead"/>）。</summary>
    public SmallSupportHeads? ConfiguredSmallByHead { get; init; }

    /// <summary>原版所用的支撑生成器（只用于原版进度）：整盘缺省值，<see cref="ObjectGenerators"/> 里的物体除外。有机树只筏本库走普通生成器，原版仍走有机树，记为
    /// <see cref="SupportGenerator.OrganicTree"/>。</summary>
    public SupportGenerator Generator { get; init; }

    /// <summary>与 <see cref="Generator"/> 不同的物体（键为物体序号）。</summary>
    public IReadOnlyDictionary<int, SupportGenerator> ObjectGenerators { get; init; } = new Dictionary<int, SupportGenerator>();

    /// <summary>物体 <paramref name="obj"/> 在原版所用的支撑生成器。</summary>
    public SupportGenerator GeneratorOf(ObjectIndex obj) => ObjectGenerators.TryGetValue(obj.Value, out SupportGenerator g) ? g : Generator;

    /// <summary>有机树中原版会长树的复用组（物体，参照实例）：悬垂最高层减去顶部 Z 距离层数后 &gt; 0〔Lix 3bd21e04 TreeSupport3D.cpp〕。只用于原版进度（有树报 60 / 69，无树有筏只报 69）。
    /// </summary>
    public IReadOnlyList<(ObjectIndex Object, InstanceIndex Reference)> OrganicTreeGroups { get; init; } = [];

    /// <summary>
    /// 两个实例的支撑 / 筏互相压叠（只压在对方的支撑或筏上，不碰对方物体截面）的第一处（S-SUP-002 0.2p 6.6，Q-0361 负责人 12-15 选 A）：
    /// 照原版照切，由 P7c 在没有更早的路径冲突时按它发原版的路径冲突严重警告（W-CHK-001）。null 为没有。
    /// </summary>
    public CrossSupportOverlapAt? CrossSupportOverlap { get; init; }

    public ReadOnlySpan<InstanceSupport> Instances => _instances;

    /// <summary>没有任何支撑区域。</summary>
    public bool IsEmpty
    {
        get
        {
            foreach (InstanceSupport s in _instances)
            {
                foreach (SupportLayer l in s.Layers)
                {
                    if (l.Areas.Count > 0)
                    {
                        return false;
                    }
                }
            }

            return true;
        }
    }
}

/// <summary>
/// 一个实例的支撑阻断 / 增强区：按实例第一个区域组的层网格切片，每层为该类全部零件截面之并（任务坐标）；经 <see cref="SupportStage.WithPaint"/>
/// 后再并入涂装支撑面〔Lix：PrintObject.cpp <c>project_and_append_custom_facets</c>〕。
/// <see cref="VerticalEnforcerPoints"/> 为涂装强制面中竖直三角形的重心（x、y 为任务坐标，z 为相对 z_b 的切片高度口径），只来自涂装、只有
/// <see cref="SupportStage.WithPaint"/> 填写〔Lix：TreeSupport.cpp〕。
/// </summary>
public sealed record SupportVolumeLayers(ObjectIndex ObjectIndex, InstanceIndex Instance, IReadOnlyList<PolygonSet> Blockers, IReadOnlyList<PolygonSet> Enforcers)
{
    public IReadOnlyList<Point3> VerticalEnforcerPoints { get; init; } = [];
}

/// <summary>两个实例的支撑 / 筏压叠的位置：A、B 为（物体序号，实例序号），按 6.6 的检查次序先查到的一方为 A；Z 为 A 方该支撑层的层底、层顶（nm）。</summary>
public sealed record CrossSupportOverlapAt(int ObjectA, int InstanceA, int ObjectB, int InstanceB, long BottomNm, long TopNm);
