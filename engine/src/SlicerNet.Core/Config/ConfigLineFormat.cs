using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SlicerNet.Core.Config;

/// <summary>`key = value` (input configuration, Worker) or `; key = value` (CONFIG_BLOCK).</summary>
public enum LineStyle
{
    /// <summary>Input-configuration style; a duplicate key is E-CFG-PARSE.</summary>
    Plain,

    /// <summary>CONFIG_BLOCK style, read for comparison and diagnostics only; a duplicate key takes the last occurrence and is recorded.</summary>
    Commented,
}

/// <summary>Result of reading a configuration: the document (null on a fatal carrier error) and the diagnostics.</summary>
public sealed class ConfigReadResult
{
    internal ConfigReadResult(ConfigDocument? document, ConfigDiagnostics diagnostics)
    {
        Document = document;
        Diagnostics = diagnostics;
    }

    public ConfigDocument? Document { get; }

    public ConfigDiagnostics Diagnostics { get; }

    public bool Succeeded => Document is not null && !Diagnostics.HasErrors;
}

/// <summary>
/// One raw line entry: key and the value text exactly as written between " = " and the line end (no unescaping).
/// Used by the configuration comparison so that the reference side does not pass through the engine's codec.
/// </summary>
public readonly record struct RawLineEntry(string Key, string RawValue, int LineNumber);

/// <summary>
/// Single-line text carrier. Line ends: LF or CRLF on read
/// (one CR before LF is dropped), LF on write; blank lines and lines starting with '#' are ignored.
/// </summary>
public static class ConfigLineFormat
{
    private const string Separator = " = ";
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Carrier-only split into raw entries. Errors (bad UTF-8, bad line, duplicate key) go to <paramref name="diagnostics"/>. A duplicate key is
    /// E-CFG-PARSE in <see cref="LineStyle.Plain"/>; in <see cref="LineStyle.Commented"/> (CONFIG_BLOCK) the last occurrence replaces
    /// the earlier one in place
    /// and a W-CFG-ASSUMED record is added (the original writes wipe_tower_x / wipe_tower_y twice in every CONFIG_BLOCK).
    /// </summary>
    public static IReadOnlyList<RawLineEntry> ReadRaw(ReadOnlySpan<byte> utf8, LineStyle style, string scope, ConfigDiagnostics diagnostics)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        var entries = new List<RawLineEntry>();
        if (utf8.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            utf8 = utf8[3..];
        }

        string text;
        try
        {
            text = StrictUtf8.GetString(utf8);
        }
        catch (DecoderFallbackException)
        {
            diagnostics.AddMessage("E-CFG-PARSE.text_not_utf8", "S-CFG-001 3.2.1", string.Empty, scope, -1, null);
            return entries;
        }

        var seen = new SortedDictionary<string, int>(StringComparer.Ordinal); // key -> index in entries
        int lineNo = 0;
        int pos = 0;
        while (pos < text.Length)
        {
            int nl = text.IndexOf('\n', pos);
            int end = nl < 0 ? text.Length : nl;
            int contentEnd = nl >= 0 && end > pos && text[end - 1] == '\r' ? end - 1 : end;
            string line = text[pos..contentEnd];
            pos = nl < 0 ? text.Length : nl + 1;
            lineNo++;
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            string body = line;
            if (style == LineStyle.Commented)
            {
                if (!line.StartsWith("; ", StringComparison.Ordinal))
                {
                    diagnostics.AddMessage("E-CFG-PARSE.line_comment_form", "S-CFG-001 3.2.1", string.Empty, scope, -1, null, ("line", Num(lineNo)));
                    continue;
                }

                body = line[2..];
            }

            int sep = body.IndexOf(Separator, StringComparison.Ordinal);
            int valueStart = sep + Separator.Length;
            if (sep < 0 && body.Length > 2 && body.EndsWith(" =", StringComparison.Ordinal))
            {
                // `key =` with the trailing blank stripped is an empty value.
                sep = body.Length - 2;
                valueStart = body.Length;
            }

            if (sep <= 0)
            {
                diagnostics.AddMessage("E-CFG-PARSE.line_form", "S-CFG-001 3.2.3", string.Empty, scope, -1, null, ("line", Num(lineNo)));
                continue;
            }

            string key = body[..sep];
            if (!KeyRegistry.IsValidKeyName(key))
            {
                diagnostics.AddMessage("E-CFG-UNKNOWN-OPTION.option", "S-CFG-001 3.8.2", key, scope, -1, null, ("option", key));
                continue;
            }

            string raw = body[valueStart..];
            if (seen.TryGetValue(key, out int earlier))
            {
                if (style == LineStyle.Commented)
                {
                    diagnostics.AddMessage("W-CFG-ASSUMED.repeated_line", "S-CFG-001 3.2.3", key, scope, -1, raw, new Messages.MessageArg("line", Num(lineNo)), new Messages.MessageArg("first_line", Num(entries[earlier].LineNumber)));
                    entries[earlier] = new RawLineEntry(key, raw, lineNo);
                }
                else
                {
                    diagnostics.AddMessage("E-CFG-PARSE.line_duplicate_key", "S-CFG-001 3.2.3", key, scope, -1, null, ("line", Num(lineNo)));
                }

                continue;
            }

            seen.Add(key, entries.Count);
            entries.Add(new RawLineEntry(key, raw, lineNo));
        }

        return entries;
    }

    /// <summary>Reads a configuration from single-line text. Value-level problems are reported per <paramref name="mode"/>.</summary>
    public static ConfigReadResult Read(ReadOnlySpan<byte> utf8, LineStyle style, ParseMode mode, string scope)
    {
        var diagnostics = new ConfigDiagnostics();
        IReadOnlyList<RawLineEntry> raw = ReadRaw(utf8, style, scope, diagnostics);
        if (diagnostics.HasErrors)
        {
            return new ConfigReadResult(null, diagnostics);
        }

        ConfigDocument.Builder b = ConfigDocument.CreateBuilder();

        // 读入改名的旧键按新键读入。与新键同在时按行号后出现的胜，同原版按文件顺序逐行读入、逐行改名。
        // 条目次序不一定是行号次序（CONFIG_BLOCK 的重复键取末次出现、留在首次的位置），所以按每个键已取的行号比较。
        var takenAt = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (RawLineEntry e in raw)
        {
            // 旧键改写：改名、按值改写或丢弃；丢弃 = 本层没写这个键。
            string key = e.Key;
            string text = e.RawValue;
            if (ConfigTables.RewriteLegacy(e.Key, e.RawValue) is { } legacy)
            {
                if (legacy.Key.Length == 0)
                {
                    continue;
                }

                (key, text) = legacy;
            }

            if (takenAt.TryGetValue(key, out int other) && other > e.LineNumber)
            {
                continue;
            }

            takenAt[key] = e.LineNumber;

            b.Set(key, ConfigValueFactory.FromLine(key, text, scope, diagnostics, mode));
        }

        ConfigDocument doc = b.Build();
        ConfigValidation.Validate(doc, mode, scope, diagnostics);
        return new ConfigReadResult(doc, diagnostics);
    }

    /// <summary>Writes the document: keys in byte order, LF line ends, no comments.</summary>
    public static byte[] Write(ConfigDocument document, LineStyle style)
    {
        ArgumentNullException.ThrowIfNull(document);
        var sb = new StringBuilder();
        foreach (KeyValuePair<string, ConfigValue> kv in document.Entries)
        {
            if (style == LineStyle.Commented)
            {
                sb.Append("; ");
            }

            sb.Append(kv.Key).Append(Separator).Append(ConfigValueFactory.ToLineText(kv.Key, kv.Value)).Append('\n');
        }

        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    /// <summary>Single-line text of one value (e.g. a CONFIG_BLOCK line or a per-object override entry).</summary>
    public static string ToLineText(string key, ConfigValue value)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        return ConfigValueFactory.ToLineText(key, value);
    }

    /// <summary>Value of one key given as single-line text (3MF metadata, plate key/values).</summary>
    public static ConfigValue ParseValue(string key, string text, ParseMode mode, string scope, ConfigDiagnostics diagnostics)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(diagnostics);
        return ConfigValueFactory.FromLine(key, text, scope, diagnostics, mode);
    }

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);
}
