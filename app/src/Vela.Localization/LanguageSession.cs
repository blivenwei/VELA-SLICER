using System.Globalization;
namespace Vela.Localization;

public sealed class LanguageSession : IEngineTextCatalog
{
    private readonly LocalizationService service;
    private readonly LanguagePreferenceStore store;
    public event Action? Changed;
    public string Language => service.Language;
    public IReadOnlyList<SupportedLanguage> Languages => service.Languages;
    public LanguageSession(string catalogs, LanguagePreferenceStore store, CultureInfo systemCulture)
    {
        this.store = store;
        service = new(catalogs);
        var saved = store.Load();
        service.Select(saved is not null && Languages.Any(x => x.Code == saved) ? saved : service.ResolveLanguage(systemCulture));
    }
    public SupplementCatalog Supplements => service.Supplements;
    public string Get(string source, string? context = null) => service.Get(source, context);
    public string GetPlural(string singular, string plural, long count, string? context = null) => service.GetPlural(singular, plural, count, context);
    public void Change(string code)
    {
        if (Language == code) return;
        string previous = Language;
        service.Select(code);
        try { store.Save(code); }
        catch { service.Select(previous); throw; }
        Changed?.Invoke();
    }
}
