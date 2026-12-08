using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace SlicerNet.Core.Macro;

/// <summary>Output rules: forbidden characters (C0 controls except TAB, LF and CR; DEL; C1; U+FEFF; lone surrogates) and normalization
/// (CR LF and lone CR → LF; a final LF is added to non-empty text).</summary>
internal static class TemplateOutput
{
    /// <summary>Index of the first forbidden UTF-16 unit of <paramref name="s"/>, or −1. CR is allowed here (normalized later).</summary>
    public static int FindForbidden(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c < 0x20)
            {
                if (c is not ('\t' or '\n' or '\r'))
                {
                    return i;
                }
            }
            else if (c is (>= '\u007F' and <= '\u009F') or '﻿')
            {
                return i;
            }
            else if (char.IsHighSurrogate(c))
            {
                if (i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
                {
                    i++;
                }
                else
                {
                    return i;
                }
            }
            else if (char.IsLowSurrogate(c))
            {
                return i;
            }
        }

        return -1;
    }

    public static string Describe(string s, int index) =>
        "output contains forbidden character U+" + ((int)s[index]).ToString("X4", CultureInfo.InvariantCulture);

    public static string Normalize(string raw)
    {
        if (raw.Length == 0)
        {
            return raw;
        }

        var sb = new StringBuilder(raw.Length + 1);
        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (c == '\r')
            {
                sb.Append('\n');
                if (i + 1 < raw.Length && raw[i + 1] == '\n')
                {
                    i++;
                }
            }
            else
            {
                sb.Append(c);
            }
        }

        if (sb[^1] != '\n')
        {
            sb.Append('\n');
        }

        return sb.ToString();
    }
}

/// <summary>One line whose command word is T-class (<c>[Tt][0-9]*</c>): digits as written, their numeric value (null when empty or
/// beyond int64), and the value texts of every <c>A</c> parameter word.</summary>
public sealed record ToolLine(int LineIndex, string NumberText, long? Value, bool HasLeadingZero, System.Collections.Generic.IReadOnlyList<string> AValues)
{
    /// <summary>Offset of the command word in the scanned text.</summary>
    internal int Offset { get; init; }

    /// <summary>A qualifying tool-change line for logical filament <paramref name="filament"/>: <c>T</c>/<c>t</c> + the decimal number
    /// without leading zeros, and no <c>A</c> word or only <c>A1</c>. Not a numeric match: <c>T02</c> fails.</summary>
    public bool IsQualifyingFor(int filament)
    {
        if (filament < 0 || !string.Equals(NumberText, filament.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
        {
            return false;
        }

        foreach (string a in AValues)
        {
            if (!string.Equals(a, "1", StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Facts from the command-word scan of the expanded text. The command word of a line: text before <c>;</c>, leading spaces/TABs
/// removed, up to the first space/TAB. Standard commands
/// (<c>[A-Za-z][0-9]+</c>) compare case-insensitively with numeric value; extended commands byte-exactly. The non-moving list is
/// <c>assets/qa/nonmoving_commands.json</c>, embedded at build time.
/// </summary>
public sealed class CommandScan
{
    private const string ResourceName = "SlicerNet.Core.Macro.nonmoving_commands.json";
    private const string Preextrude = "SM_PRINT_PREEXTRUDE_FILAMENT";
    private const string BedMesh = "BED_MESH_CALIBRATE";

    private static readonly HashSet<string> NonMovingStandard = new(StringComparer.Ordinal);
    private static readonly HashSet<string> NonMovingExtended = new(StringComparer.Ordinal);

    private readonly List<string> tValues = [];
    private readonly List<ToolLine> toolLines = [];
    private readonly List<string> m109TValues = [];

    static CommandScan()
    {
        foreach (string command in LoadNonMoving())
        {
            if (TryStandard(command, out string key))
            {
                NonMovingStandard.Add(key);
            }
            else
            {
                NonMovingExtended.Add(command);
            }
        }
    }

    private CommandScan()
    {
    }

    /// <summary>Any motion command, <c>T{n}</c>, or a command outside the non-moving list (mode commands G90 G91 G21 M82 M83 excluded).</summary>
    public bool MakesXyzUnknown { get; private set; }

    public bool HasG91 { get; private set; }

    public bool HasM82 { get; private set; }

    /// <summary>Command word <c>SM_PRINT_PREEXTRUDE_FILAMENT</c> (byte-exact).</summary>
    public bool HasPreextrude { get; private set; }

    /// <summary>A moving command after the last <c>SM_PRINT_PREEXTRUDE_FILAMENT</c> line (the writer's Z re-assertion must follow the
    /// last pre-extrusion with only non-moving commands between).</summary>
    public bool MovesAfterLastPreextrude { get; private set; }

    /// <summary>Any <c>T{n}</c> command word.</summary>
    public bool HasAnyT { get; private set; }

    public int M118Count { get; private set; }

    public int FanCommands { get; private set; }

    /// <summary>Lines whose command word is <c>M104</c>, <c>M109</c>, <c>M140</c> or <c>M190</c> (heater state).</summary>
    public int HeaterCommands { get; private set; }

    /// <summary>Lines whose command word is <c>SET_VELOCITY_LIMIT</c> (byte-exact) or <c>M204</c> (motion-limit state).</summary>
    public int MotionLimitCommands { get; private set; }

    /// <summary>
    /// Lines whose command word makes the writer's last F unknown: a motion command (<c>G0</c>–<c>G3</c>, <c>G28</c>), <c>T{n}</c>, or
    /// any other command outside the non-moving list (every macro included).
    /// The line's own <c>F</c> word is not looked at. Mode commands and non-moving commands do not count. Use <see cref="FeedrateUnknown"/>.
    /// </summary>
    public int FeedrateSet { get; private set; }

    /// <summary>After this text the writer's F is unknown and its first engine move must write F. Independent of position state:
    /// assigning <c>position</c> or <c>*_after_toolchange</c> never makes F known.</summary>
    public bool FeedrateUnknown => FeedrateSet > 0;

    public int BedMeshCalibrateCount { get; private set; }

    public IReadOnlyList<ToolLine> ToolLines => toolLines;

    public bool HasTFor(int n) => n >= 0 && tValues.Contains(n.ToString(CultureInfo.InvariantCulture));

    public bool HasM109For(int n) => n >= 0 && m109TValues.Contains(n.ToString(CultureInfo.InvariantCulture));

    public static CommandScan Of(string normalizedText)
    {
        ArgumentNullException.ThrowIfNull(normalizedText);
        var scan = new CommandScan();
        int start = 0;
        int lineIndex = 0;
        while (start <= normalizedText.Length)
        {
            int end = normalizedText.IndexOfAny(['\n', '\r'], start);
            if (end < 0)
            {
                end = normalizedText.Length;
            }

            scan.ScanLine(normalizedText.AsSpan(start, end - start), lineIndex++, start);
            start = end + 1;
        }

        return scan;
    }

    private void ScanLine(ReadOnlySpan<char> line, int lineIndex, int lineStart)
    {
        int semicolon = line.IndexOf(';');
        if (semicolon >= 0)
        {
            line = line[..semicolon];
        }

        int indent = line.Length - line.TrimStart(" \t").Length;
        line = line[indent..];
        if (line.IsEmpty)
        {
            return;
        }

        int space = line.IndexOfAny(' ', '\t');
        ReadOnlySpan<char> word = space < 0 ? line : line[..space];
        ReadOnlySpan<char> rest = space < 0 ? [] : line[space..];
        string command = word.ToString();
        if ((word[0] == 'T' || word[0] == 't') && (word.Length == 1 || IsDigits(word[1..])))
        {
            AddToolLine(command, rest, lineIndex, lineStart + indent);
        }

        if (TryStandard(command, out string key))
        {
            char letter = key[0];
            string number = key[1..];
            if (letter == 'T')
            {
                HasAnyT = true;
                tValues.Add(number);
                MakesUnknown();
                return;
            }

            switch (key)
            {
                case "G90":
                case "G21":
                case "M83":
                    return;
                case "G91":
                    HasG91 = true;
                    return;
                case "M82":
                    HasM82 = true;
                    return;
                case "M118":
                    M118Count++;
                    break;
                case "M109":
                    HeaterCommands++;
                    CollectTParameters(rest);
                    break;
                case "M104":
                case "M140":
                case "M190":
                    HeaterCommands++;
                    break;
                case "M106":
                case "M107":
                    FanCommands++;
                    break;
                case "M204":
                    MotionLimitCommands++;
                    break;
            }

            if (!NonMovingStandard.Contains(key))
            {
                MakesUnknown();
            }

            return;
        }

        if (string.Equals(command, Preextrude, StringComparison.Ordinal))
        {
            HasPreextrude = true;
            MovesAfterLastPreextrude = false;
            FeedrateSet++;
            MakesXyzUnknown = true;
            return;
        }
        else if (string.Equals(command, BedMesh, StringComparison.Ordinal))
        {
            BedMeshCalibrateCount++;
        }
        else if (string.Equals(command, "SET_VELOCITY_LIMIT", StringComparison.Ordinal))
        {
            MotionLimitCommands++;
        }

        if (!NonMovingExtended.Contains(command))
        {
            MakesUnknown();
        }
    }

    private void MakesUnknown()
    {
        MakesXyzUnknown = true;
        FeedrateSet++;
        MovesAfterLastPreextrude |= HasPreextrude;
    }

    private void AddToolLine(string command, ReadOnlySpan<char> rest, int lineIndex, int offset)
    {
        string number = command[1..];
        long? value = number.Length > 0 && long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out long v) ? v : null;
        var aValues = new List<string>();
        foreach (string token in rest.ToString().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (token[0] is 'A' or 'a')
            {
                aValues.Add(token[1..]);
            }
        }

        toolLines.Add(new ToolLine(lineIndex, number, value, number.Length > 1 && number[0] == '0', aValues) { Offset = offset });
    }

    private void CollectTParameters(ReadOnlySpan<char> rest)
    {
        foreach (string token in rest.ToString().Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Length >= 2 && (token[0] == 'T' || token[0] == 't') && IsDigits(token.AsSpan(1)))
            {
                m109TValues.Add(TrimZeros(token[1..]));
            }
        }
    }

    /// <summary>Standard command <c>[A-Za-z][0-9]+</c> whose number has no leading zero (<c>G01</c>, <c>G091</c>, <c>T02</c> are
    /// unknown commands to the firmware); key = upper-case letter + digits.</summary>
    /// <summary>命令字在不动轴清单内（标准命令不分大小写、去前导零规则同 <see cref="ScanLine"/>，扩展命令逐字节），最远点延时摄影行内模板的放行判定用。</summary>
    internal static bool IsNonMoving(string word) =>
        TryStandard(word, out string key) ? NonMovingStandard.Contains(key) : NonMovingExtended.Contains(word);

    private static bool TryStandard(string word, out string key)
    {
        key = string.Empty;
        if (word.Length < 2 || !char.IsAsciiLetter(word[0]) || !IsDigits(word.AsSpan(1)) || HasLeadingZero(word))
        {
            return false;
        }

        key = char.ToUpperInvariant(word[0]) + TrimZeros(word[1..]);
        return true;
    }

    private static bool IsDigits(ReadOnlySpan<char> s)
    {
        foreach (char c in s)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return !s.IsEmpty;
    }

    /// <summary>The number part has a leading zero (<c>G01</c>, <c>T02</c>; <c>G0</c> and <c>T0</c> do not).</summary>
    internal static bool HasLeadingZero(string word) => word.Length > 2 && word[1] == '0';

    private static string TrimZeros(string digits)
    {
        string t = digits.TrimStart('0');
        return t.Length == 0 ? "0" : t;
    }

    internal static List<string> LoadNonMoving()
    {
        using Stream stream = typeof(CommandScan).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("embedded resource " + ResourceName + " is missing");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var reader = new Utf8JsonReader(buffer.ToArray());
        var commands = new List<string>();
        int depth = 0;
        bool inList = false;
        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.StartObject:
                case JsonTokenType.StartArray:
                    depth++;
                    break;
                case JsonTokenType.EndObject:
                case JsonTokenType.EndArray:
                    depth--;
                    if (depth == 1)
                    {
                        inList = false;
                    }

                    break;
                case JsonTokenType.PropertyName:
                    if (depth == 1)
                    {
                        inList = reader.ValueTextEquals("nonmoving"u8);
                    }
                    else if (inList && depth == 3 && reader.ValueTextEquals("command"u8))
                    {
                        reader.Read();
                        commands.Add(reader.GetString() ?? throw new InvalidOperationException("null command"));
                    }

                    break;
            }
        }

        return commands.Count > 0 ? commands : throw new InvalidOperationException("nonmoving list is empty");
    }

    /// <summary>Raw bytes of the embedded list (tests compare its SHA-256 with the asset).</summary>
    internal static byte[] NonMovingResourceBytes()
    {
        using Stream stream = typeof(CommandScan).Assembly.GetManifestResourceStream(ResourceName)!;
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }
}
