using System.Text;
namespace Vela.Application.Decals;

/// <summary>One font of a font file: its index in the collection (0 for a single font), its full name from the font's own
/// name table (null when it has none) and whether the text engine can map text to it at all.</summary>
public sealed record DecalFontFace(int Index, string? Name, bool Symbol);

/// <summary>Reads the faces of a .ttf / .otf / .ttc for the font list: a collection is listed per font under the name in that
/// font's own name table (the registry joins them in another order). A symbol font (no cmap subtable the text engine reads:
/// Unicode platform 0, Windows 3/1 or 3/10) cannot carry text. Only headers, the name table and the cmap directory are read.</summary>
public static class DecalFontFaces
{
    /// <summary>The faces of <paramref name="path"/>; null when it cannot be read or is not a TrueType / OpenType file.</summary>
    public static IReadOnlyList<DecalFontFace>? Read(string path)
    {
        try { using var stream = File.OpenRead(path); return Read(stream); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public static IReadOnlyList<DecalFontFace>? Read(Stream stream)
    {
        try
        {
            var tag = U32(stream, 0);
            if (tag == 0x74746366)   // 'ttcf'
            {
                var count = U32(stream, 8);
                if (count == 0 || count > 1000) return null;
                var faces = new List<DecalFontFace>((int)count);
                for (var i = 0; i < count; i++) faces.Add(Face(stream, i, U32(stream, 12 + 4L * i)));
                return faces;
            }
            return tag is 0x00010000 or 0x4F54544F or 0x74727565 ? [Face(stream, 0, 0)] : null;   // TrueType, 'OTTO', 'true'
        }
        catch (EndOfStreamException) { return null; }
    }

    private static DecalFontFace Face(Stream s, int index, long offset)
    {
        var tables = U16(s, offset + 4);
        long name = 0, cmap = 0;
        for (var t = 0; t < tables; t++)
        {
            var record = offset + 12 + 16L * t;
            var tag = U32(s, record);
            if (tag == 0x6E616D65) name = U32(s, record + 8);        // 'name'
            else if (tag == 0x636D6170) cmap = U32(s, record + 8);   // 'cmap'
        }
        return new(index, name == 0 ? null : FullName(s, name), cmap == 0 || !HasTextCmap(s, cmap));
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

    /// <summary>Name ID 4 (full name): Windows English (3/1/0x409) first, then any Windows Unicode or symbol entry, then Mac
    /// Roman English; null when none.</summary>
    private static string? FullName(Stream s, long table)
    {
        int count = U16(s, table + 2), strings = U16(s, table + 4);
        (int Rank, int Platform, long Offset, int Length)? best = null;
        for (var i = 0; i < count; i++)
        {
            var r = table + 6 + 12L * i;
            int platform = U16(s, r), encoding = U16(s, r + 2), language = U16(s, r + 4), id = U16(s, r + 6), length = U16(s, r + 8), off = U16(s, r + 10);
            if (id != 4 || length == 0) continue;
            var rank = platform == 3 && encoding is 1 or 0 ? (language == 0x409 ? 0 : 1) : platform == 1 && encoding == 0 && language == 0 ? 2 : -1;
            if (rank >= 0 && (best is null || rank < best.Value.Rank)) best = (rank, platform, table + strings + off, length);
        }
        if (best is not { } b) return null;
        var bytes = Bytes(s, b.Offset, b.Length);
        var text = b.Platform == 3 ? Encoding.BigEndianUnicode.GetString(bytes) : Encoding.Latin1.GetString(bytes);
        text = text.Replace("\0", "", StringComparison.Ordinal).Trim();
        return text.Length > 0 ? text : null;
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
