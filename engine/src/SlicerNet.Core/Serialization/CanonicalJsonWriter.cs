using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Serialization;

/// <summary>
/// 规范 JSON 值（供运行输出、ModelSummary 与 QA 工具共用）：只有对象、数组、字符串、<see cref="long"/> 整数、布尔、非整数数值（经 <see cref="NumberFormatter"/> 预格式化后传入，
/// 或用本类型的 <see cref="LengthMm"/> / <see cref="Fixed"/> / <see cref="Real"/>）与 null（只供规格中明确写作 null 的字段使用；其余不适用字段一律省略）。叶子值不可变；对象与数组是只增不删的构建器。
/// </summary>
public abstract class CanonicalJsonValue
{
    private protected CanonicalJsonValue()
    {
    }

    /// <summary>JSON null（仅 <c>import</c>、<c>support</c>、<c>validation</c>、<c>slicing</c> 字段）。</summary>
    public static CanonicalJsonValue Null { get; } = new LiteralValue("null"u8.ToArray());

    /// <summary>JSON true。</summary>
    public static CanonicalJsonValue True { get; } = new LiteralValue("true"u8.ToArray());

    /// <summary>JSON false。</summary>
    public static CanonicalJsonValue False { get; } = new LiteralValue("false"u8.ToArray());

    /// <summary>字符串（写出时按 <see cref="CanonicalJsonWriter"/> 的转义规则，不截断）。非法 UTF-16（孤立代理项）抛出 <see cref="ArgumentException"/>。</summary>
    public static CanonicalJsonValue Of(string value) => new StringValue(CanonicalJsonWriter.EncodeUtf8(value, nameof(value)));

    /// <summary>整数（不带小数点）。</summary>
    public static CanonicalJsonValue Of(long value) => new IntegerValue(value);

    /// <summary>布尔。</summary>
    public static CanonicalJsonValue Of(bool value) => value ? True : False;

    /// <summary>
    /// 预格式化数值文本（文法：可选 "-"，整数部分无前导零，可选 "." 与无尾零的小数部分，无 "-0"）。
    /// 不符合文法时抛出 <see cref="ArgumentException"/>；本类型不做任何数值转换。
    /// </summary>
    public static CanonicalJsonValue Number(ReadOnlySpan<byte> asciiText)
    {
        if (!IsCanonicalNumber(asciiText))
        {
            throw new ArgumentException("number text does not follow S-GEO-001 3.7", nameof(asciiText));
        }

        return new LiteralValue(asciiText.ToArray());
    }

    /// <summary>长度量：nm → mm 文本，经 <see cref="NumberFormatter.FormatLengthMm"/>。</summary>
    public static CanonicalJsonValue LengthMm(long nm)
    {
        Span<byte> buffer = stackalloc byte[NumberFormatter.MaxLength];
        int length = NumberFormatter.FormatLengthMm(nm, buffer);
        return Number(buffer[..length]);
    }

    /// <summary>定点缩放整数：<paramref name="scaled"/> × 10^-<paramref name="decimals"/>，经 <see cref="NumberFormatter.FormatFixed(long, int, Span{byte})"/>。</summary>
    public static CanonicalJsonValue Fixed(long scaled, int decimals)
    {
        Span<byte> buffer = stackalloc byte[NumberFormatter.MaxLength];
        int length = NumberFormatter.FormatFixed(scaled, decimals, buffer);
        return Number(buffer[..length]);
    }

    /// <summary>天然为浮点的量，经 <see cref="NumberFormatter.FormatDouble"/>（前置条件同该方法）。</summary>
    public static CanonicalJsonValue Real(double value, int decimals)
    {
        Span<byte> buffer = stackalloc byte[NumberFormatter.MaxLength];
        int length = NumberFormatter.FormatDouble(value, decimals, buffer);
        return Number(buffer[..length]);
    }

    /// <summary>数值文法检查（不用正则）。</summary>
    internal static bool IsCanonicalNumber(ReadOnlySpan<byte> text)
    {
        int i = 0;
        if (i < text.Length && text[i] == (byte)'-')
        {
            i++;
        }

        if (i >= text.Length || !IsDigit(text[i]))
        {
            return false;
        }

        bool leadingZero = text[i] == (byte)'0';
        int intStart = i;
        while (i < text.Length && IsDigit(text[i]))
        {
            i++;
        }

        if (leadingZero && i - intStart > 1)
        {
            return false;
        }

        if (i == text.Length)
        {
            // 无小数部分："-0" 不允许。
            return !(text[0] == (byte)'-' && leadingZero);
        }

        if (text[i] != (byte)'.')
        {
            return false;
        }

        i++;
        int fracStart = i;
        while (i < text.Length && IsDigit(text[i]))
        {
            i++;
        }

        // 小数部分非空、全为数字、无尾零。"-0.0…" 因无尾零规则而不可能出现。
        return i == text.Length && i > fracStart && text[i - 1] != (byte)'0';
    }

    private static bool IsDigit(byte b) => b is >= (byte)'0' and <= (byte)'9';

    internal sealed class LiteralValue(byte[] bytes) : CanonicalJsonValue
    {
        public byte[] Bytes { get; } = bytes;
    }

    internal sealed class StringValue(byte[] utf8) : CanonicalJsonValue
    {
        public byte[] Utf8 { get; } = utf8;
    }

    internal sealed class IntegerValue(long value) : CanonicalJsonValue
    {
        public long Value { get; } = value;
    }
}

/// <summary>规范 JSON 对象：键在写出时按 UTF-8 字节序排列（与插入顺序无关）；重复键在加入时拒绝。</summary>
public sealed class CanonicalJsonObject : CanonicalJsonValue
{
    private readonly List<Member> _members = [];
    private readonly HashSet<string> _keys = new(StringComparer.Ordinal);

    internal readonly record struct Member(byte[] KeyUtf8, CanonicalJsonValue Value);

    /// <summary>成员数。</summary>
    public int Count => _members.Count;

    internal List<Member> Members => _members;

    /// <summary>
    /// 加入一个成员并返回本对象（便于链式书写）。键重复（UTF-16 序号相等，对合法字符串即 UTF-8 字节相等）
    /// 或键为非法 UTF-16 时抛出 <see cref="ArgumentException"/>。
    /// </summary>
    public CanonicalJsonObject Add(string key, CanonicalJsonValue value)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        byte[] keyUtf8 = CanonicalJsonWriter.EncodeUtf8(key, nameof(key));
        if (!_keys.Add(key))
        {
            throw new ArgumentException("duplicate JSON object key: " + key, nameof(key));
        }

        _members.Add(new Member(keyUtf8, value));
        return this;
    }

    /// <summary>加入字符串成员。</summary>
    public CanonicalJsonObject Add(string key, string value) => Add(key, Of(value));

    /// <summary>加入整数成员。</summary>
    public CanonicalJsonObject Add(string key, long value) => Add(key, Of(value));

    /// <summary>加入布尔成员。</summary>
    public CanonicalJsonObject Add(string key, bool value) => Add(key, Of(value));
}

/// <summary>规范 JSON 数组：元素顺序即加入顺序（数组顺序由各字段的定义给出）。</summary>
public sealed class CanonicalJsonArray : CanonicalJsonValue
{
    private readonly List<CanonicalJsonValue> _items = [];

    /// <summary>元素数。</summary>
    public int Count => _items.Count;

    internal List<CanonicalJsonValue> Items => _items;

    /// <summary>追加一个元素并返回本数组。</summary>
    public CanonicalJsonArray Add(CanonicalJsonValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        _items.Add(value);
        return this;
    }
}

/// <summary>
/// 共用的规范 JSON 写出器：UTF-8 无 BOM；整份一行，无缩进与空白，以一个 LF 结尾；对象键按 UTF-8 字节序（逐字节无符号比较，短者为前缀时在前）；
/// 整数不带小数点；非整数原样写出调用方给出的数值文本。
/// <para>
/// 字符串转义（固定选择，属输出格式的一部分）：<c>"</c> → <c>\"</c>，<c>\</c> → <c>\\</c>；U+0008、U+0009、U+000A、U+000C、U+000D 用短形式 <c>\b</c> <c>\t</c>
/// <c>\n</c> <c>\f</c> <c>\r</c>；
/// 其余不可打印字符（C0 控制符、DEL、C1 控制符 U+0080–U+009F）写为 <c>\u00xx</c>，十六进制为小写；其他字符（含 "/" 与非 ASCII）原样写出 UTF-8，不转义。
/// </para>
/// 嵌套深度上限 <see cref="MaxDepth"/>（递归有界；同时拦住对象自包含造成的环）。
/// </summary>
public static class CanonicalJsonWriter
{
    /// <summary>对象 / 数组的最大嵌套深度；超过时抛出 <see cref="InvalidOperationException"/>。</summary>
    public const int MaxDepth = 64;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly IComparer<CanonicalJsonObject.Member> KeyComparer = new MemberKeyComparer();

    /// <summary>把 <paramref name="value"/> 写入 <paramref name="destination"/>（含结尾 LF）。</summary>
    public static void Write(Stream destination, CanonicalJsonValue value)
    {
        ArgumentNullException.ThrowIfNull(destination);
        destination.Write(ToBytes(value));
    }

    /// <summary>返回 <paramref name="value"/> 的规范字节（含结尾 LF）。</summary>
    public static byte[] ToBytes(CanonicalJsonValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var buffer = new ArrayBufferWriter<byte>(256);
        WriteValue(buffer, value, 0);
        buffer.Write("\n"u8);
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>严格 UTF-8 编码；非法 UTF-16（孤立代理项）抛出 <see cref="ArgumentException"/>，不做替换。</summary>
    internal static byte[] EncodeUtf8(string text, string paramName)
    {
        ArgumentNullException.ThrowIfNull(text, paramName);
        try
        {
            return StrictUtf8.GetBytes(text);
        }
        catch (EncoderFallbackException ex)
        {
            throw new ArgumentException("string is not valid UTF-16", paramName, ex);
        }
    }

    /// <summary>UTF-8 字节序比较（逐字节无符号；前缀在前）。</summary>
    internal static int CompareUtf8(ReadOnlySpan<byte> x, ReadOnlySpan<byte> y) => x.SequenceCompareTo(y);

    private static void WriteValue(ArrayBufferWriter<byte> output, CanonicalJsonValue value, int depth)
    {
        switch (value)
        {
            case CanonicalJsonValue.LiteralValue literal:
                output.Write(literal.Bytes);
                break;
            case CanonicalJsonValue.StringValue str:
                WriteString(output, str.Utf8);
                break;
            case CanonicalJsonValue.IntegerValue integer:
                WriteInteger(output, integer.Value);
                break;
            case CanonicalJsonObject obj:
                WriteObject(output, obj, depth + 1);
                break;
            case CanonicalJsonArray array:
                WriteArray(output, array, depth + 1);
                break;
            default:
                throw new InvalidOperationException("unknown JSON value type");
        }
    }

    private static void WriteObject(ArrayBufferWriter<byte> output, CanonicalJsonObject obj, int depth)
    {
        CheckDepth(depth);
        CanonicalJsonObject.Member[] members = [.. obj.Members];
        StableSort.Sort(members, KeyComparer);
        output.Write("{"u8);
        for (int i = 0; i < members.Length; i++)
        {
            if (i > 0)
            {
                output.Write(","u8);
            }

            WriteString(output, members[i].KeyUtf8);
            output.Write(":"u8);
            WriteValue(output, members[i].Value, depth);
        }

        output.Write("}"u8);
    }

    private static void WriteArray(ArrayBufferWriter<byte> output, CanonicalJsonArray array, int depth)
    {
        CheckDepth(depth);
        output.Write("["u8);
        List<CanonicalJsonValue> items = array.Items;
        for (int i = 0; i < items.Count; i++)
        {
            if (i > 0)
            {
                output.Write(","u8);
            }

            WriteValue(output, items[i], depth);
        }

        output.Write("]"u8);
    }

    private static void CheckDepth(int depth)
    {
        if (depth > MaxDepth)
        {
            throw new InvalidOperationException("JSON nesting deeper than " + MaxDepth.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    private static void WriteInteger(ArrayBufferWriter<byte> output, long value)
    {
        // 十进制 ASCII，负数带 "-"；long.MinValue 经 ulong 取绝对值。
        Span<byte> digits = stackalloc byte[20];
        ulong magnitude = value < 0 ? unchecked(0UL - (ulong)value) : (ulong)value;
        int pos = digits.Length;
        do
        {
            digits[--pos] = (byte)('0' + (int)(magnitude % 10));
            magnitude /= 10;
        }
        while (magnitude != 0);

        if (value < 0)
        {
            output.Write("-"u8);
        }

        output.Write(digits[pos..]);
    }

    private static void WriteString(ArrayBufferWriter<byte> output, ReadOnlySpan<byte> utf8)
    {
        output.Write("\""u8);
        int runStart = 0;
        for (int i = 0; i < utf8.Length; i++)
        {
            byte b = utf8[i];
            int escapeLength = 0;
            int codePoint = -1;
            if (b < 0x20 || b == (byte)'"' || b == (byte)'\\' || b == 0x7F)
            {
                codePoint = b;
                escapeLength = 1;
            }
            else if (b == 0xC2 && i + 1 < utf8.Length && utf8[i + 1] >= 0x80 && utf8[i + 1] <= 0x9F)
            {
                // C1 控制符 U+0080–U+009F 的 UTF-8 编码为 C2 80 – C2 9F。
                codePoint = utf8[i + 1];
                escapeLength = 2;
            }

            if (escapeLength == 0)
            {
                continue;
            }

            output.Write(utf8[runStart..i]);
            WriteEscape(output, codePoint);
            i += escapeLength - 1;
            runStart = i + 1;
        }

        output.Write(utf8[runStart..]);
        output.Write("\""u8);
    }

    private static void WriteEscape(ArrayBufferWriter<byte> output, int codePoint)
    {
        switch (codePoint)
        {
            case '"':
                output.Write("\\\""u8);
                return;
            case '\\':
                output.Write("\\\\"u8);
                return;
            case '\b':
                output.Write("\\b"u8);
                return;
            case '\t':
                output.Write("\\t"u8);
                return;
            case '\n':
                output.Write("\\n"u8);
                return;
            case '\f':
                output.Write("\\f"u8);
                return;
            case '\r':
                output.Write("\\r"u8);
                return;
            default:
                ReadOnlySpan<byte> hex = "0123456789abcdef"u8;
                Span<byte> escape = [(byte)'\\', (byte)'u', (byte)'0', (byte)'0', hex[codePoint >> 4], hex[codePoint & 0xF]];
                output.Write(escape);
                return;
        }
    }

    private sealed class MemberKeyComparer : IComparer<CanonicalJsonObject.Member>
    {
        public int Compare(CanonicalJsonObject.Member x, CanonicalJsonObject.Member y) => CompareUtf8(x.KeyUtf8, y.KeyUtf8);
    }
}
