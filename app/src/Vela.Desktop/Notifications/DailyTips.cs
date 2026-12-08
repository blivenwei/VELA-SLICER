using System.Text;
using Vela.Localization;
namespace Vela.Desktop.Notifications;

/// <summary>One hint of resources/data/hints.ini as Lix's HintDatabase reads it: the untranslated text (C-style unescaped) and the
/// optional documentation link.</summary>
public sealed record HintSource(string Id, string Text, string? DocumentationLink);

/// <summary>A translated tip: the headline (text up to the first new line) and the body; the body may hold &lt;b&gt; marks, drawn
/// in the highlight colour.</summary>
public sealed record DailyTip(string Title, string Body, string? DocumentationLink);

/// <summary>Lix's daily tips of the slicing progress card: every hint of hints.ini in file order, a random one at each slice start,
/// previous/next wrapping around, expanded or collapsed as "show_hints".</summary>
public sealed class DailyTips
{
    private readonly IReadOnlyList<HintSource> hints;
    private readonly Random random;
    private readonly Func<string, string> translate;
    private bool expanded;

    public DailyTips(IReadOnlyList<HintSource> hints, HintPreferenceStore? store, Random? random = null, Func<string, string>? translate = null)
    {
        this.hints = hints; Store = store; this.random = random ?? new Random();
        // The hints speak of the original's name; for this software's own features it becomes ours.
        this.translate = translate ?? (text => Vela.Application.ProductBrand.Brand(LocalText.Get(text)));
        expanded = store?.LoadExpanded() ?? false;
        // A random first hint, as the original.
        Index = hints.Count == 0 ? 0 : this.random.Next(hints.Count);
    }

    internal HintPreferenceStore? Store { get; set; }
    public event Action? Changed;
    public int Index { get; private set; }
    public int Count => hints.Count;
    public string PageText => Count == 0 ? "" : (Index + 1) + "/" + Count;

    public DailyTip? Current
    {
        get
        {
            if (Count == 0) return null;
            var hint = hints[Index];
            var text = translate(hint.Text);
            var newline = text.IndexOf('\n');
            return newline < 0 ? new("", text, hint.DocumentationLink) : new(text[..newline], text[(newline + 1)..], hint.DocumentationLink);
        }
    }

    public bool Expanded
    {
        get => expanded;
        set
        {
            if (expanded == value) return;
            expanded = value;
            Store?.SaveExpanded(value);
            Changed?.Invoke();
        }
    }

    public void Next() { if (Count == 0) return; Index = Index < Count - 1 ? Index + 1 : 0; Changed?.Invoke(); }
    public void Previous() { if (Count == 0) return; Index = Index > 0 ? Index - 1 : Count - 1; Changed?.Invoke(); }
    public void Randomize() { if (Count == 0) return; Index = random.Next(Count); Changed?.Invoke(); }

    /// <summary>The [hint:*] sections of a hints.ini: "text" unescaped, sections without text skipped. The hypertext of a hint is not
    /// drawn, so a hint text with &lt;a&gt; keeps the part before it.</summary>
    public static IReadOnlyList<HintSource> Parse(string ini)
    {
        var result = new List<HintSource>();
        string? id = null; string? text = null; string? link = null;
        void Flush()
        {
            if (id is not null && text is not null)
            {
                var hypertext = text.IndexOf("<a>", StringComparison.Ordinal);
                result.Add(new(id, hypertext < 0 ? text : text[..hypertext], link));
            }
            id = null; text = null; link = null;
        }
        foreach (var raw in ini.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or ';') continue;
            if (line[0] == '[')
            {
                Flush();
                var name = line.TrimStart('[').TrimEnd(']');
                if (name.StartsWith("hint:", StringComparison.Ordinal)) id = name[5..];
                continue;
            }
            if (id is null) continue;
            var equals = line.IndexOf('=');
            if (equals < 0) continue;
            var key = line[..equals].Trim(); var value = line[(equals + 1)..].Trim();
            if (key == "text") text = Unescape(value);
            else if (key == "documentation_link") link = value;
        }
        Flush();
        return result;
    }

    /// <summary>C-style unescape: \n and \r; any other escaped character stands for itself (\" and \\).</summary>
    internal static string Unescape(string value)
    {
        var builder = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c != '\\' || i + 1 == value.Length) { builder.Append(c); continue; }
            var next = value[++i];
            builder.Append(next switch { 'n' => '\n', 'r' => '\r', _ => next });
        }
        return builder.ToString();
    }

    /// <summary>A body split at its &lt;b&gt; marks: (text, highlighted).</summary>
    public static IReadOnlyList<(string Text, bool Highlighted)> Segments(string body)
    {
        var result = new List<(string, bool)>();
        var at = 0;
        while (at < body.Length)
        {
            var open = body.IndexOf("<b>", at, StringComparison.Ordinal);
            if (open < 0) { result.Add((body[at..], false)); break; }
            if (open > at) result.Add((body[at..open], false));
            var close = body.IndexOf("</b>", open + 3, StringComparison.Ordinal);
            if (close < 0) { result.Add((body[(open + 3)..], true)); break; }
            result.Add((body[(open + 3)..close], true));
            at = close + 4;
        }
        return result;
    }
}
