using System;
using System.Collections.Generic;
using SlicerNet.Core.Config;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Pipeline.Stages;

internal enum PercentChainStatus
{
    /// <summary>链在 ≤ 2 级内以长度值结束。</summary>
    Length,

    /// <summary>链上某个键缺失、元素对不上头号或不是数值。</summary>
    Unreadable,

    /// <summary>百分比链出现循环。</summary>
    Cycle,

    /// <summary>百分比超过 2 级。</summary>
    TooDeep,

    /// <summary>末端不是长度：某级写成百分比，但该键没有已确认的百分比基准键。</summary>
    NotLengthEnd,
}

/// <summary>
/// 一条百分比链：<see cref="Percents"/> 自外向内（第 0 个为被读键本身的百分数），<see cref="TerminalKey"/> 为末端键，
/// <see cref="TerminalMm"/> 为末端的长度值（mm，binary64）。只有 <see cref="Status"/> 为 <see cref="PercentChainStatus.Length"/> 时后三项有意义。
/// </summary>
internal readonly record struct PercentChain(PercentChainStatus Status, string Key, double[] Percents, string TerminalKey, double TerminalMm)
{
    /// <summary>
    /// 换算为 nm：末端长度一次换算，然后自内向外每级 HalfUp(base × p / 100)（每级一次取整，与 <see cref="ConfigView"/> 的链式读取同一做法）。
    /// 每级百分比的取整可能与类型化读取（两个 binary64 的精确积一次取整）差 1 nm，<paramref name="margin"/> 为级数。不可换算或越界时 null。
    /// </summary>
    public long? ToNm(out long margin)
    {
        margin = Percents.Length;
        if (Status != PercentChainStatus.Length)
        {
            return null;
        }

        ConversionResult t = LengthConversion.FromMm(TerminalMm);
        if (!t.IsOk)
        {
            return null;
        }

        long nm = t.Value;
        for (int i = Percents.Length - 1; i >= 0; i--)
        {
            if (SupportRuleEval.PercentOfNm(nm, Percents[i]) is not long next)
            {
                return null;
            }

            nm = next;
        }

        return nm;
    }

    /// <summary>说明文本（英文，进入 report.json 的原因说明）。</summary>
    public string Describe() => Status switch
    {
        PercentChainStatus.Cycle => "percentage chain of " + Key + " has a cycle",
        PercentChainStatus.TooDeep => "percentage chain of " + Key + " is longer than two levels",
        PercentChainStatus.NotLengthEnd => "percentage chain of " + Key + " does not end at a length",
        PercentChainStatus.Unreadable => "a value on the percentage chain of " + Key + " is missing or not a number",
        _ => "percentage chain of " + Key + " ends at " + TerminalKey,
    };

    public const int MaxLevels = 2;

    /// <summary>
    /// 沿已确认的百分比基准（<paramref name="baseOf"/>，生产中为 <see cref="ConfirmedDimensions.PercentBaseOf"/>）按值文本走链：
    /// 值写成长度（不带 %）即结束；写成百分比则转到基准键（在同一头 <paramref name="head"/> 取元素）。
    /// 回到已访问的键 ⇒ <see cref="PercentChainStatus.Cycle"/>；百分比写法的键没有基准 ⇒ <see cref="PercentChainStatus.NotLengthEnd"/>；
    /// 百分比超过 <see cref="MaxLevels"/> 级 ⇒ <see cref="PercentChainStatus.TooDeep"/>。三者均判为不支持。
    /// </summary>
    public static PercentChain Resolve(ConfigView view, string key, int head, Func<string, string?> baseOf)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(baseOf);
        var visited = new List<string>();
        var percents = new List<double>();
        string k = key;
        while (true)
        {
            if (visited.Contains(k))
            {
                return Fail(PercentChainStatus.Cycle);
            }

            visited.Add(k);
            // 按头取元素由配置层按槽位身份选择：布局 B 下工艺键按工艺槽位展开（print_extruder_id = 1,1 即头 1 的两个变体），
            // 不能取文本的第 head 个元素。
            ConfigRead<string> read = view.GetHeadElementText(k, head);
            string? text = read.IsOk ? read.Value.Trim().Trim('"') : null;
            if (text is null || !SupportRuleEval.TryNumber(text, out double value, out bool percent))
            {
                return Fail(PercentChainStatus.Unreadable);
            }

            if (!percent || SupportRuleEval.PercentReadsAsNumber(k))
            {
                return new PercentChain(PercentChainStatus.Length, key, [.. percents], k, value);
            }

            percents.Add(value);
            if (baseOf(k) is not { } next)
            {
                return Fail(PercentChainStatus.NotLengthEnd);
            }

            if (percents.Count > MaxLevels)
            {
                return Fail(PercentChainStatus.TooDeep);
            }

            k = next;
        }

        PercentChain Fail(PercentChainStatus s) => new(s, key, [], string.Empty, 0);
    }
}
