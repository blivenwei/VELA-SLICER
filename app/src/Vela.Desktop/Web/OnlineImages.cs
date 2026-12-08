using Avalonia.Media.Imaging;

namespace Vela.Desktop.Web;

/// <summary>
/// Remote images for the model library, decoded to the shown width and kept in memory: the least recently used go first once
/// the decoded pictures pass <see cref="BudgetBytes"/> or <see cref="Limit"/> entries. One instance per source, shared by every
/// library source of a plugin. A picture dropped here stays alive while a card still shows it.
/// </summary>
internal sealed class OnlineImages(HttpClient http)
{
    internal const int Limit = 400;
    /// <summary>Decoded bytes kept (width × height × 4): a large cover is about 0.6 MB.</summary>
    internal const long BudgetBytes = 128L * 1024 * 1024;

    private sealed class Entry(string key, Task<Bitmap?> picture)
    {
        public string Key { get; } = key;
        public Task<Bitmap?> Picture { get; } = picture;
        public long Bytes { get; set; }
    }

    private readonly Dictionary<string, LinkedListNode<Entry>> cache = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> recent = new();
    private readonly Func<string, int, Task<Bitmap?>> load = (url, width) => LoadAsync(http, url, width);
    private long bytes;

    internal OnlineImages(Func<string, int, Task<Bitmap?>> load) : this(new HttpClient()) => this.load = load;

    internal long Bytes => bytes;
    internal int Count => cache.Count;

    public Task<Bitmap?> GetAsync(string url, int width)
    {
        if (string.IsNullOrEmpty(url)) return Task.FromResult<Bitmap?>(null);
        var key = width + "|" + url;
        if (cache.TryGetValue(key, out var hit))
        {
            recent.Remove(hit);
            recent.AddFirst(hit);
            return hit.Value.Picture;
        }
        var entry = new Entry(key, load(url, width));
        var node = recent.AddFirst(entry);
        cache[key] = node;
        _ = CountWhenDecoded(node);
        Trim();
        return entry.Picture;
    }

    private async Task CountWhenDecoded(LinkedListNode<Entry> node)
    {
        var picture = await node.Value.Picture; // resumes on the UI thread (no ConfigureAwait): the lists are not shared with others
        if (picture is null || node.List is null) return;
        node.Value.Bytes = (long)picture.PixelSize.Width * picture.PixelSize.Height * 4;
        bytes += node.Value.Bytes;
        Trim();
    }

    private void Trim()
    {
        while (recent.Count > 1 && (recent.Count > Limit || bytes > BudgetBytes))
        {
            var last = recent.Last!;
            recent.RemoveLast();
            cache.Remove(last.Value.Key);
            bytes -= last.Value.Bytes;
        }
    }

    private static async Task<Bitmap?> LoadAsync(HttpClient http, string url, int width)
    {
        try
        {
            var data = await http.GetByteArrayAsync(url).ConfigureAwait(false);
            using var stream = new MemoryStream(data);
            return Bitmap.DecodeToWidth(stream, width, BitmapInterpolationMode.MediumQuality);
        }
        // Skia throws NullReferenceException for a format it cannot decode (avif, ...): a placeholder too, not an unobserved task error.
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or ArgumentException or IOException or NullReferenceException)
        {
            return null;
        }
    }
}
