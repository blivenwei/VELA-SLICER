using System;
using System.Collections.Generic;
using System.Globalization;

namespace SlicerNet.Core.Macro;

public sealed record MacroDiagnostic(string Code, string TemplateName, int Line, int Column, string Message, string SourceLine)
{
    /// <summary>What kind of failure this is: a template error, a regex literal outside the supported subset
    /// (MACRO_UNSUPPORTED_REGEX), or a not-supported outcome whose <see cref="Code"/> is the reason code (MACRO_UNSUPPORTED_VAR / _KEY
    /// / _VALUE).</summary>
    public MacroFailureKind Kind { get; internal init; }

    /// <summary>For E-TOOLCHANGE: the extruder numbers P8 reports with MACRO_TOOLCHANGE_T; null otherwise.</summary>
    internal int? PreviousExtruder { get; init; }

    /// <inheritdoc cref="PreviousExtruder"/>
    internal int? NextExtruder { get; init; }

    /// <inheritdoc cref="PreviousExtruder"/>
    internal int? CurrentExtruder { get; init; }

    /// <summary>
    /// The three-line form, LF-joined, without a trailing LF; the pointer line is <c>"  | "</c>, then C − 1 spaces, then <c>^</c>;
    /// TABs in the source line are kept.
    /// For the E-* codes this returns the block alone; the message text carries the original's two outer sentences.
    /// </summary>
    public string Format()
    {
        string id = Code + ".diagnostic";
        return Messages.MessageTable.Entry(id).Parts is null
            ? Messages.MessageTable.Text(id, MessageArgs()).Text
            : Messages.MessageTable.FormatPart(id, 2, MessageArgs());
    }

    /// <summary>Parameters of the <c>.diagnostic</c> entries: <c>code</c>, <c>template</c>, <c>line</c>, <c>column</c>, <c>detail</c>
    /// (<see cref="Message"/>), <c>source</c> and <c>pointer</c>.</summary>
    internal Messages.MessageArg[] MessageArgs() =>
    [
        new("code", Code),
        new("template", TemplateName),
        new("line", Line.ToString(CultureInfo.InvariantCulture)),
        new("column", Column.ToString(CultureInfo.InvariantCulture)),
        new("detail", Message),
        new("source", SourceLine),
        new("pointer", new string(' ', Math.Max(0, Column - 1)) + "^"),
    ];
}

/// <summary>
/// Classification of a <see cref="MacroDiagnostic"/>. Callers map <see cref="Unsupported"/> (and, in the front Worker,
/// <see cref="Toolchange"/>) to a structured "not supported" outcome (CLI exit 3), never to an internal error.
/// </summary>
public enum MacroFailureKind
{
    Error,
    RegexOutsideSubset,
    Unsupported,

    Toolchange,
}

internal static class MacroCodes
{
    /// <summary>Transitional: template evaluation through the public entry points is not available in this build; kind <see
    /// cref="MacroFailureKind.Unsupported"/>, so a production caller falls back instead of failing.</summary>
    public const string NotAvailable = "MACRO_NOT_AVAILABLE";

    public const string Syntax = "E-SYNTAX";
    public const string Literal = "E-LITERAL";
    public const string UnknownVar = "E-UNKNOWN-VAR";
    public const string UnknownFunc = "E-UNKNOWN-FUNC";
    public const string Arg = "E-ARG";
    public const string Type = "E-TYPE";
    public const string Index = "E-INDEX";
    public const string Div0 = "E-DIV0";
    public const string Overflow = "E-OVERFLOW";
    public const string ReadOnly = "E-READONLY";
    public const string Undeclared = "E-UNDECLARED";
    public const string Redecl = "E-REDECL";
    public const string Regex = "E-REGEX";
    public const string Output = "E-OUTPUT";
    public const string State = "E-STATE";
    public const string UnknownPos = "E-UNKNOWN-POS";
    public const string Toolchange = "E-TOOLCHANGE";
    public const string UnsupportedVar = "MACRO_UNSUPPORTED_VAR";
    public const string UnsupportedFunc = "MACRO_UNSUPPORTED_FUNC";
    public const string UnsupportedKey = "MACRO_UNSUPPORTED_KEY";
    public const string UnsupportedValue = "MACRO_UNSUPPORTED_VALUE";

    public const string ToolchangeMissingT = "MACRO_TOOLCHANGE_MISSING_T";

    public const string ToolchangeT = "MACRO_TOOLCHANGE_T";
}

internal readonly record struct SourcePos(int Line, int Column);

/// <summary>Internal non-local exit carrying a template error; converted to a <see cref="MacroDiagnostic"/> at the public boundary,
/// never leaves the module.</summary>
internal sealed class MacroError : Exception
{
    public MacroError(string code, SourcePos pos, string message, MacroFailureKind kind = MacroFailureKind.Error)
        : base(message)
    {
        Code = code;
        Pos = pos;
        Kind = kind;
    }

    public MacroFailureKind Kind { get; }

    public string Code { get; }

    public SourcePos Pos { get; }

    public MacroDiagnostic ToDiagnostic(string templateName, SourceMap map) =>
        new(Code, templateName, Pos.Line, Pos.Column, Message, map.LineText(Pos.Line)) { Kind = Kind };
}

/// <summary>Line/column mapping of a template text: LF, CR LF and a lone CR each end one line; columns count code points.</summary>
internal sealed class SourceMap
{
    private readonly string text;
    private readonly int[] lineStarts;
    private readonly int[] lineEnds;

    public SourceMap(string text)
    {
        this.text = text;
        var starts = new List<int> { 0 };
        var ends = new List<int>();
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\n' || c == '\r')
            {
                ends.Add(i);
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                starts.Add(i + 1);
            }
        }

        ends.Add(text.Length);
        lineStarts = starts.ToArray();
        lineEnds = ends.ToArray();
    }

    public SourcePos PosOf(int offset)
    {
        offset = Math.Clamp(offset, 0, text.Length);
        int lo = 0;
        int hi = lineStarts.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (lineStarts[mid] <= offset)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        int column = 1;
        for (int i = lineStarts[lo]; i < offset; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < offset && char.IsLowSurrogate(text[i + 1]))
            {
                i++;
            }

            column++;
        }

        return new SourcePos(lo + 1, column);
    }

    /// <summary>The text of line <paramref name="line"/> (1-based) without its line break; empty when out of range.</summary>
    public string LineText(int line) =>
        line >= 1 && line <= lineStarts.Length ? text[lineStarts[line - 1]..lineEnds[line - 1]] : string.Empty;
}
