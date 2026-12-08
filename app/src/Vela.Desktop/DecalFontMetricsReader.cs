using System.Collections.Concurrent;
using Vela.Application.Decals;
using SkiaSharp;
namespace Vela.Desktop;

/// <summary>Reads a font file's unitsPerEm (head) and line height (hhea ascender - descender + lineGap, the engine's
/// Emboss.GetLineHeight source) with SkiaSharp. Null when the file cannot be opened or lacks the tables. Cached per file, collection
/// index and last-write time and length, so a font replaced in place is read again; a failed read is not cached.</summary>
internal static class DecalFontMetricsReader
{
    private const uint Hhea = 0x68686561;
    private static readonly ConcurrentDictionary<(string Path, int Collection, long Ticks, long Length), DecalFontMetrics> Cache = new();

    public static DecalFontMetrics? Read(string? path, int collection)
    {
        if (string.IsNullOrEmpty(path)) return null;
        FileInfo file;
        try
        {
            file = new FileInfo(path);
            if (!file.Exists) return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        var key = (path.ToUpperInvariant(), Math.Max(0, collection), file.LastWriteTimeUtc.Ticks, file.Length);
        if (Cache.TryGetValue(key, out var cached)) return cached;
        try
        {
            using var typeface = SKTypeface.FromFile(path, key.Item2);
            if (typeface is null || !typeface.TryGetTableData(Hhea, out var hhea) || hhea.Length < 10) return null;
            static short At(byte[] t, int offset) => (short)((t[offset] << 8) | t[offset + 1]);
            var metrics = new DecalFontMetrics(typeface.UnitsPerEm, At(hhea, 4) - At(hhea, 6) + At(hhea, 8));
            if (!metrics.Usable) return null;
            Cache[key] = metrics;
            return metrics;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            System.Diagnostics.Trace.WriteLine("Decal font metrics: " + ex.Message);
            return null;
        }
    }
}
