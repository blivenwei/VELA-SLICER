using System.Globalization;

namespace Vela.Localization;

public sealed record SupportedLanguage(string Code, string NativeName);

public sealed class LocalizationService
{
    // Original whitelist. Basque files exist but are not offered by the old UI.
    private static readonly SupportedLanguage[] Whitelist =
    [
        new("ca", "Catalan"), new("zh_CN", "中文(简体)"), new("zh_TW", "中文(繁體)"), new("cs", "Czech"),
        new("nl", "Nederlands"), new("en", "English"), new("fr", "Français"), new("de", "Deutsch"),
        new("hu", "Magyar"), new("it", "italiano"), new("ja", "日本語"), new("ko", "한국어"),
        new("lt", "Lietuvių"), new("pl", "Polski"), new("pt_BR", "Português (Brasil)"), new("ro", "Romanian"),
        new("ru", "Русский"), new("es", "Español"), new("sv", "Svenska"), new("th", "ไทย"),
        new("tr", "Turkish"), new("uk", "Ukrainian"), new("vi", "Tiếng Việt")
    ];
    private readonly string directory;
    private GettextCatalog catalog = GettextCatalog.Empty;
    private SupplementCatalog supplements = SupplementCatalog.Empty;
    public SupplementCatalog Supplements => supplements;
    public string Language { get; private set; } = "en";
    public IReadOnlyList<SupportedLanguage> Languages { get; }
    public LocalizationService(string directory)
    {
        this.directory = Path.GetFullPath(directory);
        Languages = Array.AsReadOnly(Whitelist.Where(x => x.Code == "en" || File.Exists(CatalogPath(x.Code))).ToArray());
    }
    private string CatalogPath(string code) => Path.Combine(directory, code, "Snapmaker_Orca.mo");
    public void Select(string code)
    {
        if (!Languages.Any(x => x.Code == code)) throw new ArgumentException("Language is not deployed.", nameof(code));
        string path = CatalogPath(code);
        var selected = File.Exists(path) ? GettextCatalog.Read(File.ReadAllBytes(path)) : GettextCatalog.Empty;
        var extra = SupplementCatalog.Load(Path.Combine(directory, code, SupplementCatalog.DirectoryName));
        foreach (var warning in extra.Warnings)
            System.Diagnostics.Trace.TraceError("UI text supplement (" + code + ") problem, affected texts show in English: " + warning);
        catalog = selected; supplements = extra; Language = code;
    }
    public string ResolveLanguage(CultureInfo culture)
    {
        string name = culture.Name.Replace('-', '_');
        if (Languages.Any(x => x.Code == name)) return name;
        string language = culture.TwoLetterISOLanguageName;
        string candidate = language == "zh" ? (name.Contains("Hant", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("_TW", StringComparison.OrdinalIgnoreCase) || name.EndsWith("_HK", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("_MO", StringComparison.OrdinalIgnoreCase) ? "zh_TW" : "zh_CN") : language;
        return Languages.Any(x => x.Code == candidate) ? candidate : "en";
    }
    public string Get(string source, string? context = null) =>
        catalog.TryGet(source, context, out var value) ? value : supplements.TryGet(source, context, out var extra) ? extra : source;
    public string GetPlural(string singular, string plural, long count, string? context = null) => catalog.GetPlural(singular, plural, count, context);
}
