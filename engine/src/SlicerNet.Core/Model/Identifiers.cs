using System;

namespace SlicerNet.Core.Model;

// 标识类型。均包装非负 int，彼此不能隐式转换，也不提供到 int 的隐式转换，防止逻辑耗材号与物理喷头号混用。

/// <summary>物体序号，从 0 起：按构建项首次引用物体的次序，整个场景统一编号。</summary>
public readonly record struct ObjectIndex : IComparable<ObjectIndex>
{
    public ObjectIndex(int value) => Value = Ids.CheckNonNegative(value, nameof(value));

    public int Value { get; }

    public int CompareTo(ObjectIndex other) => Value.CompareTo(other.Value);

    public static bool operator <(ObjectIndex left, ObjectIndex right) => left.CompareTo(right) < 0;

    public static bool operator <=(ObjectIndex left, ObjectIndex right) => left.CompareTo(right) <= 0;

    public static bool operator >(ObjectIndex left, ObjectIndex right) => left.CompareTo(right) > 0;

    public static bool operator >=(ObjectIndex left, ObjectIndex right) => left.CompareTo(right) >= 0;

    public override string ToString() => Ids.Format(Value);
}

/// <summary>物体内实例序号，从 0 起。</summary>
public readonly record struct InstanceIndex : IComparable<InstanceIndex>
{
    public InstanceIndex(int value) => Value = Ids.CheckNonNegative(value, nameof(value));

    public int Value { get; }

    public int CompareTo(InstanceIndex other) => Value.CompareTo(other.Value);

    public static bool operator <(InstanceIndex left, InstanceIndex right) => left.CompareTo(right) < 0;

    public static bool operator <=(InstanceIndex left, InstanceIndex right) => left.CompareTo(right) <= 0;

    public static bool operator >(InstanceIndex left, InstanceIndex right) => left.CompareTo(right) > 0;

    public static bool operator >=(InstanceIndex left, InstanceIndex right) => left.CompareTo(right) >= 0;

    public override string ToString() => Ids.Format(Value);
}

/// <summary>物体内零件序号：模型中零件顺序，从 0 起。</summary>
public readonly record struct PartIndex : IComparable<PartIndex>
{
    public PartIndex(int value) => Value = Ids.CheckNonNegative(value, nameof(value));

    public int Value { get; }

    public int CompareTo(PartIndex other) => Value.CompareTo(other.Value);

    public static bool operator <(PartIndex left, PartIndex right) => left.CompareTo(right) < 0;

    public static bool operator <=(PartIndex left, PartIndex right) => left.CompareTo(right) <= 0;

    public static bool operator >(PartIndex left, PartIndex right) => left.CompareTo(right) > 0;

    public static bool operator >=(PartIndex left, PartIndex right) => left.CompareTo(right) >= 0;

    public override string ToString() => Ids.Format(Value);
}

/// <summary>
/// 逻辑耗材号，从 0 起，即 G-code <c>T{n}</c> 的 n（0–31）。
/// 配置键 <c>extruder</c>（从 1 起）只在 P1 边界经 <see cref="FromConfigExtruder"/> 转换。
/// </summary>
public readonly record struct FilamentId : IComparable<FilamentId>
{
    /// <summary>逻辑耗材数上限：物理耗材加混色虚拟耗材，照原版 64〔Lix libslic3r.h MAXIMUM_FILAMENT_NUMBER〕。</summary>
    public const int MaxCount = 64;

    public FilamentId(int value)
    {
        if ((uint)value >= MaxCount)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "logical filament must be in [0, 64)");
        }

        Value = value;
    }

    public int Value { get; }

    /// <summary>由配置 <c>extruder</c> 的取值（从 1 起）得到逻辑耗材号。</summary>
    public static FilamentId FromConfigExtruder(int extruder) => new(extruder - 1);

    public int CompareTo(FilamentId other) => Value.CompareTo(other.Value);

    public static bool operator <(FilamentId left, FilamentId right) => left.CompareTo(right) < 0;

    public static bool operator <=(FilamentId left, FilamentId right) => left.CompareTo(right) <= 0;

    public static bool operator >(FilamentId left, FilamentId right) => left.CompareTo(right) > 0;

    public static bool operator >=(FilamentId left, FilamentId right) => left.CompareTo(right) >= 0;

    public override string ToString() => Ids.Format(Value);
}

/// <summary>
/// 物理喷头号，从 0 起。由 <c>filament_map</c>（值从 1 起）在 P1 一次确定（自动映射判为不支持），区域描述与耗材块中均非空。
/// G-code 不输出物理号。
/// </summary>
public readonly record struct ToolId : IComparable<ToolId>
{
    public ToolId(int value) => Value = Ids.CheckNonNegative(value, nameof(value));

    public int Value { get; }

    /// <summary>由 <c>filament_map</c> 的元素（从 1 起）得到物理喷头号。</summary>
    public static ToolId FromFilamentMap(int head) => new(head - 1);

    public int CompareTo(ToolId other) => Value.CompareTo(other.Value);

    public static bool operator <(ToolId left, ToolId right) => left.CompareTo(right) < 0;

    public static bool operator <=(ToolId left, ToolId right) => left.CompareTo(right) <= 0;

    public static bool operator >(ToolId left, ToolId right) => left.CompareTo(right) > 0;

    public static bool operator >=(ToolId left, ToolId right) => left.CompareTo(right) >= 0;

    public override string ToString() => Ids.Format(Value);
}

/// <summary>区域组编号 r，从 0 起连续：P3 规划时按稳定键（物体，实例，逻辑耗材）升序分配。</summary>
public readonly record struct RegionGroupId : IComparable<RegionGroupId>
{
    public RegionGroupId(int value) => Value = Ids.CheckNonNegative(value, nameof(value));

    public int Value { get; }

    public int CompareTo(RegionGroupId other) => Value.CompareTo(other.Value);

    public static bool operator <(RegionGroupId left, RegionGroupId right) => left.CompareTo(right) < 0;

    public static bool operator <=(RegionGroupId left, RegionGroupId right) => left.CompareTo(right) <= 0;

    public static bool operator >(RegionGroupId left, RegionGroupId right) => left.CompareTo(right) > 0;

    public static bool operator >=(RegionGroupId left, RegionGroupId right) => left.CompareTo(right) >= 0;

    public override string ToString() => Ids.Format(Value);
}

/// <summary>区域组的稳定键。</summary>
/// <param name="Region">
/// 按区域合层的实例：区域组按打印区域分，<c>Region</c> 为该区域在原版建区域次序中的序号
/// 〔照 Lix <c>PrintObjectSlice.cpp</c> 按 <c>region_id</c> 逐区域成段〕；其余实例为 0。
/// </param>
public readonly record struct RegionGroupKey(ObjectIndex ObjectIndex, InstanceIndex Instance, FilamentId Filament, int Region = 0)
    : IComparable<RegionGroupKey>
{
    public int CompareTo(RegionGroupKey other)
    {
        int c = ObjectIndex.CompareTo(other.ObjectIndex);
        if (c != 0)
        {
            return c;
        }

        c = Instance.CompareTo(other.Instance);
        c = c != 0 ? c : Filament.CompareTo(other.Filament);
        return c != 0 ? c : Region.CompareTo(other.Region);
    }

    public static bool operator <(RegionGroupKey left, RegionGroupKey right) => left.CompareTo(right) < 0;

    public static bool operator <=(RegionGroupKey left, RegionGroupKey right) => left.CompareTo(right) <= 0;

    public static bool operator >(RegionGroupKey left, RegionGroupKey right) => left.CompareTo(right) > 0;

    public static bool operator >=(RegionGroupKey left, RegionGroupKey right) => left.CompareTo(right) >= 0;
}

/// <summary>对象实例引用（对象片段、EXCLUDE_OBJECT 的单位）。</summary>
public readonly record struct ObjectRef(ObjectIndex ObjectIndex, InstanceIndex Instance) : IComparable<ObjectRef>
{
    public int CompareTo(ObjectRef other)
    {
        int c = ObjectIndex.CompareTo(other.ObjectIndex);
        return c != 0 ? c : Instance.CompareTo(other.Instance);
    }

    public static bool operator <(ObjectRef left, ObjectRef right) => left.CompareTo(right) < 0;

    public static bool operator <=(ObjectRef left, ObjectRef right) => left.CompareTo(right) <= 0;

    public static bool operator >(ObjectRef left, ObjectRef right) => left.CompareTo(right) > 0;

    public static bool operator >=(ObjectRef left, ObjectRef right) => left.CompareTo(right) >= 0;
}

internal static class Ids
{
    internal static int CheckNonNegative(int value, string name)
    {
        if (value < 0)
        {
            throw new ArgumentOutOfRangeException(name, "identifier must be non-negative");
        }

        return value;
    }

    internal static string Format(int value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
