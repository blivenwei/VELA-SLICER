using Avalonia;
using Avalonia.Media;

namespace Vela.Desktop;

/// <summary>
/// Symbols the app font (HarmonyOS Sans SC) lacks come from Segoe UI Symbol. Without a configured fallback Avalonia asks the system for a
/// font on every text layout holding such a symbol and keeps each answer alive (about 15,000 font objects after 1,000 model cards);
/// a configured fallback is looked up once. Only the symbol blocks, so other scripts keep their own font.
/// </summary>
public static class SymbolFontFallback
{
    internal static readonly UnicodeRange Symbols = UnicodeRange.Parse("U+2000-2BFF");

    public static AppBuilder WithSymbolFontFallback(this AppBuilder builder) => builder.With(new FontManagerOptions
    {
        FontFallbacks = [new FontFallback { FontFamily = new FontFamily("Segoe UI Symbol"), UnicodeRange = Symbols }],
    });
}
