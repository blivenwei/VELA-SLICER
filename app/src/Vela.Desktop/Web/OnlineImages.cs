using Avalonia.Media.Imaging;

namespace Vela.Desktop.Web;

/// <summary>
/// Remote images for the model library, decoded to the shown width and kept in memory: the least recently used go first once
/// the decoded pictures pass <see cref="BudgetBytes"/> or <see cref="Limit"/> entries. One instance per source, shared by every
/// library source of a plugin. A picture dropped here stays alive while a card still shows it. Animated pictures (owner 12-17) keep
/// their file in <see cref="AnimatedFiles"/> too, for playing while the pointer is on the card.
/// </summary>
internal sealed class OnlineImages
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
    private readonly Func<string, int, Task<Bitmap?>> load;
    private readonly Func<string, Task<byte[]?>> fetch;
    private long bytes;

    internal OnlineImages(HttpClient http)
    {
        load = (url, width) => LoadAsync(http, url, width, Animations);
        fetch = url => FetchAsync(http, url);
    }

    internal OnlineImages(Func<string, int, Task<Bitmap?>> load, Func<string, Task<byte[]?>>? fetch = null)
    {
        this.load = load;
        this.fetch = fetch ?? (_ => Task.FromResult<byte[]?>(null));
    }

    internal AnimatedFiles Animations { get; } = new();

    /// <summary>The file of an animated picture (kept from its load, else fetched again); null for a still picture or a failure.</summary>
    public Task<byte[]?> AnimationAsync(string url) => string.IsNullOrEmpty(url) ? Task.FromResult<byte[]?>(null) : Animations.GetAsync(url, fetch);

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

    private static async Task<Bitmap?> LoadAsync(HttpClient http, string url, int width, AnimatedFiles animations)
    {
        try
        {
            var data = await http.GetByteArrayAsync(url).ConfigureAwait(false);
            animations.Note(url, data);
            using var stream = new MemoryStream(data);
            return Bitmap.DecodeToWidth(stream, width, BitmapInterpolationMode.MediumQuality);
        }
        // Skia throws NullReferenceException for a format it cannot decode (avif, ...): a placeholder too, not an unobserved task error.
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or ArgumentException or IOException or NullReferenceException)
        {
            return null;
        }
    }

    private static async Task<byte[]?> FetchAsync(HttpClient http, string url)
    {
        try { return await http.GetByteArrayAsync(url).ConfigureAwait(false); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or ArgumentException or IOException) { return null; }
    }
}

/// <summary>
/// Which loaded pictures move (by their file, not the address's extension) and the files of the animated ones, least recently
/// used first out past <see cref="BudgetBytes"/>; a file dropped here is fetched again when asked. Thread-safe: loads note from
/// worker threads.
/// </summary>
internal sealed class AnimatedFiles
{
    /// <summary>Animated files kept: covers of 1 to 20 MB were seen (2026-12-17).</summary>
    internal const long BudgetBytes = 64L * 1024 * 1024;
    /// <summary>Verdicts remembered; past this they are forgotten and asked again.</summary>
    internal const int MostVerdicts = 4096;

    private readonly object gate = new();
    private readonly Dictionary<string, bool> verdicts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LinkedListNode<(string Url, byte[] Data)>> files = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Url, byte[] Data)> recent = new();
    private long bytes;

    internal long Bytes { get { lock (gate) return bytes; } }
    internal int Count { get { lock (gate) return files.Count; } }

    internal bool? Known(string url) { lock (gate) return verdicts.TryGetValue(url, out var animated) ? animated : null; }

    /// <summary>A file just loaded: counts its frames (not on the UI thread) and keeps it when it moves.</summary>
    internal bool Note(string url, byte[] data)
    {
        bool animated;
        try { animated = AnimatedImageFormat.IsAnimated(data); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NullReferenceException) { animated = false; }
        lock (gate)
        {
            if (verdicts.Count >= MostVerdicts) verdicts.Clear();
            verdicts[url] = animated;
            if (animated) Keep(url, data);
        }
        return animated;
    }

    internal async Task<byte[]?> GetAsync(string url, Func<string, Task<byte[]?>> fetch)
    {
        lock (gate)
        {
            if (verdicts.TryGetValue(url, out var animated) && !animated) return null;
            if (files.TryGetValue(url, out var hit))
            {
                recent.Remove(hit);
                recent.AddFirst(hit);
                return hit.Value.Data;
            }
        }
        var data = await fetch(url).ConfigureAwait(false);
        if (data is null) return null;
        return await Task.Run(() => Note(url, data)).ConfigureAwait(false) ? data : null;
    }

    private void Keep(string url, byte[] data)
    {
        if (files.Remove(url, out var old)) { recent.Remove(old); bytes -= old.Value.Data.Length; }
        if (data.Length > BudgetBytes) return;
        files[url] = recent.AddFirst((url, data));
        bytes += data.Length;
        while (bytes > BudgetBytes && recent.Last is { } last)
        {
            recent.RemoveLast();
            files.Remove(last.Value.Url);
            bytes -= last.Value.Data.Length;
        }
    }
}
