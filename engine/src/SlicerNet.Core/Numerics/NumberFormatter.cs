using System;

namespace SlicerNet.Core.Numerics;

/// <summary>
/// 数值输出格式：ASCII，可选 "-"，无千分位 / 指数 / "+"，小数点为 "."，无 "-0"；去尾零与省略整数 0 由 <see cref="NumberFormatOptions"/> 控制。
/// 写入调用方的缓冲区，不分配。全部入口共用一个精确缩放核心与一个版式写出器。
/// <para>
/// G-code 格式记号与入口：sN / fN（nm 长度）→ <see cref="FormatNm"/>；sN / fN（E 单位等缩放整数）→ <see cref="FormatFixed(long, int, Span{byte}, NumberFormatOptions)"/>、
/// <see cref="FormatE(long, Span{byte}, NumberFormatOptions)"/>；sN / fN（浮点量）→ <see cref="FormatDoubleExact"/>；i → decimals = 0 的整数入口；
/// g6 → <see cref="FormatG6Nm"/>（nm）、<see cref="FormatG6"/>（binary64）；一般的有效数字模式 → <see cref="FormatSignificant(long, int, int, Span{byte}, NumberFormatOptions)"/>。
/// </para>
/// </summary>
public static class NumberFormatter
{
    /// <summary>E 的整数分辨率：10^-5 mm（待 S-GC 规定，集中定义于此）。</summary>
    public const int EDecimals = 5;

    /// <summary>
    /// 整数入口（FormatFixed / FormatLengthMm / FormatNm / FormatE）、<see cref="FormatSignificant(long, int, int, Span{byte}, NumberFormatOptions)"/>
    /// 与 g6 入口结果的最大长度（Int128 缩放整数 + 符号 + 小数点）。
    /// </summary>
    public const int MaxLength = 48;

    /// <summary>
    /// <see cref="FormatDoubleExact"/> 结果的最大长度：|v| ≤ double.MaxValue &lt; 2^1024 的整数部分至多 309 位，
    /// 加符号、不去尾零时的小数点与 20 个 "0"，共 331（去尾零时至多 310）；
    /// 有非零小数时整数部分 &lt; 2^53（至多 16 位）+ 符号 + 小数点 + 20 位小数 = 38。
    /// </summary>
    public const int MaxExactLength = 331;

    /// <summary><see cref="FormatDoubleExact"/> 的最大小数位数。</summary>
    public const int MaxExactDecimals = 20;

    /// <summary>有效数字模式的最大有效数字位数（结果 &lt; 10^17 &lt; 2^57）。</summary>
    public const int MaxSignificantDigits = 17;

    /// <summary>
    /// <see cref="FormatSignificant(double, int, Span{byte}, NumberFormatOptions)"/> 结果的最大长度：
    /// 最小次正规数 ≈ 4.94×10^-324，取 17 位有效数字时小数位数 d = 16 + 324 = 340，"-0." + 340 位 = 343。
    /// </summary>
    public const int MaxSignificantLength = 343;

    // 10^19 < 2^64：大整数路径按 19 位十进制一段做除法。
    private const ulong ChunkDivisor = 10_000_000_000_000_000_000UL;
    private const int ChunkDigits = 19;

    // 2^1024 / 2^64 = 16 段，多留 1 段给 m·2^(e mod 64) 跨段时的高位（恒为 0）。
    private const int MaxLimbs = 17;

    // 5^31 < 2^72：m·5^d（m < 2^53，d ≤ 31）< 2^125，在 Int128 内（ScaleAndRound 情形 A）。
    private const int MaxInt128Pow5 = 31;

    // 5^27 < 2^63：小量路径逐步乘入的最大因子。
    private const int Pow5StepDigits = 27;

    // 小量路径：m·5^d，d ≤ 342（17 位有效数字、k ≥ −324，估计偏差 1），< 2^53·2^795 = 2^848 → 14 段，留 1 段余量。
    private const int TinyLimbs = 15;

    // 1/2^18 刻度下的 log10 2 ≈ 0.3010292（偏小 7.9e-7）。对 n ∈ [−1100, 1100]，(n·78913) >> 18 恰等于 ⌊n·log10 2⌋
    // （逐个 n 以高精度核对；RoundSignificant 用到的 n = b − 1 ∈ [−1074, 52]，由 FormatSignificant 的 2 的整数幂测试覆盖）。
    private const int Log10Of2Times2Pow18 = 78913;

    private static readonly Int128[] PowersOfTen = BuildPowers(10, MaxExactDecimals);
    private static readonly Int128[] PowersOfFive = BuildPowers(5, MaxInt128Pow5);

    /// <summary>坐标与一切长度量：nm → mm，3 位小数（µm），nm→µm 按中点向 +∞。去尾零，写整数 0。</summary>
    public static int FormatLengthMm(long nm, Span<byte> destination) =>
        FormatNm(nm, 3, destination, default);

    /// <summary>G-code s3 / f3 坐标：同 <see cref="FormatLengthMm(long, Span{byte})"/>，版式由 <paramref name="options"/> 决定。</summary>
    public static int FormatLengthMm(long nm, Span<byte> destination, NumberFormatOptions options) =>
        FormatNm(nm, 3, destination, options);

    /// <summary>
    /// nm → mm，<paramref name="decimals"/> ∈ [0, 6] 位小数（s1 CENTER/POLYGON、s2 LENGTH、s3/f3 坐标、f2 宽度等）。
    /// 先在整数上取整：HalfUp(nm, 10^(6 − decimals))，再按 <paramref name="options"/> 写出。全程不经过浮点。
    /// 位宽：|nm| &lt; 2^63，除数 ≤ 10^6，Rounding.HalfUp 的 2·num + den &lt; 2^65，在 Int128 内。
    /// </summary>
    public static int FormatNm(long nm, int decimals, Span<byte> destination, NumberFormatOptions options = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(decimals);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(decimals, 6);
        Int128 scaled = decimals == 6 ? nm : Rounding.HalfUp(nm, PowersOfTen[6 - decimals]);
        return WriteScaled(scaled, decimals, options, destination);
    }

    /// <summary>挤出量 E：由整数累计值格式化；单位为 10^-<see cref="EDecimals"/> mm。去尾零，写整数 0。</summary>
    public static int FormatE(long eUnits, Span<byte> destination) => FormatFixed(eUnits, EDecimals, destination);

    /// <summary>
    /// 挤出量 E（10^-<see cref="EDecimals"/> mm 单位）按 <paramref name="options"/> 写出：s5 用 <see cref="NumberFormatOptions.TokenS"/>，f5 用 <see cref="NumberFormatOptions.TokenF"/>。
    /// 塔段 f4（10^-4 mm 单位）用 <see cref="FormatFixed(long, int, Span{byte}, NumberFormatOptions)"/>(units, 4, …, TokenF)。
    /// </summary>
    public static int FormatE(long eUnits, Span<byte> destination, NumberFormatOptions options) =>
        FormatFixed(eUnits, EDecimals, destination, options);

    /// <summary>
    /// 天然为浮点的量（速度、温度、比例、时间：精确十进制值、中点向 +∞）。
    /// 前置条件：值有限；|v| &lt; 2^53；decimals ∈ [0, 9]。违反时抛出 <see cref="ArgumentOutOfRangeException"/>。
    /// 去尾零。前置条件检查后与 <see cref="FormatDoubleExact"/> 共用同一实现，在此定义域上逐字节相同。
    /// 位宽：见 <see cref="FormatDoubleExact"/>。
    /// </summary>
    public static int FormatDouble(double value, int decimals, Span<byte> destination)
    {
        if (!double.IsFinite(value) || Math.Abs(value) >= 9007199254740992.0)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "value must be finite and |v| < 2^53");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(decimals);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(decimals, 9);
        return FormatDoubleCore(value, decimals, destination, default);
    }

    /// <summary>
    /// 任意有限 binary64 的精确十进制值，按中点向 +∞ 取整到 <paramref name="decimals"/> 位小数。不用任意精度整数。
    /// <para>
    /// <see cref="NumberFormatOptions.TrimTrailingZeros"/> 为 true（缺省）时去尾零，无小数时不写 "."；为 false 时（G-code fN）小数部分恰为 <paramref name="decimals"/> 位。
    /// <see cref="NumberFormatOptions.OmitLeadingZero"/> 为 true（G-code sN）时，非零且绝对值 &lt; 1 的结果省略整数 "0"。
    /// 零值符号规则（所有模式相同）：舍入结果为零时不写 "-"；非零时保留 "-"（(-0.125, 2, false) → "-0.12"）。−0.0 按零处理。
    /// </para>
    /// 前置条件：值有限；decimals ∈ [0, <see cref="MaxExactDecimals"/>]，违反时抛出 <see cref="ArgumentOutOfRangeException"/>。
    /// 缓冲区不够时抛出 <see cref="ArgumentException"/>；长度 ≥ <see cref="MaxExactLength"/> 总是够用。
    /// 位宽：e &lt; 0 时 |v| &lt; 2^53，经 ScaleAndRound 情形 A：m·5^d &lt; 2^100，|结果| &lt; 2^120，分母 2^t（t ≤ 125，否则结果为 0）；
    /// e ≥ 0 时值为整数 m·2^e &lt; 2^1024，在 17 个 64 位段中逐段除以 10^19，每步被除数 &lt; 2^128。
    /// </summary>
    public static int FormatDoubleExact(double value, int decimals, Span<byte> destination, NumberFormatOptions options = default)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(nameof(value), "value must be finite");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(decimals);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(decimals, MaxExactDecimals);
        return FormatDoubleCore(value, decimals, destination, options);
    }

    /// <summary>
    /// 有效数字模式（binary64）：把精确值按 HalfUp（中点向 +∞）取整到 <paramref name="significantDigits"/> 位有效数字，
    /// 定点写出，无指数。新生成配置数值即 significantDigits = 6 的缺省版式（<see cref="SlicerNet.Core.Config.ConfigNumber.FormatGeneratedFloat"/>）。
    /// <para>
    /// 取整位置：先求精确的十进制量级 k，小数位数 d = significantDigits − 1 − k（可为负，即取整到 10^−d 的倍数）；
    /// k 由二进制指数估出初值，再以精确的 floor(|v|·10^d) 纠正。取整进位成 10^p 时（9.999995 → 10），量级加 1。
    /// </para>
    /// <para>
    /// 版式：缺省去尾零、写整数 0；<see cref="NumberFormatOptions.TrimTrailingZeros"/> = false 时恰为 p 位有效数字；
    /// <see cref="NumberFormatOptions.OmitLeadingZero"/> 同其他入口。零值写 "0"。
    /// </para>
    /// 前置条件：值有限且 |v| &lt; 2^53；significantDigits ∈ [1, <see cref="MaxSignificantDigits"/>]；违反时抛出 <see cref="ArgumentOutOfRangeException"/>。
    /// 结果长度 ≤ <see cref="MaxSignificantLength"/>（极小值的定点写法很长）。
    /// 位宽：|v| ≥ 10^p 时 d &lt; 0，分母 &lt; 2^103，分子 &lt; 2^53；0 ≤ d ≤ 31 时 m·5^d &lt; 2^125，结果 &lt; 2^64；
    /// d &gt; 31（|v| &lt; 10^−14 量级）时 m·5^d &lt; 2^848 用 15 个 64 位段的乘法得出，再右移 t 位、按位判断余数与 1/2 的大小，商 &lt; 2^64。
    /// </summary>
    public static int FormatSignificant(double value, int significantDigits, Span<byte> destination, NumberFormatOptions options = default)
    {
        CheckSignificantDomain(value);
        ArgumentOutOfRangeException.ThrowIfLessThan(significantDigits, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(significantDigits, MaxSignificantDigits);
        Int128 q = RoundSignificant(value, significantDigits, out int decimals);
        return WriteScaled(q, decimals, options, destination);
    }

    /// <summary>
    /// 有效数字模式（缩放整数）：值 = <paramref name="scaled"/> × 10^−<paramref name="scaleDecimals"/>（例如 nm 时 scaleDecimals = 6），
    /// 在整数上按 HalfUp 取整到 <paramref name="significantDigits"/> 位有效数字，不经过浮点。语义与版式同
    /// <see cref="FormatSignificant(double, int, Span{byte}, NumberFormatOptions)"/>。
    /// 前置条件：scaleDecimals ∈ [0, 18]；significantDigits ∈ [1, <see cref="MaxSignificantDigits"/>]。结果长度 ≤ <see cref="MaxLength"/>。
    /// 位宽：|scaled| ≤ 2^63，除数 ≤ 10^18 &lt; 2^60；均在 Int128 内。
    /// </summary>
    public static int FormatSignificant(long scaled, int scaleDecimals, int significantDigits, Span<byte> destination, NumberFormatOptions options = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(scaleDecimals);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(scaleDecimals, 18);
        ArgumentOutOfRangeException.ThrowIfLessThan(significantDigits, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(significantDigits, MaxSignificantDigits);
        Int128 q = RoundSignificant(scaled, scaleDecimals, significantDigits, out int decimals);
        return WriteScaled(q, decimals, options, destination);
    }

    /// <summary>
    /// G-code g6（;Z: / ;HEIGHT: / ;WIDTH: / {z} / max_layer_z）：nm 整数，值 = nm × 10^−6 mm，
    /// 即 <see cref="FormatSignificant(long, int, int, Span{byte}, NumberFormatOptions)"/>(nm, 6, 6) 的缺省版式：6 位有效数字、去尾零、写整数 0、无指数。
    /// <para>
    /// 范围：取整后的值须满足 10^−4 ≤ |r| &lt; 10^6（与 C 的 %.6g 选择定点写法的条件相同），否则（含零）抛出 <see cref="ArgumentOutOfRangeException"/>
    /// （调用方错误：g6 只用于层高、层厚、线宽一类量）。例：nm = 999_999_500_000 取整为 10^6，越界；nm = 99 越界。
    /// </para>
    /// <para>
    /// 与 %.6g 的等同只指位数与版式；取整规则按 HalfUp（中点向 +∞），不是 C 库的取整：正值中点进位（nm = 1_234_565 → "1.23457"），
    /// 负值中点向零（nm = −1_234_565 → "-1.23456"）。结果长度 ≤ 12。负数与接近 1e6 时与 %.6g 不同，调用方保证值域（G-code 写出器只传入非负、≤ 270 mm 的长度）。
    /// </para>
    /// </summary>
    public static int FormatG6Nm(long nm, Span<byte> destination)
    {
        Int128 q = RoundSignificant(nm, 6, 6, out int decimals);
        CheckG6Range(q, decimals, nameof(nm));
        return WriteScaled(q, decimals, default, destination);
    }

    /// <summary>
    /// G-code g6（binary64 输入）：精确值按 HalfUp 取整到 6 位有效数字，经与 <see cref="FormatSignificant(double, int, Span{byte}, NumberFormatOptions)"/> 相同的核心。
    /// 范围与取整说明同 <see cref="FormatG6Nm"/>。非有限值、零与越界值抛出 <see cref="ArgumentOutOfRangeException"/>。结果长度 ≤ 12。
    /// </summary>
    public static int FormatG6(double value, Span<byte> destination)
    {
        if (!double.IsFinite(value) || Math.Abs(value) >= 9007199254740992.0)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "g6 value must be finite and within 1e-4 <= |v| < 1e6 after rounding");
        }

        Int128 q = RoundSignificant(value, 6, out int decimals);
        CheckG6Range(q, decimals, nameof(value));
        return WriteScaled(q, decimals, default, destination);
    }

    /// <summary>整数路径：<paramref name="scaled"/> 为"真实值 × 10^decimals"。decimals ∈ [0, 18]。去尾零；零输出 "0"，不输出 "-0"。返回写入的字节数。</summary>
    public static int FormatFixed(long scaled, int decimals, Span<byte> destination) =>
        FormatFixed((Int128)scaled, decimals, destination, default);

    /// <inheritdoc cref="FormatFixed(long, int, Span{byte})"/>
    public static int FormatFixed(Int128 scaled, int decimals, Span<byte> destination) =>
        FormatFixed(scaled, decimals, destination, default);

    /// <summary>
    /// 整数路径，版式由 <paramref name="options"/> 决定（G-code sN = <see cref="NumberFormatOptions.TokenS"/>、fN = <see cref="NumberFormatOptions.TokenF"/>，
    /// i = decimals 0）。<paramref name="scaled"/> 为"真实值 × 10^decimals"，decimals ∈ [0, 18]；不取整，不经过浮点。
    /// 例：(578, 5, TokenS) → ".00578"；(-15000, 4, TokenF) → "-1.5000"；(0, 4, TokenF) → "0.0000"。
    /// </summary>
    public static int FormatFixed(long scaled, int decimals, Span<byte> destination, NumberFormatOptions options) =>
        FormatFixed((Int128)scaled, decimals, destination, options);

    /// <inheritdoc cref="FormatFixed(long, int, Span{byte}, NumberFormatOptions)"/>
    public static int FormatFixed(Int128 scaled, int decimals, Span<byte> destination, NumberFormatOptions options)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(decimals);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(decimals, 18);
        return WriteScaled(scaled, decimals, options, destination);
    }

    // 浮点格式化的唯一实现（FormatDouble 与 FormatDoubleExact 共用）。前置条件由调用方检查：值有限，decimals ∈ [0, 20]。
    private static int FormatDoubleCore(double value, int decimals, Span<byte> destination, NumberFormatOptions options)
    {
        LengthConversion.Decompose(value, out bool negative, out long mantissa, out int exponent);
        if (mantissa == 0)
        {
            return WriteScaled(Int128.Zero, decimals, options, destination);
        }

        if (exponent >= 0)
        {
            // 整数，无需舍入；小数位全为 0（去尾零时即整数本身）。
            return FormatInteger(negative, (ulong)mantissa, exponent, decimals, options, destination);
        }

        // 符号并入舍入：中点向 +∞；结果为零时版式写出器不写 "-"。
        Int128 scaled = ScaleAndRound(negative, (ulong)mantissa, exponent, decimals, out _);
        return WriteScaled(scaled, decimals, options, destination);
    }

    /// <summary>
    /// 唯一的精确缩放核心：x = m·2^e·10^d（m &lt; 2^53，m ≠ 0），返回 HalfUp(±x)，并给出 floor(|x|)。
    /// 前置条件（由调用方的定义域保证）：|x| &lt; 2^120；d ∈ [−20, 342]；d &gt; 31 时 floor(|x|) &lt; 2^64。
    /// </summary>
    private static Int128 ScaleAndRound(bool negative, ulong m, int e, int d, out UInt128 floorMagnitude)
    {
        if (d < 0)
        {
            // 情形 C：x = m·2^e / 10^j。e ≥ 0 时分子 m·2^e &lt; 2^120（|x|·10^j 由调用方定义域 |v| &lt; 2^53 保证 &lt; 2^53），
            // e &lt; 0 时分母 10^j·2^−e（调用方保证 &lt; 2^125）。Rounding.HalfUp 的 2·num + den &lt; 2^127。
            Int128 den = PowersOfTen[-d];
            Int128 num;
            if (e >= 0)
            {
                num = (Int128)m << e;
            }
            else
            {
                num = m;
                den <<= -e;
            }

            floorMagnitude = (UInt128)(num / den);
            return Rounding.HalfUp(negative ? -num : num, den);
        }

        int t = -(e + d); // x = (m·5^d) / 2^t
        if (d <= MaxInt128Pow5)
        {
            // 情形 A：N = m·5^d &lt; 2^53·2^72 = 2^125。
            Int128 n = (Int128)m * PowersOfFive[d];
            if (t <= 0)
            {
                // x 为整数 N·2^−t，调用方保证 &lt; 2^120。
                Int128 x = n << -t;
                floorMagnitude = (UInt128)x;
                return negative ? -x : x;
            }

            if (t > 125)
            {
                // |x| &lt; 2^125 / 2^126 = 1/2：floor 为 0，HalfUp(±x) 为 0（−1/2 &lt; −x 时 floor(−x + 1/2) = 0）。
                floorMagnitude = 0;
                return Int128.Zero;
            }

            // 分母 2^t ≤ 2^125：2·|N| + 2^t &lt; 2^127，2·den ≤ 2^126。
            floorMagnitude = (UInt128)(n >> t);
            return Rounding.HalfUp(negative ? -n : n, Int128.One << t);
        }

        return ScaleTiny(negative, m, d, t, out floorMagnitude);
    }

    /// <summary>
    /// 情形 B（d &gt; 31，只在有效数字模式的极小值出现）：N = m·5^d 用 64 位段精确相乘（&lt; 2^848，15 段），x = N / 2^t。
    /// floor = N >> t（前置条件 &lt; 2^64）；余数与 1/2 的比较看第 t−1 位与其下各位。
    /// 取整与 Rounding.HalfUp 相同：正值余数 ≥ 1/2 进 1；负值余数 &gt; 1/2 时绝对值进 1（中点向 +∞）。
    /// </summary>
    private static Int128 ScaleTiny(bool negative, ulong m, int d, int t, out UInt128 floorMagnitude)
    {
        Span<ulong> limbs = stackalloc ulong[TinyLimbs];
        limbs.Clear();
        limbs[0] = m;
        int top = 0;
        for (int remaining = d; remaining > 0;)
        {
            int step = Math.Min(remaining, Pow5StepDigits);
            ulong factor = (ulong)PowersOfFive[step];
            ulong carry = 0;
            for (int i = 0; i <= top; i++)
            {
                UInt128 p = ((UInt128)limbs[i] * factor) + carry;
                limbs[i] = (ulong)p;
                carry = (ulong)(p >> 64);
            }

            if (carry != 0)
            {
                limbs[++top] = carry;
            }

            remaining -= step;
        }

        // N ≥ 5^32 > 2^74 而商 < 2^64，故 t > 10。
        if (t <= 0)
        {
            throw new InvalidOperationException("ScaleTiny: quotient out of range");
        }

        int index = t >> 6;
        int bit = t & 63;
        ulong floor = 0;
        if (index <= top)
        {
            floor = limbs[index] >> bit;
            // top 为最高非零段：商 < 2^64 要求 top ≤ index + 1，且 top = index + 1 时该段右移 bit 位后为 0（bit = 0 时不允许）。
            if (top > index + 1 || (top == index + 1 && (bit == 0 || (limbs[top] >> bit) != 0)))
            {
                throw new InvalidOperationException("ScaleTiny: quotient out of range");
            }

            if (top == index + 1)
            {
                floor |= limbs[top] << (64 - bit);
            }
        }

        // 余数 r = N mod 2^t 与 2^(t−1) 比较。
        int halfBit = t - 1;
        bool halfSet = (halfBit >> 6) <= top && ((limbs[halfBit >> 6] >> (halfBit & 63)) & 1) != 0;
        int halfCompare;
        if (!halfSet)
        {
            halfCompare = -1;
        }
        else
        {
            halfCompare = AnyBitBelow(limbs, top, halfBit) ? 1 : 0;
        }

        floorMagnitude = floor;
        if (negative)
        {
            return -((Int128)floor + (halfCompare > 0 ? 1 : 0));
        }

        return (Int128)floor + (halfCompare >= 0 ? 1 : 0);
    }

    private static bool AnyBitBelow(ReadOnlySpan<ulong> limbs, int top, int position)
    {
        int index = position >> 6;
        for (int i = 0; i < index && i <= top; i++)
        {
            if (limbs[i] != 0)
            {
                return true;
            }
        }

        return index <= top && (limbs[index] & ((1UL << (position & 63)) - 1)) != 0;
    }

    /// <summary>
    /// binary64 的有效数字取整：返回 q（|q| ∈ [10^(p−1), 10^p)，或 0），值 = q × 10^−decimals。
    /// 量级 k：初值 k0 = ⌊(b−1)·log10 2⌋ 只可能偏小、至多偏小 1；以精确 floor(|v|·10^d) 判定：floor ≥ 10^p 时 k 加 1（至多一次）。
    /// floor &lt; 10^(p−1) 不可达，保留为防御性断言（抛出 <see cref="InvalidOperationException"/>）。前置条件：值有限，|v| &lt; 2^53，p ∈ [1, 17]。
    /// </summary>
    private static Int128 RoundSignificant(double value, int significantDigits, out int decimals)
    {
        LengthConversion.Decompose(value, out bool negative, out long mantissa, out int exponent);
        if (mantissa == 0)
        {
            decimals = significantDigits - 1;
            return Int128.Zero;
        }

        // 2^(b−1) ≤ |v| &lt; 2^b；k 初值 ≈ ⌊(b−1)·log10 2⌋（算术右移即向 −∞ 取整）。
        int b = 64 - System.Numerics.BitOperations.LeadingZeroCount((ulong)mantissa) + exponent;
        int k = ((b - 1) * Log10Of2Times2Pow18) >> 18;
        Int128 lower = PowersOfTen[significantDigits - 1];
        Int128 upper = PowersOfTen[significantDigits];
        while (true)
        {
            int d = significantDigits - 1 - k;
            Int128 q = ScaleAndRound(negative, (ulong)mantissa, exponent, d, out UInt128 floor);
            if (floor >= (UInt128)upper)
            {
                k++;
                continue;
            }

            if (floor < (UInt128)lower)
            {
                // 防御性断言：按上文论证不可达。
                throw new InvalidOperationException("RoundSignificant: magnitude estimate too high");
            }

            return Normalize(q, d, upper, out decimals);
        }
    }

    private static Int128 RoundSignificant(long scaled, int scaleDecimals, int significantDigits, out int decimals)
    {
        if (scaled == 0)
        {
            decimals = significantDigits - 1;
            return Int128.Zero;
        }

        Int128 value = scaled;
        UInt128 magnitude = scaled < 0 ? (UInt128)(-value) : (UInt128)value;
        int digitCount = 1;
        while (digitCount < 20 && magnitude >= (UInt128)PowersOfTen[digitCount])
        {
            digitCount++;
        }

        if (digitCount > significantDigits)
        {
            int drop = digitCount - significantDigits; // ≤ 18
            Int128 q = Rounding.HalfUp(value, PowersOfTen[drop]);
            return Normalize(q, scaleDecimals - drop, PowersOfTen[significantDigits], out decimals);
        }

        int pad = significantDigits - digitCount;
        decimals = scaleDecimals + pad;
        return value * PowersOfTen[pad];
    }

    // 取整进位为 ±10^p 时（9.999995 → 10），改写为 ±10^(p−1)、小数位数减 1：数值相同，仍为 p 位有效数字。
    private static Int128 Normalize(Int128 q, int d, Int128 upper, out int decimals)
    {
        if (q == upper || q == -upper)
        {
            decimals = d - 1;
            return q / 10;
        }

        decimals = d;
        return q;
    }

    // g6 的范围：q 非零且 |q| ∈ [10^5, 10^6) 时十进制量级 X = 5 − decimals，要求 −4 ≤ X ≤ 5，即 0 ≤ decimals ≤ 9。
    private static void CheckG6Range(Int128 q, int decimals, string paramName)
    {
        if (q == Int128.Zero || decimals < 0 || decimals > 9)
        {
            throw new ArgumentOutOfRangeException(paramName, "g6 value must satisfy 1e-4 <= |v| < 1e6 after rounding to 6 significant digits");
        }
    }

    private static void CheckSignificantDomain(double value)
    {
        if (!double.IsFinite(value) || Math.Abs(value) >= 9007199254740992.0)
        {
            throw new ArgumentOutOfRangeException(nameof(value), "value must be finite and |v| < 2^53");
        }
    }

    // 缩放整数 → 十进制数字，交给唯一的版式写出器。值 = scaled × 10^−decimals；decimals 可为负（整数部分补 0）或大于 20（极小值）。
    private static int WriteScaled(Int128 scaled, int decimals, NumberFormatOptions options, Span<byte> destination)
    {
        bool negative = scaled < Int128.Zero;
        UInt128 magnitude = negative ? (UInt128)(-(scaled + 1)) + 1 : (UInt128)scaled;
        Span<byte> digits = stackalloc byte[40];
        int start = digits.Length;
        do
        {
            digits[--start] = (byte)('0' + (int)(magnitude % 10));
            magnitude /= 10;
        }
        while (magnitude != 0);

        return WriteLayout(negative, digits[start..], 0, decimals, options, destination);
    }

    /// <summary>±m·2^e（m &lt; 2^53，0 ≤ e ≤ 971，非零）：整数，小数部分为 decimals 个 "0"。</summary>
    private static int FormatInteger(bool negative, ulong mantissa, int exponent, int decimals, NumberFormatOptions options, Span<byte> destination)
    {
        // 小端 64 位段。
        Span<ulong> limbs = stackalloc ulong[MaxLimbs];
        limbs.Clear();
        int index = exponent >> 6;
        int bit = exponent & 63;
        limbs[index] = mantissa << bit;
        limbs[index + 1] = bit == 0 ? 0 : mantissa >> (64 - bit);
        int top = index + 1;
        while (top > 0 && limbs[top] == 0)
        {
            top--;
        }

        // 反复除以 10^19，每段 19 位，由低到高从缓冲区尾部向前填：至多 ⌈309 / 19⌉ = 17 段。
        Span<byte> digits = stackalloc byte[MaxLimbs * ChunkDigits];
        int start = digits.Length;
        while (top > 0 || limbs[0] != 0)
        {
            UInt128 remainder = 0;
            for (int i = top; i >= 0; i--)
            {
                UInt128 current = (remainder << 64) | limbs[i];
                limbs[i] = (ulong)(current / ChunkDivisor);
                remainder = current % ChunkDivisor;
            }

            ulong chunk = (ulong)remainder;
            for (int k = 0; k < ChunkDigits; k++)
            {
                digits[--start] = (byte)('0' + (int)(chunk % 10));
                chunk /= 10;
            }

            while (top > 0 && limbs[top] == 0)
            {
                top--;
            }
        }

        // 去掉最高段补出的前导零（值非零，至少留一位）。
        while (digits[start] == (byte)'0')
        {
            start++;
        }

        // 数字串后接 decimals 个 "0"，再按 decimals 位小数排版：整数部分即原数字，小数部分全为 "0"。
        return WriteLayout(negative, digits[start..], decimals, decimals, options, destination);
    }

    /// <summary>
    /// 唯一的版式写出器：[-][整数][.小数]。所有格式化入口都经过这里。
    /// 数值 = S × 10^−decimals，S = <paramref name="digits"/> 后接 <paramref name="appendedZeros"/> 个 "0"；digits 无前导零（零为 "0"）。
    /// decimals &lt; 0 时整数部分再补 −decimals 个 "0"；S 的位数不超过 decimals 时整数部分为 "0"，小数部分先补前导 "0"。
    /// 去尾零时删去小数末尾的 "0"，小数为空则不写 "."；不去尾零时小数恰为 decimals 位（decimals ≤ 0 时不写 "."）。
    /// 省略整数 0 时，非零值的整数部分为 "0" 则不写这个 "0"。
    /// 数值为零时不写 "-"，任何模式都不会出现 "-0"、"-." 或空串。
    /// </summary>
    private static int WriteLayout(bool negative, ReadOnlySpan<byte> digits, int appendedZeros, int decimals, NumberFormatOptions options, Span<byte> destination)
    {
        bool isZero = digits.Length == 1 && digits[0] == (byte)'0';
        if (decimals < 0)
        {
            appendedZeros = isZero ? 0 : appendedZeros - decimals;
            decimals = 0;
        }

        int length = digits.Length + appendedZeros;
        int integerLength = length - decimals; // ≤ 0：整数部分为 "0"
        int fractionLength = decimals;
        if (options.TrimTrailingZeros)
        {
            while (fractionLength > 0 && DigitAt(digits, integerLength + fractionLength - 1) == (byte)'0')
            {
                fractionLength--;
            }
        }

        int pos = 0;
        if (negative && !isZero)
        {
            pos = Write(destination, pos, (byte)'-');
        }

        if (integerLength > 0)
        {
            for (int i = 0; i < integerLength; i++)
            {
                pos = Write(destination, pos, DigitAt(digits, i));
            }
        }
        else if (isZero || fractionLength == 0 || !options.OmitLeadingZero)
        {
            pos = Write(destination, pos, (byte)'0');
        }

        if (fractionLength > 0)
        {
            pos = Write(destination, pos, (byte)'.');
            for (int j = 0; j < fractionLength; j++)
            {
                pos = Write(destination, pos, DigitAt(digits, integerLength + j));
            }
        }

        return pos;
    }

    // S 的第 i 位：i < 0 为小数前导 "0"，i ≥ digits.Length 为补出的 "0"。
    private static byte DigitAt(ReadOnlySpan<byte> digits, int i) =>
        i >= 0 && i < digits.Length ? digits[i] : (byte)'0';

    private static int Write(Span<byte> destination, int pos, byte b)
    {
        if (pos >= destination.Length)
        {
            throw new ArgumentException("destination too small", nameof(destination));
        }

        destination[pos] = b;
        return pos + 1;
    }

    private static Int128[] BuildPowers(int radix, int maxExponent)
    {
        var powers = new Int128[maxExponent + 1];
        powers[0] = Int128.One;
        for (int i = 1; i < powers.Length; i++)
        {
            powers[i] = powers[i - 1] * radix;
        }

        return powers;
    }
}
