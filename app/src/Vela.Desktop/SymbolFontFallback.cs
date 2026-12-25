using System.Globalization;
using Avalonia;
using Avalonia.Media;
using SkiaSharp;

namespace Vela.Desktop;

/// <summary>
/// The app font's fallbacks. The app font is Segoe UI (Latin, digits; Windows system font, named, not bundled,
/// <see cref="ShellStyles.SourceFont"/>). Chinese, Japanese, Korean and Thai text and the symbols Segoe UI lacks are drawn in the
/// families the system itself gives for them (a zh-CN Windows: Microsoft YaHei UI, zh-TW: Microsoft JhengHei UI, ja: Yu Gothic UI),
/// as the running app always drew them. The families are asked from the system once at start and written down as configured
/// fallbacks, because Avalonia must not be left to find them:
/// <para>Avalonia 11.3.9 asked the system on every text layout holding such a character and kept each answer alive (the owner's app
/// grew to 12 GB in 9 hours on the device page, 12-23). Since 11.3.10 it searches the families it has already loaded first, in the
/// order of its cache, so a family loaded by name (SimHei chosen in the text tool) takes over the UI's Chinese text until the app
/// is restarted (seen on a test build, 12-23). A configured fallback is asked before both, in the order given here.</para>
/// A character none of these families has goes on to Avalonia's own search, as before.
/// </summary>
public static class SymbolFontFallback
{
    /// <summary>CJK radicals and punctuation, kana, bopomofo, enclosed / compatibility CJK, the ideograph blocks (also extension B and
    /// later), compatibility ideographs, vertical forms, CJK compatibility forms and full-width forms (，：（） ...).</summary>
    internal static readonly UnicodeRange Cjk = UnicodeRange.Parse(
        "U+2E80-2FFF, U+3000-312F, U+3190-33FF, U+3400-4DBF, U+4E00-9FFF, U+F900-FAFF, U+FE10-FE1F, U+FE30-FE4F, U+FF00-FFEF, U+20000-3FFFF");

    /// <summary>The bundled font. Used only when the system gives no usable family for Chinese text (<see cref="SystemFallbacks"/>).
    /// It can only be a configured fallback: in a family list ("Segoe UI, avares://…#Noto Sans SC") Avalonia splits the source at
    /// '#' and drops the bundled family.</summary>
    internal static readonly FontFamily CjkFont = new("avares://Vela.Desktop/Assets/Fonts#Noto Sans SC");

    /// <summary>The blocks asked from the system, each with the characters asked for it. A block gets one fallback per family found,
    /// in the order found. The first character is one every font of the script has; a later one is a character the first family
    /// lacks on some systems (the Japanese and the Korean font the system gives for 中 have no 设; the Korean font has no 々, ー or ｱ;
    /// the emoji font has no 🞄), so the family the system takes next comes next. An earlier block wins where blocks overlap.</summary>
    private static readonly (UnicodeRange Range, string Asked)[] Blocks =
    [
        (UnicodeRange.Parse("U+3000-303F, U+FE10-FE1F, U+FE30-FE4F"), "。々"),   // CJK punctuation
        (UnicodeRange.Parse("U+3040-30FF, U+31F0-31FF"), "あー"),   // kana
        (UnicodeRange.Parse("U+FF00-FFEF"), "，ｱ"),   // full-width and half-width forms
        (Cjk, "中设"),   // ideographs and the rest
        (UnicodeRange.Parse("U+1100-11FF, U+3130-318F, U+A960-A97F, U+AC00-D7FF"), "가"),   // Hangul
        (UnicodeRange.Parse("U+0E00-0E7F"), "ก"),   // Thai
        (UnicodeRange.Parse("U+1F000-1FAFF"), "😀🞄"),   // emoji and pictographs
    ];

    /// <summary>Symbols are asked one by one: the system picks a symbol's family per character, not per block (on a zh-CN Windows
    /// ⋯ comes from Segoe UI Symbol, ✓ and ❤ from Segoe UI Emoji, ★ and ℃ from Microsoft YaHei UI, ∅ from Yu Gothic UI). Asked are
    /// every character of <see cref="SymbolBlocks"/> and, listed here, the symbols outside those blocks that the UI's own texts
    /// (code and catalogues) have and Segoe UI lacks. Any other symbol is drawn by Avalonia's own search; SystemFontFallbackTests
    /// names a character of the UI's texts that is missing here.</summary>
    internal const string Symbols = "※↗↻∅⋯①②▸▾◢";

    /// <summary>Letterlike symbols (℃ ℹ), miscellaneous technical (⌃ ⌄ ⌚ ⏰), miscellaneous symbols and dingbats (⚠ ✓ ✕ ★ ❤).
    /// They hold every character below the emoji block for which Windows 10 gives its emoji font (211 characters, measured 12-23
    /// with the system languages zh-CN, zh-TW, ja-JP, ko-KR, th-TH and en-US).</summary>
    private static readonly (int First, int Last)[] SymbolBlocks = [(0x2100, 0x214F), (0x2300, 0x23FF), (0x2600, 0x27BF)];

    public static AppBuilder WithSymbolFontFallback(this AppBuilder builder)
    {
        var fallbacks = SystemFallbacks(CultureInfo.CurrentUICulture);
        return builder.With(new FontManagerOptions { FontFallbacks = fallbacks }).AfterSetup(_ => LoadFaces(FontManager.Current, fallbacks));
    }

    /// <summary>The fallbacks of a system with this UI language: per block and per symbol the family the system gives, by name.
    /// The bundled Noto Sans SC comes last, and only when the system has no usable family for Chinese text.</summary>
    internal static IReadOnlyList<FontFallback> SystemFallbacks(CultureInfo culture)
    {
        var fonts = SKFontManager.Default;
        string[] language = [culture.Name];
        var appFont = PlatformUi.AppFont().Name;
        var named = new Dictionary<string, SKTypeface?>();   // a family loaded by its name; null when its name does not find it
        // The family the system gives for a character, asked as Avalonia's Skia backend asks for a character the text's font lacks
        // (FontManagerImpl.TryMatchCharacter: no family, the UI language). Null when the system gives none, gives the app font
        // itself (one weight of it has the character: no fallback needed), or gives a family that cannot be loaded by its name with
        // the character in it (macOS gives families whose names start with a dot; no name finds them).
        string? Family(int character)
        {
            using var match = fonts.MatchCharacter(null, SKFontStyle.Normal, language, character);
            if (match is null || match.FamilyName == appFont) return null;
            if (!named.TryGetValue(match.FamilyName, out var face))
            {
                face = fonts.MatchFamily(match.FamilyName, SKFontStyle.Normal);
                if (face is not null && face.FamilyName != match.FamilyName) { face.Dispose(); face = null; }
                named[match.FamilyName] = face;
            }
            return face is not null && face.ContainsGlyph(character) ? match.FamilyName : null;
        }
        var fallbacks = new List<FontFallback>();
        foreach (var (range, asked) in Blocks)
            foreach (var family in asked.EnumerateRunes().Select(rune => Family(rune.Value)).OfType<string>().Distinct())
                fallbacks.Add(new FontFallback { FontFamily = new FontFamily(family), UnicodeRange = range });
        var oneByOne = Symbols.EnumerateRunes().Select(rune => rune.Value)
            .Concat(SymbolBlocks.SelectMany(block => Enumerable.Range(block.First, block.Last - block.First + 1)));
        foreach (var symbols in oneByOne.Select(character => (Family: Family(character), Character: character))
                     .Where(symbol => symbol.Family is not null).GroupBy(symbol => symbol.Family!, symbol => symbol.Character))
            fallbacks.Add(new FontFallback { FontFamily = new FontFamily(symbols.Key),
                UnicodeRange = new UnicodeRange(symbols.Select(character => new UnicodeRangeSegment(character, character)).ToArray()) });
        if (Family('中') is null) fallbacks.Add(new FontFallback { FontFamily = CjkFont, UnicodeRange = Cjk });
        foreach (var face in named.Values) face?.Dispose();
        return fallbacks;
    }

    /// <summary>The face the interface draws a character in, for text drawn without Avalonia (the names on the plates): the app font's when it has
    /// the character, else the one of the family the font manager answers for it, by the fallbacks above or by its own search. Null when no font has
    /// the character. The family is asked for in regular (see <see cref="LoadFaces"/>). The face belongs to the font manager; it is not to be
    /// disposed.</summary>
    internal static SKTypeface? FaceFor(int character, bool bold)
    {
        SKTypeface? Face(string family) => (bold ? new[] { SKFontStyle.Bold, SKFontStyle.Normal } : [SKFontStyle.Normal])
            .Select(style => SKFontManager.Default.MatchFamily(family, style)).FirstOrDefault(face => face is not null && face.ContainsGlyph(character));
        return Face(ShellStyles.SourceFont.Name)
            ?? (FontManager.Current.TryMatchCharacter(character, FontStyle.Normal, FontWeight.Normal, FontStretch.Normal, ShellStyles.SourceFont,
                CultureInfo.CurrentUICulture, out var found) ? Face(found.FontFamily.Name) : null);
    }

    /// <summary>Loads the faces of every configured system family in the order medium, regular, before any text asks for one.
    /// Avalonia (11.3.10 and later) stores the first face a family gives under that face's own weight and answers a weight it has no
    /// face for with the nearest one it has stored. Two things follow. A family without a bold face (Segoe UI Symbol, Segoe UI
    /// Emoji) answers a bold request with the system's emboldened regular face, whose own weight is still regular: asked in bold
    /// first, that face would become the family's regular one and every regular symbol after it would be drawn bold. And medium asked
    /// while a regular face is stored gets the regular face, where the system draws medium in the semibold face of a family that has
    /// one (Yu Gothic UI); asked first, it gets the system's face.</summary>
    internal static void LoadFaces(FontManager fonts, IReadOnlyList<FontFallback> fallbacks)
    {
        foreach (var family in fallbacks.Select(fallback => fallback.FontFamily).Where(family => family != CjkFont).DistinctBy(family => family.Name))
            foreach (var weight in new[] { FontWeight.Medium, FontWeight.Normal })
                fonts.TryGetGlyphTypeface(new Typeface(family, FontStyle.Normal, weight), out _);
    }
}
