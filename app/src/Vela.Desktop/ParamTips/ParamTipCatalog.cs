namespace Vela.Desktop.ParamTips;

/// <summary>One curated hover card as Bambu ParamTipEntry: picture id (empty: none), description, details (one bullet per line)
/// and note, translated under <see cref="ParamTipCatalog.Context"/>; an empty text falls back like the original.
/// <paramref name="Wide"/>: a wider card for a side-by-side picture.</summary>
internal sealed record ParamTip(string BambuKey, string Image, string Description, string Details, string Note,
    IReadOnlyDictionary<string, string>? ValueTips = null, bool Wide = false);

/// <summary>Our option key -> curated card (generated from Bambu's ParamTipStore with a key mapping and two dropped details lines).</summary>
internal static partial class ParamTipCatalog
{
    public const string Context = "param-tip";
    public const string NotePrefix = "Note: ";

    public static IReadOnlyDictionary<string, ParamTip> All => Entries;

    public static ParamTip? Find(string key) => Entries.TryGetValue(key, out var tip) || SwitchEntries.TryGetValue(key, out tip) ? tip : null;

    /// <summary>Our own cards of the U1 switch rows, kept apart from Bambu's.</summary>
    public static IReadOnlyDictionary<string, ParamTip> Switches => SwitchEntries;

    /// <summary>The translated tip of one drop-down value, or null.</summary>
    public static string? ItemTip(string key, string value) =>
        Find(key)?.ValueTips is { } tips && tips.TryGetValue(value, out var text) ? Text(text) : null;

    public static string Text(string source) => LocalText.Get(source, Context);
}
