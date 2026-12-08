using System;
using System.Text;
using System.Text.Unicode;

namespace SlicerNet.Core.Validation.Parsing;

/// <summary>命令词的种类。</summary>
public enum CommandKind : byte
{
    /// <summary>无命令（空行、纯空白、纯注释）。</summary>
    None,

    /// <summary>标准命令：一个字母 + 十进制数字（字母大写化，数字按数值；其后可直接接参数）；单独的 <c>T</c> 也归此类（无号）。</summary>
    Standard,

    /// <summary>扩展命令（宏等），名称按 ASCII 大写（固件整行大写）。</summary>
    Extended,
}

public enum MalformedReason : byte
{
    None,
    Overlong,
    InvalidUtf8,
    NonAsciiCommand,
    ControlCharacter,
    LoneCarriageReturn,
    BadNumber,
    CommandNumberTooLong,
    DuplicateParameter,
    ParameterWithoutLetter,

    /// <summary>标准命令中参数名多于一个字母（<c>XY10</c>、<c>Z_HOP</c>）。</summary>
    MultiLetterParameter,

    /// <summary>扩展指令的参数词不含 <c>=</c>（固件整行报格式错误）。</summary>
    ExtendedParameterWithoutEquals,
}

/// <summary>解析层的附加标志（只记录，规则判定）。</summary>
[Flags]
public enum LineTraits : ushort
{
    None = 0,

    /// <summary>命令部分含 TAB。</summary>
    Tab = 1,

    /// <summary>参数之间无空白、由字母切开（<c>X1e5</c> → X1、E5）。</summary>
    AdjacentParameters = 2,

    /// <summary>注释部分含非法 UTF-8。</summary>
    InvalidUtf8InComment = 4,

    /// <summary>注释部分含控制字符。</summary>
    ControlInComment = 8,

    /// <summary>非 ASCII 字符（任何部分）。</summary>
    NonAscii = 16,

    /// <summary>标准命令号有前导零（<c>T02</c>、<c>G01</c>）。</summary>
    CommandLeadingZero = 32,

    /// <summary>参数字母为小写或命令字母为小写。</summary>
    LowerCase = 64,

    /// <summary>命令部分有首尾空白。</summary>
    SurroundingWhitespace = 128,

    /// <summary>标准命令中，数值后紧跟 <c>e</c>/<c>E</c> 与数字或符号（科学计数写法；U1 固件会切成 E 参数）。</summary>
    ExponentNotation = 256,

    /// <summary>行首有 <c>N…</c> 行号（固件跳过）。</summary>
    LineNumberPrefix = 512,

    /// <summary>标准命令词与第一个参数之间无空白（<c>G1X10</c>）。</summary>
    CommandGlued = 1024,
}

/// <summary>标准命令的一个参数。</summary>
public readonly record struct GcodeParameter(char Letter, bool HasValue, GcodeNumber Value, int TextStart, int TextLength);

/// <summary>
/// 一行 G-code 的解析结果。对象由校验器复用：只在回调内有效，需要保留的内容请复制。
/// </summary>
public sealed class GcodeLine
{
    private const int MaxCommandDigits = 9;

    private static readonly string[] StandardNames = BuildStandardNames();

    private byte[] bytes = new byte[256];
    private GcodeParameter[] parameters = new GcodeParameter[8];
    private (int Start, int Length, int Eq)[] tokens = new (int, int, int)[8];
    private readonly NameCache names = new();

    /// <summary>行号（从 1 起）。</summary>
    public long LineNumber { get; private set; }

    /// <summary>行首字节偏移。</summary>
    public long ByteOffset { get; private set; }

    /// <summary>行内容（不含行尾；超长行只含开头部分）。</summary>
    public ReadOnlySpan<byte> Bytes => bytes.AsSpan(0, Length);

    /// <summary>保存的字节数。</summary>
    public int Length { get; private set; }

    public RawLineTraits RawTraits { get; private set; }

    public LineTraits Traits { get; private set; }

    public MalformedReason Malformed { get; private set; }

    public bool IsMalformed => Malformed != MalformedReason.None;

    public CommandKind Kind { get; private set; }

    /// <summary>标准命令的字母（大写）；否则为 '\0'。</summary>
    public char Letter { get; private set; }

    /// <summary>标准命令号；单独的 <c>T</c> 为 −1。</summary>
    public int Code { get; private set; }

    /// <summary>扩展命令名（ASCII 大写），或标准命令的规范名（如 <c>G1</c>、<c>T2</c>）。无命令时为空串。</summary>
    public string CommandName { get; private set; } = string.Empty;

    /// <summary>是否有注释（<c>;</c>）。</summary>
    public bool HasComment => CommentStart >= 0;

    private int CommentStart { get; set; } = -1;

    private int CommandStart { get; set; }

    private int CommandEnd { get; set; }

    private int ArgsStart { get; set; }

    /// <summary>注释内容（<c>;</c> 之后）。</summary>
    public ReadOnlySpan<byte> Comment => CommentStart < 0 ? default : Bytes[(CommentStart + 1)..];

    /// <summary>注释去掉首尾空白后的内容（标记匹配用）。</summary>
    public ReadOnlySpan<byte> CommentTrimmed => Trim(Comment);

    /// <summary>命令部分（去首尾空白）。</summary>
    public ReadOnlySpan<byte> CommandPart => Bytes[CommandStart..CommandEnd];

    /// <summary>命令词之后的文本（<c>M117</c>/<c>M118</c> 的消息，或扩展命令的参数原文），去首尾空白。</summary>
    public ReadOnlySpan<byte> ArgumentText => ArgsStart >= CommandEnd ? default : Trim(Bytes[ArgsStart..CommandEnd]);

    /// <summary>标准命令的参数（按出现顺序）。</summary>
    public ReadOnlySpan<GcodeParameter> Parameters => parameters.AsSpan(0, ParameterCount);

    private int ParameterCount { get; set; }

    private int TokenCount { get; set; }

    /// <summary>是否为指定标准命令。</summary>
    public bool Is(char letter, int code) => Kind == CommandKind.Standard && Letter == letter && Code == code;

    /// <summary>是否为指定扩展命令（<paramref name="name"/> 用大写）。</summary>
    public bool IsExtended(string name) => Kind == CommandKind.Extended && string.Equals(CommandName, name, StringComparison.Ordinal);

    /// <summary>取参数（字母大写）。</summary>
    public bool TryGetParameter(char letter, out GcodeParameter parameter)
    {
        foreach (var p in Parameters)
        {
            if (p.Letter == letter)
            {
                parameter = p;
                return true;
            }
        }

        parameter = default;
        return false;
    }

    /// <summary>取有值的参数。</summary>
    public bool TryGetValue(char letter, out GcodeNumber value)
    {
        if (TryGetParameter(letter, out var p) && p.HasValue)
        {
            value = p.Value;
            return true;
        }

        value = default;
        return false;
    }

    /// <summary>扩展命令参数 <c>KEY=VALUE</c>：按 KEY 查找，ASCII 不分大小写。</summary>
    public bool TryGetExtendedParameter(ReadOnlySpan<byte> key, out ReadOnlySpan<byte> value)
    {
        var b = Bytes;
        for (int i = 0; i < TokenCount; i++)
        {
            var (start, length, eq) = tokens[i];
            if (eq < 0)
            {
                continue;
            }

            if (Ascii.EqualsIgnoreCase(b.Slice(start, eq - start), key))
            {
                value = b.Slice(eq + 1, start + length - eq - 1);
                return true;
            }
        }

        value = default;
        return false;
    }

    /// <summary>扩展命令的参数词个数。</summary>
    public int ExtendedTokenCount => TokenCount;

    /// <summary>第 i 个扩展参数词原文。</summary>
    public ReadOnlySpan<byte> ExtendedToken(int index)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)TokenCount, nameof(index));
        var (start, length, _) = tokens[index];
        return Bytes.Slice(start, length);
    }

    /// <summary>行文本（非法 UTF-8 以 U+FFFD 替换），用于消息。超长时在字符边界截断，不把多字节字符切成两半。</summary>
    public string TextForDisplay(int maxBytes = 120)
    {
        var b = Bytes;
        if (b.Length > maxBytes)
        {
            int cut = maxBytes;
            // 退到 UTF-8 起始字节前（续字节为 10xxxxxx，至多退 3 个）。
            for (int back = 0; back < 3 && cut > 0 && (b[cut] & 0xC0) == 0x80; back++)
            {
                cut--;
            }

            b = b[..cut];
        }

        return Encoding.UTF8.GetString(b);
    }

    internal void Load(ReadOnlySpan<byte> data, long lineNumber, long byteOffset, RawLineTraits rawFlags)
    {
        if (bytes.Length < data.Length)
        {
            bytes = new byte[Math.Max(data.Length, bytes.Length * 2)];
        }

        data.CopyTo(bytes);
        Length = data.Length;
        LineNumber = lineNumber;
        ByteOffset = byteOffset;
        RawTraits = rawFlags;
        Parse();
    }

    private void Reset()
    {
        Traits = LineTraits.None;
        Malformed = MalformedReason.None;
        Kind = CommandKind.None;
        Letter = '\0';
        Code = 0;
        CommandName = string.Empty;
        CommentStart = -1;
        CommandStart = 0;
        CommandEnd = 0;
        ArgsStart = 0;
        ParameterCount = 0;
        TokenCount = 0;
    }

    private void Parse()
    {
        Reset();
        var b = Bytes;
        int semi = b.IndexOf((byte)';');
        int cmdLimit = semi < 0 ? b.Length : semi;
        CommentStart = semi;

        // 字节层检查：
        // 注释部分只记特征（非法 UTF-8、控制字符、CR 都不判畸形，固件丢弃注释）；
        // 命令部分的非法 UTF-8、控制字符与 CR 判畸形；非 ASCII 字符待命令词确定后再判（M117/M118 正文与扩展参数值放行）。
        var cmdBytes = b[..cmdLimit];
        var comment = semi < 0 ? default : b[(semi + 1)..];
        if (!Utf8.IsValid(cmdBytes))
        {
            SetMalformed(MalformedReason.InvalidUtf8);
        }

        if (!comment.IsEmpty && !Utf8.IsValid(comment))
        {
            Traits |= LineTraits.InvalidUtf8InComment;
        }

        bool cmdNonAscii = false;
        for (int i = 0; i < b.Length; i++)
        {
            byte c = b[i];
            bool inCmd = i < cmdLimit;
            if (c >= 0x80)
            {
                Traits |= LineTraits.NonAscii;
                cmdNonAscii |= inCmd;
            }
            else if (c == (byte)'\t')
            {
                if (inCmd)
                {
                    Traits |= LineTraits.Tab;
                }
            }
            else if (c < 0x20 || c == 0x7F)
            {
                if (!inCmd)
                {
                    Traits |= LineTraits.ControlInComment;
                }
                else
                {
                    SetMalformed(c == (byte)'\r' ? MalformedReason.LoneCarriageReturn : MalformedReason.ControlCharacter);
                }
            }
        }

        if ((RawTraits & RawLineTraits.Overlong) != 0)
        {
            Malformed = MalformedReason.Overlong;
        }

        int s = 0;
        int e = cmdLimit;
        while (s < e && IsSpace(b[s]))
        {
            s++;
        }

        while (e > s && IsSpace(b[e - 1]))
        {
            e--;
        }

        if ((s > 0 || e < cmdLimit) && e > s)
        {
            Traits |= LineTraits.SurroundingWhitespace;
        }

        // 行首 N…（行号）：固件跳过。
        if (e - s >= 2 && (b[s] | 0x20) == 'n' && IsDigit(b[s + 1]))
        {
            Traits |= LineTraits.LineNumberPrefix;
            s++;
            while (s < e && IsDigit(b[s]))
            {
                s++;
            }

            while (s < e && IsSpace(b[s]))
            {
                s++;
            }
        }

        CommandStart = s;
        CommandEnd = e;
        if (s == e)
        {
            if (cmdNonAscii)
            {
                SetMalformed(MalformedReason.NonAsciiCommand);
            }

            return;
        }

        bool unreliable = Malformed is MalformedReason.InvalidUtf8 or MalformedReason.Overlong;

        // 传统指令：字母 + 数字（字母不分大小写）；其后可以直接接参数。单独的 T 为无号 T 类。
        bool standard = IsLetter(b[s]) && ((s + 1 < e && IsDigit(b[s + 1])) || ((b[s] | 0x20) == 't' && (s + 1 == e || IsSpace(b[s + 1]))));
        if (!unreliable && standard)
        {
            Kind = CommandKind.Standard;
            Letter = (char)(b[s] & ~0x20);
            if (b[s] != (byte)Letter)
            {
                Traits |= LineTraits.LowerCase;
            }

            int w = s + 1;
            while (w < e && IsDigit(b[w]))
            {
                w++;
            }

            ArgsStart = w;
            if (w == s + 1)
            {
                Code = -1;
                CommandName = "T";
            }
            else
            {
                var digits = b[(s + 1)..w];
                int nz = 0;
                while (nz < digits.Length - 1 && digits[nz] == (byte)'0')
                {
                    nz++;
                }

                if (nz > 0)
                {
                    Traits |= LineTraits.CommandLeadingZero;
                }

                if (digits.Length - nz > MaxCommandDigits)
                {
                    SetMalformed(MalformedReason.CommandNumberTooLong);
                    Kind = CommandKind.Extended;
                    CommandName = names.Get(b[s..w]);
                    return;
                }

                int code = 0;
                for (int i = nz; i < digits.Length; i++)
                {
                    code = (code * 10) + (digits[i] - '0');
                }

                Code = code;
                CommandName = StandardName(Letter, code);
            }

            if (w < e && !IsSpace(b[w]))
            {
                Traits |= LineTraits.CommandGlued;
            }

            if (Letter == 'M' && (Code == 117 || Code == 118))
            {
                // 消息正文：固件不大写、不解析参数；合法 UTF-8 的非 ASCII 字符放行。
                return;
            }

            if (cmdNonAscii)
            {
                SetMalformed(MalformedReason.NonAsciiCommand);
            }

            if (IsMalformed)
            {
                return;
            }

            ParseStandardParameters(w, e);
            return;
        }

        int we = s;
        while (we < e && !IsSpace(b[we]))
        {
            we++;
        }

        ArgsStart = we;
        Kind = CommandKind.Extended;
        var word = b[s..we];
        if (unreliable || word.ContainsAnyInRange((byte)0x80, (byte)0xFF))
        {
            // 命令词不可靠：不再解析参数，命令词照记（供状态机保守处理）。
            SetMalformed(MalformedReason.NonAsciiCommand);
            CommandName = names.Get(word);
            return;
        }

        // 扩展指令名：固件整行大写，按大写名匹配。
        CommandName = names.GetUpper(word);
        ParseExtendedTokens(we, e);
    }

    private void ParseStandardParameters(int i, int end)
    {
        var b = Bytes;
        while (i < end)
        {
            if (IsSpace(b[i]))
            {
                i++;
                continue;
            }

            byte c = b[i];
            if (!IsLetter(c))
            {
                SetMalformed(MalformedReason.ParameterWithoutLetter);
                return;
            }

            char letter = (char)(c & ~0x20);
            if (c != (byte)letter)
            {
                Traits |= LineTraits.LowerCase;
            }

            int vs = i + 1;
            if (vs < end && (IsLetter(b[vs]) || b[vs] == (byte)'_'))
            {
                // 固件把连续字母或下划线读作一个参数名，与单字母参数不同，保守判畸形。
                SetMalformed(MalformedReason.MultiLetterParameter);
                return;
            }

            int ve = vs;
            while (ve < end && !IsSpace(b[ve]) && !IsLetter(b[ve]))
            {
                ve++;
            }

            if (ve < end && IsLetter(b[ve]))
            {
                Traits |= LineTraits.AdjacentParameters;
                if (ve > vs && (b[ve] | 0x20) == 'e' && ve + 1 < end && (IsDigitOrSign(b[ve + 1]) || b[ve + 1] == (byte)'.'))
                {
                    Traits |= LineTraits.ExponentNotation;
                }
            }

            bool hasValue = ve > vs;
            GcodeNumber value = default;
            if (hasValue && !GcodeNumber.TryParse(b[vs..ve], out value))
            {
                SetMalformed(MalformedReason.BadNumber);
                return;
            }

            for (int k = 0; k < ParameterCount; k++)
            {
                if (parameters[k].Letter == letter)
                {
                    SetMalformed(MalformedReason.DuplicateParameter);
                    return;
                }
            }

            if (ParameterCount == parameters.Length)
            {
                Array.Resize(ref parameters, parameters.Length * 2);
            }

            parameters[ParameterCount++] = new GcodeParameter(letter, hasValue, value, vs, ve - vs);
            i = ve;
        }
    }

    private void ParseExtendedTokens(int i, int end)
    {
        var b = Bytes;
        while (i < end)
        {
            if (IsSpace(b[i]))
            {
                i++;
                continue;
            }

            int ts = i;
            int eq = -1;
            while (i < end && !IsSpace(b[i]))
            {
                if (eq < 0 && b[i] == (byte)'=')
                {
                    eq = i;
                }
                else if (eq < 0 && b[i] >= 0x80)
                {
                    // 非 ASCII 只允许出现在参数值中；参数名或无 = 的词中判畸形。
                    SetMalformed(MalformedReason.NonAsciiCommand);
                }

                i++;
            }

            if (TokenCount == tokens.Length)
            {
                Array.Resize(ref tokens, tokens.Length * 2);
            }

            tokens[TokenCount++] = (ts, i - ts, eq);
            if (eq < 0)
            {
                SetMalformed(MalformedReason.ExtendedParameterWithoutEquals);
            }
        }
    }

    private void SetMalformed(MalformedReason reason)
    {
        if (Malformed == MalformedReason.None)
        {
            Malformed = reason;
        }
    }

    private static string StandardName(char letter, int code)
    {
        if (code < 1000)
        {
            int idx = ((letter - 'A') * 1000) + code;
            return StandardNames[idx];
        }

        return letter + code.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string[] BuildStandardNames()
    {
        var a = new string[26 * 1000];
        for (int l = 0; l < 26; l++)
        {
            for (int c = 0; c < 1000; c++)
            {
                a[(l * 1000) + c] = ((char)('A' + l)) + c.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        return a;
    }

    internal static ReadOnlySpan<byte> Trim(ReadOnlySpan<byte> s)
    {
        int a = 0;
        int z = s.Length;
        while (a < z && IsSpace(s[a]))
        {
            a++;
        }

        while (z > a && IsSpace(s[z - 1]))
        {
            z--;
        }

        return s[a..z];
    }

    private static bool IsDigitOrSign(byte c) => (c >= (byte)'0' && c <= (byte)'9') || c == (byte)'+' || c == (byte)'-';

    private static bool IsDigit(byte c) => c >= (byte)'0' && c <= (byte)'9';

    private static bool IsSpace(byte c) => c == (byte)' ' || c == (byte)'\t';

    private static bool IsLetter(byte c) => (uint)((c | 0x20) - 'a') <= 'z' - 'a';

    /// <summary>扩展命令名的小缓存，避免每行分配（内容按字节比较）。</summary>
    private sealed class NameCache
    {
        private readonly string[] entries = new string[64];
        private int count;
        private int next;

        /// <summary>取 ASCII 大写后的名字（调用方保证全 ASCII）。</summary>
        public string GetUpper(ReadOnlySpan<byte> word)
        {
            Span<byte> up = word.Length <= 256 ? stackalloc byte[word.Length] : new byte[word.Length];
            Ascii.ToUpper(word, up, out _);
            return Get(up);
        }

        public string Get(ReadOnlySpan<byte> word)
        {
            for (int i = 0; i < count; i++)
            {
                if (Equal(entries[i], word))
                {
                    return entries[i];
                }
            }

            string s = Encoding.UTF8.GetString(word);
            entries[next] = s;
            next = (next + 1) % entries.Length;
            count = Math.Min(count + 1, entries.Length);
            return s;
        }

        private static bool Equal(string s, ReadOnlySpan<byte> word)
        {
            if (s.Length != word.Length)
            {
                return false;
            }

            for (int i = 0; i < word.Length; i++)
            {
                if (word[i] >= 0x80 || s[i] != (char)word[i])
                {
                    return false;
                }
            }

            return true;
        }
    }
}
