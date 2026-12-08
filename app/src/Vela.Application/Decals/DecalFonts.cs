using System.Security.Cryptography;
using Vela.Contracts;
namespace Vela.Application.Decals;

/// <summary>An installed font (display name, absolute file path, index in a .ttc collection; Symbol: no cmap subtable the
/// text engine reads, so text cannot be set in it).</summary>
public sealed record DecalFontChoice(string Name, string Path, int Collection = 0, bool Symbol = false) { public override string ToString() => Name; }

public enum DecalFontMatch { Found, Differs, Missing }

/// <summary>Font lookup of the text and shapes tool. Pure apart from reading the candidate file for its SHA-256.</summary>
public static class DecalFonts
{
    /// <summary>A read-back decal's font: by file name (case-insensitive), then checked by SHA-256.</summary>
    public static (DecalFontMatch Match, DecalFontChoice? Font) ForDecal(string? fontFile, string? fontSha256, IReadOnlyList<DecalFontChoice> fonts, Func<string, string?>? sha = null)
    {
        if (string.IsNullOrEmpty(fontFile)) return (DecalFontMatch.Missing, null);
        var named = fonts.FirstOrDefault(f => string.Equals(System.IO.Path.GetFileName(f.Path), fontFile, StringComparison.OrdinalIgnoreCase));
        if (named is null) return (DecalFontMatch.Missing, null);
        var digest = (sha ?? Sha256)(named.Path);
        return string.Equals(digest, fontSha256, StringComparison.OrdinalIgnoreCase) ? (DecalFontMatch.Found, named) : (DecalFontMatch.Differs, named);
    }

    /// <summary>The list entries of one font file: a collection one per font, named from that font's own
    /// name table (the registry name with the index when it has none); a single font keeps the registry name. Unreadable
    /// faces (null): one plain entry.</summary>
    public static IEnumerable<DecalFontChoice> Choices(string registryName, string path, IReadOnlyList<DecalFontFace>? faces)
    {
        if (faces is not { Count: > 0 }) return [new(registryName, path)];
        var collection = System.IO.Path.GetExtension(path).Equals(".ttc", StringComparison.OrdinalIgnoreCase);
        if (!collection) return [new(registryName, path, 0, faces[0].Symbol)];
        return faces.Select(f => new DecalFontChoice(f.Name ?? registryName + " #" + f.Index, path, f.Index, f.Symbol));
    }

    /// <summary>The list order: text fonts by name, symbol fonts after them.</summary>
    public static IReadOnlyList<DecalFontChoice> Ordered(IEnumerable<DecalFontChoice> fonts) =>
        fonts.OrderBy(f => f.Symbol).ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(f => f.Collection).ToArray();

    /// <summary>The list entry of a font path and collection index (a loaded decal's fontFile + collection): the exact face,
    /// else the file's first entry; null when the file is not listed.</summary>
    public static DecalFontChoice? Choice(IReadOnlyList<DecalFontChoice> fonts, string? path, int collection)
    {
        if (path is null) return null;
        return fonts.FirstOrDefault(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase) && f.Collection == collection)
            ?? fonts.Where(f => string.Equals(f.Path, path, StringComparison.OrdinalIgnoreCase)).OrderBy(f => f.Collection).FirstOrDefault();
    }

    /// <summary>One entry per font file (the manual font choice of an old text part's conversion): the engine converts with
    /// the collection index stored in the part, so only the file is chosen; a collection is named after all its fonts.</summary>
    public static IReadOnlyList<DecalFontChoice> PerFile(IReadOnlyList<DecalFontChoice> fonts) =>
        fonts.GroupBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Count() == 1 ? g.First() with { Collection = 0 }
                : new DecalFontChoice(string.Join(" / ", g.OrderBy(f => f.Collection).Select(f => f.Name)), g.First().Path, 0, g.All(f => f.Symbol)))
            .ToArray();

    public static string? Sha256(string path)
    {
        try { using var stream = File.OpenRead(path); return Convert.ToHexStringLower(SHA256.HashData(stream)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>An old text part's font: file_name → the descriptor if it is an existing absolute path, else its
    /// file name in the list; wxFontDescriptor_* → display name by face_name, then family (case-insensitive), preferring the
    /// entry whose name carries the Bold / Italic suffix the style / weight ask for. Null when not found.</summary>
    public static DecalFontChoice? ForTextPart(DecalFontDescriptor font, IReadOnlyList<DecalFontChoice> fonts, Func<string, bool>? exists = null)
    {
        exists ??= File.Exists;
        if (font.Type == "file_name")
        {
            if (font.Descriptor is { Length: > 0 } d)
            {
                if (System.IO.Path.IsPathFullyQualified(d) && exists(d)) return new(System.IO.Path.GetFileNameWithoutExtension(d), d);
                var file = System.IO.Path.GetFileName(d);
                return fonts.Where(f => string.Equals(System.IO.Path.GetFileName(f.Path), file, StringComparison.OrdinalIgnoreCase)).OrderBy(f => f.Collection).FirstOrDefault();
            }
            return null;
        }
        var bold = font.Weight is { } w && (w.Contains("bold", StringComparison.OrdinalIgnoreCase) || int.TryParse(w, out var n) && n >= 600);
        var italic = font.Style is { } s && (s.Contains("italic", StringComparison.OrdinalIgnoreCase) || s.Contains("slant", StringComparison.OrdinalIgnoreCase));
        foreach (var name in new[] { font.FaceName, font.Family })
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            var matches = fonts.Where(f => f.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase)
                && (f.Name.Length == name.Length || f.Name[name.Length] == ' ')).ToArray();
            if (matches.Length == 0) continue;
            int Score(DecalFontChoice f)
            {
                var suffix = f.Name[name.Length..];
                var hasBold = suffix.Contains("Bold", StringComparison.OrdinalIgnoreCase);
                var hasItalic = suffix.Contains("Italic", StringComparison.OrdinalIgnoreCase) || suffix.Contains("Oblique", StringComparison.OrdinalIgnoreCase);
                return (hasBold == bold ? 2 : 0) + (hasItalic == italic ? 1 : 0) - (suffix.Trim().Length > 0 && !hasBold && !hasItalic ? 1 : 0);
            }
            return matches.OrderByDescending(Score).ThenBy(f => f.Name.Length).First();
        }
        return null;
    }

    public static string DisplayName(DecalFontDescriptor font) => font.FaceName ?? font.Family ?? (font.Descriptor is { } d ? System.IO.Path.GetFileName(d) : "?");
}
