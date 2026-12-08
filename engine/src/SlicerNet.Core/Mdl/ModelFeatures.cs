using System.Collections.Generic;

namespace SlicerNet.Core.Mdl;

[System.Flags]
public enum PaintKinds
{
    None = 0,

    /// <summary><c>paint_color</c>：多色涂色。</summary>
    Color = 1,

    /// <summary><c>paint_seam</c>：接缝涂色。</summary>
    Seam = 2,

    /// <summary><c>paint_fuzzy</c>、<c>paint_fuzzy_skin</c>：绒毛涂色。</summary>
    Fuzzy = 4,

    /// <summary><c>paint_supports</c>：支撑涂色。</summary>
    Supports = 8,
}

/// <summary>导入后的特征标志。只有能证明不存在时才为 false，不能确定时为 true（不确定即不支持）；不可变。</summary>
public sealed class ModelFeatures
{
    internal ModelFeatures(
        bool hasLayerHeightProfile,
        bool hasLayerConfigRanges,
        bool hasPainting,
        bool hasSeamData,
        bool hasCustomGcodePerLayer,
        bool hasModifiers,
        bool hasNegativeVolumes,
        bool hasSupportBlockers,
        bool hasSupportEnforcers,
        bool hasUnknownPartTypes,
        IReadOnlyList<string> evidence,
        bool stlInput = false,
        bool meshFileInput = false,
        bool hasUnusableLayerHeightProfile = false,
        PaintKinds paintKinds = PaintKinds.None)
    {
        PaintKinds = paintKinds;
        HasUnusableLayerHeightProfile = hasUnusableLayerHeightProfile;
        HasLayerHeightProfile = hasLayerHeightProfile;
        HasLayerConfigRanges = hasLayerConfigRanges;
        HasPainting = hasPainting;
        HasSeamData = hasSeamData;
        HasCustomGcodePerLayer = hasCustomGcodePerLayer;
        HasModifiers = hasModifiers;
        HasNegativeVolumes = hasNegativeVolumes;
        HasSupportBlockers = hasSupportBlockers;
        HasSupportEnforcers = hasSupportEnforcers;
        HasUnknownPartTypes = hasUnknownPartTypes;
        Evidence = evidence;
        StlInput = stlInput;
        MeshFileInput = meshFileInput || stlInput;
    }

    /// <summary>输入为 STL、OBJ 或 AMF：没有工程包与工程配置、没有盘级映射，读入后居中 + 落床。STL 时恒为真；3MF 恒为假。</summary>
    public bool MeshFileInput { get; }

    /// <summary>输入格式识别为 STL。只由 STL 导入置真，随场景重建（选盘）原样传递；门禁只读本标志，不读 <see cref="Scene.SourceFormat"/>。</summary>
    public bool StlInput { get; }

    public bool HasLayerHeightProfile { get; }

    /// <summary>不能使用的层高曲线数据（判 <c>LAYER_HEIGHT_PROFILE</c>）：条目中有原版丢弃的行、读不出的数值或本实现不用的曲线。</summary>
    public bool HasUnusableLayerHeightProfile { get; }

    public bool HasLayerConfigRanges { get; }

    /// <summary>任一种涂色：任一三角形带原版读入的涂色属性且取值非空。</summary>
    public bool HasPainting { get; }

    /// <summary>涂色种类（<see cref="HasPainting"/> 为真时至少一种）。</summary>
    public PaintKinds PaintKinds { get; }

    /// <summary>多色涂色（<c>paint_color</c>）。</summary>
    public bool HasColorPainting => (PaintKinds & PaintKinds.Color) != 0;

    /// <summary>支撑涂色（<c>paint_supports</c>）。</summary>
    public bool HasSupportPainting => (PaintKinds & PaintKinds.Supports) != 0;

    /// <summary>绒毛涂色（<c>paint_fuzzy</c>、<c>paint_fuzzy_skin</c>）。</summary>
    public bool HasFuzzyPainting => (PaintKinds & PaintKinds.Fuzzy) != 0;

    /// <summary>接缝数据：接缝涂色（<c>paint_seam</c>）存在，或存在未知零件类型（只有多色涂色不算）。</summary>
    public bool HasSeamData { get; }

    /// <summary>逐层自定义 G-code：LA-2 <c>Metadata/custom_gcode_per_layer.xml</c> 或 LB-4 存在。</summary>
    public bool HasCustomGcodePerLayer { get; }

    /// <summary>存在修饰体零件，或存在未知类型的零件。</summary>
    public bool HasModifiers { get; }

    /// <summary>存在负体积零件。字面值未登记，因此等于"存在未知类型的零件"。</summary>
    public bool HasNegativeVolumes { get; }

    /// <summary>存在支撑阻断零件。字面值未登记，等于"存在未知类型的零件"。</summary>
    public bool HasSupportBlockers { get; }

    /// <summary>存在支撑增强零件。字面值未登记，等于"存在未知类型的零件"。</summary>
    public bool HasSupportEnforcers { get; }

    /// <summary>存在 <see cref="PartKind.Unknown"/> 零件。</summary>
    public bool HasUnknownPartTypes { get; }

    /// <summary>使任一标志为 true 的依据（"类别: 部件路径 细节"），序数排序、不重复；全部为 false 时为空。</summary>
    public IReadOnlyList<string> Evidence { get; }
}
