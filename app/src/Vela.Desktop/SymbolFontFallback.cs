using Avalonia;
using Avalonia.Media;

namespace Vela.Desktop;

/// <summary>
/// The app font's fallbacks (owner 12-08). The app font is Segoe UI (Latin, digits; Windows system font, named, not bundled,
/// <see cref="ShellStyles.SourceFont"/>); Chinese / Japanese text comes from the bundled Noto Sans SC (<see cref="Cjk"/>), and symbols
/// Segoe UI lacks from Segoe UI Symbol. A family list ("Segoe UI, avares://…#Noto Sans SC") cannot do this: Avalonia splits the
/// source at '#' and drops the bundled family, so Chinese came from Microsoft YaHei. Without a configured fallback Avalonia also asks
/// the system for a font on every text layout holding such a character and keeps each answer alive (about 15,000 font objects after
/// 1,000 model cards); a configured fallback is looked up once. Only these blocks, so other scripts (Thai, Korean, ...) keep the
/// system's font as before.
/// </summary>
public static class SymbolFontFallback
{
    internal static readonly UnicodeRange Symbols = UnicodeRange.Parse("U+2000-2BFF");

    /// <summary>CJK radicals and punctuation, kana, bopomofo, enclosed / compatibility CJK, the ideograph blocks (also extension B and
    /// later), compatibility ideographs, vertical forms, CJK compatibility forms and full-width forms (，：（） ...).</summary>
    internal static readonly UnicodeRange Cjk = UnicodeRange.Parse(
        "U+2E80-2FFF, U+3000-312F, U+3190-33FF, U+3400-4DBF, U+4E00-9FFF, U+F900-FAFF, U+FE10-FE1F, U+FE30-FE4F, U+FF00-FFEF, U+20000-3FFFF");

    internal static readonly FontFamily CjkFont = new("avares://Vela.Desktop/Assets/Fonts#Noto Sans SC");

    public static AppBuilder WithSymbolFontFallback(this AppBuilder builder) => builder.With(new FontManagerOptions
    {
        FontFallbacks =
        [
            new FontFallback { FontFamily = CjkFont, UnicodeRange = Cjk },
            new FontFallback { FontFamily = new FontFamily("Segoe UI Symbol"), UnicodeRange = Symbols },
        ],
    });
}
