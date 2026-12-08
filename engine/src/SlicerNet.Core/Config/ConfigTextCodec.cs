using System;
using System.Collections.Generic;
using System.Text;

namespace SlicerNet.Core.Config;

/// <summary>Strict = Worker configuration read/write; Import = presets, 3MF projects, per-object overrides.</summary>
public enum ParseMode
{
    Strict,
    Import,
}

/// <summary>Single-line value text encoding. Escapes are symmetric ('\' ↔ "\\", CR ↔ "\r", LF ↔ "\n", '"' ↔ "\"") in string scalars
/// and quoted string-vector elements (as the original escape_string_cstyle).</summary>
public static class ConfigTextCodec
{
    // ---------------------------------------------------------------- string scalars

    public static string EncodeStringScalar(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.Length == 0)
        {
            return string.Empty;
        }

        string escaped = Escape(value);
        // 以 CR 结尾不加引号：CR 已转义为 \r（同原版）。
        bool quote = IsBlank(value[0]) || IsBlank(value[^1]) || value[0] == '"';
        return quote ? "\"" + escaped + "\"" : escaped;
    }

    public static string DecodeStringScalar(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"' && !IsEscaped(text, text.Length - 1))
        {
            return Unescape(text.AsSpan(1, text.Length - 2));
        }

        return Unescape(text);
    }

    /// <summary>原版 <c>unescape_string_cstyle</c> 的同义实现：反斜杠后 <c>r</c> → CR、<c>n</c> → LF，其他字符原样取出；不去引号。末尾孤立的反斜杠为失败。只用于 Worker 配置 JSON
    /// 的字符串标量。</summary>
    public static bool TryUnescapeCStyle(string text, out string value)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.IndexOf('\\', StringComparison.Ordinal) < 0)
        {
            value = text;
            return true;
        }

        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\\')
            {
                if (++i == text.Length)
                {
                    value = string.Empty;
                    return false;
                }

                c = text[i];
                sb.Append(c switch
                {
                    'r' => '\r',
                    'n' => '\n',
                    _ => c,
                });
            }
            else
            {
                sb.Append(c);
            }
        }

        value = sb.ToString();
        return true;
    }

    /// <summary>原版 <c>escape_string_cstyle</c> 的同义实现：CR → <c>\r</c>、LF → <c>\n</c>、反斜杠与双引号前加反斜杠；不加引号。是 <see cref="TryUnescapeCStyle"/> 的逆。</summary>
    public static string EscapeCStyle(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.AsSpan().IndexOfAny("\\\"\r\n") < 0)
        {
            return value;
        }

        var sb = new StringBuilder(value.Length + 8);
        foreach (char c in value)
        {
            switch (c)
            {
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                default: sb.Append(c); break;
            }
        }

        return sb.ToString();
    }

    // ---------------------------------------------------------------- string vectors

    /// <summary>Writes a string vector with ';': one empty element is `""`, the empty vector is empty.</summary>
    public static string EncodeStringVector(IReadOnlyList<string> elements)
    {
        ArgumentNullException.ThrowIfNull(elements);
        if (elements.Count == 1 && elements[0].Length == 0)
        {
            return "\"\"";
        }

        var sb = new StringBuilder();
        for (int i = 0; i < elements.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(';');
            }

            string e = elements[i];
            if (e.Length > 0 && NeedsQuotes(e))
            {
                sb.Append('"').Append(Escape(e)).Append('"');
            }
            else
            {
                sb.Append(e);
            }
        }

        return sb.ToString();
    }

    /// <summary>Reads a string vector. Returns false for an unterminated quote or text after a closing quote.</summary>
    public static bool TryDecodeStringVector(string text, out string[] elements)
    {
        ArgumentNullException.ThrowIfNull(text);
        var list = new List<string>();
        elements = [];
        if (text.Length == 0)
        {
            return true;
        }

        int i = 0;
        int n = text.Length;
        while (true)
        {
            if (i < n && text[i] == '"')
            {
                int j = i + 1;
                while (j < n && !(text[j] == '"' && !IsEscaped(text, j)))
                {
                    j++;
                }

                if (j >= n)
                {
                    return false;
                }

                list.Add(Unescape(text.AsSpan(i + 1, j - i - 1)));
                i = j + 1;
                if (i == n)
                {
                    break;
                }

                if (text[i] != ';')
                {
                    return false;
                }

                i++;
                if (i == n)
                {
                    list.Add(string.Empty);
                    break;
                }
            }
            else
            {
                int j = text.IndexOf(';', i);
                if (j < 0)
                {
                    list.Add(text[i..]);
                    break;
                }

                list.Add(text[i..j]);
                i = j + 1;
                if (i == n)
                {
                    list.Add(string.Empty);
                    break;
                }
            }
        }

        elements = list.ToArray();
        return true;
    }

    // ---------------------------------------------------------------- other vectors

    public static string JoinElements(IReadOnlyList<string> elements, char separator)
    {
        ArgumentNullException.ThrowIfNull(elements);
        return string.Join(separator, elements);
    }

    /// <summary>Splits a non-string vector; the empty text is the empty vector.</summary>
    public static string[] SplitElements(string text, char separator) => text.Length == 0 ? [] : text.Split(separator);

    // ---------------------------------------------------------------- escapes

    /// <summary>单行文本的转义，与原版 escape_string_cstyle 逐字一致。CR 也转义：模板常从 Windows 记事本粘贴，带 CRLF，原样写出会让配置块写出器报内部错误。</summary>
    public static string Escape(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (value.AsSpan().IndexOfAny("\\\n\r\"") < 0)
        {
            return value;
        }

        var sb = new StringBuilder(value.Length + 8);
        foreach (char c in value)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '\r': sb.Append("\\r"); break;
                case '\n': sb.Append("\\n"); break;
                case '"': sb.Append("\\\""); break;
                default: sb.Append(c); break;
            }
        }

        return sb.ToString();
    }

    public static string Unescape(ReadOnlySpan<char> text)
    {
        if (text.IndexOf('\\') < 0)
        {
            return text.ToString();
        }

        var sb = new StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\\' && i + 1 < text.Length)
            {
                char d = text[i + 1];
                if (d == '\\' || d == '"')
                {
                    sb.Append(d);
                    i++;
                    continue;
                }

                if (d == 'n')
                {
                    sb.Append('\n');
                    i++;
                    continue;
                }

                if (d == 'r')
                {
                    // \r 还原为 CR，与原版 unescape_string_cstyle 一致。
                    sb.Append('\r');
                    i++;
                    continue;
                }
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    private static readonly System.Buffers.SearchValues<char> QuoteTriggers = System.Buffers.SearchValues.Create(" ;\"\\\n\r");

    private static bool NeedsQuotes(string e) =>
        e.AsSpan().IndexOfAny(QuoteTriggers) >= 0 || IsBlank(e[0]) || IsBlank(e[^1]);

    private static bool IsBlank(char c) => c is ' ' or '\t';

    /// <summary>True when text[index] is preceded by an odd number of backslashes.</summary>
    private static bool IsEscaped(string text, int index)
    {
        int count = 0;
        for (int k = index - 1; k >= 0 && text[k] == '\\'; k--)
        {
            count++;
        }

        return (count & 1) == 1;
    }
}

internal static class ConfigValueFactory
{
    /// <summary>Value of <paramref name="key"/> from single-line text. Unrecognized keys keep the raw text.</summary>
    public static ConfigValue FromLine(string key, string text, string scope, ConfigDiagnostics diagnostics, ParseMode mode)
    {
        KeyDefinition? def = KeyRegistry.Find(key);
        if (def is null)
        {
            return ConfigValue.RawText(text);
        }

        if (!def.IsVector)
        {
            return ConfigValue.Scalar(def.IsStringTyped ? ConfigTextCodec.DecodeStringScalar(text) : text);
        }

        return VectorFromText(def, text, JsonForm.None, null, scope, diagnostics, mode);
    }

    public static ConfigValue VectorFromText(KeyDefinition def, string text, JsonForm form, string? jsonString, string scope, ConfigDiagnostics diagnostics, ParseMode mode)
    {
        switch (def.Type)
        {
            case ConfigValueType.Text:
                if (ConfigTextCodec.TryDecodeStringVector(text, out string[] items))
                {
                    return ConfigValue.Create(ValueShape.Vector, string.Empty, items, form, null, jsonString, '\0', false);
                }

                Report(diagnostics, mode, def.Name, scope, "S-CFG-001 3.2.3", "E-CFG-PARSE.unterminated_quote", "W-CFG-UNPARSED.unterminated_quote", text);
                return ConfigValue.Create(ValueShape.Raw, text, [], form, null, jsonString, '\0', false);
            case ConfigValueType.PointsGroups:
                // Point groups: ';' between groups, ',' inside a group; a non-empty value without ';' is one element.
                return ConfigValue.Create(ValueShape.Vector, string.Empty, ConfigTextCodec.SplitElements(text, ';'), form, null, jsonString, ';', false);
            case ConfigValueType.Enum:
                {
                    char sep = text.Contains(';', StringComparison.Ordinal) && !text.Contains(',', StringComparison.Ordinal) ? ';' : ',';
                    return ConfigValue.Create(ValueShape.Vector, string.Empty, ConfigTextCodec.SplitElements(text, sep), form, null, jsonString, sep, false);
                }

            default:
                return ConfigValue.Create(ValueShape.Vector, string.Empty, ConfigTextCodec.SplitElements(text, ','), form, null, jsonString, '\0', false);
        }
    }

    public static string ToLineText(string key, ConfigValue value)
    {
        KeyDefinition? def = KeyRegistry.Find(key);
        switch (value.Shape)
        {
            case ValueShape.Raw:
                return value.Text.AsSpan().IndexOfAny('\n', '\r') >= 0 ? ConfigTextCodec.EncodeStringScalar(value.Text) : value.Text;
            case ValueShape.Scalar:
                if (def is null || def.IsStringTyped || value.Text.AsSpan().IndexOfAny('\n', '\r') >= 0)
                {
                    return ConfigTextCodec.EncodeStringScalar(value.Text);
                }

                return value.Text;
            default:
                if (def is null || def.IsStringTyped || !def.IsVector)
                {
                    return ConfigTextCodec.EncodeStringVector(value.Elements);
                }

                // Enum vectors keep the separator they were read with; point groups always use ';'.
                return ConfigTextCodec.JoinElements(value.Elements, value.Separator == ';' || def.Type == ConfigValueType.PointsGroups ? ';' : ',');
        }
    }

    /// <summary>Strict mode: error; import: W-CFG-UNPARSED.</summary>
    public static void Report(ConfigDiagnostics diagnostics, ParseMode mode, string key, string scope, string clause, string strictMessageId, string importMessageId, string? value)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        diagnostics.AddMessage(mode == ParseMode.Strict ? strictMessageId : importMessageId, clause, key, scope, -1, value);
    }
}
