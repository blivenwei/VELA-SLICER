using System;
using System.Collections.Generic;
using System.Text.Json;

namespace SlicerNet.Core.Machine;

/// <summary>一层档案对 <c>wipe_tower.supported_types</c> 的声明。</summary>
public enum WipeTowerTypesState
{
    /// <summary>没有 <c>wipe_tower</c> 节、节内没有该键，或值为 null：按缺省 <c>["type2"]</c>。</summary>
    NotDeclared,

    /// <summary>值为只含 <c>type1</c> / <c>type2</c> 的字符串数组。</summary>
    Declared,

    /// <summary>形状不对（不是数组、元素不是字符串、元素不在枚举内、节或键重复等）：fail-closed，不得据此声明 type1。</summary>
    Invalid,
}

/// <summary>一层档案的声明：状态与（<see cref="WipeTowerTypesState.Declared"/> 时的）类型集合，集合按字节序、去重。</summary>
public sealed record WipeTowerTypes(WipeTowerTypesState State, IReadOnlyList<string> Types)
{
    public static WipeTowerTypes NotDeclared { get; } = new(WipeTowerTypesState.NotDeclared, []);

    public static WipeTowerTypes Invalid { get; } = new(WipeTowerTypesState.Invalid, []);

    public static WipeTowerTypes Of(params string[] types)
    {
        ArgumentNullException.ThrowIfNull(types);
        var set = new SortedSet<string>(types, StringComparer.Ordinal);
        foreach (string t in set)
        {
            if (!MachineWipeTower.IsKnownType(t))
            {
                throw new ArgumentException("not a wipe tower type: " + t, nameof(types));
            }
        }

        return new(WipeTowerTypesState.Declared, [.. set]);
    }
}

/// <summary>
/// 机型档案的擦料塔类型（<c>wipe_tower.supported_types</c>）与特征 <c>machine_declares_wipe_tower_type1</c>。
/// 缺省 <c>["type2"]</c>；覆盖层只能删减（不得加入基准层没有的类型）；无档案时不声明。只读本键所在的块，档案的其余部分不在此解析。
/// </summary>
public static class MachineWipeTower
{
    public const string Type1 = "type1";
    public const string Type2 = "type2";

    /// <summary>键缺省时的生效值：不声明按 <c>["type2"]</c>。</summary>
    public static IReadOnlyList<string> DefaultTypes { get; } = [Type2];

    internal static bool IsKnownType(string t) => string.Equals(t, Type1, StringComparison.Ordinal) || string.Equals(t, Type2, StringComparison.Ordinal);

    /// <summary>
    /// 生效的类型集合；<paramref name="baseLayer"/> 为 null 即没有档案，返回 null。基准层未声明或无效 → 缺省 <c>["type2"]</c>（fail-closed，不含 type1）。
    /// 覆盖层：未声明 → 不变；基准层未声明本键时一律忽略；基准层已声明时取交集（只能删减）；覆盖层无效 → 去掉 type1（无效的删减不能当作没有删减）。
    /// </summary>
    public static IReadOnlyList<string>? Effective(WipeTowerTypes? baseLayer, WipeTowerTypes? overrideLayer)
    {
        if (baseLayer is null)
        {
            return null;
        }

        if (baseLayer.State != WipeTowerTypesState.Declared)
        {
            return DefaultTypes;
        }

        IReadOnlyList<string> types = baseLayer.Types;
        if (overrideLayer is null || overrideLayer.State == WipeTowerTypesState.NotDeclared)
        {
            return types;
        }

        var result = new List<string>();
        foreach (string t in types)
        {
            bool keep = overrideLayer.State == WipeTowerTypesState.Declared
                ? Contains(overrideLayer.Types, t)
                : !string.Equals(t, Type1, StringComparison.Ordinal);
            if (keep)
            {
                result.Add(t);
            }
        }

        return result;
    }

    /// <summary>特征 <c>machine_declares_wipe_tower_type1</c>：生效集合含 <c>type1</c>；无档案（null）为假。</summary>
    public static bool DeclaresType1(IReadOnlyList<string>? effective) => effective is not null && Contains(effective, Type1);

    /// <summary>从一份档案文档（<c>tco.calibration/2</c> 的 JSON 顶层对象）读出本键的声明。顶层不是对象时为 <see cref="WipeTowerTypesState.Invalid"/>。</summary>
    public static WipeTowerTypes Read(JsonElement profile)
    {
        if (profile.ValueKind != JsonValueKind.Object)
        {
            return WipeTowerTypes.Invalid;
        }

        if (!TryUnique(profile, "wipe_tower", out JsonElement block))
        {
            return WipeTowerTypes.Invalid;
        }

        if (block.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return WipeTowerTypes.NotDeclared;
        }

        if (block.ValueKind != JsonValueKind.Object || !TryUnique(block, "supported_types", out JsonElement value))
        {
            return WipeTowerTypes.Invalid;
        }

        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return WipeTowerTypes.NotDeclared;
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            return WipeTowerTypes.Invalid;
        }

        var list = new List<string>();
        foreach (JsonElement e in value.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.String || e.GetString() is not { } s || !IsKnownType(s))
            {
                return WipeTowerTypes.Invalid;
            }

            list.Add(s);
        }

        return WipeTowerTypes.Of([.. list]);
    }

    /// <summary>取对象的属性；不存在时 <paramref name="value"/> 为 Undefined；同名属性出现多次时返回假（不猜取哪一个）。</summary>
    private static bool TryUnique(JsonElement obj, string name, out JsonElement value)
    {
        value = default;
        int n = 0;
        foreach (JsonProperty p in obj.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.Ordinal))
            {
                value = p.Value;
                n++;
            }
        }

        return n <= 1;
    }

    private static bool Contains(IReadOnlyList<string> list, string t)
    {
        foreach (string x in list)
        {
            if (string.Equals(x, t, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
