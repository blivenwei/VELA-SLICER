using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Config;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Pipeline;

namespace SlicerNet.Core.ToolChange;

/// <summary>
/// 擦拭塔位置的按盘取值。
/// <list type="bullet">
/// <item><c>wipe_tower_x</c>、<c>wipe_tower_y</c> 为盘向量，取下标 <c>plater_id</c> − 1 的元素，越界照原版取第 0 个元素（各键各自判）；所取元素为盘内坐标。</item>
/// <item>元素解析为有限数（<see cref="ConfigNumber.TryParseDouble"/>，不接受前缀写法、<c>nil</c>、<c>nan</c>），换成 nm 后与原 <c>GetLengthNm</c> 同一舍入。</item>
/// <item><c>enable_prime_tower</c> = 1（读不出按 1）时，任一键元素个数为 0 或所取元素写坏 → E-TC-006（前置条件，退出码 5，不回退）。</item>
/// <item>"用到擦拭塔"只有 <see cref="TowerBuilt"/> 一个判定：用到塔且越界 → W-TC-014；不用塔且越界 → I-TC-WTPOS-FALLBACK。</item>
/// </list>
/// </summary>
public static class WipeTowerPosition
{
    public const string XKey = "wipe_tower_x";

    public const string YKey = "wipe_tower_y";

    /// <summary>塔位两个盘向量键之一。</summary>
    public static bool IsPositionKey(string key) => key is XKey or YKey;

    public const string EnableKey = "enable_prime_tower";

    /// <summary>E-TC-006 的条款出处（消息尾注）。</summary>
    private const string Clause = "S-TC-001 3.6.6";

    /// <summary>一个轴的取值：所取元素与解析结果（mm，已按 nm 舍入）；写坏时 <see cref="Mm"/> 为 null。</summary>
    public readonly record struct Axis(PlateVectorElement Element, double? Mm)
    {
        public bool Broken => Mm is null;
    }

    /// <summary>两轴的取值。</summary>
    public sealed record Reading(Axis X, Axis Y, PlateContext Plate)
    {
        /// <summary>任一键越界回落到第 0 个元素。</summary>
        public bool FellBack => X.Element.FellBack || Y.Element.FellBack;

        /// <summary>两键都可用（元素个数 ≥ 1 且所取元素为有限数）。</summary>
        public bool Valid => !X.Broken && !Y.Broken;
    }

    public static bool TowerBuilt(bool? enablePrimeTower, int usedFilamentCount) => (enablePrimeTower ?? true) && usedFilamentCount > 1;

    /// <summary>同上，另计缠绕检测：禁区有效时没有换刀也出塔〔Lix Print.cpp has_wipe_tower〕。</summary>
    public static bool TowerBuilt(bool? enablePrimeTower, int usedFilamentCount, bool wrappingForcesTower) =>
        (enablePrimeTower ?? true) && (usedFilamentCount > 1 || wrappingForcesTower);

    /// <summary>从配置视图按所选盘取两键（视图须声明两键）。</summary>
    public static Reading Read(ConfigView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return new Reading(Parse(view.GetPlateElement(XKey)), Parse(view.GetPlateElement(YKey)), view.Plate);
    }

    /// <summary>从生效配置按 <paramref name="plate"/> 取两键（P1：视图尚未建立时；与 <see cref="Read(ConfigView)"/> 同一切分与解析）。</summary>
    public static Reading Read(EffectiveConfig effective, PlateContext plate)
    {
        ArgumentNullException.ThrowIfNull(effective);
        ArgumentNullException.ThrowIfNull(plate);
        return new Reading(
            Parse(PlateVector.Select(XKey, effective.Get(XKey)?.LineText(), plate)),
            Parse(PlateVector.Select(YKey, effective.Get(YKey)?.LineText(), plate)),
            plate);
    }

    /// <summary><c>enable_prime_tower</c> 的文本值：<c>1</c> / <c>true</c> 为真，<c>0</c> / <c>false</c> 为假；缺键取约定值 0（<see
    /// cref="KeyConventions"/>）；其余为 null（读不出，按启用处理）。</summary>
    public static bool? ParseEnable(string? text) => text?.Trim() switch
    {
        null => false,
        "1" or "true" => true,
        "0" or "false" => false,
        _ => null,
    };

    /// <summary>经视图读 <c>enable_prime_tower</c>：缺键取约定值 0，读不出为 null（按启用）。</summary>
    public static bool? ReadEnable(ConfigView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        ConfigRead<bool> r = view.GetBool(EnableKey);
        return r.IsOk ? r.Value : r.Status == ReadStatus.Missing ? false : null;
    }

    public static Axis Parse(PlateVectorElement e)
    {
        // 尾随一个 % 照原版略去（Lix Config.hpp：浮点向量元素以 istringstream 读数）。
        if (e.Text is not string t || !ConfigNumber.TryParseDouble(t.EndsWith('%') ? t.AsSpan(0, t.Length - 1) : t, out double mm))
        {
            return new Axis(e, null);
        }

        ConversionResult nm = LengthConversion.FromMm(mm);
        return nm.IsOk ? new Axis(e, nm.Value / 1e6) : new Axis(e, null);
    }

    /// <summary>E-TC-006（前置条件，退出码 5，不回退）：<paramref name="enablePrimeTower"/> 为真或读不出时，每个写坏的键一条，**整键缺省同样判**。不为真时不判：整键缺省走统一出口
    /// <c>KEY_MISSING_NO_CONVENTION</c>，其余只写配置块。</summary>
    public static IReadOnlyList<SceneIssue> Precondition(bool? enablePrimeTower, Reading r)
    {
        ArgumentNullException.ThrowIfNull(r);
        if (enablePrimeTower == false || r.Valid)
        {
            return [];
        }

        var list = new List<SceneIssue>(2);
        foreach (Axis a in (ReadOnlySpan<Axis>)[r.X, r.Y])
        {
            if (a.Broken)
            {
                list.Add(new SceneIssue(-1, TcCodes.RuleOrderETc006, ETc006Message(a.Element, r.Plate), a.Element.Key, null));
            }
        }

        return list;
    }

    internal static Messages.MessageText ETc006Message(PlateVectorElement e, PlateContext plate) =>
        e.Missing
            ? Messages.MessageTable.Text(TcCodes.ETc006 + ".missing", ("key", e.Key))
            : e.Count == 0
            ? Messages.MessageTable.Text(TcCodes.ETc006 + ".empty", ("key", e.Key))
            : Messages.MessageTable.Text(
                TcCodes.ETc006 + ".element",
                ("key", e.Key),
                ("index", (e.Index + 1).ToString(CultureInfo.InvariantCulture)),
                ("count", e.Count.ToString(CultureInfo.InvariantCulture)),
                ("plate", plate.PlateId.ToString(CultureInfo.InvariantCulture)),
                ("text", e.Text));

    public static Messages.MessageText WTc014Message(Reading r)
    {
        ArgumentNullException.ThrowIfNull(r);
        return Messages.MessageTable.Text(
            "W-TC-014",
            ("plate", FormattableString.Invariant($"{r.Plate.PlateId}")),
            ("x_count", FormattableString.Invariant($"{r.X.Element.Count}")),
            ("y_count", FormattableString.Invariant($"{r.Y.Element.Count}")),
            ("x", FormattableString.Invariant($"{r.X.Mm}")),
            ("y", FormattableString.Invariant($"{r.Y.Mm}")));
    }

    public static IReadOnlyList<Messages.MessageText> FallbackInfoMessages(Reading r)
    {
        ArgumentNullException.ThrowIfNull(r);
        var list = new List<Messages.MessageText>(2);
        foreach (Axis a in (ReadOnlySpan<Axis>)[r.X, r.Y])
        {
            if (a.Element.FellBack)
            {
                list.Add(Messages.MessageTable.Text(
                    "I-TC-WTPOS-FALLBACK",
                    ("plate", FormattableString.Invariant($"{r.Plate.PlateId}")),
                    ("option", a.Element.Key),
                    ("count", FormattableString.Invariant($"{a.Element.Count}"))));
            }
        }

        return list;
    }

    /// <summary>配置块第一行的数值：按所选盘取元素（越界取第 0 个），再按原版的解析结果取值——空串、<c>nil</c> 或解析不出为 0，只能解析出前缀的写法取前缀值〔Lix Config.hpp，<c>istringstream
    /// &gt;&gt; double</c>〕。用塔的作业所取元素已由 E-TC-006 保证可用。</summary>
    public static double BlockValueMm(string key, string? lineText, PlateContext plate)
    {
        ArgumentNullException.ThrowIfNull(plate);
        PlateVectorElement e = PlateVector.Select(key, lineText, plate);
        return e.Text is string t ? PrefixValue(t) : 0;
    }

    /// <summary>十进制浮点数的最长前缀（可带符号、小数点与指数）；没有数字为 0。</summary>
    internal static double PrefixValue(string text)
    {
        int i = 0;
        if (i < text.Length && (text[i] == '+' || text[i] == '-'))
        {
            i++;
        }

        int digits = 0;
        while (i < text.Length && char.IsAsciiDigit(text[i]))
        {
            i++;
            digits++;
        }

        if (i < text.Length && text[i] == '.')
        {
            i++;
            while (i < text.Length && char.IsAsciiDigit(text[i]))
            {
                i++;
                digits++;
            }
        }

        if (digits == 0)
        {
            return 0;
        }

        int end = i;
        if (i < text.Length && (text[i] == 'e' || text[i] == 'E'))
        {
            int j = i + 1;
            if (j < text.Length && (text[j] == '+' || text[j] == '-'))
            {
                j++;
            }

            int expDigits = 0;
            while (j < text.Length && char.IsAsciiDigit(text[j]))
            {
                j++;
                expDigits++;
            }

            if (expDigits > 0)
            {
                end = j;
            }
        }

        string s = text[..end];
        if (s.EndsWith('.'))
        {
            s += "0";
        }

        double v = double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
        return v == 0 ? 0.0 : v;
    }
}
