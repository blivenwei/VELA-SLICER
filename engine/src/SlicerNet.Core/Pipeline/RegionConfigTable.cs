using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Mdl.ThreeMf;
using SlicerNet.Core.Model;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.Text;
using ImportReport = SlicerNet.Core.Config.ImportReport;

namespace SlicerNet.Core.Pipeline;

/// <summary>
/// 区域配置表：P1 顺序代码静态枚举每个可打印零件的配置组合（零件 + 包围盒两两相交的修饰体子集），按层级叠加（基础层 → 物体 → 零件 → 高度范围 → 各修饰体）
/// 求生效配置，按 A 类键的生效文本去重编号。表项 0 为运行的基础配置；编号按首次出现的次序分配，与调度无关。
/// 高度范围是组合的又一维（<see cref="HeightRangeIntervals"/>）：范围只叠加到零件，修饰体从所在段的零件区域出发〔Lix PrintObject.cpp <c>region_config_from_model_volume</c>〕。
/// </summary>
internal sealed class RegionConfigTable : IRegionCombos
{
    private readonly Dictionary<(int Obj, int Part, int Range, string Mods), ComboResult> _combos = [];
    private readonly Dictionary<int, HeightRangeInterval[]> _intervals = [];
    private readonly HashSet<(int Obj, int Part)> _inertModifiers = [];
    private readonly Dictionary<int, RangeLayerHeight[]> _rangeHeights = [];
    private readonly Dictionary<int, long[]> _layerProfiles = [];
    private readonly Dictionary<int, long> _minLayers = [];
    private readonly Dictionary<int, long> _objectLayers = [];
    private readonly Dictionary<int, int> _objectEntries = [];
    private readonly SortedSet<int> _usedEntries = [];
    private readonly Dictionary<int, SortedSet<int>> _entriesOfObject = [];
    private readonly HashSet<int> _objectsSplit = []; // 有修饰体、高度范围段、修饰体子组合或跨耗材共墙的物体
    private readonly Dictionary<int, IReadOnlyDictionary<string, string>> _objectSpeeds = [];
    private readonly Dictionary<(int Obj, int Part), List<FilamentId>> _filaments = [];
    private readonly HashSet<int> _objectsWithCombos = [];
    private readonly List<ExpandedConfig> _entries = [];
    private readonly Dictionary<int, Dictionary<(int Config, FilamentId Filament, RoleFilaments Roles), int>> _regionOrder = [];
    private readonly Dictionary<int, VolumeRegionEntry[][]> _volumeRegions = [];
    private readonly Dictionary<(int Obj, int Part, int Range, string Mods, int Filament), ComboResult> _painted = [];
    private readonly Dictionary<int, List<(ComboResult Combo, int Painted)>> _paintRegions = [];
    private readonly Dictionary<int, SortedDictionary<int, (FilamentId Filament, bool Text)>> _filamentModifiers = [];
    private readonly Dictionary<(int Entry, int Obj, int Part), int> _taggedEntries = [];
    private readonly Dictionary<int, (int Object, int Part)> _entryPart = [];

    // 表项的区域配置类（原版 PrintRegionConfig 相等即同一打印区域，PrintApply.cpp get_create_region 按配置哈希复用）：读到的区域类键（用途耗材六键除外，
    // 它们另由区域身份中的用途耗材比较）文本相同的表项同类；逐零件渐变另编号的表项各自成类。下标即表项号。
    private readonly List<int> _entryClass = [0];

    private RegionConfigTable(ExpandedConfig baseConfig) => _entries.Add(baseConfig);

    /// <summary>表项（下标即 <see cref="RegionConfigRef.Index"/>）。</summary>
    public IReadOnlyList<ExpandedConfig> Entries => _entries;

    public SortedSet<string> DifferingRegionKeys { get; } = new(StringComparer.Ordinal);

    public List<string> ModifierBlockers { get; } = [];

    /// <summary>
    /// 螺旋花瓶下多耗材或墙不兼容的物体（每条一句说明）〔Lix Print.cpp：物体用到多个耗材，或多个区域且与区域 0 墙不兼容，原版报错拒切〕；
    /// P2 判 SPIRAL_MODE_REFUSED。
    /// </summary>
    public List<string> SpiralMultiMaterial { get; } = [];

    public SortedSet<int>[] ObjectFilaments { get; private set; } = [];

    /// <summary>各物体各配置组合解析后的六个用途耗材（逻辑耗材下标）：并入 U_all（修饰体上显式写 0 会把用途改回基础耗材）。</summary>
    public SortedSet<int>[] ObjectRoleFilaments { get; private set; } = [];

    /// <summary><see cref="ObjectRoleFilaments"/> 按来源分两份：零件基础区域解析出的为"自身用途"，叠了修饰体层或高度范围层的表项解析出的为"其他用途"；两份之并即 <see
    /// cref="ObjectRoleFilaments"/>。</summary>
    internal SortedSet<int>[] ObjectOwnRoleFilaments { get; private set; } = [];

    /// <summary>见 <see cref="ObjectOwnRoleFilaments"/>。</summary>
    internal SortedSet<int>[] ObjectOtherRoleFilaments { get; private set; } = [];

    private readonly Dictionary<(int Object, int Part), SortedSet<int>> _outerWalls = [];

    internal IReadOnlyCollection<int> OuterWallFilaments(int obj, int part) =>
        _outerWalls.TryGetValue((obj, part), out SortedSet<int>? set) ? set : [];

    /// <summary>各物体各区域的合层读数与六个用途耗材：体积区域与涂色区域按表项逐项，同值只记一次。P2 据此判物体有没有合层区域；混色虚拟号不展开（虚拟耗材不合层）。某区域的墙圈数、顶 / 底壳层或稀疏密度读不出时该物体为 null（P2 按可能合层）。</summary>
    public HashSet<(Slicing.MultiHead.RegionRunPass.RegionConfig Config, RoleFilaments Roles)>?[] ObjectRegionPitch { get; private set; } = [];

    public List<ConfigUnsupportedReason> LayerErrors { get; } = [];

    public List<SupportReason> ExtruderReasons { get; } = [];

    public List<SupportReason> RangeReasons { get; } = [];

    /// <summary>
    /// 有高度范围的物体（物体下标）各范围的层高，按 (min, max) 升序、同键只留最后一个〔Lix：<c>t_layer_config_ranges</c> 为有序映射〕。
    /// 物体有范围即在表中（原版 <c>has_custom_layering</c>），不论层高是否等于物体层高。
    /// </summary>
    public IReadOnlyDictionary<int, RangeLayerHeight[]> RangeHeights => _rangeHeights;

    public IReadOnlyDictionary<int, long[]> LayerProfiles => _layerProfiles;

    /// <summary>有高度范围或层高曲线的物体的 <c>min_layer_height</c>（nm）：生成器的探测高度取层底 + 它的一半。照原版无支撑时的求法：可打印零件所用各耗材 <c>min_layer_height</c>（0 取 0.07
    /// mm，不小于 0.01 mm）的最大值，再与 <c>layer_height</c> 取小〔Lix Slicing.cpp、PrintObject.cpp〕。读不出的元素不计入。</summary>
    public IReadOnlyDictionary<int, long> ProbeMinLayers => _minLayers;

    /// <summary>物体层高与工艺层高不同的物体的物体层高 H_o（nm，可为 ≤ 0，由 P2 报错）。零件上的 <c>layer_height</c> 照原版不起作用〔Lix PrintObject.cpp〕。</summary>
    public IReadOnlyDictionary<int, long> ObjectLayers => _objectLayers;

    /// <summary>各物体的一个表项下标：该物体第一个可打印零件、第一段、不含修饰体的组合所在表项。物体类键只在物体层起作用，P3 / P4 按它读切片参数与尺寸补偿。没有可打印组合的物体不在表中（取表项 0）。</summary>
    public IReadOnlyDictionary<int, int> ObjectEntries => _objectEntries;

    public IReadOnlySet<int> UsedEntries => _usedEntries;

    /// <summary>各物体物体层自己写了的 brim 速度键与原文，同键取后出现的。自动 brim 宽度的物体速度按"物体写了哪些键"覆盖，与值是否等于全局无关，也不看零件层〔Lix Model.cpp：只遍历
    /// <c>ModelObject::config</c>〕。</summary>
    public IReadOnlyDictionary<int, IReadOnlyDictionary<string, string>> ObjectSpeedSettings => _objectSpeeds;

    public bool HasCombos(ObjectIndex obj) => _objectsWithCombos.Contains(obj.Value);

    public RegionConfigRef? UniformEntry(ObjectIndex obj) =>
        !_objectsSplit.Contains(obj.Value) && _entriesOfObject.TryGetValue(obj.Value, out SortedSet<int>? set) && set.Count == 1 && set.Min != 0
            ? new RegionConfigRef(set.Min)
            : null;

    bool IRegionCombos.SameEntries(ObjectIndex a, ObjectIndex b) =>
        a == b
        || (_entriesOfObject.TryGetValue(a.Value, out SortedSet<int>? x) && _entriesOfObject.TryGetValue(b.Value, out SortedSet<int>? y) && x.SetEquals(y)
            && _paintRegions.GetValueOrDefault(a.Value, []).SequenceEqual(_paintRegions.GetValueOrDefault(b.Value, []))
            && _filamentModifiers.GetValueOrDefault(a.Value, []).SequenceEqual(_filamentModifiers.GetValueOrDefault(b.Value, [])));

    IReadOnlyDictionary<int, (FilamentId Filament, bool Text)>? IRegionCombos.FilamentModifiers(ObjectIndex obj) => _filamentModifiers.GetValueOrDefault(obj.Value);

    public bool EmptyVolumeEntry(RegionConfigRef entry) =>
        entry.Index >= 0 && entry.Index < _entries.Count && IsEmptyVolume(_entries[entry.Index].Effective);

    public ComboResult? Resolve(ObjectIndex obj, long sliceZNm, PartIndex part, ReadOnlySpan<PartIndex> modifiers)
    {
        int range = _intervals.TryGetValue(obj.Value, out HeightRangeInterval[]? intervals) ? HeightRangeIntervals.IndexOf(intervals, sliceZNm) : 0;
        return _combos.TryGetValue((obj.Value, part.Value, range, Key(obj.Value, part.Value, range, modifiers)), out ComboResult r) ? r : null;
    }

    public IReadOnlyCollection<int> RoleFilamentsOf(ObjectIndex obj) => ObjectRoleFilaments[obj.Value];

    public IReadOnlyList<FilamentId> FilamentsOf(ObjectIndex obj, PartIndex part) =>
        _filaments.TryGetValue((obj.Value, part.Value), out List<FilamentId>? list) ? list : [];

    public int RegionOrder(ObjectIndex obj, ComboResult result) =>
        _regionOrder.TryGetValue(obj.Value, out var order) && order.TryGetValue((result.Config.Index, result.Filament, result.Roles), out int id) ? id : -1;

    /// <summary>登记一个区域身份并返回其原版区域号：已登记的身份取原号；与已登记身份同类（表项区域配置类相同、用途耗材相同；区域耗材不比）的取那一项的号，不另占号〔Lix PrintApply.cpp
    /// get_create_region：PrintRegionConfig 相等即复用同一打印区域〕；否则新号为现有最大号 + 1。</summary>
    private int AddRegion(Dictionary<(int Config, FilamentId Filament, RoleFilaments Roles), int> order, (int Config, FilamentId Filament, RoleFilaments Roles) id)
    {
        if (order.TryGetValue(id, out int rank))
        {
            return rank;
        }

        int cls = _entryClass[id.Config];
        int next = 0;
        foreach (KeyValuePair<(int Config, FilamentId Filament, RoleFilaments Roles), int> kv in order)
        {
            if (_entryClass[kv.Key.Config] == cls && kv.Key.Roles == id.Roles)
            {
                order.Add(id, kv.Value);
                return kv.Value;
            }

            next = Math.Max(next, kv.Value + 1);
        }

        order.Add(id, next);
        return next;
    }

    /// <summary>物体的全部打印区域按原版区域号排列（体积区域在前、涂色区域续号在后）；每项为表项与六个用途耗材。头块线宽注释按它逐区域写一组。</summary>
    public IReadOnlyList<(RegionConfigRef Config, RoleFilaments Roles)> RegionsInOrder(ObjectIndex obj)
    {
        if (!_regionOrder.TryGetValue(obj.Value, out Dictionary<(int Config, FilamentId Filament, RoleFilaments Roles), int>? order))
        {
            return [];
        }

        int count = 0;
        foreach (KeyValuePair<(int Config, FilamentId Filament, RoleFilaments Roles), int> kv in order)
        {
            count = Math.Max(count, kv.Value + 1);
        }

        var list = new (RegionConfigRef Config, RoleFilaments Roles)[count];
        var set = new bool[count];
        foreach (KeyValuePair<(int Config, FilamentId Filament, RoleFilaments Roles), int> kv in order)
        {
            if (!set[kv.Value] || kv.Key.Config < list[kv.Value].Config.Index)
            {
                list[kv.Value] = (new RegionConfigRef(kv.Key.Config), kv.Key.Roles); // 同类区域共用一个号（原版只有一个打印区域），取表项号最小的一项
                set[kv.Value] = true;
            }
        }

        return list;
    }

    public IReadOnlyList<VolumeRegionEntry>? VolumeRegions(ObjectIndex obj, long sliceZNm)
    {
        if (!_volumeRegions.TryGetValue(obj.Value, out VolumeRegionEntry[][]? byRange))
        {
            return null;
        }

        int range = _intervals.TryGetValue(obj.Value, out HeightRangeInterval[]? intervals) ? HeightRangeIntervals.IndexOf(intervals, sliceZNm) : 0;
        return range >= 0 && range < byRange.Length ? byRange[range] : null;
    }

    public ComboResult? Painted(ObjectIndex obj, long sliceZNm, PartIndex part, ReadOnlySpan<PartIndex> modifiers, FilamentId painted)
    {
        if (!_paintRegions.ContainsKey(obj.Value))
        {
            return null;
        }

        int range = _intervals.TryGetValue(obj.Value, out HeightRangeInterval[]? intervals) ? HeightRangeIntervals.IndexOf(intervals, sliceZNm) : 0;
        return _painted.TryGetValue((obj.Value, part.Value, range, Key(obj.Value, part.Value, range, modifiers), painted.Value), out ComboResult r) ? r : null;
    }

    public ComboResult? PaintedOf(ObjectIndex obj, long sliceZNm, ComboResult parent, Func<PartIndex, bool> paintedPart, FilamentId painted)
    {
        if (!_paintRegions.ContainsKey(obj.Value))
        {
            return null;
        }

        int range = _intervals.TryGetValue(obj.Value, out HeightRangeInterval[]? intervals) ? HeightRangeIntervals.IndexOf(intervals, sliceZNm) : 0;
        (int Part, string Mods)? best = null;
        foreach (KeyValuePair<(int Obj, int Part, int Range, string Mods), ComboResult> kv in _combos)
        {
            (int o, int part, int r, string mods) = kv.Key;
            if (o != obj.Value || r != range || !paintedPart(new PartIndex(part)) || kv.Value.Config != parent.Config || kv.Value.Filament != parent.Filament || kv.Value.Roles != parent.Roles)
            {
                continue;
            }

            if (best is null || part < best.Value.Part || (part == best.Value.Part && string.CompareOrdinal(mods, best.Value.Mods) < 0))
            {
                best = (part, mods);
            }
        }

        return best is { } b && _painted.TryGetValue((obj.Value, b.Part, range, b.Mods, painted.Value), out ComboResult res) ? res : null;
    }

    public IReadOnlyList<(ComboResult Combo, int Painted)> PaintRegions(ObjectIndex obj) =>
        _paintRegions.TryGetValue(obj.Value, out List<(ComboResult Combo, int Painted)>? list) ? list : [];

    /// <summary>
    /// 两张表第一处不同的名字，相同时为 null（D-PERF-012 3.3）：表项的键值由各阶段的读取记录比，这里只比表项的展开布局与表的结构；
    /// 直接读表项键的 <see cref="EmptyVolumeEntry"/> 按表项逐个求值比较；<see cref="ComboResult.SparseDensityPercent"/> 只用来在同一物体的组合之间比大小，比次序。
    /// <see cref="ObjectRegionPitch"/> 只有 P2 读（经 <see cref="SupportInputs.ObjectRegionPitch"/>），不比。
    /// </summary>
    internal static string? Difference(RegionConfigTable a, RegionConfigTable b)
    {
        if (!SliceBase.Each(a._entries, b._entries, static (x, y) => x.SameLayout(y)) || !SliceBase.Items(a._entryClass, b._entryClass))
        {
            return "entries";
        }

        for (int e = 0; e < a._entries.Count; e++)
        {
            if (a.EmptyVolumeEntry(new RegionConfigRef(e)) != b.EmptyVolumeEntry(new RegionConfigRef(e)))
            {
                return nameof(EmptyVolumeEntry);
            }
        }

        if (!SliceBase.Pairs(a._combos, b._combos, SameCombo) || !SliceBase.Pairs(a._painted, b._painted, SameCombo)
            || !SliceBase.Pairs(a._paintRegions, b._paintRegions, static (x, y) => SliceBase.Each(x, y, static (p, q) => p.Painted == q.Painted && SameCombo(p.Combo, q.Combo))))
        {
            return "combos";
        }

        if (!SameDensityOrder(a, b))
        {
            return "density order";
        }

        if (!SliceBase.Pairs(a._intervals, b._intervals, SliceBase.Items) || !SliceBase.Pairs(a._rangeHeights, b._rangeHeights, SliceBase.Items)
            || !SliceBase.Pairs(a._layerProfiles, b._layerProfiles, SliceBase.Items) || !SliceBase.Pairs(a._minLayers, b._minLayers, Same) || !SliceBase.Pairs(a._objectLayers, b._objectLayers, Same))
        {
            return "layers";
        }

        if (!a._inertModifiers.SetEquals(b._inertModifiers) || !SliceBase.Pairs(a._objectEntries, b._objectEntries, Same) || !a._usedEntries.SetEquals(b._usedEntries)
            || !SliceBase.Pairs(a._entriesOfObject, b._entriesOfObject, Sets) || !a._objectsSplit.SetEquals(b._objectsSplit) || !a._objectsWithCombos.SetEquals(b._objectsWithCombos)
            || !SliceBase.Pairs(a._taggedEntries, b._taggedEntries, Same) || !SliceBase.Pairs(a._entryPart, b._entryPart, Same)
            || !SliceBase.Pairs(a._filamentModifiers, b._filamentModifiers, static (x, y) => x.SequenceEqual(y)))
        {
            return "objects";
        }

        if (!SliceBase.Pairs(a._objectSpeeds, b._objectSpeeds, static (x, y) => SliceBase.Pairs(x, y, static (p, q) => p == q)))
        {
            return "object speeds";
        }

        if (!SliceBase.Pairs(a._filaments, b._filaments, SliceBase.Items) || !SliceBase.Pairs(a._regionOrder, b._regionOrder, static (x, y) => SliceBase.Pairs(x, y, Same))
            || !SliceBase.Pairs(a._volumeRegions, b._volumeRegions, SliceBase.Lists) || !SliceBase.Pairs(a._outerWalls, b._outerWalls, Sets))
        {
            return "regions";
        }

        if (!SliceBase.Each(a.ObjectFilaments, b.ObjectFilaments, Sets) || !SliceBase.Each(a.ObjectRoleFilaments, b.ObjectRoleFilaments, Sets)
            || !SliceBase.Each(a.ObjectOwnRoleFilaments, b.ObjectOwnRoleFilaments, Sets) || !SliceBase.Each(a.ObjectOtherRoleFilaments, b.ObjectOtherRoleFilaments, Sets))
        {
            return "object filaments";
        }

        return a.DifferingRegionKeys.SetEquals(b.DifferingRegionKeys) && SliceBase.Items(a.ModifierBlockers, b.ModifierBlockers) && SliceBase.Items(a.SpiralMultiMaterial, b.SpiralMultiMaterial)
            && SliceBase.Items(a.LayerErrors, b.LayerErrors) && SliceBase.SameReasons(a.ExtruderReasons, b.ExtruderReasons) && SliceBase.SameReasons(a.RangeReasons, b.RangeReasons)
            ? null : "reasons";

        static bool Same<T>(T x, T y) => EqualityComparer<T>.Default.Equals(x, y);

        static bool Sets(SortedSet<int> x, SortedSet<int> y) => x.SetEquals(y);

        static bool SameCombo(ComboResult x, ComboResult y) => x with { SparseDensityPercent = 0 } == y with { SparseDensityPercent = 0 };
    }

    // 同一物体任意两个组合的密度大小关系在两张表里相同（SlicingStages.Combos 只取一组里密度最大的，相等取前者）。
    private static bool SameDensityOrder(RegionConfigTable a, RegionConfigTable b)
    {
        var pairs = new SortedDictionary<int, HashSet<(double A, double B)>>();
        void Add(int obj, double x, double y)
        {
            if (!pairs.TryGetValue(obj, out HashSet<(double, double)>? set))
            {
                pairs.Add(obj, set = []);
            }

            set.Add((x, y));
        }

        foreach (KeyValuePair<(int Obj, int Part, int Range, string Mods), ComboResult> kv in a._combos)
        {
            Add(kv.Key.Obj, kv.Value.SparseDensityPercent, b._combos[kv.Key].SparseDensityPercent);
        }

        foreach (KeyValuePair<(int Obj, int Part, int Range, string Mods, int Filament), ComboResult> kv in a._painted)
        {
            Add(kv.Key.Obj, kv.Value.SparseDensityPercent, b._painted[kv.Key].SparseDensityPercent);
        }

        foreach (KeyValuePair<int, List<(ComboResult Combo, int Painted)>> kv in a._paintRegions)
        {
            for (int k = 0; k < kv.Value.Count; k++)
            {
                Add(kv.Key, kv.Value[k].Combo.SparseDensityPercent, b._paintRegions[kv.Key][k].Combo.SparseDensityPercent);
            }
        }

        foreach (HashSet<(double A, double B)> set in pairs.Values)
        {
            foreach ((double x, double y) in set)
            {
                foreach ((double p, double q) in set)
                {
                    if (x.CompareTo(p) != y.CompareTo(q))
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    /// <summary>P1 的输入（M4Inputs 内部给出）。</summary>
    internal sealed record BuildInput(
        Scene Scene,
        PreparedScene Prepared,
        IReadOnlyList<ConfigLayer> BaseLayers,
        EffectiveConfig BaseEffective,
        ExpandedConfig BaseConfig,
        ImportReport Report,
        Func<IReadOnlyList<KeyValuePair<string, string>>, string, ConfigDocument> SettingsDocument,
        Func<int, int, FilamentId?> PartFilament,
        int FilamentCount,
        IReadOnlySet<string> RegionReadKeys,
        Func<int, int> HeadOfFilament,
        List<(string Code, Messages.MessageText Message)> Diagnostics,
        string ExtruderReasonCode,
        Mixed.MixedSlicing? Mixed = null,
        IReadOnlySet<int>? PerPartSlots = null)
    {
        // PerPartSlots：开逐零件渐变的混色槽（1 起，MixedSlotSetup.TrackedSlots 的 perPart）。
        /// <summary>零件 / 修饰体 / 高度范围的 <c>extruder</c> 与六键的收回上限：有混色时为 N + 启用行数（虚拟号保留，原版按总耗材数夹取〔Lix PrintApply.cpp、PrintObject.cpp〕），否则为
        /// N。涂色区域按物理耗材与物体涂到的虚拟号建。</summary>
        public int IdLimit => Mixed?.Total ?? FilamentCount;
    }

    internal const string ModifierObjectKeyInfo = "I-MT2-MODIFIER-OBJKEY";

    internal const string RangeObjectKeyInfo = "I-SLC-RANGE-OBJKEY";

    internal const string RangeNoLayerHeightInfo = "I-SLC-RANGE-NOLH";

    internal const string RangeExtruderCode = "RANGE_EXTRUDER_INVALID";

    internal const string RangeLayerHeightCode = "RANGE_LAYER_HEIGHT";

    internal static RegionConfigTable Build(BuildInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var table = new RegionConfigTable(input.BaseConfig);
        string[] aKeys = [.. input.RegionReadKeys.Where(k => RegionKeyClasses.RegionKeys.Contains(k)).Order(StringComparer.Ordinal)];
        // C 类不含键目录登记为不起作用 / 未生效的键：全局值也不起作用，修饰体、高度范围上不同不判 PER_PART_SETTINGS。
        string[] cKeys = [.. RegionKeyClasses.RegionKeys.Where(k => !input.RegionReadKeys.Contains(k) && !KeyCatalog.HasNoEffect(k)).Order(StringComparer.Ordinal)];
        string[] sigKeys = RegionKeyClasses.WallCompatKeys;
        // 表项的签名另含物体级的 layer_height 与逐物体生效的物体类键，以及按用途耗材六键：带这些值的区域单独成表项，P5 / P6 / P2 的区域视图读到物体值；写了用途键的区域不落在表项 0。
        string[] entryKeys = [.. aKeys.Append("layer_height").Concat(RegionKeyClasses.PerObjectKeys).Concat(RoleFilaments.Keys).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        string[] stateKeys = [.. RegionKeyClasses.RegionKeys.Concat(entryKeys).Concat(sigKeys).Concat(RegionKeyClasses.WallHeadSpeedKeys).Append("sparse_infill_density").Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        var entryOf = new Dictionary<string, int>(StringComparer.Ordinal) { [Text(input.BaseEffective, entryKeys)] = 0 };
        string[] classKeys = [.. aKeys.Where(k => Array.IndexOf(RoleFilaments.Keys, k) < 0)];
        var classOf = new Dictionary<string, int>(StringComparer.Ordinal) { [Text(input.BaseEffective, classKeys)] = 0 };
        void AddClass(EffectiveConfig eff)
        {
            string ct = Text(eff, classKeys);
            if (!classOf.TryGetValue(ct, out int cls))
            {
                cls = classOf.Count;
                classOf.Add(ct, cls);
            }

            table._entryClass.Add(cls);
        }

        long? baseLayer = LayerHeightNm(input.BaseEffective);
        var signatureOf = new Dictionary<string, int>(StringComparer.Ordinal);
        bool spiral = IsOn(input.BaseEffective, "spiral_mode");
        var processRoles = new int[RoleFilaments.Keys.Length];
        for (int k = 0; k < processRoles.Length; k++)
        {
            processRoles[k] = RoleValue(TextOf(input.BaseEffective, RoleFilaments.Keys[k]));
        }

        // 工艺层 extruder 照原版 normalize_fdm_1 填进为 0 的六键（之后按显式算，零件 extruder 不再覆盖）〔Lix PrintConfig.cpp、PrintApply.cpp、PrintObject.cpp〕。
        if (RoleValue(TextOf(input.BaseEffective, RegionKeyClasses.ExtruderKey)) is int processExtruder and > 0)
        {
            for (int k = 0; k < processRoles.Length; k++)
            {
                if (processRoles[k] == 0)
                {
                    processRoles[k] = processExtruder;
                }
            }
        }

        Scene scene = input.Scene;
        // 涂色物体的体积区域：涂色区域在全部物体建完之后另行编号签名，不改动体积区域的签名号。
        string[] nonRoleStateKeys = [.. stateKeys.Where(k => Array.IndexOf(RoleFilaments.Keys, k) < 0)];
        var paintNodes = new List<(int Obj, int Part, int Range, string Mods, List<ConfigLayer> Layers, string Others, ComboResult Combo, int Base, bool Painted)>();
        table.ObjectFilaments = new SortedSet<int>[scene.Objects.Count];
        table.ObjectRoleFilaments = new SortedSet<int>[scene.Objects.Count];
        table.ObjectOwnRoleFilaments = new SortedSet<int>[scene.Objects.Count];
        table.ObjectOtherRoleFilaments = new SortedSet<int>[scene.Objects.Count];
        table.ObjectRegionPitch = new HashSet<(Slicing.MultiHead.RegionRunPass.RegionConfig, RoleFilaments)>?[scene.Objects.Count];
        for (int o = 0; o < scene.Objects.Count; o++)
        {
            ModelObject obj = scene.Objects[o];
            var objectFilaments = new SortedSet<int>();
            table.ObjectFilaments[o] = objectFilaments;
            table.ObjectRoleFilaments[o] = [];
            table.ObjectOwnRoleFilaments[o] = [];
            table.ObjectOtherRoleFilaments[o] = [];
            table.ObjectRegionPitch[o] = [];
            if (obj.LayerHeightProfile.Count > 0)
            {
                table._layerProfiles[o] = [.. obj.LayerHeightProfile];
            }

            string objScope = "object:" + obj.Id;
            var speeds = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> kv in obj.Settings)
            {
                if (Array.IndexOf(Brim.BrimStage.OverrideOrder, kv.Key) >= 0)
                {
                    speeds[kv.Key] = kv.Value;
                }
            }

            if (speeds.Count > 0)
            {
                table._objectSpeeds[o] = speeds;
            }

            ConfigDocument objDoc = input.SettingsDocument(obj.Settings, objScope);
            int objExtruder = RawExtruder(obj.Settings);
            bool paintObject = input.FilamentCount > 1 && obj.Parts.Any(x => x.Kind == PartKind.Printable && x.Mesh.PaintColor is not null);
            if (paintObject)
            {
                table._paintRegions[o] = [];
            }

            // 物体层高 H_o：工艺层 + 物体层的生效 layer_height；与工艺层高不同时登记（读不出的不登记，由配置读入报错）。
            long? objectLayer = objDoc.Keys.Contains("layer_height")
                ? LayerHeightNm(ConfigLayering.Resolve([.. input.BaseLayers, new ConfigLayer(ConfigLevel.PerObject, objScope, ConfigImport.Import(objDoc, objScope, input.Report), LayerOrigin.Import)]))
                : baseLayer;
            if (objectLayer is long hObj && objectLayer != baseLayer)
            {
                table._objectLayers[o] = hObj;
            }

            var modifiers = new List<int>();
            var modDocs = new Dictionary<int, ConfigDocument>();
            var modExtruder = new Dictionary<int, FilamentId?>();
            bool extruderInvalid = false;
            for (int p = 0; p < obj.Parts.Count; p++)
            {
                if (obj.Parts[p].Kind != PartKind.Modifier)
                {
                    continue;
                }

                modifiers.Add(p);
                Part part = obj.Parts[p];
                string scope = "modifier:" + obj.Id + "/" + part.Id;
                var kept = new List<KeyValuePair<string, string>>();
                string? extruderText = null;
                foreach (KeyValuePair<string, string> kv in part.Settings)
                {
                    if (ModelSettingsKeys.IsStructure(kv.Key, part: true))
                    {
                        continue;
                    }

                    if (kv.Key == RegionKeyClasses.ExtruderKey)
                    {
                        extruderText = kv.Value;
                    }
                    else if (RegionKeyClasses.RegionKeys.Contains(kv.Key))
                    {
                        kept.Add(kv);
                    }
                    else
                    {
                        input.Diagnostics.Add((ModifierObjectKeyInfo, Messages.MessageTable.Text(
                            "I-MT2-MODIFIER-OBJKEY", ("object", obj.Name), ("modifier", part.Name), ("option", kv.Key))));
                    }
                }

                modDocs[p] = ConfigImport.Import(input.SettingsDocument(kept, scope), scope, input.Report);
                FilamentId? f = ParseExtruder(extruderText, input.IdLimit, out bool invalid);
                modExtruder[p] = f;
                if (invalid)
                {
                    extruderInvalid = true;
                    table.ExtruderReasons.Add(SupportReason.Of("model", RegionKeyClasses.ExtruderKey, extruderText ?? string.Empty, input.ExtruderReasonCode + ".modifier",
                        ("object", obj.Name), ("part", part.Name)));
                }

                // 不写区域键、也不改耗材的修饰体不派生区域，不参与组合〔Lix PrintApply.cpp：派生前比较配置，与父区域相同即不派生〕。
                if (kept.Count == 0 && f is null && !invalid)
                {
                    table._inertModifiers.Add((o, p));
                }
            }

            // 文字工具做的文字写明了耗材时，涂色不盖过它（与原版不同，D-TXT-002 第 8 节）；别的修饰体照原版被涂色盖过。
            if (paintObject && modifiers.Exists(m => modExtruder[m] is not null && BambuTextInfo.Of(obj.Parts[m].Emboss) is not null))
            {
                var own = new SortedDictionary<int, (FilamentId Filament, bool Text)>();
                foreach (int m in modifiers)
                {
                    if (modExtruder[m] is { } filament)
                    {
                        own.Add(m, (filament, BambuTextInfo.Of(obj.Parts[m].Emboss) is not null));
                    }
                }

                table._filamentModifiers[o] = own;
            }

            // 高度范围：每个范围一份区域键文档与 extruder；layer_height 照原版改层高。
            HeightRangeInterval[] intervals = HeightRangeIntervals.Normalize(obj.HeightRanges);
            var rangeDocs = new ConfigDocument[obj.HeightRanges.Count];
            var rangeExtruder = new FilamentId?[obj.HeightRanges.Count];
            if (obj.HeightRanges.Count > 0)
            {
                var rangeHeights = new SortedDictionary<(long Min, long Max), long>();
                for (int k = 0; k < obj.HeightRanges.Count; k++)
                {
                    string scope = "range:" + obj.Id + "/" + (k + 1).ToString(CultureInfo.InvariantCulture);
                    var kept = new List<KeyValuePair<string, string>>();
                    string? extruderText = null, layerText = null;
                    foreach (KeyValuePair<string, string> kv in obj.HeightRanges[k].Settings)
                    {
                        if (kv.Key == RegionKeyClasses.ExtruderKey)
                        {
                            extruderText = kv.Value;
                        }
                        else if (kv.Key == "layer_height")
                        {
                            layerText = kv.Value;
                        }
                        else if (RegionKeyClasses.RegionKeys.Contains(kv.Key))
                        {
                            kept.Add(kv);
                        }
                        else
                        {
                            input.Diagnostics.Add((RangeObjectKeyInfo, Messages.MessageTable.Text(
                                "I-SLC-RANGE-OBJKEY", ("object", obj.Name), ("range", (k + 1).ToString(CultureInfo.InvariantCulture)), ("option", kv.Key))));
                        }
                    }

                    rangeDocs[k] = ConfigImport.Import(input.SettingsDocument(kept, scope), scope, input.Report);
                    rangeExtruder[k] = ParseExtruder(extruderText, input.IdLimit, out bool invalid);
                    if (invalid)
                    {
                        extruderInvalid = true;
                        table.ExtruderReasons.Add(SupportReason.Of("model", RegionKeyClasses.ExtruderKey, (k + 1).ToString(CultureInfo.InvariantCulture) + ": " + (extruderText ?? string.Empty),
                            RangeExtruderCode, ("object", obj.Name), ("range", (k + 1).ToString(CultureInfo.InvariantCulture))));
                    }

                    // 范围的层高：照原版改层高；缺键按物体层高（原版此时崩溃，本规格按继承处理）；读不出或小于 0.01 mm 判 RANGE_LAYER_HEIGHT。
                    long? rangeNm = layerText is null ? objectLayer : RangeLayerHeightNm(layerText);
                    if (layerText is null)
                    {
                        input.Diagnostics.Add((RangeNoLayerHeightInfo, Messages.MessageTable.Text(
                            "I-SLC-RANGE-NOLH", ("object", obj.Name), ("range", (k + 1).ToString(CultureInfo.InvariantCulture)))));
                    }

                    // 读不出照旧判（原版同样加载失败〔Lix bbs_3mf.cpp〕）。小于原版 MIN_LAYER_HEIGHT（0.01 mm）的值收回到 0.01 mm
                    // （原版直接使用、≤ 0 时求层不终止，收回是唯一安全的取法〔Lix Slicing.cpp〕）。
                    if (rangeNm is long tooThin && tooThin < ObjectLayering.MinLayerNm)
                    {
                        rangeNm = ObjectLayering.MinLayerNm;
                    }

                    if (rangeNm is not long hNm)
                    {
                        table.RangeReasons.Add(SupportReason.Of("model", "layer_height", (k + 1).ToString(CultureInfo.InvariantCulture) + ": " + (layerText ?? "(object)"),
                            RangeLayerHeightCode, ("object", obj.Name), ("range", (k + 1).ToString(CultureInfo.InvariantCulture))));
                        continue;
                    }

                    rangeHeights[(obj.HeightRanges[k].MinNm, obj.HeightRanges[k].MaxNm)] = hNm; // 同 (min, max) 后者覆盖〔Lix bbs_3mf.cpp〕
                }

                table._rangeHeights[o] = [.. rangeHeights.Select(kv => new RangeLayerHeight(kv.Key.Min, kv.Key.Max, kv.Value))];

                if (intervals.Length > 1)
                {
                    table._intervals[o] = intervals;
                    table._objectsWithCombos.Add(o);
                    table._objectsSplit.Add(o);
                }
            }

            (Dictionary<int, BoundingBox3[]> boxes, int instances) = Boxes(input.Prepared, o);
            // 候选组合数不设上限：原版逐修饰体按包围盒相交派生子区域，同样无上限〔Lix PrintApply.cpp〕。
            var signatures = new HashSet<(int, int)>();
            for (int p = 0; p < obj.Parts.Count && !extruderInvalid; p++)
            {
                if (obj.Parts[p].Kind != PartKind.Printable || input.PartFilament(o, p) is not FilamentId partFilament)
                {
                    continue; // 零件 extruder 无效：P1 另判（PartExtruderCode），不求组合
                }

                string partScope = "part:" + obj.Id + "/" + obj.Parts[p].Id;
                ConfigDocument partDoc = input.SettingsDocument(obj.Parts[p].Settings, partScope);
                var baseLayers = new List<ConfigLayer>(input.BaseLayers)
                {
                    new(ConfigLevel.PerObject, objScope, ConfigImport.Import(objDoc, objScope, input.Report), LayerOrigin.Import),
                    new(ConfigLevel.PerPart, partScope, ConfigImport.Import(partDoc, partScope, input.Report), LayerOrigin.Import),
                };

                ConfigDocument objImported = baseLayers[^2].Document;
                ConfigDocument partImported = baseLayers[^1].Document;
                int partExtruder = RawExtruder(obj.Parts[p].Settings);
                // 修饰体只作用于体积次序中排在它之前的零件〔Lix PrintApply.cpp：修饰体只从已建立的项中找父项〕。写在零件之前的修饰体不派生该零件的组合，P4 查表时同样跳过（Key）。
                int[] near = [.. modifiers.Where(m => m > p && !table._inertModifiers.Contains((o, m)) && Meets(boxes, instances, p, m))];
                var fils = new SortedSet<int>();
                EffectiveConfig? partEff = null;
                EffectiveConfig? noRangeEff = intervals.Length > 1 ? ConfigLayering.Resolve(baseLayers) : null;
                int range = 0;
                FilamentId rangeFilament = partFilament;
                ConfigLayer? rangeLayer = null;
                int rangeExtruderValue = 0;

                void Visit(List<int> subset, int from, string? parentState)
                {
                    var layers = new List<ConfigLayer>(baseLayers);
                    if (rangeLayer is not null)
                    {
                        layers.Add(rangeLayer);
                    }

                    FilamentId filament = rangeFilament;
                    foreach (int m in subset)
                    {
                        layers.Add(new ConfigLayer(ConfigLevel.Range, "modifier:" + obj.Id + "/" + obj.Parts[m].Id, modDocs[m], LayerOrigin.Import));
                        if (modExtruder[m] is FilamentId mf)
                        {
                            filament = mf; // 修饰体写了 extruder > 0 才覆盖（BB-03），多个按 π 后者优先
                        }
                    }

                    EffectiveConfig eff = ConfigLayering.Resolve(layers);
                    RoleFilaments roles = ResolveRoles(processRoles, objExtruder, [(objImported, objExtruder), (partImported, partExtruder), (rangeLayer?.Document, rangeExtruderValue)],
                        [.. subset.Select(m => (modDocs[m], modExtruder[m] is FilamentId mf ? mf.Value + 1 : 0))], input.IdLimit);
                    foreach (ConfigDiagnostic d in eff.Diagnostics.InOrder)
                    {
                        if (d.IsError)
                        {
                            table.LayerErrors.Add(new ConfigUnsupportedReason(d.Key, d.Clause, d.Slot, d.Code + " at " + d.Scope + ": " + d.Detail));
                        }
                    }

                    // 照原版：叠上这个修饰体后配置与父组合相同，不派生子组合，也不再往下派生；查表时跳过它（Resolve）〔Lix PrintApply.cpp〕。
                    string state = filament.Value.ToString(CultureInfo.InvariantCulture) + "\u0001" + roles.ToString() + "\u0001" + Text(eff, stateKeys);
                    if (parentState is not null && string.Equals(state, parentState, StringComparison.Ordinal))
                    {
                        return;
                    }

                    if (subset.Count == 0)
                    {
                        partEff = eff;
                        if (noRangeEff is not null)
                        {
                            foreach (string k in cKeys)
                            {
                                if (!string.Equals(TextOf(eff, k), TextOf(noRangeEff, k), StringComparison.Ordinal))
                                {
                                    table.DifferingRegionKeys.Add(k); // 高度范围上不同于零件区域的 C 类键，同修饰体
                                }
                            }
                        }
                    }
                    else
                    {
                        foreach (string k in cKeys)
                        {
                            if (!string.Equals(TextOf(eff, k), TextOf(partEff!, k), StringComparison.Ordinal))
                            {
                                table.DifferingRegionKeys.Add(k);
                            }
                        }
                    }

                    string aText = Text(eff, entryKeys);
                    if (!entryOf.TryGetValue(aText, out int entry))
                    {
                        entry = table._entries.Count;
                        ExpandedConfig x = ConfigExpansion.Build(eff);
                        table._entries.Add(x);
                        AddClass(eff);
                        entryOf.Add(aText, entry);
                    }

                    // 墙兼容按解析后的外墙、内墙耗材比较。区域耗材不进签名：原版不比较它〔Lix Layer.cpp〕。
                    string sigText = roles.OuterWall.Value.ToString(CultureInfo.InvariantCulture) + ","
                        + roles.InnerWall.Value.ToString(CultureInfo.InvariantCulture) + "\u0001" + Text(eff, sigKeys)
                        + "\u0001" + HeadText(eff, RegionKeyClasses.WallHeadSpeedKeys, input.HeadOfFilament(roles.OuterWall.Value));
                    if (!signatureOf.TryGetValue(sigText, out int sig))
                    {
                        sig = signatureOf.Count;
                        signatureOf.Add(sigText, sig);
                    }

                    table._objectEntries.TryAdd(o, entry);
                    table._usedEntries.Add(entry);
                    if (!table._entriesOfObject.TryGetValue(o, out SortedSet<int>? objectEntrySet))
                    {
                        objectEntrySet = [];
                        table._entriesOfObject[o] = objectEntrySet;
                    }

                    objectEntrySet.Add(entry);
                    var r = new ComboResult(new RegionConfigRef(entry), filament, sig, Density(eff)) { Roles = roles, EmptyVolume = IsEmptyVolume(eff) };
                    table._combos[(o, p, range, Key(subset))] = r;
                    if (paintObject)
                    {
                        // 涂色配置的基础耗材取父区域自身体积的 extruder（体积写了 > 0 取体积的，否则取物体的）：修饰体区域取该修饰体，高度范围的 extruder 不计〔Lix PrintApply.cpp、Model.cpp〕。
                        // 超出上限的 extruder 原版读入时记 0，基础耗材随之取物体的或 0。
                        int volumeExtruder = subset.Count == 0 ? partExtruder : RawExtruder(obj.Parts[subset[^1]].Settings);
                        volumeExtruder = volumeExtruder > input.IdLimit ? 0 : volumeExtruder;
                        int baseExtruder = volumeExtruder > 0 ? volumeExtruder : objExtruder > input.IdLimit ? 0 : objExtruder;
                        paintNodes.Add((o, p, range, Key(subset), layers, Text(eff, nonRoleStateKeys),
                            r, baseExtruder, obj.Parts[p].Mesh.PaintColor is not null));
                    }
                    SortedSet<int> bySource = subset.Count == 0 && rangeLayer is null ? table.ObjectOwnRoleFilaments[o] : table.ObjectOtherRoleFilaments[o];
                    for (int k = 0; k < RoleFilaments.Keys.Length; k++)
                    {
                        table.ObjectRoleFilaments[o].Add(roles.Of((FilamentRole)k).Value);
                        bySource.Add(roles.Of((FilamentRole)k).Value);
                    }

                    if (!table._outerWalls.TryGetValue((o, p), out SortedSet<int>? outerWalls))
                    {
                        outerWalls = [];
                        table._outerWalls[(o, p)] = outerWalls;
                    }

                    outerWalls.Add(roles.OuterWall.Value);

                    AddPitch(table, o, eff, roles);

                    fils.Add(filament.Value);
                    signatures.Add((filament.Value, sig));
                    if (subset.Count > 0)
                    {
                        table._objectsSplit.Add(o);
                    }

                    if (entry != 0 || subset.Count > 0)
                    {
                        table._objectsWithCombos.Add(o);
                    }

                    for (int t = from; t < near.Length; t++)
                    {
                        int m = near[t];
                        if (subset.All(s => Meets(boxes, instances, s, m)))
                        {
                            subset.Add(m);
                            Visit(subset, t + 1, state);
                            subset.RemoveAt(subset.Count - 1);
                        }
                    }
                }

                for (range = 0; range < intervals.Length; range++)
                {
                    // 范围的 extruder > 0 覆盖零件耗材；修饰体的 extruder 在其后叠加〔Lix：范围 extruder 作区域的基础耗材〕。
                    int? source = intervals[range].Source;
                    rangeLayer = source is int sk ? new ConfigLayer(ConfigLevel.Range, "range:" + obj.Id + "/" + (sk + 1).ToString(CultureInfo.InvariantCulture), rangeDocs[sk], LayerOrigin.Import) : null;
                    rangeFilament = source is int sf && rangeExtruder[sf] is FilamentId rf ? rf : partFilament;
                    rangeExtruderValue = source is int se && rangeExtruder[se] is FilamentId re ? re.Value + 1 : 0;
                    Visit([], 0, null);
                }

                table._filaments[(o, p)] = [.. fils.Select(f => new FilamentId(f))];
                objectFilaments.UnionWith(fils);
            }

            if (input.PerPartSlots is { Count: > 0 } perPartSlots && !extruderInvalid)
            {
                TagPerPartRegions(table, obj, o, intervals.Length, perPartSlots, signatureOf, signatures);

                // 涂色的父区域取另编号后的组合：涂色区域本身不带标签（原版）。
                for (int i = 0; i < paintNodes.Count; i++)
                {
                    var n = paintNodes[i];
                    if (n.Obj == o && n.Mods.Length == 0 && table._combos.TryGetValue((o, n.Part, n.Range, n.Mods), out ComboResult tc) && tc != n.Combo)
                    {
                        paintNodes[i] = n with { Combo = tc };
                    }
                }
            }

            (table._regionOrder[o], table._volumeRegions[o]) = RegionOrderOf(table, obj, o, intervals, boxes, instances, input.Prepared.TaskOffset.Z);

            if (modifiers.Count > 0 || SharesWallsAcrossFilaments(signatures) || PaintNeedsEntries(paintNodes, o, input.FilamentCount))
            {
                // 区域耗材不同而墙签名相同的区域（显式用途键把墙指到同一耗材）要合成一个墙组，只有组合剖分能跨区域组合并。
                table._objectsWithCombos.Add(o);
                table._objectsSplit.Add(o);
            }

            if (spiral && signatures.Count > 1)
            {
                // 原版报错拒切（不是修饰体组合的实现缺口）：改判 SPIRAL_MODE_REFUSED。
                table.SpiralMultiMaterial.Add("object '" + obj.Name + "': Spiral (vase) mode does not work when an object contains more than one material.");
            }
        }

        // 涂色区域〔Lix PrintApply.cpp〕：先列各体积区域，再按高度范围段、涂到的耗材、父区域派生；涂色配置与父区域相同即别名（不另建）。父区域须以涂色零件为根。
        foreach (IGrouping<int, (int Obj, int Part, int Range, string Mods, List<ConfigLayer> Layers, string Others, ComboResult Combo, int Base, bool Painted)> objectNodes in paintNodes.GroupBy(x => x.Obj))
        {
            List<(ComboResult Combo, int Painted)> regions = table._paintRegions[objectNodes.Key];
            var nodes = objectNodes.ToList();
            List<int> paintTargets = PaintTargets(input, scene.Objects[objectNodes.Key]);
            var paintedOf = new Dictionary<((int Config, FilamentId Filament, RoleFilaments Roles) Parent, int Painted), ComboResult>(); // （父区域，涂到的耗材）→ 涂色区域（含别名）
            var existing = new Dictionary<string, ComboResult>(StringComparer.Ordinal);
            foreach (var n in nodes)
            {
                regions.Add((n.Combo, -1));
                if (!table._entryPart.ContainsKey(n.Combo.Config.Index))
                {
                    // 带逐零件标签的区域不作涂色区域的别名目标：原版按（配置，标签）查找，涂色区域不带标签（get_create_region）。
                    existing.TryAdd(PaintState(n.Combo.Filament, n.Combo.Roles, n.Others), n.Combo);
                }
            }

            int ranges = table._intervals.TryGetValue(objectNodes.Key, out HeightRangeInterval[]? iv) ? iv.Length : 1;
            for (int range = 0; range < ranges; range++)
            {
                foreach (int e in paintTargets)
                {
                    var painted = new FilamentId(e);
                    foreach (var n in nodes)
                    {
                        if (n.Range != range || !n.Painted)
                        {
                            continue;
                        }

                        RoleFilaments roles = SlicingStages.PaintedRoles(n.Combo.Roles, n.Base, painted);
                        if (roles == n.Combo.Roles)
                        {
                            continue;
                        }

                        // 原版按解析后的整份配置共用区域：涂色配置与已有体积区域相同即落到该区域上，否则另建表项，六键写成解析值，与父区域分属不同表项。
                        string state = PaintState(painted, roles, n.Others);
                        if (existing.TryGetValue(state, out ComboResult same))
                        {
                            table._painted[(n.Obj, n.Part, n.Range, n.Mods, e)] = same;
                            paintedOf.TryAdd(((n.Combo.Config.Index, n.Combo.Filament, n.Combo.Roles), e), same);
                            continue;
                        }

                        var keys = new List<KeyValuePair<string, string>>(RoleFilaments.Keys.Length);
                        for (int k = 0; k < RoleFilaments.Keys.Length; k++)
                        {
                            keys.Add(new(RoleFilaments.Keys[k], (roles.Of((FilamentRole)k).Value + 1).ToString(CultureInfo.InvariantCulture)));
                        }

                        string scope = "paint:" + scene.Objects[n.Obj].Id + "/" + (e + 1).ToString(CultureInfo.InvariantCulture);
                        EffectiveConfig eff = ConfigLayering.Resolve([.. n.Layers, new ConfigLayer(ConfigLevel.Range, scope, ConfigImport.Import(input.SettingsDocument(keys, scope), scope, input.Report), LayerOrigin.Import)]);
                        string aText = Text(eff, entryKeys);
                        if (!entryOf.TryGetValue(aText, out int entry))
                        {
                            entry = table._entries.Count;
                            table._entries.Add(ConfigExpansion.Build(eff));
                            AddClass(eff);
                            entryOf.Add(aText, entry);
                        }

                        table._usedEntries.Add(entry);
                        string sigText = roles.OuterWall.Value.ToString(CultureInfo.InvariantCulture) + ","
                            + roles.InnerWall.Value.ToString(CultureInfo.InvariantCulture) + "\u0001" + Text(eff, sigKeys)
                            + "\u0001" + HeadText(eff, RegionKeyClasses.WallHeadSpeedKeys, input.HeadOfFilament(roles.OuterWall.Value));
                        if (!signatureOf.TryGetValue(sigText, out int sig))
                        {
                            sig = signatureOf.Count;
                            signatureOf.Add(sigText, sig);
                        }

                        var pr = new ComboResult(new RegionConfigRef(entry), painted, sig, Density(eff)) { Roles = roles, EmptyVolume = IsEmptyVolume(eff) };
                        existing[state] = pr;
                        table._painted[(n.Obj, n.Part, n.Range, n.Mods, e)] = pr;
                        paintedOf.TryAdd(((n.Combo.Config.Index, n.Combo.Filament, n.Combo.Roles), e), pr);
                        regions.Add((pr, e));
                        AddPitch(table, n.Obj, eff, roles);
                    }
                }
            }

            // 涂色区域的原版区域号：排在全部体积区域之后，按原版建立次序续号；落到已有区域上（别名）不另占号。
            if (table._regionOrder.TryGetValue(objectNodes.Key, out Dictionary<(int Config, FilamentId Filament, RoleFilaments Roles), int>? order)
                && table._volumeRegions.TryGetValue(objectNodes.Key, out VolumeRegionEntry[][]? byRange))
            {
                // 同类身份共用一个区域号（AddRegion）：号下每个身份的涂色结果都登记，免得只取其一时其余身份的涂色区域查不到号。
                var parentsOfRank = order.GroupBy(x => x.Value).ToDictionary(g => g.Key, g => g.Select(x => x.Key).ToArray());
                foreach (VolumeRegionEntry[] volumes in byRange)
                {
                    foreach (int e in paintTargets)
                    {
                        foreach (VolumeRegionEntry v in volumes)
                        {
                            if (v.Region < 0)
                            {
                                continue;
                            }

                            foreach ((int Config, FilamentId Filament, RoleFilaments Roles) parent in parentsOfRank[v.Region])
                            {
                                if (paintedOf.TryGetValue((parent, e), out ComboResult pr))
                                {
                                    table.AddRegion(order, (pr.Config.Index, pr.Filament, pr.Roles));
                                }
                            }
                        }
                    }
                }
            }
        }

        for (int o = 0; o < scene.Objects.Count; o++)
        {
            // 混色：高度加权 / 只限涂色区的抖动步长改写层高时，探测高度照原版按物体的 min_layer_height（只在走曲线求层的物体上用到）。
            if (table._rangeHeights.ContainsKey(o) || table._layerProfiles.ContainsKey(o) || input.Mixed is not null)
            {
                table._minLayers[o] = ProbeMinLayerNm(input, table, o);
            }
        }

        // 混色：物体耗材与用途耗材集合给 P1 的"用到"与喷头（宁多不少），虚拟号换成可能解析到的物理耗材。
        if (input.Mixed is { } mixed)
        {
            for (int o = 0; o < scene.Objects.Count; o++)
            {
                table.ObjectFilaments[o] = [.. mixed.Expand([.. table.ObjectFilaments[o]])];
                table.ObjectRoleFilaments[o] = [.. mixed.Expand([.. table.ObjectRoleFilaments[o]])];
                table.ObjectOwnRoleFilaments[o] = [.. mixed.Expand([.. table.ObjectOwnRoleFilaments[o]])];
                table.ObjectOtherRoleFilaments[o] = [.. mixed.Expand([.. table.ObjectOtherRoleFilaments[o]])];
            }
        }

        return table;
    }

    /// <summary>物体的打印区域按原版建立次序编号，照原版逐行移植〔Lix PrintApply.cpp
    /// get_create_region：配置相同即复用、否则新建；按体积次序逐个高度范围段建立，修饰体从该段已有体积区域倒序找对包围盒相交、叠上后配置改变的父项各建一个派生项〕。区域身份为（表项，区域耗材，用途耗材），与 P4
    /// 剖分合并区域的键相同。同时给出各段的体积区域项（<see cref="VolumeRegions"/>；负体积照原版占一项）。</summary>
    private static (Dictionary<(int Config, FilamentId Filament, RoleFilaments Roles), int> Order, VolumeRegionEntry[][] Entries) RegionOrderOf(RegionConfigTable table, ModelObject obj, int o,
        HeightRangeInterval[] intervals, Dictionary<int, BoundingBox3[]> boxes, int instances, long bedZ)
    {
        int ranges = intervals.Length;

        // 体积只进入它在 Z 上落到的高度范围段（照原版：各段只收在 [lo − ε, hi + ε] 内有三角形的体积〔Lix PrintApply.cpp〕）。
        // 包围盒是放置后的网格坐标，高度范围从物体底面起：各实例减去该实例可打印零件的最低 Z（组的 ZBase），换到物体坐标再比。
        var instBase = new long[instances];
        Array.Fill(instBase, long.MaxValue);
        foreach ((int part, BoundingBox3[] bs) in boxes)
        {
            if (part < obj.Parts.Count && obj.Parts[part].Kind == PartKind.Printable)
            {
                for (int i = 0; i < bs.Length && i < instances; i++)
                {
                    if (!bs[i].IsEmpty)
                    {
                        instBase[i] = Math.Min(instBase[i], Math.Max(bs[i].Min.Z, bedZ)); // 沉入的 3MF 实例从床面起
                    }
                }
            }
        }

        bool InRange(int part, int r)
        {
            if (ranges <= 1 || !boxes.TryGetValue(part, out BoundingBox3[]? bs))
            {
                return true;
            }

            long lo = intervals[r].LoNm - HeightRangeIntervals.EpsilonNm;
            long hi = intervals[r].HiNm == long.MaxValue ? long.MaxValue : intervals[r].HiNm + HeightRangeIntervals.EpsilonNm;
            for (int i = 0; i < bs.Length; i++)
            {
                BoundingBox3 b = bs[i];
                long zb = i < instances && instBase[i] != long.MaxValue ? instBase[i] : 0;
                if (!b.IsEmpty && b.Min.Z - zb <= hi && b.Max.Z - zb >= lo)
                {
                    return true;
                }
            }

            return false;
        }

        var order = new Dictionary<(int, FilamentId, RoleFilaments), int>();
        // 每个高度范围段的体积区域项：根零件、组合键（修饰体下标，逗号分隔）、该项的体积是否为零件本身；volumes 为同序的对外项（体积、父项、区域号）。
        var entries = new List<(int Part, string Key, bool IsPart)>[ranges];
        var volumes = new List<VolumeRegionEntry>[ranges];
        for (int r = 0; r < ranges; r++)
        {
            entries[r] = [];
            volumes[r] = [];
        }

        int Create(int part, int range, string key)
        {
            ComboResult c = table._combos[(o, part, range, key)];
            (int, FilamentId, RoleFilaments) id = (c.Config.Index, c.Filament, c.Roles);
            return table.AddRegion(order, id);
        }

        for (int v = 0; v < obj.Parts.Count; v++)
        {
            PartKind kind = obj.Parts[v].Kind;
            for (int r = 0; r < ranges; r++)
            {
                if (!InRange(v, r))
                {
                    continue;
                }

                List<(int Part, string Key, bool IsPart)> list = entries[r];
                List<VolumeRegionEntry> vol = volumes[r];
                if (kind == PartKind.Printable)
                {
                    if (table._combos.ContainsKey((o, v, r, string.Empty)))
                    {
                        list.Add((v, string.Empty, true));
                        vol.Add(new VolumeRegionEntry(PartRole.Printable, new PartIndex(v), new PartIndex(v), -1, Create(v, r, string.Empty)));
                    }

                    continue;
                }

                if (kind == PartKind.NegativeVolume)
                {
                    // 负体积：没有区域、没有父项；修饰体找父项时跳过它，但它占一个下标。
                    list.Add((-1, string.Empty, false));
                    vol.Add(new VolumeRegionEntry(PartRole.Negative, new PartIndex(v), new PartIndex(v), -1, -1));
                    continue;
                }

                if (kind != PartKind.Modifier)
                {
                    continue;
                }

                bool added = false;
                int parentPart = -1;
                string m1 = v.ToString(CultureInfo.InvariantCulture);
                for (int e = list.Count - 1; e >= 0; e--)
                {
                    (int part, string key, bool isPart) = list[e];
                    if (part < 0)
                    {
                        continue; // 负体积项
                    }

                    string next = key.Length == 0 ? m1 : key + "," + m1;
                    if (!table._inertModifiers.Contains((o, v)) && table._combos.ContainsKey((o, part, r, next)))
                    {
                        added = true;
                        list.Add((part, next, false));
                        vol.Add(new VolumeRegionEntry(PartRole.Modifier, new PartIndex(v), new PartIndex(part), e, Create(part, r, next)));
                    }
                    else if (parentPart == -1 && isPart && Meets(boxes, instances, part, v))
                    {
                        parentPart = e;
                    }
                }

                // 挂在零件上的项只记根零件与组合键：原版父项的包围盒是该项体积沿父链直到零件的包围盒之并，所以后来的修饰体只要与根零件相交就同样从这一项派生；
                // 只与这个修饰体相交、不与根零件相交的，派生的区域在任何层都不出现，只差一个不出现的占号。
                if (!added && parentPart >= 0)
                {
                    list.Add((list[parentPart].Part, list[parentPart].Key, false));
                    vol.Add(new VolumeRegionEntry(PartRole.Modifier, new PartIndex(v), new PartIndex(list[parentPart].Part), parentPart, vol[parentPart].Region));
                }
            }
        }

        return (order, [.. volumes.Select(x => x.ToArray())]);
    }

    /// <summary>逐零件渐变的区域另建〔Lix PrintApply.cpp：<c>compute_volume_tag</c> 给用途键指到开了逐零件的槽、且计数 ≥ 2 的零件自身区域带上零件标签，<c>get_create_region</c>
    /// 按（配置，标签）查找〕。本库给带标签零件的自身组合换成同配置、另编号的表项，区域身份因而各零件分开；墙组不跨零件合并。修饰体派生的组合、涂色组合不带标签；修饰体不改配置时沿用带标签的区域。</summary>
    private static void TagPerPartRegions(RegionConfigTable table, ModelObject obj, int o, int ranges, IReadOnlySet<int> perPartSlots,
        Dictionary<string, int> signatureOf, HashSet<(int, int)> signatures)
    {
        var users = new Dictionary<int, int>();
        for (int p = 0; p < obj.Parts.Count; p++)
        {
            if (obj.Parts[p].Kind == PartKind.Printable && table._combos.TryGetValue((o, p, 0, string.Empty), out ComboResult c))
            {
                for (int k = 0; k < RoleFilaments.Keys.Length; k++)
                {
                    int slot = c.Roles.Of((FilamentRole)k).Value + 1;
                    if (perPartSlots.Contains(slot))
                    {
                        users[slot] = users.GetValueOrDefault(slot) + 1;
                    }
                }
            }
        }

        bool tagged = false;
        for (int p = 0; p < obj.Parts.Count; p++)
        {
            if (obj.Parts[p].Kind != PartKind.Printable)
            {
                continue;
            }

            for (int r = 0; r < ranges; r++)
            {
                if (!table._combos.TryGetValue((o, p, r, string.Empty), out ComboResult c) || !Qualifies(c.Roles))
                {
                    continue;
                }

                // 同一零件各段按（表项，签名）各取一个另编号的表项与签名；表项内容与原表项为同一份展开配置。
                if (!table._taggedEntries.TryGetValue((c.Config.Index, o, p), out int entry))
                {
                    entry = table._entries.Count;
                    table._entries.Add(table._entries[c.Config.Index]);
                    table._entryClass.Add(-entry - 1); // 另编号表项各自成类
                    table._taggedEntries.Add((c.Config.Index, o, p), entry);
                    table._entryPart[entry] = (o, p);
                }

                string sigKey = "\u0002part\u0001" + c.WallSignature.ToString(CultureInfo.InvariantCulture) + "\u0001" + o.ToString(CultureInfo.InvariantCulture)
                    + "\u0001" + p.ToString(CultureInfo.InvariantCulture);
                if (!signatureOf.TryGetValue(sigKey, out int sig))
                {
                    sig = signatureOf.Count;
                    signatureOf.Add(sigKey, sig);
                }

                table._usedEntries.Add(entry);
                table._entriesOfObject[o].Add(entry);
                signatures.Add((c.Filament.Value, sig));
                table._combos[(o, p, r, string.Empty)] = c with { Config = new RegionConfigRef(entry), WallSignature = sig };
                tagged = true;
            }
        }

        if (tagged)
        {
            // 带标签的零件不能走按耗材整组求并的写法（P4 原写法把同一耗材的零件合成一个区域）。
            table._objectsWithCombos.Add(o);
            table._objectsSplit.Add(o);
        }

        bool Qualifies(RoleFilaments roles)
        {
            for (int k = 0; k < RoleFilaments.Keys.Length; k++)
            {
                int slot = roles.Of((FilamentRole)k).Value + 1;
                if (perPartSlots.Contains(slot) && users.GetValueOrDefault(slot) >= 2)
                {
                    return true;
                }
            }

            return false;
        }
    }

    public (int Object, int Part)? GradientVolumeOf(RegionConfigRef config) =>
        _entryPart.TryGetValue(config.Index, out (int Object, int Part) v) ? v : null;

    /// <summary>有逐零件渐变标签的表项时为真。</summary>
    public bool HasGradientVolumes => _entryPart.Count > 0;

    /// <summary>物体涂色区域的耗材（0 起）：各物理耗材，再接物体涂到的虚拟号（按号升序，排在物理号之后，原版
    /// <c>painting_extruders</c>）。收缩的虚拟通道逐层并入物理耗材，其涂色区域始终为空，只占区域号；不收缩的通道（Local-Z 行、Z
    /// 渐变行，<see cref="Mixed.MixedSlicing.KeepsPaintedChannel"/>）留在虚拟号的涂色区域。</summary>
    private static List<int> PaintTargets(BuildInput input, ModelObject obj)
    {
        // 原版只为涂到的状态建涂色区域〔Lix PrintApply.cpp：各体积 used_states 之并，混色状态另补其可能解析到的物理耗材〕；没涂到的耗材不占区域号（头块线宽注释少一组）。
        int physical = input.Mixed is { } mx0 ? mx0.Physical : input.FilamentCount;
        int total = input.Mixed is { } mx1 && mx1.Total > mx1.Physical ? mx1.Total : physical;
        var used = new bool[Math.Max(total, input.FilamentCount) + 1];
        bool mixedUsed = false;
        foreach (Part part in obj.Parts)
        {
            if (part.Mesh.PaintColor is null)
            {
                continue;
            }

            IReadOnlyList<bool> usedStates = PaintTree.UsedStates(part);
            for (int state = 1; state < usedStates.Count && state < used.Length; state++)
            {
                if (usedStates[state])
                {
                    used[state] = true;
                    mixedUsed |= state > physical;
                }
            }
        }

        var targets = new List<int>(used.Length);
        for (int s = 1; s < used.Length; s++)
        {
            // 混色状态的组成耗材：本库不逐行解析混色行的组成，涂到混色时照旧为全部物理耗材预建（宁多不少，与原版"可能解析到的物理耗材"同向）。
            if (s <= physical ? used[s] || mixedUsed : s <= total && used[s])
            {
                targets.Add(s - 1);
            }
        }

        return targets;
    }

    private static string PaintState(FilamentId filament, RoleFilaments roles, string rest) =>
        filament.Value.ToString(CultureInfo.InvariantCulture) + "\u0001" + roles.ToString() + "\u0001" + rest;

    /// <summary>涂色区域的用途耗材按原版的基础耗材（零件体积的 extruder，可为 0）与按区域耗材求的不同时为真：只在零件上写耗材的单零件物体且有显式用途键、涂成与父区域同一耗材时原版另建区域。只有组合路径给这样的涂色区域另建表项。</summary>
    private static bool PaintNeedsEntries(List<(int Obj, int Part, int Range, string Mods, List<ConfigLayer> Layers, string Others, ComboResult Combo, int Base, bool Painted)> nodes, int o, int filamentCount)
    {
        foreach (var n in nodes)
        {
            if (n.Obj != o || !n.Painted || n.Base == n.Combo.Filament.Value + 1)
            {
                continue;
            }

            for (int e = 0; e < filamentCount; e++)
            {
                if (SlicingStages.PaintedRoles(n.Combo.Roles, n.Base, new FilamentId(e)) != SlicingStages.PaintedRoles(n.Combo.Roles, n.Combo.Filament, new FilamentId(e)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>同一物体中有两个区域耗材不同、墙签名相同的（耗材，签名）对。</summary>
    private static bool SharesWallsAcrossFilaments(HashSet<(int Filament, int Signature)> signatures)
    {
        var filamentOf = new Dictionary<int, int>();
        foreach ((int f, int sig) in signatures)
        {
            if (filamentOf.TryGetValue(sig, out int other) && other != f)
            {
                return true;
            }

            filamentOf.TryAdd(sig, f);
        }

        return false;
    }

    // 查表的组合键：按修饰体次序逐个叠加，表中没有"当前组合 + 该修饰体"的（配置与父组合相同而未派生，或不参与组合）即跳过，同原版沿父区域逐级派生的结果。
    private string Key(int obj, int part, int range, ReadOnlySpan<PartIndex> modifiers)
    {
        string current = string.Empty;
        foreach (PartIndex m in modifiers)
        {
            if (_inertModifiers.Contains((obj, m.Value)))
            {
                continue;
            }

            string m1 = m.Value.ToString(CultureInfo.InvariantCulture);
            string next = current.Length == 0 ? m1 : current + "," + m1;
            if (_combos.ContainsKey((obj, part, range, next)))
            {
                current = next;
            }
        }

        return current;
    }

    private static string Key(List<int> modifiers) => string.Join(",", modifiers.Select(m => m.ToString(CultureInfo.InvariantCulture)));

    // 原版的耗材集合（object_extruders）只计可打印零件及其按用途键；本实现只计零件耗材。
    // 耗材下标超出向量长度时取第 0 个元素（原版 get_at）。
    private static long ProbeMinLayerNm(BuildInput input, RegionConfigTable table, int o)
    {
        long min = ObjectLayering.MinLayerNm;
        EffectiveValue? v = input.BaseEffective.Get("min_layer_height");
        ModelObject obj = input.Scene.Objects[o];
        for (int p = 0; p < obj.Parts.Count; p++)
        {
            if (obj.Parts[p].Kind != PartKind.Printable || input.PartFilament(o, p) is not FilamentId f || v is not { IsUnparsed: false, Count: > 0 })
            {
                continue;
            }

            if (LayerHeightNm(v.Texts[f.Value < v.Count ? f.Value : 0]) is long m)
            {
                min = Math.Max(min, m == 0 ? ObjectLayering.MinLayerDefaultNm : Math.Max(ObjectLayering.MinLayerNm, m));
            }
        }

        long? h = table._objectLayers.TryGetValue(o, out long ho) ? ho : LayerHeightNm(input.BaseEffective);
        return h is long hh && hh > 0 ? Math.Min(min, hh) : min;
    }

    private static long? LayerHeightNm(EffectiveConfig eff) =>
        eff.Get("layer_height") is { IsUnparsed: false, Count: > 0 } v ? LayerHeightNm(v.Texts[0]) : null;

    /// <summary>高度范围的 <c>layer_height</c> 文本（原版读数字前缀，如 <c>0.2mm</c> 读作 0.2）〔Lix bbs_3mf.cpp、Config.hpp〕；整段读不成数为 null（原版加载失败，判
    /// RANGE_LAYER_HEIGHT）。</summary>
    private static long? RangeLayerHeightNm(string text) => Config.LixDefaults.StreamDoubleStrict(text) is { } n ? LayerHeightNm(n) : null;

    /// <summary>层高文本换算为 nm；尾随一个 % 照原版略去；读不出为 null（按不相等判，偏严）。</summary>
    private static long? LayerHeightNm(string text)
    {
        string t = text.Trim();
        try
        {
            Numerics.ConversionResult c = Numerics.LengthConversion.ParseMm(t.EndsWith('%') ? t[..^1] : t, "layer_height");
            return c.IsOk ? c.Value : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>一个配置组合六个用途的耗材〔Lix PrintObject.cpp〕：零件区域从工艺六键出发，依次叠加物体、零件、高度范围；修饰体从零件区域的结果出发，逐个叠加。每层：该层 <c>extruder</c> &gt; 0 时更新基础耗材
    /// B；该层写了的用途键 &gt; 0 取该值并标显式，否则取 B 并撤销显式；<c>extruder</c> &gt; 0 时未标显式的用途都改为它。最后 0 与越界值改为耗材 1。</summary>
    internal static RoleFilaments ResolveRoles(
        int[] process, int objectExtruder, IReadOnlyList<(ConfigDocument? Doc, int Extruder)> partScopes, IReadOnlyList<(ConfigDocument? Doc, int Extruder)> modifierScopes, int filamentCount)
    {
        int n = RoleFilaments.Keys.Length;
        var v = (int[])process.Clone();
        var explicitRole = new bool[n];
        for (int k = 0; k < n; k++)
        {
            explicitRole[k] = v[k] > 0;
        }

        int b = Math.Max(0, objectExtruder);
        foreach ((ConfigDocument? doc, int extruder) in partScopes)
        {
            ApplyRoleScope(v, explicitRole, ref b, doc, extruder);
        }

        foreach ((ConfigDocument? doc, int extruder) in modifierScopes)
        {
            Array.Clear(explicitRole);
            b = Math.Max(0, objectExtruder);
            ApplyRoleScope(v, explicitRole, ref b, doc, extruder);
        }

        Span<int> ids = stackalloc int[6];
        for (int k = 0; k < n; k++)
        {
            int x = v[k] < 1 || v[k] > filamentCount || v[k] > FilamentId.MaxCount ? 1 : v[k];
            ids[k] = x - 1;
        }

        return RoleFilaments.FromValues(ids);
    }

    private static void ApplyRoleScope(int[] v, bool[] explicitRole, ref int b, ConfigDocument? doc, int extruder)
    {
        if (extruder > 0)
        {
            b = extruder;
        }

        if (doc is not null)
        {
            for (int k = 0; k < v.Length; k++)
            {
                if (doc.TryGet(RoleFilaments.Keys[k], out ConfigValue? cv))
                {
                    int x = RoleValue(cv.Shape == ValueShape.Vector ? (cv.Elements.Count > 0 ? cv.Elements[0] : null) : cv.Text);
                    v[k] = x > 0 ? x : b;
                    explicitRole[k] = x > 0;
                }
            }
        }

        if (extruder > 0)
        {
            for (int k = 0; k < v.Length; k++)
            {
                if (!explicitRole[k])
                {
                    v[k] = extruder;
                }
            }
        }
    }

    /// <summary>用途键或 <c>extruder</c> 的整数值；没有、写不成整数或 ≤ 0 为 0。</summary>
    private static int RoleValue(string? text) =>
        text is not null && int.TryParse(text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int x) && x > 0 ? x : 0;

    /// <summary>物体或零件设置中的 <c>extruder</c>（同键取后出现的）；没有或 ≤ 0 为 0。</summary>
    private static int RawExtruder(IReadOnlyList<KeyValuePair<string, string>> settings)
    {
        string? text = null;
        foreach (KeyValuePair<string, string> kv in settings)
        {
            if (kv.Key == RegionKeyClasses.ExtruderKey)
            {
                text = kv.Value;
            }
        }

        return RoleValue(text);
    }

    private static string? TextOf(EffectiveConfig eff, string key) => eff.Get(key)?.LineText() ?? eff.GetUnrecognizedText(key);

    private static string Text(EffectiveConfig eff, string[] keys)
    {
        var parts = new string[keys.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            parts[i] = TextOf(eff, keys[i]) ?? "\u0000";
        }

        return string.Join("\u0001", parts);
    }

    private static string HeadText(EffectiveConfig eff, string[] keys, int head)
    {
        var parts = new string[keys.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            parts[i] = eff.Get(keys[i]) is { IsUnparsed: false, Count: > 0 } v ? v.Texts[head < v.Count ? head : 0] : TextOf(eff, keys[i]) ?? "\u0000";
        }

        return string.Join("\u0001", parts);
    }

    private static void AddPitch(RegionConfigTable table, int o, EffectiveConfig eff, RoleFilaments roles)
    {
        if (table.ObjectRegionPitch[o] is not { } set)
        {
            return;
        }

        if (IntOf(eff, "wall_loops") is not int loops || IntOf(eff, "top_shell_layers") is not int top || IntOf(eff, "bottom_shell_layers") is not int bottom
            || PercentOf(eff, "sparse_infill_density") is not double density)
        {
            table.ObjectRegionPitch[o] = null;
            return;
        }

        string? adjustFilament = TextOf(eff, "split_wall_adjust_filament")?.Trim();
        string? adjustDirection = TextOf(eff, "split_wall_adjust_direction")?.Trim();
        set.Add((new Slicing.MultiHead.RegionRunPass.RegionConfig(loops, top, bottom, density, IsOn(eff, "extra_perimeters_on_overhangs"), IsOn(eff, "split_wall_adjust"),
            adjustFilament != "inner_wall", adjustDirection == "increase", PercentOf(eff, "top_surface_density") ?? 100,
            IsOn(eff, "alternate_extra_wall")), roles));
    }

    private static int? IntOf(EffectiveConfig eff, string key) =>
        eff.Get(key) is { IsUnparsed: false, Count: > 0 } v && int.TryParse(v.Texts[0].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int n) ? n : null;

    private static double? PercentOf(EffectiveConfig eff, string key) =>
        eff.Get(key) is { IsUnparsed: false, Count: > 0 } v && double.TryParse(v.Texts[0].Trim().TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : null;

    private static bool IsOn(EffectiveConfig eff, string key) =>
        eff.Get(key) is { IsUnparsed: false, Count: > 0 } v && v.Texts[0].Trim() is not ("0" or "false" or "");

    /// <summary>原版 <c>Layer::merged</c> 的区域筛选取反〔Lix Layer.cpp〕：底 / 顶壳层数、稀疏密度、墙圈数都不 &gt; 0 时为"减料体"。任一键读不出按非减料体（照常并入）。</summary>
    private static bool IsEmptyVolume(EffectiveConfig eff)
    {
        foreach (string key in (string[])["bottom_shell_layers", "top_shell_layers", "wall_loops"])
        {
            if (eff.Get(key) is not { IsUnparsed: false, Count: > 0 } v
                || !int.TryParse(v.Texts[0].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int n) || n > 0)
            {
                return false;
            }
        }

        return eff.Get("sparse_infill_density") is { IsUnparsed: false, Count: > 0 } && Density(eff) <= 0;
    }

    private static double Density(EffectiveConfig eff)
    {
        if (eff.Get("sparse_infill_density") is not { IsUnparsed: false, Count: > 0 } v)
        {
            return 0;
        }

        string t = v.Texts[0].Trim().TrimEnd('%');
        return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) ? d : 0;
    }

    private static FilamentId? ParseExtruder(string? text, int filamentCount, out bool invalid)
    {
        invalid = false;
        if (text is null || text.Trim() == "0")
        {
            return null;
        }

        // 照原版 istringstream 读整数前缀（`2.0`、`2.5` 读作 2）；没有数字或溢出时原版同样加载失败〔Lix bbs_3mf.cpp、Config.hpp〕。
        if (Config.LixDefaults.StreamIntStrict(text) is not int v)
        {
            invalid = true;
            return null;
        }

        // 越界照原版：≤ 0 为继承（不改），大于耗材数的收回到耗材 1〔Lix PrintObject.cpp〕。
        if (v < 1)
        {
            return null;
        }

        return FilamentId.FromConfigExtruder(v > filamentCount ? 1 : v);
    }

    /// <summary>物体 <paramref name="o"/> 各实例中按零件序的包围盒（实例 × 零件）。</summary>
    private static (Dictionary<int, BoundingBox3[]> Boxes, int Instances) Boxes(PreparedScene prepared, int o)
    {
        var byPart = new Dictionary<int, List<(int Inst, BoundingBox3 Box)>>();
        int instances = 0;
        foreach (PreparedPart pp in prepared.Parts)
        {
            if (pp.ObjectIndex.Value != o)
            {
                continue;
            }

            instances = Math.Max(instances, pp.InstanceIndex.Value + 1);
            if (!byPart.TryGetValue(pp.PartIndex.Value, out List<(int, BoundingBox3)>? list))
            {
                list = [];
                byPart[pp.PartIndex.Value] = list;
            }

            list.Add((pp.InstanceIndex.Value, pp.Mesh.Bounds()));
        }

        var boxes = new Dictionary<int, BoundingBox3[]>();
        foreach ((int part, List<(int Inst, BoundingBox3 Box)> list) in byPart)
        {
            var arr = new BoundingBox3[instances];
            foreach ((int inst, BoundingBox3 box) in list)
            {
                arr[inst] = box;
            }

            boxes[part] = arr;
        }

        return (boxes, instances);
    }

    /// <summary>两零件在某个实例中包围盒相交（闭区间，含接触：只会多枚举，不会漏）。</summary>
    private static bool Meets(Dictionary<int, BoundingBox3[]> boxes, int instances, int a, int b)
    {
        if (!boxes.TryGetValue(a, out BoundingBox3[]? ba) || !boxes.TryGetValue(b, out BoundingBox3[]? bb))
        {
            return false;
        }

        for (int i = 0; i < instances; i++)
        {
            BoundingBox3 x = ba[i], y = bb[i];
            if (!x.IsEmpty && !y.IsEmpty
                && x.Min.X <= y.Max.X && y.Min.X <= x.Max.X
                && x.Min.Y <= y.Max.Y && y.Min.Y <= x.Max.Y
                && x.Min.Z <= y.Max.Z && y.Min.Z <= x.Max.Z)
            {
                return true;
            }
        }

        return false;
    }
}
