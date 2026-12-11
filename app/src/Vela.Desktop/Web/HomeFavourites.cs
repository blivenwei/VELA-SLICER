using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Threading;
using SkiaSharp;
using Vela.Contracts;

namespace Vela.Desktop.Web;

/// <summary>One saved model (D-HOME-003 4.1): where it comes from (plugin and component of the home source, its name when saved), the
/// model id and web address, and the card as it was when saved; <see cref="Thumb"/> is the file name of the small cached cover.</summary>
internal sealed record HomeFavourite(string Plugin, string Component, string SourceName, string Id, string Url, string Title, string Cover,
    string Thumb, string Creator, long Downloads, long Likes, DateTimeOffset Saved)
{
    internal bool Is(string plugin, string component, string id) =>
        Plugin == plugin && Component == component && Id == id;

    /// <summary>What the source's on_favourite gets (and the cards of the favourites page show).</summary>
    internal JsonObject Item() => new()
    {
        ["id"] = Id, ["title"] = Title, ["creator"] = Creator, ["cover"] = Cover, ["url"] = Url, ["downloads"] = Downloads, ["likes"] = Likes,
    };
}

/// <summary>
/// The local favourites of the online model pages (D-HOME-003): one list for every source, newest first, kept in
/// &lt;data root&gt;\home-favourites\favourites.json with a small JPEG of each cover in thumbs\ (shown offline). At most
/// <see cref="Limit"/> models; adding beyond that is refused, nothing old is dropped. No account, no sync. UI thread only; the
/// file is written through a temporary file, an unreadable one is kept as favourites.json.bad.
/// </summary>
internal sealed class HomeFavourites
{
    internal const int Limit = 500;
    internal const int ThumbWidth = 240;
    internal const string FolderName = "home-favourites";
    private const string FileName = "favourites.json";
    private static readonly Dictionary<string, HomeFavourites> Stores = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<HomeFavourite> items = [];

    private HomeFavourites(string userData)
    {
        Folder = Path.Combine(userData, FolderName);
        Load();
    }

    /// <summary>The favourites of a data root (one instance per folder for the whole app).</summary>
    internal static HomeFavourites For(string userData)
    {
        var key = Path.GetFullPath(userData);
        lock (Stores)
        {
            if (!Stores.TryGetValue(key, out var store)) Stores[key] = store = new HomeFavourites(key);
            return store;
        }
    }

    /// <summary>Tests: the next <see cref="For"/> reads the folder again, as after a restart.</summary>
    internal static void Forget() { lock (Stores) Stores.Clear(); }

    internal string Folder { get; }
    internal string ThumbFolder => Path.Combine(Folder, "thumbs");
    internal IReadOnlyList<HomeFavourite> Items => items;
    internal int Count => items.Count;

    /// <summary>The list or a thumbnail changed (UI thread).</summary>
    internal event Action? Changed;

    internal bool Contains(string plugin, string component, string id) => items.Any(f => f.Is(plugin, component, id));

    internal HomeFavourite? Find(string plugin, string component, string id) => items.FirstOrDefault(f => f.Is(plugin, component, id));

    /// <summary>The cached cover of a favourite, or null when it has none (yet).</summary>
    internal string? ThumbPath(HomeFavourite favourite) =>
        favourite.Thumb.Length > 0 && File.Exists(Path.Combine(ThumbFolder, favourite.Thumb)) ? Path.Combine(ThumbFolder, favourite.Thumb) : null;

    /// <summary>Saves a model (first in the list). Busy when <see cref="Limit"/> models are saved already; a model saved before stays
    /// where it is.</summary>
    internal KernelResult Add(HomeFavourite favourite)
    {
        if (favourite.Id.Length == 0) return new(ErrorCode.InvalidArgument, "no model id");
        if (Contains(favourite.Plugin, favourite.Component, favourite.Id)) return new(ErrorCode.Success);
        if (items.Count >= Limit) return new(ErrorCode.Busy, "the favourites are full");
        items.Insert(0, favourite with { Thumb = "" });
        Save();
        Changed?.Invoke();
        return new(ErrorCode.Success);
    }

    internal bool Remove(string plugin, string component, string id)
    {
        var index = items.FindIndex(f => f.Is(plugin, component, id));
        if (index < 0) return false;
        var gone = items[index];
        items.RemoveAt(index);
        Save();
        if (gone.Thumb.Length > 0) TryDelete(Path.Combine(ThumbFolder, gone.Thumb));
        Changed?.Invoke();
        return true;
    }

    /// <summary>Downloads the cover with <paramref name="fetch"/> (the source's HTTP client), keeps it as a <see cref="ThumbWidth"/>
    /// pixel wide JPEG and records it with the favourite. A failure leaves the favourite without one (the page shows the cover online).</summary>
    internal async Task SaveThumbnailAsync(string plugin, string component, string id, string cover, Func<string, Task<byte[]>> fetch)
    {
        if (!cover.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && !cover.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return;
        var name = ThumbName(plugin, component, id);
        var path = Path.Combine(ThumbFolder, name);
        bool written;
        try
        {
            var data = await fetch(cover).ConfigureAwait(false);
            written = await Task.Run(() => WriteThumbnail(data, path)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            written = false;
        }
        if (!written) return;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            var index = items.FindIndex(f => f.Is(plugin, component, id));
            if (index < 0) { TryDelete(path); return; }   // removed while it downloaded
            items[index] = items[index] with { Thumb = name };
            Save();
            Changed?.Invoke();
        });
    }

    internal static string ThumbName(string plugin, string component, string id) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plugin + "\n" + component + "\n" + id)))[..24].ToLowerInvariant() + ".jpg";

    private static bool WriteThumbnail(byte[] data, string path)
    {
        using var original = SKBitmap.Decode(data);
        if (original is null || original.Width <= 0 || original.Height <= 0) return false;
        var width = Math.Min(ThumbWidth, original.Width);
        var height = Math.Max(1, (int)Math.Round(original.Height * (double)width / original.Width));
        using var scaled = original.Resize(new SKImageInfo(width, height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        if (scaled is null) return false;
        using var image = SKImage.FromBitmap(scaled);
        using var jpeg = image.Encode(SKEncodedImageFormat.Jpeg, 80);
        if (jpeg is null) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        using (var file = File.Create(temp)) jpeg.SaveTo(file);
        File.Move(temp, path, overwrite: true);
        return true;
    }

    private string FilePath => Path.Combine(Folder, FileName);

    private void Load()
    {
        string text;
        try
        {
            if (!File.Exists(FilePath)) return;
            text = File.ReadAllText(FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        try
        {
            if (JsonNode.Parse(text) is not JsonObject root || root["items"] is not JsonArray list) throw new JsonException("no items");
            foreach (var node in list.OfType<JsonObject>())
                if (Read(node) is { } favourite && !Contains(favourite.Plugin, favourite.Component, favourite.Id) && items.Count < Limit) items.Add(favourite);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            // Unreadable: kept beside for a look, the favourites start empty (the next save writes a new file).
            try { File.Copy(FilePath, FilePath + ".bad", overwrite: true); } catch (Exception copy) when (copy is IOException or UnauthorizedAccessException) { }
            items.Clear();
        }
    }

    private static HomeFavourite? Read(JsonObject o)
    {
        static string S(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        static long L(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<long>(out var n) ? n : 0;
        var id = S(o, "id");
        var plugin = S(o, "plugin");
        if (id.Length == 0 || plugin.Length == 0) return null;
        var saved = DateTimeOffset.TryParse(S(o, "saved"), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var t) ? t : DateTimeOffset.UnixEpoch;
        var thumb = S(o, "thumb");
        if (thumb.Length > 0 && (thumb.Contains('/', StringComparison.Ordinal) || thumb.Contains('\\', StringComparison.Ordinal) || thumb.Contains("..", StringComparison.Ordinal))) thumb = "";
        return new HomeFavourite(plugin, S(o, "component"), S(o, "source"), id, S(o, "url"), S(o, "title"), S(o, "cover"), thumb, S(o, "creator"),
            L(o, "downloads"), L(o, "likes"), saved);
    }

    private void Save()
    {
        var list = new JsonArray();
        foreach (var f in items)
            list.Add(new JsonObject
            {
                ["plugin"] = f.Plugin, ["component"] = f.Component, ["source"] = f.SourceName, ["id"] = f.Id, ["url"] = f.Url, ["title"] = f.Title,
                ["cover"] = f.Cover, ["thumb"] = f.Thumb, ["creator"] = f.Creator, ["downloads"] = f.Downloads, ["likes"] = f.Likes,
                ["saved"] = f.Saved.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
            });
        var text = new JsonObject { ["version"] = 1, ["items"] = list }.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        try
        {
            Directory.CreateDirectory(Folder);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, text);
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("home", "favourites could not be saved: " + ex.Message);
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
