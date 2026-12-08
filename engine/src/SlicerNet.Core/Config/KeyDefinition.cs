using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Config;

/// <summary>Value type of a key (appendix A "推断类型"). Unverified types use the widest candidate.</summary>
public enum ConfigValueType
{
    FloatNumber,
    IntNumber,

    /// <summary>"int（枚举编码）": parsed as int; the code's meaning belongs to the using spec.</summary>
    IntEnumCode,
    Percent,
    FloatOrPercent,
    Bool,
    Enum,
    Text,
    Point,
    PointsGroups,
}

/// <summary>Preset category of a key (appendix A tables and "归类" column). Flags: two keys are in both process and filament.</summary>
[Flags]
public enum KeyCategory
{
    None = 0,
    Printer = 1,
    Process = 2,
    Filament = 4,

    /// <summary>"工程级 / 未定": only at project level and above.</summary>
    ProjectOnly = 8,

    /// <summary>"工程级 / 组合生成（推断）".</summary>
    Generated = 16,

    /// <summary>
    /// "逐物体 / 逐零件（3MF model_settings.config）" (the per-part key `extruder`). Admitted like <see cref="ProjectOnly"/>
    /// (project level and above): the conservative reading.
    /// </summary>
    ObjectLevel = 32,
}

/// <summary>Where the key is listed in appendix A.</summary>
public enum AppendixSection
{
    A1,
    A2,
    A3,
    A4,
    A6,
}

/// <summary>Vector expansion class: fixes the target length of the length check and whether one element (valid for every head /
/// filament / slot) is accepted; an empty vector passes every class.</summary>
public enum VectorExpansion
{
    Scalar,

    /// <summary>Head-level key: one element per head in both layouts. Target H; 1 element accepted.</summary>
    PerExtruder,

    /// <summary>Per head in layout A, per printer (head, variant) slot in layout B. Target H / Sₚ; 1 accepted.</summary>
    PerExtruderSlot,

    /// <summary>Printer key: flow columns in layout A, printer slots in layout B. Target C / Sₚ; 1 accepted.</summary>
    PrinterSlot,

    /// <summary>Process key: flow columns in layout A, process slots in layout B. Target C / Sᵣ; 1 accepted.</summary>
    ProcessSlot,

    /// <summary>Two machine-limit sets: 2 elements in layout A, 2 × printer slots in layout B. 1 accepted.</summary>
    MachineLimits,

    /// <summary>One element per logical filament. Target N; 1 accepted.</summary>
    PerFilament,

    /// <summary>Per filament × flow column (A) or per filament × variant slot (B). Target S_f in layout B; in a read layout-A
    /// configuration C when N = 1 and N when N &gt; 1. 1 accepted.</summary>
    PerFilamentSlot,

    /// <summary>"每耗材 2 元（2 × N）": `flush_volumes_vector`. Exactly 2N; 1 element not accepted.</summary>
    FilamentPair,

    /// <summary>"耗材×耗材矩阵 × 头（N² × 头数）": `flush_volumes_matrix`. Exactly N² × H; 1 not accepted.</summary>
    FilamentMatrix,

    /// <summary>"两元素" and "两点点列" rows (`machine_min_*`; "定长（两元素）"). Exactly 2; 1 not accepted.</summary>
    FixedPair,

    /// <summary>Not expanded: point lists, name lists. No length check.</summary>
    List,

    /// <summary>"展开方式待核对" rows: elements are carried, no per-head value is derived, no length check.</summary>
    Undetermined,

    /// <summary>"按盘": one element per plate, element i belongs to `plater_id` = i + 1. The count is not checked and one element is not
    /// broadcast (it is plate 1's value); read through <see cref="ConfigView"/>'s plate accessor. Only `wipe_tower_x`,
    /// `wipe_tower_y`.</summary>
    PerPlate,

    /// <summary>Layout keys (`*_extruder_id`, `*_extruder_variant`, `filament_self_index`, `filament_extruder_variant`,
    /// `extruder_variant_list`, `*_flow_support`): they define slot identity and are checked against each other, not by a target
    /// length.</summary>
    LayoutKey,
}

/// <summary>Dimension attribute (appendix A "量纲"). Inferred unless confirmed in <see cref="ConfirmedDimensions"/>.</summary>
public enum KeyDimension
{
    Length,
    ZLength,
    LengthOrPercent,
    PointLength,
    NonLength,
    WholeNumber,
    Boolean,
    Enumeration,
    Text,
    Undetermined,

    /// <summary>"`mm·s⁻¹` / `mm·s⁻²` 或基准键的百分比": an absolute non-length number, or a percentage of a confirmed absolute non-length base
    /// key of the same unit. Binary64, exact product correctly rounded; no chaining. Functional-spec confirmations only.</summary>
    NonLengthOrPercent,
}

[Flags]
public enum KeyAttributes
{
    None = 0,

    /// <summary>The type has a basis other than "待核对".</summary>
    TypeVerified = 1,

    /// <summary>"bool 或数值": parsed as float; the "0"/"1" restriction does not apply.</summary>
    CandidateBool = 2,
    Vector = 4,

    /// <summary>`nil` observed (appendix "可空"); informational, nil is accepted on every vector key.</summary>
    NullableObserved = 8,
}

/// <summary>Static description of one known key (generated from appendix A).</summary>
public sealed class KeyDefinition
{
    private readonly string[] enumValues;

    internal KeyDefinition(
        string name,
        KeyCategory category,
        AppendixSection section,
        ConfigValueType type,
        KeyAttributes flags,
        VectorExpansion expansion,
        int tier,
        KeyDimension dimension,
        string[] enumValues)
    {
        Name = name;
        Category = category;
        Section = section;
        Type = type;
        Attributes = flags;
        Expansion = expansion;
        Tier = tier;
        Dimension = dimension;
        this.enumValues = enumValues;
    }

    public string Name { get; }

    public KeyCategory Category { get; }

    public AppendixSection Section { get; }

    public ConfigValueType Type { get; }

    public KeyAttributes Attributes { get; }

    public VectorExpansion Expansion { get; }

    /// <summary>1 = in the U1 default chain; 2 = other (appendix A.0).</summary>
    public int Tier { get; }

    /// <summary>Inferred dimension from appendix A. Stages use <see cref="ConfirmedDimensions"/>.</summary>
    public KeyDimension Dimension { get; }

    /// <summary>Observed enum literals (incomplete).</summary>
    public IReadOnlyList<string> EnumValues => enumValues;

    public bool IsVector => (Attributes & KeyAttributes.Vector) != 0;

    public bool TypeVerified => (Attributes & KeyAttributes.TypeVerified) != 0;

    public bool IsStringTyped => Type == ConfigValueType.Text;

    /// <summary>Numeric types that `numeric_equal` and the typed view treat as numbers.</summary>
    public bool IsNumeric => Type is ConfigValueType.FloatNumber or ConfigValueType.IntNumber or ConfigValueType.IntEnumCode
        or ConfigValueType.Percent or ConfigValueType.FloatOrPercent or ConfigValueType.Point;

    internal bool IsKnownEnumValue(string text)
    {
        foreach (string v in enumValues)
        {
            if (string.Equals(v, text, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    public override string ToString() => Name;
}
