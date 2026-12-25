using System.Globalization;
using Avalonia.Controls;
using Avalonia.Media.TextFormatting;
namespace Vela.Desktop;

/// <summary>One line of text with a file path. Where the path does not fit, its middle is left out: its first characters, "…" and
/// as much of its end as there is room for ("C:\Users…\bracket.3mf"). <see cref="TextBlock.Text"/> stays the whole path.
/// Avalonia's own TextTrimming.PrefixCharacterEllipsis, which cuts the same way, is not used (11.3.11): a path that mixes scripts
/// is several shaped runs, and it then throws from the layout pass (which ends the app) when the last run fits whole, or leaves
/// room unused.</summary>
internal sealed class PathTextBlock : TextBlock
{
    /// <summary>How many characters of the start are kept.</summary>
    private const int Head = 8;

    protected override Type StyleKeyOverride => typeof(TextBlock);

    // The room is the constraint of the measure or arrange pass that asks for the layout (NaN before the first one: not cut).
    protected override TextLayout CreateTextLayout(string? text)
    {
        var room = _constraint.Width;
        return base.CreateTextLayout(double.IsNaN(room) ? text : Shorten(text ?? "", candidate =>
        {
            using var layout = base.CreateTextLayout(candidate);
            return layout.WidthIncludingTrailingWhitespace <= room;
        }));
    }

    /// <summary><paramref name="text"/> itself when it fits; otherwise its start, "…" and the longest end that fits; without room for
    /// any of the end, as much of the start as fits, and nothing where not even "…" fits. Never cuts inside one visible character
    /// (a surrogate pair, a letter with its combining marks).</summary>
    internal static string Shorten(string text, Func<string, bool> fits)
    {
        if (text.Length == 0 || fits(text)) return text;
        var starts = StringInfo.ParseCombiningCharacters(text);
        string Cut(int head, int tail) => text[..(head < starts.Length ? starts[head] : text.Length)] + "…" + (tail > 0 ? text[starts[^tail]..] : "");
        var kept = Math.Min(Head, starts.Length - 1);
        int tail = 0, tooLong = starts.Length - kept;
        while (tooLong - tail > 1)
        {
            var middle = (tail + tooLong) / 2;
            if (fits(Cut(kept, middle))) tail = middle; else tooLong = middle;
        }
        if (tail > 0) return Cut(kept, tail);
        for (var head = kept; head >= 0; head--)
            if (Cut(head, 0) is var start && fits(start)) return start;
        return "";
    }
}
