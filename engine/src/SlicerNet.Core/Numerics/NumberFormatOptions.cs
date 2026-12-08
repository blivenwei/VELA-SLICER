namespace SlicerNet.Core.Numerics;

/// <summary>
/// <see cref="NumberFormatter"/> 各入口共用的输出选项。<c>default</c> 即缺省口径：去尾零、写整数部分的 0。零值永远不带 "-"，与选项无关。
/// g6 与 i 不靠选项表达，见 <see cref="NumberFormatter.FormatG6Nm"/>、<see cref="NumberFormatter.FormatG6"/> 与 decimals = 0 的整数入口。
/// </summary>
public readonly record struct NumberFormatOptions
{
    // 按反义存储，使 default(NumberFormatOptions) 与 new NumberFormatOptions() 都表示"去尾零"。
    private readonly bool _keepTrailingZeros;

    /// <param name="trimTrailingZeros">true：去尾零；false：小数恰为 decimals 位（宏 digits / zdigits，G-code fN）。</param>
    /// <param name="omitLeadingZero">true：|舍入结果| &lt; 1 且非零时省略整数部分的 "0"（G-code sN）。</param>
    public NumberFormatOptions(bool trimTrailingZeros = true, bool omitLeadingZero = false)
    {
        _keepTrailingZeros = !trimTrailingZeros;
        OmitLeadingZero = omitLeadingZero;
    }

    /// <summary>G-code 的 sN：去尾零，省略整数部分的 0（".65"、"-.3"、"125.4"、"131"、".00578"；零写 "0"）。</summary>
    public static NumberFormatOptions TokenS => new(trimTrailingZeros: true, omitLeadingZero: true);

    /// <summary>G-code 的 fN：恰好 N 位小数，保留尾零，整数部分照写（"0.850"、"243.460"、"0.0000"）。</summary>
    public static NumberFormatOptions TokenF => new(trimTrailingZeros: false, omitLeadingZero: false);

    /// <summary>是否去尾零。缺省 true。</summary>
    public bool TrimTrailingZeros
    {
        get => !_keepTrailingZeros;
        init => _keepTrailingZeros = !value;
    }

    /// <summary>
    /// 是否省略整数部分的 "0"。缺省 false。只在舍入结果非零且绝对值 &lt; 1 时生效（"0.65" → ".65"，"-0.3" → "-.3"）；
    /// 零值照写整数 "0"（去尾零时为 "0"，不去尾零时为 "0.000" 一类），永不写 "-0" 或 "-."。
    /// </summary>
    public bool OmitLeadingZero { get; init; }
}
