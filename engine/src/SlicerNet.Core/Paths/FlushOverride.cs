using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.ToolChange;

namespace SlicerNet.Core.Paths;

/// <summary>区域在一层上的三部分：墙、纯内部稀疏填充、其余填充。</summary>
[Flags]
internal enum FlushParts : byte
{
    None = 0,
    Walls = 1,
    Sparse = 2,
    Rest = 4,
    All = Walls | Sparse | Rest,
}

/// <summary>一个部分的打印耗材与是否算改派（<paramref name="Overridden"/>：原版 set_extruder_override，进第一遍；否则为原耗材不在本层、由本层最后一个耗材代打，在第二遍）。</summary>
internal readonly record struct FlushTarget(FilamentId Filament, bool Overridden)
{
    /// <summary>"代打"逐路径：只有打印耗材不在本层集合中的路径交给 <see cref="Filament"/>（排序链末位），其余照原耗材。由 <see cref="FlushOverridePlan.Resolve"/> 解开。</summary>
    public bool MissingOnly { get; init; }
}

/// <summary>收集次序中跳过区域的墙 / 填充（该部分全可被改派，不进层耗材集合）。</summary>
internal readonly record struct CollectSkip(bool Walls, bool Fills);

/// <summary>一个区域三部分各自的打印耗材；null 为照常（按区域耗材或各用途耗材打印）。</summary>
internal readonly record struct FlushTargets(FlushTarget? Walls, FlushTarget? Sparse, FlushTarget? Rest)
{
    public FlushTarget? Of(FlushParts part) => part switch
    {
        FlushParts.Walls => Walls,
        FlushParts.Sparse => Sparse,
        FlushParts.Rest => Rest,
        _ => throw new ArgumentOutOfRangeException(nameof(part)),
    };
}

/// <summary>改派所需的配置。逐耗材数组按已配置的逻辑耗材（<see cref="FilamentMap.Count"/>）；<see cref="Region"/> 给区域配置表项的
/// <c>flush_into_infill</c>、<c>flush_into_objects</c> 生效值。</summary>
internal sealed class FlushSettings
{
    public required bool[] Soluble { get; init; }

    public required bool[] IsSupport { get; init; }

    /// <summary>逻辑耗材所在头的 <c>nozzle_diameter</c>，nm。</summary>
    public required long[] NozzleNm { get; init; }

    public required FilamentMap Map { get; init; }

    public required ToolOrderSettings Order { get; set; }

    public required Func<RegionConfigRef, (bool Infill, bool Objects)> Region { get; init; }

    /// <summary>区域配置表项的 <c>is_infill_first</c>（只对开了改派的表项为真）：改派的首 / 末耗材。</summary>
    public Func<RegionConfigRef, bool> InfillFirst { get; init; } = _ => false;

    /// <summary>有区域配置表项打开了两键之一；否则不求改派表（缺省作业不多做任何事）。</summary>
    public required bool AnyOn { get; init; }

    /// <summary>出塔（原版 <c>has_wipe_tower</c>）：不出塔时原版不跑塔规划，没有改派，只剩原耗材不在本层时由最后一个耗材代打。缺省为真。</summary>
    public bool TowerBuilt { get; init; } = true;

    /// <summary>P7 岛级路线的起点：原版 <c>Point(wipe_tower_x, wipe_tower_y)</c>，mm 数值直接作 nm 坐标；塔位写坏或缺省时取原点（只影响平局）。</summary>
    public Geo.Point2 TourStart { get; init; }

    /// <summary>实例级访问：<c>print_sequence</c> = by object 或 <c>print_order</c> = as_obj_list 时原版关岛级路线。</summary>
    public bool InstanceLevel { get; init; }

    internal IslandOrder IslandOrder { get; init; }
}

/// <summary>改派表的一个区域项输入：区域描述、三部分是否有路径、三部分本层各路径的打印耗材，以及只换刀的墙耗材（墙不可覆盖时计入层集合）。</summary>
internal readonly record struct FlushItem(int Group, int Region, RegionDescriptor Descriptor, FlushParts Present, FlushPartFilaments Filaments, IReadOnlyList<FilamentId> Reserved)
{
    /// <summary>本层有 Local-Z 拆分：整层不可覆盖（原版 <c>has_local_z_subdivision</c> 时 is_overriddable 恒假）。</summary>
    public bool LocalZLayer { get; init; }

    /// <summary>墙组成员号：原版一个 LayerRegion 为一个成员，成员按填充路径的（区域配置表项，用途耗材）区分。0 为区域描述本身，墙只属成员 0；其余成员只有填充。</summary>
    public int Member { get; init; }

    /// <summary>成员的区域配置表项；null 为区域描述的。</summary>
    public RegionConfigRef? MemberConfig { get; init; }

    /// <summary>成员的用途耗材；null 为区域描述的。</summary>
    public RoleFilaments? MemberRoles { get; init; }

    /// <summary>成员生效的区域配置表项（区域级键 <c>flush_into_infill</c>、<c>is_infill_first</c> 按它读）。</summary>
    public RegionConfigRef Config => MemberConfig ?? Descriptor.Config;

    /// <summary>成员的用途耗材（不带用途耗材时为 null）。</summary>
    public RoleFilaments? Roles => MemberRoles ?? Descriptor.Roles?.Filaments;
}

internal sealed record FlushPartFilaments(FilamentId[] Walls, FilamentId[] Sparse, FilamentId[] Rest)
{
    public FilamentId[] Of(FlushParts part) => part switch
    {
        FlushParts.Walls => Walls,
        FlushParts.Sparse => Sparse,
        FlushParts.Rest => Rest,
        _ => throw new ArgumentOutOfRangeException(nameof(part)),
    };
}

/// <summary>
/// 开子层的混色槽：原版先解析（子层组的槽在层集合里换成各分量）、再按最小冲刷排序、再按分量次序重排，之后才改派。
/// <see cref="Expand"/> 把子层组的槽换成分量，<see cref="Enforce"/> 按分量次序重排，<see cref="IsGroupSlot"/> 判子层组的槽；
/// <see cref="DontCare"/> 为解析前的"任意"层取值（−1 为不是"任意"层），<see cref="Resolve"/> 把耗材换成本层解析出的（子层组的槽不换）；
/// <see cref="FirstGroupLayer"/> 为第一个有子层组的输出层（没有时为 int.MaxValue）。
/// </summary>
internal sealed record FlushSlotHooks(Action<int, SortedSet<int>> Expand, Func<int, FilamentId[], FilamentId[]> Enforce, Func<int, int, bool> IsGroupSlot, int[]? DontCare, Func<int, int, int> Resolve, int FirstGroupLayer);

/// <summary>
/// 冲刷进填充 / 进物体的改派表。U1（Type2 塔）上不吸收冲刷量，只改派：可覆盖的部分不把区域耗材计入层集合；
/// 塔层上墙给本层第一个、填充按条件给最后一个同喷嘴直径的非可溶非支撑耗材；非塔层上区域耗材不在本层集合中的部分由本层最后一个耗材打印。
/// 层内顺序用 P7t 同一排序函数（<see cref="ToolchangePlanner.LayerOrders"/>），P7t 按块重算后须一致（<see cref="LayerToolpaths.FlushOrder"/>）。
/// </summary>
internal sealed class FlushOverridePlan
{
    /// <summary>本层没有与原耗材同喷嘴直径的非可溶工具（原版退到任意工具，我方回退原版）。</summary>
    public const string NozzleMismatchCode = "FLUSH_INTO_NOZZLE_MISMATCH";

    private readonly Dictionary<(int Group, int Region, int Member), FlushTargets>[] _targets;
    private readonly FilamentId[][] _orders;
    private readonly FilamentId[][] _chains;
    private readonly Func<int, int, bool>? _groupSlot;
    private readonly SortedSet<int>[] _sets;
    private readonly FilamentMap _map;
    private readonly int _checkUntil;
    private readonly bool[] _overridden;
    private readonly Dictionary<(int, int), CollectSkip>[] _skips;

    private FlushOverridePlan(Dictionary<(int, int, int), FlushTargets>[] targets, bool[] overridden, Dictionary<(int, int), CollectSkip>[] skips, FilamentId[][] orders,
        FilamentId[][] chains, Func<int, int, bool>? groupSlot, SortedSet<int>[] sets, FilamentMap map, int checkUntil)
    {
        _targets = targets;
        _chains = chains;
        _groupSlot = groupSlot;
        _overridden = overridden;
        _skips = skips;
        _orders = orders;
        _sets = sets;
        _map = map;
        _checkUntil = checkUntil;
    }

    /// <summary>第 <paramref name="layer"/> 层的层耗材集合（塔指定耗材插入前）。按用途耗材时集合中的耗材可能本层没有路径（其部分全被改派），原版照样换刀，P7 为它补只换刀的空块。</summary>
    public IReadOnlySet<int> Set(int layer) => _sets[layer];

    /// <summary>目标耗材的物理头（<c>filament_map</c>）。</summary>
    public ToolId ToolOf(FilamentId f) => _map.ToolOf(f);

    /// <summary>第 <paramref name="layer"/> 层的层内顺序（耗材序列）。</summary>
    public FilamentId[] Order(int layer) => _orders[layer];

    /// <summary>供 P7t 核对的层内顺序。混色子层组层起为 null：改派按层集合（含分量）求，P7t 把子层段排在名义块之前，此后各层起始耗材可不同，不再核对。</summary>
    public FilamentId[]? CheckOrder(int layer) => layer < _checkUntil ? _orders[layer] : null;

    /// <summary>本层有任一部分被改派（原版 <c>is_anything_overridden</c>）：有改派的层按墙圈分组的墙不按圈拆，整串按外墙、内墙用途解析。</summary>
    public bool AnyOverridden(int layer) => _overridden[layer];

    /// <summary>区域项在收集次序中跳过的部分（见 <see cref="SkipOf"/>）；无该项时都不跳过。</summary>
    public CollectSkip SkipAt(int layer, int group, int region) =>
        _skips[layer].TryGetValue((group, region), out CollectSkip k) ? k : default;

    /// <summary>收集次序跳过的部分：墙全可被改派时不收墙耗材、不按墙圈展开；填充全可被改派时不收填充耗材。与 <see cref="AddLayerFilaments"/> 同一判定。</summary>
    internal static CollectSkip SkipOf(in FlushItem it, FlushSettings s)
    {
        FlushParts ov = OverridableParts(it, s);
        FlushParts fills = it.Present & (FlushParts.Sparse | FlushParts.Rest);
        return new CollectSkip((it.Present & FlushParts.Walls) != 0 && (ov & FlushParts.Walls) != 0, fills != FlushParts.None && (fills & ~ov) == FlushParts.None);
    }

    /// <summary>一层各区域项的 <see cref="SkipOf"/>，键（组，区域下标）。区域拆成多个成员时合并：墙按成员 0，填充在各有填充的成员都跳过时才跳过。</summary>
    internal static Dictionary<(int Group, int Region), CollectSkip> SkipsOf(IReadOnlyList<FlushItem> items, FlushSettings s)
    {
        ArgumentNullException.ThrowIfNull(items);
        var map = new Dictionary<(int, int), CollectSkip>(items.Count);
        var fillsSeen = new HashSet<(int, int)>();
        foreach (FlushItem it in items)
        {
            CollectSkip k = SkipOf(it, s);
            bool hasFills = (it.Present & (FlushParts.Sparse | FlushParts.Rest)) != 0;
            if (map.TryGetValue((it.Group, it.Region), out CollectSkip cur))
            {
                bool fills = hasFills ? (fillsSeen.Contains((it.Group, it.Region)) ? cur.Fills && k.Fills : k.Fills) : cur.Fills;
                k = new CollectSkip(cur.Walls || k.Walls, fills);
            }

            if (hasFills)
            {
                fillsSeen.Add((it.Group, it.Region));
            }

            map[(it.Group, it.Region)] = k;
        }

        return map;
    }

    /// <summary>区域项（成员 <paramref name="member"/>）的三部分目标；无该项时返回 null。</summary>
    public FlushTargets? Targets(int layer, int group, int region, int member = 0) =>
        _targets[layer].TryGetValue((group, region, member), out FlushTargets t) ? t : null;

    /// <summary>一条路径的实际目标："只代打缺席耗材"时，路径耗材 <paramref name="own"/> 在本层排序链中（或为子层组的槽）则照原耗材（null），否则交排序链末位。</summary>
    public FlushTarget? Resolve(int layer, FlushTarget? target, FilamentId own)
    {
        if (target is not { MissingOnly: true } t)
        {
            return target;
        }

        return Array.IndexOf(_chains[layer], own) >= 0 || _groupSlot?.Invoke(layer, own.Value) == true ? null : new FlushTarget(t.Filament, false);
    }

    /// <summary>按输出层顺序求改派表。没有任何可覆盖的部分时返回 null；命中 <see cref="NozzleMismatchCode"/> 时抛运行期不支持。</summary>
    /// <summary>
    /// 解析前的"任意"层取值：原版 handle_dontcare_extruder 紧跟 collect_extruders、在混色解析之前，按区域耗材（含槽号）的层集合与排序链取上一层的最后一个耗材。
    /// 返回各层取值，−1 为不是"任意"层；没有可覆盖的部分时返回 null。
    /// </summary>
    /// <remarks>
    /// 有支撑时原版先把支撑耗材收进层集合再 handle_dontcare_extruder：<paramref name="support"/> 为各层解析前的显式支撑耗材，
    /// <paramref name="supportPin"/> 按本层集合给出支撑耗材限定钉入的耗材，<paramref name="supportAny"/> 为该层有支撑路径。
    /// </remarks>
    public static int[]? DontCare(IReadOnlyList<IReadOnlyList<FlushItem>> layers, FlushSettings s,
        IReadOnlyList<IReadOnlyCollection<int>>? support = null, Action<int, SortedSet<int>>? supportPin = null, bool[]? supportAny = null)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(s);
        if (!BaseSets(layers, s, out _, out SortedSet<int>[] baseSets))
        {
            return null;
        }

        for (int j = 0; j < baseSets.Length; j++)
        {
            if (support is not null)
            {
                baseSets[j].UnionWith(support[j]);
            }

            supportPin?.Invoke(j, baseSets[j]);
        }

        return DontCareOf(baseSets, j => HasPaths(layers[j]) || supportAny?[j] == true, s);
    }

    /// <summary>按解析前层集合求"任意"层取值：集合为空且 <paramref name="hasPaths"/> 为真的层取排序链上一层的最后一个耗材；−1 为不是"任意"层。</summary>
    public static int[] DontCareOf(SortedSet<int>[] baseSets, Func<int, bool> hasPaths, FlushSettings s)
    {
        ArgumentNullException.ThrowIfNull(baseSets);
        ArgumentNullException.ThrowIfNull(hasPaths);
        ArgumentNullException.ThrowIfNull(s);
        // 解析前的"任意"取值不带分组保序（混色槽与分组、冲刷同开且有"任意"层时可能与原版不同）。
        (_, SortedSet<int>[] sets, bool[] resolved, _, _) = RawOrders(baseSets.Length, hasPaths, s, baseSets, (_, d) => d);
        var result = new int[baseSets.Length];
        for (int j = 0; j < result.Length; j++)
        {
            result[j] = resolved[j] ? sets[j].Min : -1;
        }

        return result;
    }

    /// <summary>第 2 条的层集合（只按区域项，可覆盖的部分不计入）；没有可覆盖的部分时返回 null。支撑耗材限定按此集合钉入。</summary>
    public static SortedSet<int>[]? LayerBaseSets(IReadOnlyList<IReadOnlyList<FlushItem>> layers, FlushSettings s)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(s);
        return BaseSets(layers, s, out _, out SortedSet<int>[] baseSets) ? baseSets : null;
    }

    // 第 1 条：可覆盖判定；第 2 条：层集合。返回是否有可覆盖的部分。
    private static bool BaseSets(IReadOnlyList<IReadOnlyList<FlushItem>> layers, FlushSettings s, out FlushParts[][] overridable, out SortedSet<int>[] baseSets)
    {
        int n = layers.Count;
        overridable = new FlushParts[n][];
        baseSets = new SortedSet<int>[n];
        bool any = false;
        for (int j = 0; j < n; j++)
        {
            IReadOnlyList<FlushItem> items = layers[j];
            overridable[j] = new FlushParts[items.Count];
            baseSets[j] = [];
            for (int k = 0; k < items.Count; k++)
            {
                FlushItem it = items[k];
                FlushParts ov = OverridableParts(it, s);
                overridable[j][k] = ov;
                any |= ov != FlushParts.None;
                AddLayerFilaments(it, ov, baseSets[j]);
            }
        }

        return any;
    }

    /// <remarks>
    /// <paramref name="support"/>：各层的显式支撑耗材与限定钉入的耗材，不可覆盖，计入层集合（原版在可覆盖判定之前进集合）；
    /// <paramref name="supportFollow"/> 为该层有跟随当前的支撑（"任意"），集合为空时同样取上一层最后一个耗材。
    /// 与混色槽同用时 <paramref name="support"/> 为解析后的支撑耗材，"任意"层取值须按含支撑的解析前集合求（<see cref="DontCare"/>）。
    /// </remarks>
    /// <para>
    /// <paramref name="preserve"/>：各层按墙圈分组图案的收集次序（P7 <c>LayerPathPlanner.PreservedOrderOf</c>，没有为 null）。
    /// 求层序的空块层带上它，与 P7t 同用 <c>ToolchangePlanner.CustomOrder</c> 的保序分支（保序层不做冲刷排序、不旋转）；
    /// <paramref name="preserveAscending"/>（配置里有混色槽）时保序层改为本层耗材升序。
    /// </para>
    public static FlushOverridePlan? Build(IReadOnlyList<IReadOnlyList<FlushItem>> layers, FlushSettings s, FlushSlotHooks? slots = null,
        IReadOnlyList<IReadOnlyCollection<int>>? support = null, bool[]? supportFollow = null,
        IReadOnlyList<IReadOnlyList<FilamentId>?>? preserve = null, bool preserveAscending = false)
    {
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(s);
        int n = layers.Count;

        LayerToolpaths Preserved(int j, LayerToolpaths dummy)
        {
            if (preserve is null || j >= preserve.Count || preserve[j] is not { } order)
            {
                return dummy;
            }

            if (!preserveAscending)
            {
                return dummy.WithPreserveOrder(order);
            }

            var ascending = new SortedSet<FilamentId>();
            foreach (ToolBlock b in dummy.Blocks)
            {
                ascending.Add(b.Filament);
            }

            return dummy.WithPreserveOrder([.. ascending]);
        }

        bool any = BaseSets(layers, s, out FlushParts[][] overridable, out SortedSet<int>[] baseSets);
        if (!any)
        {
            return null;
        }

        for (int j = 0; j < n && support is not null; j++)
        {
            baseSets[j].UnionWith(support[j]);
        }

        bool LayerHasPaths(int j) => HasPaths(layers[j]) || (support is not null && support[j].Count > 0) || (supportFollow is not null && supportFollow[j]);

        FilamentId[][] orders;
        FilamentId[][] chains;
        SortedSet<int>[] sets;
        int lastEventLayer;
        if (slots is null)
        {
            (orders, sets, _, lastEventLayer, chains) = RawOrders(n, LayerHasPaths, s, baseSets, Preserved);
        }
        else
        {
            // 混色槽：用解析前的"任意"取值（DontCare），经本层解析换成物理耗材或保留子层组的槽；排序用解析后的集合（子层组的槽换成分量），
            // 整轮排完再按分量次序重排（重排不回头影响排序链）。给 P7 补空块的集合（Set）仍按区域耗材，不加只因展开才进来的分量。
            sets = new SortedSet<int>[n];
            var dummies = new LayerToolpaths[n];
            for (int j = 0; j < n; j++)
            {
                int dc = slots.DontCare is { } d && j < d.Length ? d[j] : -1;
                sets[j] = baseSets[j].Count == 0 && dc >= 0 ? [slots.Resolve(j, dc)] : baseSets[j];
                dummies[j] = Preserved(j, Dummy(j, Expanded(j, sets[j], slots), s.Map));
            }

            // 解析前后可覆盖判定不同（极少）而本层仍空时，照无槽时取当前耗材。
            orders = ToolchangePlanner.LayerOrders(dummies, s.Order, (j, current) =>
            {
                if (dummies[j].Blocks.Length > 0 || !LayerHasPaths(j))
                {
                    return null;
                }

                sets[j] = [current is FilamentId cur ? cur.Value : 0];
                dummies[j] = Dummy(j, sets[j], s.Map);
                return dummies[j];
            }, out lastEventLayer, out chains);
            for (int j = 0; j < n; j++)
            {
                orders[j] = slots.Enforce(j, orders[j]);
                chains[j] = slots.Enforce(j, chains[j]);
            }
        }

        var targets = new Dictionary<(int, int, int), FlushTargets>[n];
        var overridden = new bool[n];
        for (int j = 0; j < n; j++)
        {
            targets[j] = [];

            // "代打"按排序链次序（原版 lt.extruders，写出时才旋转）取首末与先后。
            FilamentId[] order = chains[j];
            bool tower = s.TowerBuilt && j <= lastEventLayer;
            IReadOnlyList<FlushItem> items = layers[j];
            for (int k = 0; k < items.Count; k++)
            {
                FlushItem it = items[k];
                FlushParts ov = overridable[j][k];
                if (ov == FlushParts.None)
                {
                    targets[j][(it.Group, it.Region, it.Member)] = new FlushTargets(null, null, null);
                    continue;
                }

                FlushTarget? Target(FlushParts part)
                {
                    if ((ov & part) == 0)
                    {
                        return null;
                    }

                    // 原耗材不在本层集合中、又没有改派的部分由本层最后一个耗材代打，不算改派；原版不看喷嘴直径，我方喷嘴直径不同时判 FLUSH_INTO_NOZZLE_MISMATCH。
                    FilamentId[] own = it.Filaments.Of(part);
                    FlushTarget? Usual()
                    {
                        // 子层组的槽不在层内顺序中（已换成分量），原版不交给最后一个耗材，留给子层段。
                        bool Present(FilamentId f) => Array.IndexOf(order, f) >= 0 || slots?.IsGroupSlot(j, f.Value) == true;
                        if (Array.TrueForAll(own, Present))
                        {
                            return null;
                        }

                        foreach (FilamentId f in own)
                        {
                            if (!Present(f) && Nozzle(s, order[^1].Value) != Nozzle(s, f.Value))
                            {
                                throw NozzleMismatch(j, f);
                            }
                        }

                        return new FlushTarget(order[^1], false) { MissingOnly = part != FlushParts.Walls };
                    }
                    if (!tower)
                    {
                        // 第 6 条：非塔层不改派（原版塔规划在最后一次换刀所在层后停止，不再调 ensure_perimeters_infills_order）。
                        return Usual();
                    }

                    // 墙给本层第一个（is_infill_first = 1 时最后一个）同喷嘴直径的非可溶耗材；is_infill_first = 1 时填充一律改派给第一个，否则按下面的条件。
                    bool infillFirst = s.InfillFirst(it.Config);
                    if (part == FlushParts.Walls)
                    {
                        return new FlushTarget(Matching(order, own[0], first: !infillFirst, s, j), true);
                    }

                    if (infillFirst)
                    {
                        return new FlushTarget(Matching(order, own[0], first: true, s, j), true);
                    }

                    // 填充（原样照搬原版括号位置）：条件写作 is_extruder_order(wall_extruder_id, last_nonsoluble || !has_extruder(sparse))，`||` 落在第二个参数内，该参数是 0 或 1 号耗材：
                    // 最后一个非可溶耗材不是 0 号（含没有）或稀疏填充耗材不在本层集合中时为 1 号，否则为 0 号。
                    // 外墙耗材不是该号且在本层顺序中先于它出现（或该号不在本层）时，给最后一个同喷嘴直径的非可溶耗材；否则不动。
                    RoleFilaments? roles = it.Roles; // 成员自己的用途耗材（原版 wall_extruder_id(region)、sparse_infill_filament_id(region) 按该 LayerRegion）
                    FilamentId wall = roles?.OuterWall ?? it.Descriptor.Filament;
                    FilamentId sparse = roles?.Sparse ?? it.Descriptor.Filament;
                    FilamentId? lastNonSoluble = null;
                    for (int q = order.Length - 1; q >= 0 && lastNonSoluble is null; q--)
                    {
                        if (NonSoluble(order[q], s))
                        {
                            lastNonSoluble = order[q];
                        }
                    }

                    bool inLayer = Array.IndexOf(order, sparse) >= 0;
                    var against = new FilamentId(lastNonSoluble is not FilamentId last || last.Value != 0 || !inLayer ? 1 : 0);

                    return IsBefore(order, wall, against) ? new FlushTarget(Matching(order, own[0], first: false, s, j), true) : Usual();
                }

                var ft = new FlushTargets(Target(FlushParts.Walls), Target(FlushParts.Sparse), Target(FlushParts.Rest));
                targets[j][(it.Group, it.Region, it.Member)] = ft;
                overridden[j] |= ft.Walls is { Overridden: true } || ft.Sparse is { Overridden: true } || ft.Rest is { Overridden: true };
            }
        }

        var skips = new Dictionary<(int, int), CollectSkip>[n];
        for (int j = 0; j < n; j++)
        {
            skips[j] = SkipsOf(layers[j], s);
        }

        return new FlushOverridePlan(targets, overridden, skips, orders, chains, slots?.IsGroupSlot, sets, s.Map, slots?.FirstGroupLayer ?? int.MaxValue);
    }

    /// <summary>
    /// 第 1 条（is_overriddable）：原耗材非可溶；另有非可溶、非支撑、同喷嘴直径的耗材；<c>flush_into_objects</c> = 1 时三部分都可覆盖，否则 <c>flush_into_infill</c> = 1 时只有稀疏填充可覆盖。
    /// 原耗材按用途：一个部分的各打印耗材都满足、且喷嘴直径相同时该部分可覆盖（原版逐路径集合判；部分内有的可覆盖有的不可时我方整部分不改派，已知差异）。
    /// </summary>
    private static FlushParts Overridable(in FlushItem it, FlushSettings s)
    {
        (bool infill, bool objects) = s.Region(it.Config);
        if ((!infill && !objects) || it.LocalZLayer)
        {
            return FlushParts.None;
        }

        FlushParts result = FlushParts.None;
        foreach (FlushParts part in (ReadOnlySpan<FlushParts>)[FlushParts.Walls, FlushParts.Sparse, FlushParts.Rest])
        {
            // 按墙圈分组的墙按整串解析的外墙、内墙耗材判（原版 is_overriddable 用 lt.extruder），与收集次序（SkipOf）同一口径。
            FilamentId[] own = part == FlushParts.Walls && it.Descriptor.Roles?.Rings is not null
                ? [it.Descriptor.FilamentOf(FilamentRole.OuterWall), it.Descriptor.FilamentOf(FilamentRole.InnerWall)]
                : it.Filaments.Of(part);
            if ((objects || part == FlushParts.Sparse) && Overridable(own, s))
            {
                result |= part;
            }
        }

        return result;
    }

    private static bool Overridable(FilamentId[] own, FlushSettings s)
    {
        if (own.Length == 0)
        {
            return true; // 无路径的部分（与 Present 相与后不起作用）
        }

        long nozzle = Nozzle(s, own[0].Value);
        foreach (FilamentId f in own)
        {
            if (Flag(s.Soluble, f.Value) || Nozzle(s, f.Value) != nozzle)
            {
                return false;
            }

            bool candidate = false;
            for (int g = 0; g < s.Soluble.Length && !candidate; g++)
            {
                candidate = g != f.Value && NonSoluble(new FilamentId(g), s) && Nozzle(s, g) == nozzle;
            }

            if (!candidate)
            {
                return false;
            }
        }

        return true;
    }

    // 空层放"任意"，取上一层的最后一个耗材；首个有物体的层为空时取初始工具（之后第一个有耗材的层的最小号，同 P7t）。
    // 每层只取一次值：原版先处理"任意"，再插入擦拭塔指定耗材，所以塔指定耗材的第二遍排序沿用第一遍的取值；P7t 由 <see cref="Set"/> 重算塔层范围时与第一遍一致。
    private static (FilamentId[][] Orders, SortedSet<int>[] Sets, bool[] Resolved, int LastEventLayer, FilamentId[][] Chains) RawOrders(
        int n, Func<int, bool> hasPaths, FlushSettings s, SortedSet<int>[] baseSets, Func<int, LayerToolpaths, LayerToolpaths> preserved)
    {
        var dummies = new LayerToolpaths[n];
        var sets = new SortedSet<int>[n];
        for (int j = 0; j < n; j++)
        {
            sets[j] = baseSets[j];
            dummies[j] = preserved(j, Dummy(j, sets[j], s.Map));
        }

        var resolved = new bool[n];
        FilamentId[][] orders = ToolchangePlanner.LayerOrders(dummies, s.Order, (j, current) =>
        {
            if (baseSets[j].Count > 0 || !hasPaths(j))
            {
                return null;
            }

            if (resolved[j])
            {
                return dummies[j];
            }

            resolved[j] = true;

            // 全部层都只有"任意"时没有当前耗材：原版 handle_dontcare_extruder(-1) 找不到非零耗材即返回、不再减 1，"任意"标记 0 原样当作 0 号耗材。
            // 0 号耗材不能接（可溶、支撑或喷嘴直径不同）时由 Matching 判 FLUSH_INTO_NOZZLE_MISMATCH 回退。
            int c = current is FilamentId cur ? cur.Value : 0;
            sets[j] = [c];
            dummies[j] = Dummy(j, sets[j], s.Map);
            return dummies[j];
        }, out int lastEventLayer, out FilamentId[][] chains);
        return (orders, sets, resolved, lastEventLayer, chains);
    }

    internal static FlushParts OverridableParts(in FlushItem it, FlushSettings s) => Overridable(it, s) & it.Present;

    /// <summary>区域项进本层耗材集合的耗材：墙有不可覆盖的：外墙、内墙耗材（含只换刀的内墙耗材）入层集合；填充有不可覆盖的：本层各填充用途的耗材都入层集合。混色槽按同一集合判槽是否在本层。</summary>
    internal static void AddLayerFilaments(in FlushItem it, FlushParts ov, SortedSet<int> set)
    {
        FlushParts fills = it.Present & (FlushParts.Sparse | FlushParts.Rest);
        if ((it.Present & FlushParts.Walls) != 0 && (ov & FlushParts.Walls) == 0)
        {
            Add(set, it.Filaments.Walls);
            foreach (FilamentId reservedWall in it.Reserved)
            {
                set.Add(reservedWall.Value);
            }
        }

        if (fills != FlushParts.None && (fills & ~ov) != FlushParts.None)
        {
            Add(set, (fills & FlushParts.Sparse) != 0 ? it.Filaments.Sparse : []);
            Add(set, (fills & FlushParts.Rest) != 0 ? it.Filaments.Rest : []);
        }
    }

    private static SortedSet<int> Expanded(int layer, SortedSet<int> set, FlushSlotHooks? slots)
    {
        if (slots is null)
        {
            return set;
        }

        var copy = new SortedSet<int>(set);
        slots.Expand(layer, copy);
        return copy;
    }

    private static void Add(SortedSet<int> set, FilamentId[] filaments)
    {
        foreach (FilamentId f in filaments)
        {
            set.Add(f.Value);
        }
    }

    /// <summary>nonsoluble_matching_extruder：按层内顺序从前（或从后）取第一个与原耗材同喷嘴直径的非可溶非支撑耗材；无则判不支持。</summary>
    private static FilamentId Matching(FilamentId[] order, FilamentId intended, bool first, FlushSettings s, int layer)
    {
        long nozzle = Nozzle(s, intended.Value);
        for (int q = 0; q < order.Length; q++)
        {
            FilamentId f = order[first ? q : order.Length - 1 - q];
            if (NonSoluble(f, s) && Nozzle(s, f.Value) == nozzle)
            {
                return f;
            }
        }

        throw NozzleMismatch(layer, intended);
    }

    private static PipelineFailureException NozzleMismatch(int layer, FilamentId intended) =>
        Unsupported(NozzleMismatchCode, FormattableString.Invariant($"layer={layer + 1};filament={intended.Value + 1}"),
            ("layer", (layer + 1).ToString(CultureInfo.InvariantCulture)), ("filament", (intended.Value + 1).ToString(CultureInfo.InvariantCulture)));

    /// <summary>is_extruder_order：a ≠ b 且 a 在层内顺序中先于 b 出现。</summary>
    private static bool IsBefore(FilamentId[] order, FilamentId a, FilamentId b)
    {
        if (a == b)
        {
            return false;
        }

        foreach (FilamentId f in order)
        {
            if (f == a)
            {
                return true;
            }

            if (f == b)
            {
                return false;
            }
        }

        return false;
    }

    private static bool HasPaths(IReadOnlyList<FlushItem> items)
    {
        foreach (FlushItem it in items)
        {
            if (it.Present != FlushParts.None)
            {
                return true;
            }
        }

        return false;
    }

    private static bool NonSoluble(FilamentId f, FlushSettings s) => !Flag(s.Soluble, f.Value) && !Flag(s.IsSupport, f.Value);

    private static bool Flag(bool[] v, int f) => (uint)f < (uint)v.Length && v[f];

    private static long Nozzle(FlushSettings s, int f) =>
        (uint)f < (uint)s.NozzleNm.Length ? s.NozzleNm[f] : throw new InvalidOperationException("filament " + (f + 1).ToString(CultureInfo.InvariantCulture) + " has no nozzle diameter");

    /// <summary>只含耗材号（升序、空路径块）的层，供共用排序函数使用（排序只看块的耗材）。</summary>
    private static LayerToolpaths Dummy(int layer, SortedSet<int> set, FilamentMap map)
    {
        var blocks = new List<ToolBlock>(set.Count);
        foreach (int f in set)
        {
            var id = new FilamentId(f);
            blocks.Add(new ToolBlock(id, map.ToolOf(id), []));
        }

        return new LayerToolpaths(layer, 0, blocks);
    }

    private static PipelineFailureException Unsupported(string code, string value, params Messages.MessageArg[] args)
    {
        SupportReason reason = SupportReason.Of("dynamic", code, value, code, args);
        return PipelineFailureException.Unsupported(LayerPathPlanner.RuntimeUnsupportedCode, reason);
    }
}
