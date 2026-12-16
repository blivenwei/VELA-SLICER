using System.Globalization;
using Vela.Localization;
namespace Vela.Desktop;

internal static class LocalText
{
    private static LanguageSession? current;
    public static LanguageSession Current => current ?? throw new InvalidOperationException("Localization was not initialized.");
    public static void Initialize()
    {
        var directory = Vela.Application.DataRoot.Root;
        var store = new LanguagePreferenceStore(Path.Combine(directory, "preferences.json"));
        current = new(Vela.Contracts.PlatformFileNames.DataFolder(AppContext.BaseDirectory, "I18n"), store, CultureInfo.CurrentUICulture);
    }
    public static string Get(string source, string? context = null) => Current.Get(source, context);
    public static string GetPlural(string singular, string plural, long count, string? context = null) => Current.GetPlural(singular, plural, count, context);
}
