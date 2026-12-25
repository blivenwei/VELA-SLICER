using System;
using System.Collections.Generic;
using System.Linq;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Mdl;

/// <summary>网格源：原始坐标 binary64（x, y, z 交错，文件顶点顺序）、单位系数 K、三角形下标。不可变，可被多个零件共享。</summary>
public sealed class MeshSource
{
    internal MeshSource(double[] coordinates, int[] triangles, long nmPerUnit, string partPath, string objectId, SourcePrecision precision = SourcePrecision.Binary64)
    {
        Precision = precision;
        Coordinates = coordinates;
        Triangles = triangles;
        NmPerUnit = nmPerUnit;
        PartPath = partPath;
        ObjectId = objectId;
    }

    public double[] Coordinates { get; }

    public int[] Triangles { get; }

    public long NmPerUnit { get; }

    public string PartPath { get; }

    public string ObjectId { get; }

    /// <summary>变换的平移按 mm 读、不乘单位系数（3MF，照原版）。AMF 等其他格式为 false：平移与顶点同按文件单位。</summary>
    public bool TranslationInMm { get; init; }

    /// <summary>坐标的来源精度（STL 为 binary32，其余为 binary64）；只供报告。</summary>
    public SourcePrecision Precision { get; }

    /// <summary>逐三角形的多色涂色串（<c>paint_color</c>）；没有该属性的网格为 null，未涂或坏串的三角形为 null。往返写出仍用三角形的原样属性，不读本表。</summary>
    public string?[]? PaintColor { get; init; }

    /// <summary>其余逐三角形涂色串：属性名（<c>paint_supports</c>、<c>paint_seam</c>、<c>paint_fuzzy_skin</c>；旧名 <c>paint_fuzzy</c> 记作后者）→
    /// 各三角形的串。只供会话原样写回，切片不读。</summary>
    public System.Collections.Generic.SortedDictionary<string, string?[]>? OtherPaint { get; init; }

    /// <summary>3MF 网格上只取 <c>slic3rpe:</c> 前缀涂色的同一张表；导入组装后的零件网格上为 null。</summary>
    internal System.Collections.Generic.SortedDictionary<string, string?[]>? PrusaPaint { get; init; }

    public int VertexCount => Coordinates.Length / 3;

    public int TriangleCount => Triangles.Length / 3;
}

public enum SourcePrecision
{
    Binary64 = 0,
    Binary32 = 1,
}

/// <summary>场景的来源格式：只供报告；任何判定只读 <see cref="ModelFeatures.StlInput"/> / <see cref="ModelFeatures.MeshFileInput"/>。</summary>
public enum SourceFormat
{
    ThreeMf = 0,
    StlBinary = 1,
    StlAscii = 2,
    Obj = 3,
    Amf = 4,
    AmfZip = 5,

    Drc = 6,

    Svg = 7,
}

/// <summary>组件矩阵链的一个节点（持久链表，父节点为更外层）。</summary>
public sealed record ChainLink(AffineRaw Transform, ChainLink? Parent);

public enum PartKind
{
    Printable = 0,
    Modifier = 1,
    Unknown = 2,

    /// <summary>支撑阻断体（`part@subtype` = `support_blocker`〔Lix：Model.cpp〕）：不打印，只在生成支撑时切片。</summary>
    SupportBlocker = 3,

    /// <summary>支撑增强体（`part@subtype` = `support_enforcer`〔Lix：Model.cpp〕）：不打印，只在生成支撑时切片。</summary>
    SupportEnforcer = 4,

    /// <summary>负体积（`part@subtype` = `negative_part`，旧格式 `volume_type` 同）〔Lix：Model.cpp、PrintObjectSlice.cpp〕：不打印，从按零件次序排在它之前的可打印零件截面中减去。</summary>
    NegativeVolume = 5,

    /// <summary>
    /// 精确接缝强辅助体（`precise_seam_center` / `precise_seam_left` / `precise_seam_right`）〔Lix：Model.cpp；GCode/PreciseSeam.cpp〕：不打印，
    /// 只在放接缝时逐层切片，把外墙接缝放到辅助体截面与外墙环公共段的中点 / 左端 / 右端。
    /// </summary>
    PreciseSeamCenter = 6,

    /// <summary>同上，公共段左端（逆时针走向的第一点）。</summary>
    PreciseSeamLeft = 7,

    /// <summary>同上，公共段右端（逆时针走向的最后一点）。</summary>
    PreciseSeamRight = 8,

    /// <summary>精确接缝弱辅助体（`precise_seam_enforced`）：把与外墙环公共段上的候选点标为增强。</summary>
    PreciseSeamEnforced = 9,

    /// <summary>同上，`precise_seam_blocked`：标为阻断。</summary>
    PreciseSeamBlocked = 10,

    /// <summary>同上，`precise_seam_neutral`：标为中性（覆盖较低优先级的弱辅助体）。</summary>
    PreciseSeamNeutral = 11,
}

/// <summary>零件类型的归类。</summary>
public static class PartKinds
{
    /// <summary>精确接缝辅助体（强弱六类）：不打印、不是区域〔Lix：Model.hpp is_precise_seam〕。</summary>
    public static bool IsPreciseSeam(this PartKind kind) => kind is >= PartKind.PreciseSeamCenter and <= PartKind.PreciseSeamNeutral;
}

/// <summary>零件：网格源、三角形子集、组成矩阵链（零件到物体；链首为最外层组件）、类型与逐零件设置原文。</summary>
public sealed class Part
{
    private readonly ChainLink? chain;

    internal Part(string id, string name, PartKind kind, string kindText, MeshSource mesh, TriangleSubset subset, ChainLink? componentChain, IReadOnlyList<KeyValuePair<string, string>> settings)
    {
        Id = id;
        Name = name;
        Kind = kind;
        KindText = kindText;
        Mesh = mesh;
        Subset = subset;
        chain = componentChain;
        Settings = Config.LixDefaults.StreamSettings(settings);
    }

    public string Id { get; }

    public string Name { get; }

    public PartKind Kind { get; }

    /// <summary>类型原文（风格 A 的 subtype 或核心对象 type）。</summary>
    public string KindText { get; }

    public MeshSource Mesh { get; }

    public TriangleSubset Subset { get; }

    /// <summary>零件到物体的组成矩阵链，按 M′ = T_item · T1 · … · Tk 中 T1…Tk 的顺序；不在 MDL 中相乘。链以共享前缀的持久链表保存（内存随链数而非零件数 × 深度增长），调用时才展开。</summary>
    public AffineRaw[] ComponentChain()
    {
        int n = 0;
        for (ChainLink? l = chain; l is not null; l = l.Parent)
        {
            n++;
        }

        var a = new AffineRaw[n];
        for (ChainLink? l = chain; l is not null; l = l.Parent)
        {
            a[--n] = l.Transform;
        }

        return a;
    }

    /// <summary>（实例，零件）的完整放置链：构建项变换 + 组件链。</summary>
    public AffineRaw[] PlacementChain(Instance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        AffineRaw[] c = ComponentChain();
        var a = new AffineRaw[c.Length + 1];
        a[0] = instance.Transform;
        c.CopyTo(a, 1);
        return a;
    }

    public IReadOnlyList<KeyValuePair<string, string>> Settings { get; }

    /// <summary>零件带表面浮雕（3MF 文字 / SVG 部件的 <c>use_surface</c> =
    /// 1）。只供混色守卫判"表面浮雕指定混色耗材"（<c>MIX_UNSUPPORTED_INTERIM.surface_emboss</c>）；浮雕深度等其余数据不读。</summary>
    public bool SurfaceEmboss { get; init; }

    /// <summary>表面浮雕的投影深度（mm）：新式 shape 为 0 时取 10，旧式 text 照读。混色夺取的外扩量按它求。</summary>
    public double SurfaceEmbossDepthMm { get; init; }

    /// <summary>透传的浮雕元素原文与 SVG 条目；文档会话挂到零件上原样写回，切片不读。没有时 null。</summary>
    public Session.EmbossPassthrough? Emboss { get; init; }

    /// <summary>同一零件，逐零件设置换为 <paramref name="settings"/>（切片请求的逐对象设置）。</summary>
    internal Part WithSettings(IReadOnlyList<KeyValuePair<string, string>> settings) => new(Id, Name, Kind, KindText, Mesh, Subset, chain, Config.LixDefaults.StreamSettings(settings, Settings))
    {
        SurfaceEmboss = SurfaceEmboss,
        SurfaceEmbossDepthMm = SurfaceEmbossDepthMm,
        Emboss = Emboss,
    };

    /// <summary>零件三角形数（子集大小）。</summary>
    public int TriangleCount => Subset.IsAll ? Mesh.TriangleCount : Subset.Resolve(Mesh.TriangleCount).Length;
}

/// <summary>实例（构建项）：实例序号、构建项变换、printable。</summary>
public sealed record Instance(int Index, AffineRaw Transform, bool Printable)
{
    /// <summary>原版实例的 auto-drop 标记（3MF 构建项 <c>auto_drop</c>，缺省为真）；只供文档会话的落床规则与 owned 3MF 写回。</summary>
    public bool AutoDrop { get; init; } = true;

    /// <summary>整数落床平移 T（nm）。只有 STL / OBJ / AMF 实例在 P1 之后求出并以 <c>with</c> 写入；3MF 实例恒为 null。在放置量化之后以整数加法施加，不写进 M′。</summary>
    public Point3? BedDropNm { get; init; }

    /// <summary>
    /// 盘原点平移（nm，= −所选盘原点）。只有 3MF 工程第 2 盘起的实例由选盘（M4Inputs.SelectPlate）以 <c>with</c> 写入；
    /// 与 <see cref="BedDropNm"/> 同一时点（放置量化之后、任务平移之前）以整数加法施加。
    /// </summary>
    public Point3? PlateShiftNm { get; init; }
}

/// <summary>高度范围：min、max（nm，物体坐标）与有序键值对原文。按文件出现顺序承载，不排序、不去重；min ≥ max 的范围也保留（导入时警告）。</summary>
public sealed record HeightRange(long MinNm, long MaxNm, IReadOnlyList<KeyValuePair<string, string>> Settings)
{
    /// <summary>键值对；数值键照原版读数字前缀后的值（<see cref="Config.LixDefaults.StreamSettings"/>）。</summary>
    public IReadOnlyList<KeyValuePair<string, string>> Settings { get; init; } = Config.LixDefaults.StreamSettings(Settings);

    /// <summary>读入时的原值：<c>min_z</c>、<c>max_z</c> 的双精度毫米值与未经数字前缀改写的键值对。会话的高度范围取它，写回后再读入得到同样的纳米值；非文件读入的范围为 null。</summary>
    internal (double MinMm, double MaxMm, IReadOnlyList<KeyValuePair<string, string>> Settings)? Raw { get; init; }
}

/// <summary>物体。</summary>
public sealed class ModelObject
{
    internal ModelObject(string id, string name, IReadOnlyList<Part> parts, IReadOnlyList<Instance> instances, IReadOnlyList<KeyValuePair<string, string>> settings,
        IReadOnlyList<HeightRange>? heightRanges = null, IReadOnlyList<long>? layerHeightProfile = null, IReadOnlyList<BrimPoint>? brimPoints = null)
    {
        Id = id;
        Name = name;
        Parts = parts;
        Instances = instances;
        Settings = Config.LixDefaults.StreamSettings(settings);
        HeightRanges = heightRanges ?? [];
        LayerHeightProfile = layerHeightProfile ?? [];
        BrimPoints = brimPoints ?? [];
    }

    public string Id { get; }

    public string Name { get; }

    public IReadOnlyList<Part> Parts { get; }

    public IReadOnlyList<Instance> Instances { get; }

    public IReadOnlyList<KeyValuePair<string, string>> Settings { get; }

    public IReadOnlyList<HeightRange> HeightRanges { get; }

    /// <summary>层高曲线：(z, h) 平铺，nm，物体坐标；没有或不能使用时为空。</summary>
    public IReadOnlyList<long> LayerHeightProfile { get; }

    /// <summary>手绘 brim 耳朵点（<c>brim_type</c> = painted 时用），按文件出现顺序；没有时为空。</summary>
    public IReadOnlyList<BrimPoint> BrimPoints { get; }

    /// <summary>同一物体，零件与逐物体设置换为给定值（切片请求的逐对象设置）。</summary>
    internal ModelObject With(IReadOnlyList<Part> parts, IReadOnlyList<KeyValuePair<string, string>> settings) =>
        new(Id, Name, parts, Instances, Config.LixDefaults.StreamSettings(settings, Settings), HeightRanges, LayerHeightProfile, BrimPoints);
}

/// <summary>手绘 brim 耳朵点：物体坐标（mm）与耳朵半径（mm），单精度照原版〔Lix：<c>BrimEarsPoint.hpp</c> <c>BrimPoint</c>〕。</summary>
public readonly record struct BrimPoint(float X, float Y, float Z, float HeadFrontRadius);

/// <summary>逐层自定义 G-code 的工程模式〔Lix：<c>CustomGCode.hpp</c> Mode〕。</summary>
public enum CustomGcodeMode
{
    Undef,
    SingleExtruder,
    MultiAsSingle,
    MultiExtruder,
}

/// <summary>
/// 逐层自定义 G-code 的一条：层顶高度（mm，切片 print_z）、类型（原版枚举值，0 换色、1 暂停、2 换料、3 模板、4 自定义；
/// 其余值同自定义）、耗材号（从 1 起）、颜色与附加文本〔Lix：<c>CustomGCode.hpp</c>〕。
/// </summary>
public sealed record CustomGcodeItem(double PrintZ, int Type, int Extruder, string Color, string Extra)
{
    public const int ColorChange = 0;
    public const int PausePrint = 1;
    public const int ToolChange = 2;
    public const int Template = 3;
    public const int Custom = 4;
}

/// <summary>一块盘的逐层自定义 G-code：模式与条目（文件次序）。</summary>
public sealed record CustomGcodeInfo(CustomGcodeMode Mode, IReadOnlyList<CustomGcodeItem> Items);

/// <summary>盘：编号与成员（物体序号，实例序号）。</summary>
public sealed record Plate(int Number, IReadOnlyList<(int ObjectIndex, int InstanceIndex)> Members)
{
    /// <summary>文件里没有盘记录、由读入器合成的那一块盘。</summary>
    public bool Synthesized { get; init; }
}

public enum ProjectStyle
{
    Core = 0,
    StyleA = 1,
    StyleB = 2,
}

/// <summary>导入报告：警告按（代码，部件路径）汇总计数，按序数排序。</summary>
public sealed class ImportReport
{
    private readonly List<(string Code, string Path)> raw = [];
    private readonly SortedDictionary<(string Code, string Path), int> counted = new(OrdinalPair);

    private static readonly Comparer<(string Code, string Path)> OrdinalPair = Comparer<(string Code, string Path)>.Create(static (a, b) =>
    {
        int c = string.CompareOrdinal(a.Code, b.Code);
        return c != 0 ? c : string.CompareOrdinal(a.Path, b.Path);
    });

    public void Warn(string code, string partPath) => raw.Add((code, partPath));

    /// <summary>一次记 <paramref name="count"/> 次同一警告（STL 逐三角形的警告：不逐条保存，内存不随次数增长）。</summary>
    internal void Warn(string code, string partPath, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (count > 0)
        {
            counted[(code, partPath)] = checked(counted.GetValueOrDefault((code, partPath)) + count);
        }
    }

    /// <summary>把 <paramref name="other"/> 的全部记录依次接在本报告之后（并行读入的部件报告按部件次序并入，同逐个读入时直接记在本报告上）。</summary>
    internal void Append(ImportReport other)
    {
        ArgumentNullException.ThrowIfNull(other);
        raw.AddRange(other.raw);
        foreach (KeyValuePair<(string Code, string Path), int> kv in other.counted)
        {
            counted[kv.Key] = checked(counted.GetValueOrDefault(kv.Key) + kv.Value);
        }
    }

    /// <summary>（代码，部件路径，次数），按代码、路径的序数排序。</summary>
    public IReadOnlyList<(string Code, string PartPath, int Count)> Summary()
    {
        var items = raw.ToArray();
        StableSort.Sort(items, Comparer<(string Code, string Path)>.Create(static (a, b) =>
        {
            int c = string.CompareOrdinal(a.Code, b.Code);
            return c != 0 ? c : string.CompareOrdinal(a.Path, b.Path);
        }));
        var result = new List<(string, string, int)>();
        int i = 0;
        while (i < items.Length)
        {
            int j = i;
            while (j < items.Length && items[j] == items[i])
            {
                j++;
            }

            result.Add((items[i].Code, items[i].Path, j - i));
            i = j;
        }

        if (counted.Count == 0)
        {
            return result;
        }

        // 计数记录并入同（代码，路径）的逐条记录；有序字典按（代码，路径）序数次序枚举。
        var merged = new SortedDictionary<(string Code, string Path), int>(OrdinalPair);
        foreach ((string c, string p, int n) in result)
        {
            merged[(c, p)] = n;
        }

        foreach (KeyValuePair<(string Code, string Path), int> kv in counted)
        {
            merged[kv.Key] = checked(merged.GetValueOrDefault(kv.Key) + kv.Value);
        }

        var all = new List<(string, string, int)>(merged.Count);
        foreach (KeyValuePair<(string Code, string Path), int> kv in merged)
        {
            all.Add((kv.Key.Code, kv.Key.Path, kv.Value));
        }

        return all;
    }
}

/// <summary>导入成功后构造的场景（导入原子性）。</summary>
public sealed class Scene
{
    internal Scene(ProjectStyle style, IReadOnlyList<ModelObject> objects, IReadOnlyList<Plate> plates, ImportReport report, ModelFeatures features, IReadOnlyDictionary<int, IReadOnlyList<KeyValuePair<string, string>>> plateSettings, PackageLayout? package = null, SourceFormat sourceFormat = SourceFormat.ThreeMf)
    {
        // 门禁特征随场景传递，不得为 null。
        ArgumentNullException.ThrowIfNull(features);
        SourceFormat = sourceFormat;
        Package = package;
        Style = style;
        Objects = objects;
        Plates = plates;
        Report = report;
        Features = features;
        PlateSettings = plateSettings;
    }

    public ProjectStyle Style { get; }

    public SourceFormat SourceFormat { get; }

    public IReadOnlyList<ModelObject> Objects { get; }

    public IReadOnlyList<Plate> Plates { get; }

    public ImportReport Report { get; }

    public ModelFeatures Features { get; }

    /// <summary>盘级键值对原文（<c>plate/metadata</c>）：键为盘号；值为该盘全部带 key 的 metadata，按出现顺序（缺 value 取空串，不去重）。没有 plate 元素或非风格 A 时，盘 1 的列表为空。</summary>
    public IReadOnlyDictionary<int, IReadOnlyList<KeyValuePair<string, string>>> PlateSettings { get; }

    /// <summary>源包的条目布局（写出用；3MF 才有）。</summary>
    internal PackageLayout? Package { get; }

    /// <summary>根模型部件的 <c>Application</c> 元数据文本（3MF；没有为 null）。</summary>
    public string? GeneratorApplication { get; init; }

    /// <summary>根模型部件的 <c>OrcaSlicer</c> 元数据文本（3MF；没有为 null）。</summary>
    public string? GeneratorOrcaSlicer { get; init; }

    /// <summary>逐层自定义 G-code，按盘号（<c>plate_info@id</c>，从 1 起）；没有该条目或根元素不对时为空。</summary>
    public IReadOnlyDictionary<int, CustomGcodeInfo> CustomGcodes { get; init; } = new Dictionary<int, CustomGcodeInfo>();

    /// <summary>浮雕元数据读入提示（使用其他前缀、未透传的元素），文档会话并入导入报告的 <c>decalNotices</c>。</summary>
    public IReadOnlyList<string> EmbossNotices { get; init; } = [];

    /// <summary>model_settings 的 <c>assemble</c> 条目，按文件次序；只有本家风格 A 工程才有（第三方 3MF 按实例拆了物体，条目对不上，不收）。</summary>
    internal IReadOnlyList<ThreeMf.StyleAAssembleItem> AssembleItems { get; init; } = [];

    /// <summary><c>Metadata/assembly_model.json</c> 的原文；只在本家风格 A 工程读，没有或为空时 null。</summary>
    internal string? AssemblyModelJson { get; init; }

    /// <summary><c>Metadata/u1_explosion_plan.json</c> 的原文（装配视图分组爆炸的方案，D-UI-024 第 11 节）；只在本家风格 A 工程读。没有、或条目不能用时 null。</summary>
    internal string? ExplosionPlanJson { get; init; }

    /// <summary>爆炸方案条目在但不能用（不是 JSON 对象、超过上限）时的一句提示，并入导入报告的 <c>explosionPlanNotice</c>；否则 null。</summary>
    internal string? ExplosionPlanNotice { get; init; }

    /// <summary>选盘之后所选盘的逐层自定义 G-code；没有为 null。</summary>
    public CustomGcodeInfo? SelectedCustomGcodes => CustomGcodes.Count == 1 ? CustomGcodes.Values.Single() : null;
}

/// <summary>源包的条目布局：按原中央目录顺序的非目录条目；解析过的模型部件带其树（重新序列化），其余原样保留（写出时从源包重新解压、校验后写入）。</summary>
internal sealed class PackageLayout(SlicerNet.Core.Mdl.Zip.IPackageSource source, SlicerNet.Core.Mdl.Zip.ZipLimits limits, List<(SlicerNet.Core.Mdl.Zip.ZipEntry Entry, SlicerNet.Core.Mdl.Xml.XElem? Model, long TotalBefore)> entries)
{
    public SlicerNet.Core.Mdl.Zip.IPackageSource Source { get; } = source;

    public SlicerNet.Core.Mdl.Zip.ZipLimits Limits { get; } = limits;

    public List<(SlicerNet.Core.Mdl.Zip.ZipEntry Entry, SlicerNet.Core.Mdl.Xml.XElem? Model, long TotalBefore)> Entries { get; } = entries;
}
