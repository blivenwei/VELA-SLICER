using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Session;

/// <summary>会话所处的模式（D-SES-001）：模型模式只有一个会话、修订号不上线；工程模式每个 authority 一个会话。</summary>
public enum DocumentMode
{
    Model,
    Project,
}

/// <summary>一个部件的网格：毫米坐标（xyz 连续）与三角形顶点下标（三个一组），只含本部件用到的顶点。不可变，多个状态共享同一引用。</summary>
public sealed class DocumentMesh
{
    internal DocumentMesh(double[] coordinatesMm, int[] triangles)
    {
        CoordinatesMm = coordinatesMm;
        Triangles = triangles;
    }

    /// <summary>部件本地坐标（未乘部件变换），单位毫米。</summary>
    internal double[] CoordinatesMm { get; }

    internal int[] Triangles { get; }

    public int VertexCount => CoordinatesMm.Length / 3;

    public int TriangleCount => Triangles.Length / 3;
}

/// <summary>部件类型，取值与原版 <c>ModelVolumeType</c> 的整数编码相同（场景摘要 <c>type</c>）。</summary>
public enum DocumentVolumeType
{
    ModelPart = 0,
    NegativeVolume = 1,
    ParameterModifier = 2,
    SupportBlocker = 3,
    SupportEnforcer = 4,

    // 精确接缝辅助体（不打印）〔Lix：Model.hpp ModelVolumeType〕。
    PreciseSeamCenter = 5,
    PreciseSeamLeft = 6,
    PreciseSeamRight = 7,
    PreciseSeamEnforced = 8,
    PreciseSeamBlocked = 9,
    PreciseSeamNeutral = 10,
}

/// <summary>一个部件。<see cref="Config"/> 为部件自身的设置（键 → 原版序列化文本）。</summary>
public sealed record DocumentVolume(
    ulong Id,
    string Name,
    DocumentVolumeType Type,
    DocumentMesh Mesh,
    Affine34 Transform,
    ImmutableSortedDictionary<string, string> Config,
    ImmutableArray<string?> PaintColor)
{
    /// <summary>其余逐三角形涂色（<c>paint_supports</c>、<c>paint_seam</c>、<c>paint_fuzzy_skin</c> → 各三角形的串，与 <see cref="Mesh"/> 三角形次序一致）。会话只原样保留并写回
    /// owned 3MF，涂色不得丢。</summary>
    public ImmutableSortedDictionary<string, ImmutableArray<string?>> OtherPaint { get; init; } =
        ImmutableSortedDictionary.Create<string, ImmutableArray<string?>>(StringComparer.Ordinal);

    /// <summary>object-config 给的原文（只收规范写法会丢值的键）。与 <see cref="Config"/> 的值不再对应时作废。</summary>
    public ImmutableSortedDictionary<string, string> Exact { get; init; } = ImmutableSortedDictionary.Create<string, string>(StringComparer.Ordinal);

    /// <summary><see cref="Config"/> 叠上仍有效的原文：内部计算读原值用，对外读出仍用 <see cref="Config"/>。</summary>
    internal ImmutableSortedDictionary<string, string> ExactConfig => NativeOptionCodec.WithExact(Config, Exact);

    /// <summary>透传的浮雕元数据：读入时零件段里 <c>slic3rpe:shape</c> / <c>slic3rpe:text</c> 元素的原文与 shape 引用的包内 <c>3D/*.svg</c> 条目；写出时原样写回。不进贴花输入哈希；没有时为
    /// null。</summary>
    public EmbossPassthrough? Emboss { get; init; }

    /// <summary>原版 <c>ModelVolume::source</c> 为空（工程摘要卷的 <c>sourcePath</c> 为空串）：文字新建的部件、拆成对象与拆成部件得到的部件、切割得到的部件〔Lix Model.cpp、CutUtils.cpp
    /// <c>add_cut_volume</c>〕。</summary>
    public bool SourceCleared { get; init; }

    /// <summary>
    /// 3MF 零件 metadata <c>source_file</c>（原版读入时写进 <c>ModelVolume::source.input_file</c>）；
    /// 没有时为 null（工程摘要的 <c>sourcePath</c> 取载入路径）。
    /// </summary>
    public string? SourceFile { get; init; }

    /// <summary>原版 <c>ModelVolume::source.mesh_offset</c>：部件网格在其源文件坐标系里的位置，"源坐标 = 网格坐标 + 源偏移"。读入时记下居中位移，3MF 零件带 <c>source_offset_x/y/z</c>
    /// 时逐键取它；没有居中的网格为零。不来自读入的部件为 null（按零处理）。</summary>
    public MeshOffset? SourceOffset { get; init; }

    /// <summary>原版 <c>source.object_idx</c> / <c>volume_idx</c>：部件在源文件里的对象、零件序号，没有为 −1；3MF 零件带 <c>source_object_id</c> /
    /// <c>source_volume_id</c> 时照读（<c>::atoi</c>）。</summary>
    public int SourceObjectIndex { get; init; } = -1;

    /// <inheritdoc cref="SourceObjectIndex"/>
    public int SourceVolumeIndex { get; init; } = -1;

    /// <summary>原版 <c>source.is_converted_from_inches</c>：3MF 零件 <c>source_in_inches</c> 为 "1"。</summary>
    public bool SourceInInches { get; init; }

    /// <summary>原版 <c>source.is_converted_from_meters</c>：3MF 零件 <c>source_in_meters</c> 为 "1"。</summary>
    public bool SourceInMeters { get; init; }

    /// <summary>派生零件的来源（贴花 Key、Seq）；普通部件为 null。派生零件的几何由贴花决定，配置是用户数据。</summary>
    public DecalOrigin? Derived { get; init; }

    /// <summary>用户的基础涂色：只有该部件带贴花着色时非空，此时 <see cref="PaintColor"/> 为有效涂色；涂色编辑在它非空时读写它（<see cref="PaintEdit.Strings"/>）。</summary>
    public ImmutableArray<string?> BasePaintColor { get; init; } = [];

    /// <summary>原版 <c>ModelVolume::m_assemble_transformation</c>：装配视图里零件在对象中的位置；null 为未记录，此时取 <see cref="Transform"/>。不进切片。</summary>
    public Affine34? Assemble { get; init; }

    /// <summary>原版 <c>m_part_guid</c>：模型零件的稳定标识，准备模型与装配模型按它对应；3MF 写在 <c>part@uuid</c>。提交时给没有的模型零件补一个；几个零件可以相同（原版整对象复制照带）。</summary>
    public string? PartGuid { get; init; }

    /// <summary>原版 <c>m_assembly_src_guid</c>：装配模型的零件指回的准备零件 GUID；准备模型里通常为 null（3MF metadata <c>assembly_src_guid</c> 只读）。</summary>
    public string? AssemblySource { get; init; }
}

/// <summary>部件的源偏移（毫米）。</summary>
public readonly record struct MeshOffset(double X, double Y, double Z)
{
    /// <summary>逐轴相加。</summary>
    public MeshOffset Plus(MeshOffset b) => new(X + b.X, Y + b.Y, Z + b.Z);

    /// <summary>逐轴相减。</summary>
    public MeshOffset Minus(MeshOffset b) => new(X - b.X, Y - b.Y, Z - b.Z);
}

/// <summary>一个零件透传的浮雕元数据：<see cref="Elements"/> 为零件段内 <c>slic3rpe:shape</c> / <c>slic3rpe:text</c> 元素的原文（按文件次序）；<see cref="Files"/> 为
/// shape 的 <c>filepath3mf</c> 指向、且包内存在的条目（按路径去重）。</summary>
public sealed record EmbossPassthrough(ImmutableArray<string> Elements, ImmutableArray<EmbossFile> Files);

/// <summary>透传的包内文件（<c>3D/*.svg</c>）：条目名与字节。</summary>
public sealed record EmbossFile(string Path, ImmutableArray<byte> Bytes);

/// <summary>一个实例。<see cref="AutoDrop"/> 为原版的 auto-drop 标记（落床规则用）。</summary>
public sealed record DocumentInstance(ulong Id, Affine34 Transform, bool Printable, bool AutoDrop)
{
    /// <summary>原版 <c>ModelInstance::m_assemble_transformation</c>：装配视图里实例的位置；null 为单位阵（原版缺省）。缩放取打印变换的缩放（<see cref="AssemblePose.Instance"/>）
    /// 。不进切片。</summary>
    public Affine34? Assemble { get; init; }

    /// <summary>原版 <c>m_assemble_initialized</c>：装配位置已记录。未记录的对象提交时照原版 <c>set_assembly_pos</c> 摆到装配场景右侧（<see cref="AssemblePose.Heal"/>）。
    /// </summary>
    public bool AssembleInitialized { get; init; }

    /// <summary>单零件按连通拆出的块（新对象）的装配位置留到进入装配视图时，照 <c>set_assembly_pos</c> 摆在装配模型右侧（Bambu 实际表现）；提交时的 <see cref="AssemblePose.Heal"/> 不摆它。进程内标记，
    /// 不写 3MF。</summary>
    public bool AssembleDeferred { get; init; }

    /// <summary>原版 <c>ModelInstance::m_offset_to_assembly</c>（毫米）：只从 3MF 读入，爆炸时按（比例 − 1）倍外推；缺省为零。</summary>
    public MeshOffset OffsetToAssembly { get; init; }

    /// <summary>
    /// 原版 <c>ModelInstance::loaded_id</c>（工程摘要 <c>loadedId</c> / <c>members[].identifyId</c>）：文字新建、切割、拆成对象新建的实例为其实例 ID；
    /// 载入的实例取工程事实的 identify_id，其余为 0。
    /// </summary>
    public ulong LoadedId { get; init; }
}

/// <summary>一个对象。<see cref="LayerHeightProfile"/> 为原版的层高曲线平铺数组（成对：高度、层高）。</summary>
public sealed record DocumentObject(
    ulong Id,
    string Name,
    ImmutableSortedDictionary<string, string> Config,
    ImmutableArray<double> LayerHeightProfile,
    ImmutableArray<DocumentVolume> Volumes,
    ImmutableArray<DocumentInstance> Instances)
{
    /// <summary>本对象在源 3MF 中的序号（从 1 起；不是 3MF 对象 id）；不来自 3MF 时为 0。工程写出按它把源包中按对象序号存的条目（高度范围、切割信息、耳状边缘点）改到新序号。</summary>
    public int SourceObject { get; init; }

    /// <summary>切割关联的状态：缺省 <see cref="CutState.FromSource"/>（照源包 <c>cut_information.xml</c> 里本对象的段）；解除切割关联后为
    /// <see cref="CutState.Invalidated"/>；单位换算后为 <see cref="CutState.ConnectorsDropped"/>。判断见 <see cref="CutInfo"/>。</summary>
    public CutState CutState { get; init; }

    /// <summary>object-config 给的原文（只收规范写法会丢值的键）。与 <see cref="Config"/> 的值不再对应时作废。</summary>
    public ImmutableSortedDictionary<string, string> Exact { get; init; } = ImmutableSortedDictionary.Create<string, string>(StringComparer.Ordinal);

    /// <summary><see cref="Config"/> 叠上仍有效的原文：内部计算读原值用，对外读出仍用 <see cref="Config"/>。</summary>
    internal ImmutableSortedDictionary<string, string> ExactConfig => NativeOptionCodec.WithExact(Config, Exact);

    /// <summary>高度范围（原版 <c>layer_config_ranges</c>）：读入的次序照文件，整表替换后按 (min, max) 稳定排序。null 表示"未解析，沿用源包条目"：风格 B 的 3MF 与不来自读入的对象，写出时按
    /// <see cref="SourceObject"/> 从源包拷贝。</summary>
    public ImmutableArray<DocumentLayerRange>? LayerRanges { get; init; }

    /// <summary>对象上的贴花，次序即派生次序；缺省为空。</summary>
    public ImmutableArray<DocumentDecal> Decals { get; init; } = [];

    /// <summary>派生清单；没有贴花也没有清单的对象为 null。</summary>
    public DecalManifest? Manifest { get; init; }

    /// <summary>透传的对象级元数据：读入时只收白名单键（<see cref="IsOpaqueMetadataKey"/>），原样存值；写出时在 <c>model_settings.config</c> 的对象段按原值写回。不解析、不改。缺省为空。
    /// </summary>
    public ImmutableSortedDictionary<string, string> OpaqueMetadata { get; init; } = NoOpaqueMetadata;

    internal static ImmutableSortedDictionary<string, string> NoOpaqueMetadata { get; } = ImmutableSortedDictionary.Create<string, string>(StringComparer.Ordinal);

    /// <summary>透传白名单：贴花与对称涂色键。</summary>
    internal static bool IsOpaqueMetadataKey(string key) => key is "neotko_paint_decals_b64" or "neotko_paint_symmetry";
}

/// <summary>
/// 对象的一段高度范围：起点、终点（mm，对象坐标，双精度原值）与本段配置（键 → 原文，按键排序；原版 <c>t_layer_config_ranges</c> 的一项）。
/// min ≥ max 的段照原版保留。
/// </summary>
public sealed record DocumentLayerRange(double MinZ, double MaxZ, ImmutableSortedDictionary<string, string> Config)
{
    /// <summary>两段的起止点与配置逐项相同。</summary>
    public bool SameAs(DocumentLayerRange other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (MinZ.CompareTo(other.MinZ) != 0 || MaxZ.CompareTo(other.MaxZ) != 0 || Config.Count != other.Config.Count)
        {
            return false;
        }

        foreach (KeyValuePair<string, string> kv in Config)
        {
            if (!other.Config.TryGetValue(kv.Key, out string? v) || !string.Equals(v, kv.Value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>一块盘的记录：名字、锁定、盘层配置。模型模式下成员按位置计算，不存表。</summary>
public sealed record DocumentPlate(ulong EntityId, string Name, bool Locked, ImmutableSortedDictionary<string, string> Config)
{
    /// <summary>存储的盘成员表（对象 ID、实例 ID），次序同 3MF 盘记录〔RC2 project_state.inc recover_membership〕。模型模式为 null（照旧按位置归盘）；工程模式为载入时恢复的表。</summary>
    public ImmutableArray<(ulong ObjectId, ulong InstanceId)>? Members { get; init; }

    /// <summary>该盘的逐层自定义 G-code〔RC2 <c>Model::plates_custom_gcodes</c>〕：载入时按盘号取自 <c>Metadata/custom_gcode_per_layer.xml</c>，随盘记录走（删盘去掉、移盘随盘移、
    /// 新盘为空）；null 为该盘没有条目。</summary>
    public SlicerNet.Core.Mdl.CustomGcodeInfo? CustomGcodes { get; init; }
}

/// <summary>预设选择的状态槽：应用请求原样、解析结果、组合出的预设基础层。会话只保存与叠放。</summary>
public sealed record PresetSelectionState(string RequestJson, string ResolvedJson, SessionConfig BaseLayer)
{
    /// <summary>所选的预设本身（工程保存按它们重组原版的宽配置；选择之后预设文件变了也不影响）。</summary>
    public PresetSelectionSources? Sources { get; init; }
}

/// <summary>一次选择用到的预设：请求、打印机、工艺（用户工艺时另有其记录）、各槽耗材（已补齐到头数）。</summary>
public sealed record PresetSelectionSources(
    PresetSelectionRequest Request,
    SlicerNet.Core.Config.ResolvedPreset Printer,
    SlicerNet.Core.Config.ResolvedPreset Process,
    SlicerNet.Core.Config.UserPreset? UserProcess,
    IReadOnlyList<SlicerNet.Core.Config.ResolvedPreset> Filaments)
{
    /// <summary>Speed 页手选用到的用户工艺预设（重组时用这些，不再读预设目录）。</summary>
    public IReadOnlyList<SlicerNet.Core.Config.UserPreset> ChosenUserProcesses { get; init; } = [];

    /// <summary>选择时叠进来的用户打印机与耗材预设（重组时用这些，不再读预设目录）。</summary>
    public IReadOnlyList<SlicerNet.Core.Config.ResolvedPreset> UserOverlay { get; init; } = [];
}

/// <summary>
/// 文档的源文件（3MF）：绝对路径与导入时的字节数、SHA-256（小写十六进制）。
/// 3MF 写出器据此逐字节拷贝没有部件策略认领的条目；拷贝前核对文件未变，变了即报 IoError。
/// </summary>
public sealed record DocumentSource(string Path, long Length, string Sha256Hex);

/// <summary>
/// 文档会话的一个状态。不可变：一切编辑都是 状态 → 新状态，由 <see cref="DocumentSession.TryCommit"/> 一次换入。
/// ID 在会话内单调分配、不复用；编辑不改下标与 ID，append 只在末尾追加，import 全部换新；
/// 同一个文档再读一遍（切片、撤销 / 重做后重新载入）取回原来的 ID（<see cref="DocumentNumbers"/>，D-SES-001 第 10 节）。
/// </summary>
public sealed record DocumentState
{
    public static DocumentState Empty(DocumentMode mode) => new()
    {
        Mode = mode,
        Objects = [],
        Plates = [],
        Config = SessionConfig.Defaults,
        NextId = 1,
    };

    public required DocumentMode Mode { get; init; }

    public required ImmutableArray<DocumentObject> Objects { get; init; }

    /// <summary>盘记录（来自文件；STL 等为空，此时视为一块盘）。</summary>
    public required ImmutableArray<DocumentPlate> Plates { get; init; }

    /// <summary>没有盘记录时（<see cref="Plates"/> 为空，读入器合成的那块盘）该盘的逐层自定义 G-code（源包盘 1 的条目）。盘记录建出来时（<see cref="ModelPlates.PlateSet"/>）挂到第一块盘上；
    /// 有盘记录时不用。</summary>
    public SlicerNet.Core.Mdl.CustomGcodeInfo? SyntheticPlateGcodes { get; init; }

    /// <summary>当前生效的扁平配置（<c>configuration</c> 读回的就是它）。</summary>
    public required SessionConfig Config { get; init; }

    /// <summary>预设选择；未选时 null（selection 应答 null）。</summary>
    public PresetSelectionState? Presets { get; init; }

    /// <summary>最近一次 import / append 的报告（应用形状的 JSON 文本）；没有时 null。</summary>
    public string? ImportReportJson { get; init; }

    /// <summary>导入时选的盘号（场景摘要 <c>plate_index</c>）。</summary>
    public int PlateIndex { get; init; }

    /// <summary>导入时的状态（源包打开时的样子）；写出器据此按引用判断部件是否改过。STL 与新建文档为 null。</summary>
    public DocumentState? Origin { get; init; }

    /// <summary>源 3MF 文件；STL / OBJ / AMF 与新建文档为 null。</summary>
    public DocumentSource? Source { get; init; }

    /// <summary>已发布的修订号（每次成功提交 +1）。</summary>
    public ulong Revision { get; init; }

    /// <summary>预设选择或任何配置层变化时 +1（④ 据此判断是否重写工程配置与嵌入预设）。</summary>
    public ulong ConfigRevision { get; init; }

    /// <summary>改变切片输入时 +1（作废保留的切片作业与预览）。</summary>
    public ulong InputEpoch { get; init; }

    /// <summary>读入时没有挂上的贴花条目：原字节在保存时写回；无序多重集，次序没有含义。</summary>
    public ImmutableArray<DetachedDecalEntry> DetachedDecalEntries { get; init; } = [];

    /// <summary>下一个可用 ID（对象、部件、实例、贴花共用一个计数）。</summary>
    public ulong NextId { get; init; }

    /// <summary>原版准备模型的 <c>m_assembly_model_json_str</c>：读入的 <c>Metadata/assembly_model.json</c> 原文（离开装配视图时换成装配模型的序列化）；随准备状态走。没有时 null。
    /// </summary>
    public string? AssemblyJson { get; init; }

    /// <summary>独立装配模型（原版 <c>m_assemble_model</c>）：零件网格与准备零件共用，设置、涂色、装配矩阵各一份，零件的 <see cref="DocumentVolume.AssemblySource"/> 指回准备零件。null
    /// 为未派生。不进切片、不进盘成员表。</summary>
    public ImmutableArray<DocumentObject>? Assembly { get; init; }

    /// <summary>装配模型在装配视图之外被删改过（准备视图删除的传播；原版 <c>m_assemble_undo_baseline_dirty</c>）：下次进入时应用清空装配撤销栈。</summary>
    public bool AssemblyStale { get; init; }

    /// <summary>装配视图分组爆炸的方案（<see cref="ExplosionPlanEntry"/>）：<c>Metadata/u1_explosion_plan.json</c> 的 JSON 原文，引擎不解读；随准备状态走、
    /// 也在装配快照里。没有时 null。</summary>
    public string? ExplosionPlan { get; init; }

    /// <summary>模型文档读入时宿主的"自动生成混色渐变"开关（import 请求的 <c>autoGenerateGradients</c>；照原版进程级开关
    /// <c>s_mixed_filament_auto_generate_enabled</c>〔Lix 3bd21e04 MixedFilament.cpp 33、GUI_App.cpp 2975〕）。文档按读入时的取值固定，追加、编辑照带，
    /// 下次读入才换。只在模型模式用（<see cref="MixConfig"/>）；工程模式用 <c>ProjectFacts.AutoGenerateGradients</c>。不进配置、不读回、不保存（D-MIX-008）。</summary>
    public bool AutoGenerateGradients { get; init; }

    /// <summary>混色建表用的配置：模型模式且 <see cref="AutoGenerateGradients"/> 为开、配置里没有宿主开关键时叠上 <c>u1tco_auto_generate_gradients</c> = 1，
    /// 同工程模式的派生配置（<c>ProjectLoad.WithAutoGenerate</c>）；其余照 <see cref="Config"/>。只供读：结果不得写回 <see cref="Config"/>。</summary>
    public SessionConfig MixConfig => MixSwitchAdded ? Config.With(Mixed.MixedFilamentManager.AutoGenerateKey, "1") : Config;

    /// <summary><see cref="MixConfig"/> 叠了宿主开关键。</summary>
    internal bool MixSwitchAdded =>
        Mode == DocumentMode.Model && AutoGenerateGradients && !Config.TryGet(Mixed.MixedFilamentManager.AutoGenerateKey, out _);

    public bool IsEmpty => Objects.IsEmpty;

    /// <summary>从 <see cref="NextId"/> 起分配 <paramref name="count"/> 个 ID，返回第一个，<paramref name="next"/> 为分配后的计数。</summary>
    internal ulong AllocateIds(int count, out ulong next)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ulong first = NextId;
        next = checked(NextId + (ulong)count);
        return first;
    }

    internal static ImmutableSortedDictionary<string, string> EmptySettings { get; } = ImmutableSortedDictionary.Create<string, string>(StringComparer.Ordinal);

    internal static ImmutableSortedDictionary<string, string> Settings(IEnumerable<KeyValuePair<string, string>> pairs)
    {
        ImmutableSortedDictionary<string, string>.Builder b = ImmutableSortedDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> kv in pairs)
        {
            b[kv.Key] = kv.Value;
        }

        return b.ToImmutable();
    }
}
