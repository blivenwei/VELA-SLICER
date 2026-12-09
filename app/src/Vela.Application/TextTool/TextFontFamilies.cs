using System.Globalization;
using System.Text;
namespace Vela.Application.TextTool;

/// <summary>One row of the text tool's font list: a font family as Windows GDI names it (name ID 1, which keeps non-regular
/// weights such as "Microsoft YaHei Light" as families of their own, while bold and italic are styles of the family), with its
/// family names in every language the font carries and the face used for it (the regular face).</summary>
public sealed record TextFontFamily(string EnglishName, IReadOnlyDictionary<int, string> Names, string Path, int Index, string? TypographicFamily, int Weight, bool Italic)
{
    /// <summary>The family name in <paramref name="language"/> (the app's UI language, e.g. "zh_CN"): the name of that Windows
    /// language id, else of the same primary language, else English.</summary>
    public string DisplayName(string? language)
    {
        if (TextFontFamilies.LanguageId(language) is { } lcid)
        {
            if (Names.TryGetValue(lcid, out var exact)) return exact;
            // zh_CN shows the PRC name before Singapore's; zh_TW the Taiwan name before Hong Kong's and Macao's
            foreach (var (id, name) in Names.OrderBy(n => n.Key))
                if ((id & 0x3FF) == (lcid & 0x3FF) && TextFontFamilies.SameScript(id, lcid)) return name;
        }
        return EnglishName;
    }

    /// <summary>Any of the family's names is <paramref name="name"/> (a name stored in a 3MF by any language of Windows).</summary>
    public bool HasName(string name) =>
        EnglishName.Equals(name, StringComparison.OrdinalIgnoreCase) || Names.Values.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// The text tool's font list after Bambu Studio 2.9.2.62 (D-TXT-002 §3.1): GLGizmoText.cpp init_face_names (4272–4391) lists the
/// font families wxFontEnumerator gives (GDI face names), sorted, without vertical "@" faces, without Symbol / Wingdings /
/// Wingdings 2 / Wingdings 3 / Webdings (its delete_bad_font_list) and without faces that cannot be loaded; draw_font_list
/// (3242–3381) shows one row per family; bbl_combo_with_filter (ImGuiWrapper.cpp 690–800) filters by a case-insensitive part of the
/// name, the rows sorted by where the part is found. Here the families are read from the font files' own name tables; the shown
/// name follows the app's UI language rather than Windows' (owner 12-08, known difference K18).
/// </summary>
public static class TextFontFamilies
{
    /// <summary>Bambu's delete_bad_font_list on Windows (GLGizmoText.cpp 4278–4281).</summary>
    public static readonly string[] Excluded = ["Symbol", "Wingdings", "Wingdings 2", "Wingdings 3", "Webdings"];

    /// <summary>The families of the given font files (path → faces), one row each; the face of a family is its regular one
    /// (Bambu selects a family by wxFont face name at normal weight, GLGizmoText.cpp select_facename 612–631).</summary>
    public static IReadOnlyList<TextFontFamily> Build(IEnumerable<TextFontFamily> faces)
    {
        var families = new List<TextFontFamily>();
        foreach (var group in faces.Where(f => f.EnglishName.Length > 0 && f.EnglishName[0] != '@'
                     && !Excluded.Contains(f.EnglishName, StringComparer.OrdinalIgnoreCase))
                     .GroupBy(f => f.EnglishName, StringComparer.OrdinalIgnoreCase))
        {
            var best = group.OrderBy(f => f.Italic ? 1 : 0).ThenBy(f => Math.Abs(f.Weight - 400)).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ThenBy(f => f.Index).First();
            // every language name any face of the family carries
            var names = new Dictionary<int, string>();
            foreach (var f in group) foreach (var (id, name) in f.Names) names.TryAdd(id, name);
            families.Add(best with { Names = names });
        }
        return families;
    }

    /// <summary>Every face of the given font files (unreadable files and symbol faces left out).</summary>
    public static IReadOnlyList<TextFontFamily> ReadAll(IEnumerable<string> files)
    {
        var faces = new List<TextFontFamily>();
        foreach (var path in files)
            if (Read(path) is { } read) faces.AddRange(read);
        return faces;
    }

    /// <summary>The rows in the order of <paramref name="language"/>'s names (Bambu sorts the face names, std::sort on wxString).</summary>
    public static IReadOnlyList<TextFontFamily> Sorted(IReadOnlyList<TextFontFamily> families, string? language) =>
        families.OrderBy(f => f.DisplayName(language), StringComparer.Ordinal).ToArray();

    /// <summary>bbl_combo_with_filter: rows whose shown name (or English name, K18) contains <paramref name="pattern"/> ignoring case,
    /// sorted by where it is found, the list order kept for equal places.</summary>
    public static IReadOnlyList<TextFontFamily> Filter(IReadOnlyList<TextFontFamily> rows, string? pattern, string? language)
    {
        if (string.IsNullOrEmpty(pattern)) return rows;
        var found = new List<(TextFontFamily Row, int At, int Order)>();
        for (var i = 0; i < rows.Count; i++)
        {
            var at = rows[i].DisplayName(language).IndexOf(pattern, StringComparison.CurrentCultureIgnoreCase);
            if (at < 0) at = rows[i].EnglishName.IndexOf(pattern, StringComparison.CurrentCultureIgnoreCase);
            if (at >= 0) found.Add((rows[i], at, i));
        }
        return found.OrderBy(x => x.At).ThenBy(x => x.Order).Select(x => x.Row).ToArray();
    }

    /// <summary>The family a stored font name (3MF font_name, any language) belongs to; null when none is installed.</summary>
    public static TextFontFamily? Find(IReadOnlyList<TextFontFamily> families, string? name) =>
        string.IsNullOrWhiteSpace(name) ? null : families.FirstOrDefault(f => f.HasName(name));

    /// <summary>The family of a font file face.</summary>
    public static TextFontFamily? OfFace(IReadOnlyList<TextFontFamily> families, IReadOnlyList<TextFontFamily> faces, string? path, int index)
    {
        if (path is null) return null;
        var face = faces.FirstOrDefault(f => f.Path.Equals(path, StringComparison.OrdinalIgnoreCase) && f.Index == index);
        return face is null ? families.FirstOrDefault(f => f.Path.Equals(path, StringComparison.OrdinalIgnoreCase) && f.Index == index)
            : families.FirstOrDefault(f => f.EnglishName.Equals(face.EnglishName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Windows language id of an app language ("zh_CN" → 0x0804); null when unknown.</summary>
    public static int? LanguageId(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return null;
        try { var id = CultureInfo.GetCultureInfo(language.Replace('_', '-')).LCID; return id is 0x1000 or 0x7F ? null : id; }
        catch (CultureNotFoundException) { return null; }
    }

    // Chinese: the PRC / Singapore names are simplified, Taiwan / Hong Kong / Macao traditional.
    internal static bool SameScript(int a, int b)
    {
        static bool Simplified(int id) => id is 0x0804 or 0x1004;
        return (a & 0x3FF) != 0x04 || Simplified(a) == Simplified(b);
    }

    // ---- font files ----

    /// <summary>The faces of a .ttf / .otf / .ttc as rows (one per face); null when the file cannot be read. Faces without a cmap
    /// subtable the text engine reads (symbol fonts) are left out, as Bambu leaves out fonts it cannot load.</summary>
    public static IReadOnlyList<TextFontFamily>? Read(string path)
    {
        try
        {
            using var s = File.OpenRead(path);
            var tag = U32(s, 0);
            var offsets = new List<long>();
            if (tag == 0x74746366)
            {
                var count = U32(s, 8);
                if (count == 0 || count > 1000) return null;
                for (var i = 0; i < count; i++) offsets.Add(U32(s, 12 + 4L * i));
            }
            else if (tag is 0x00010000 or 0x4F54544F or 0x74727565) offsets.Add(0);
            else return null;
            var result = new List<TextFontFamily>();
            for (var i = 0; i < offsets.Count; i++)
                if (Face(s, path, i, offsets[i]) is { } face) result.Add(face);
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException) { return null; }
    }

    private static TextFontFamily? Face(Stream s, string path, int index, long offset)
    {
        var tables = U16(s, offset + 4);
        long name = 0, cmap = 0, os2 = 0;
        for (var t = 0; t < tables; t++)
        {
            var record = offset + 12 + 16L * t;
            var tag = U32(s, record);
            if (tag == 0x6E616D65) name = U32(s, record + 8);        // 'name'
            else if (tag == 0x636D6170) cmap = U32(s, record + 8);   // 'cmap'
            else if (tag == 0x4F532F32) os2 = U32(s, record + 8);    // 'OS/2'
        }
        if (name == 0 || cmap == 0 || !HasTextCmap(s, cmap)) return null;
        var family = Names(s, name, 1);
        var english = family.TryGetValue(0x409, out var en) ? en : family.Count > 0 ? family.OrderBy(f => f.Key).First().Value : null;
        if (english is null) return null;
        var typographic = Names(s, name, 16).TryGetValue(0x409, out var typo) ? typo : null;
        int weight = 400; var italic = false;
        if (os2 != 0)
        {
            weight = U16(s, os2 + 4);
            italic = (U16(s, os2 + 62) & 1) != 0;
        }
        return new(english, family, path, index, typographic, weight, italic);
    }

    private static bool HasTextCmap(Stream s, long cmap)
    {
        var count = U16(s, cmap + 2);
        for (var i = 0; i < count; i++)
        {
            int platform = U16(s, cmap + 4 + 8L * i), encoding = U16(s, cmap + 6 + 8L * i);
            if (platform == 0 || platform == 3 && encoding is 1 or 10) return true;
        }
        return false;
    }

    /// <summary>Windows Unicode names (platform 3, encoding 1 / 10) of name id <paramref name="id"/> by language id.</summary>
    private static Dictionary<int, string> Names(Stream s, long table, int id)
    {
        int count = U16(s, table + 2), strings = U16(s, table + 4);
        var result = new Dictionary<int, string>();
        for (var i = 0; i < count; i++)
        {
            var r = table + 6 + 12L * i;
            int platform = U16(s, r), encoding = U16(s, r + 2), language = U16(s, r + 4), nameId = U16(s, r + 6), length = U16(s, r + 8), off = U16(s, r + 10);
            if (nameId != id || length == 0 || platform != 3 || encoding is not (1 or 10)) continue;
            var text = Encoding.BigEndianUnicode.GetString(Bytes(s, table + strings + off, length)).Replace("\0", "", StringComparison.Ordinal).Trim();
            if (text.Length > 0) result.TryAdd(language, text);
        }
        return result;
    }

    private static byte[] Bytes(Stream s, long offset, int length)
    {
        var buffer = new byte[length];
        s.Position = offset;
        s.ReadExactly(buffer);
        return buffer;
    }

    private static int U16(Stream s, long offset) { var b = Bytes(s, offset, 2); return b[0] << 8 | b[1]; }
    private static uint U32(Stream s, long offset) { var b = Bytes(s, offset, 4); return (uint)(b[0] << 24 | b[1] << 16 | b[2] << 8 | b[3]); }
}
