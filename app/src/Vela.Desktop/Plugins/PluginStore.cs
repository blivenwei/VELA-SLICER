using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Vela.Contracts;

namespace Vela.Desktop.Plugins;

/// <summary>Why reading the list or a download did not work; the manager turns it into a plain sentence.</summary>
internal enum StoreProblem { None, Offline, Timeout, RateLimited, Server, Mismatch, TooLarge, Untrusted, Cancelled, Disk }

/// <summary>A release file: name, download address, size and the digest GitHub lists for it ("sha256:…", may be missing).</summary>
internal sealed record StoreAsset(string Name, string Url, long Size, string? Digest);

/// <summary>One plugin of the online list: the latest release of a repository of <see cref="PluginStore.Organisation"/>.</summary>
internal sealed record StoreItem(string Id, string Tag, string Version, string RepoUrl, string ReleaseUrl, StoreAsset Zip, StoreAsset Checksum,
    PluginManifest? Manifest, KernelResult Compatibility, PluginStrings Strings)
{
    internal bool Compatible => Compatibility.IsSuccess && Manifest is not null;
    internal string Name => Manifest is { } m ? Strings.Text(m.Name) : Id;
    internal string Description => Manifest is { } m ? Strings.Text(m.Description) : "";
    internal string Author => Manifest?.Author ?? "";
    internal string Origin => "GitHub · " + PluginStore.Organisation + "/" + Id + " " + Tag;
}

internal enum StoreAction { Install, Update, Installed, Incompatible }

/// <summary>The list as shown: the plugins, when it was read, whether a refresh runs and why the last one failed.</summary>
internal sealed record StoreState(IReadOnlyList<StoreItem> Items, DateTimeOffset? ReadAt, bool Refreshing, StoreProblem Problem, int HttpStatus, DateTimeOffset? RetryAfter);

/// <summary>A download that passed the checks: the zip and the folder to delete afterwards.</summary>
internal sealed record StoreDownload(StoreProblem Problem, string? Zip, string? Folder, string? Detail = null);

/// <summary>
/// The online plugin list (D-PLG-007): the latest release of every plugin repository of the GitHub organisation
/// <see cref="Organisation"/>, read without a token through the REST API with ETags, kept on disk for <see cref="Lifetime"/>; and the
/// download of a release zip checked against its .sha256 file. Only HTTPS to GitHub's own hosts, redirects followed by hand.
/// </summary>
internal sealed class PluginStore
{
    internal const string Organisation = "velaslicer-plugins";
    internal static readonly TimeSpan Lifetime = TimeSpan.FromHours(6);
    internal static readonly string[] TrustedHosts = ["api.github.com", "github.com", "raw.githubusercontent.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com"];
    internal const string OrganisationUrl = "https://github.com/" + Organisation;
    private const int MaxPages = 5, MaxStringFiles = 8, MaxRedirects = 5;
    private const long MaxListBytes = 4L * 1024 * 1024, MaxManifestBytes = 1024 * 1024, MaxStringBytes = 256 * 1024, MaxChecksumBytes = 4096;
    private static readonly Regex Hex64 = new("^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant);

    private readonly HttpClient http;
    private readonly Func<DateTimeOffset> now;
    private readonly object gate = new();
    private readonly string folder;
    private Cache cache;
    private Task? refresh;
    private StoreProblem problem;
    private int httpStatus;
    private DateTimeOffset? retryAfter;
    private IReadOnlyList<StoreItem> items = [];

    internal PluginStore(string userData, HttpMessageHandler? handler = null, Func<DateTimeOffset>? clock = null)
    {
        folder = Path.Combine(userData, "plugin-store");
        now = clock ?? (() => DateTimeOffset.Now);
        http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(30), AutomaticDecompression = DecompressionMethods.All },
            disposeHandler: handler is null) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("VelaSlicer-PluginStore/1.0");
        cache = ReadCache();
        items = Build(cache);
        // Downloads left by an earlier run (a crash mid-download); each download removes its own folder otherwise.
        try
        {
            var stale = Directory.Exists(Downloads) ? Directory.GetDirectories(Downloads) : [];
            if (stale.Length > 0) _ = Task.Run(() => { foreach (var d in stale) PluginArchive.TryDelete(d); });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Per-request time limits; tests shorten them.</summary>
    internal TimeSpan ListTimeout { get; init; } = TimeSpan.FromSeconds(20);
    internal TimeSpan AnswerTimeout { get; init; } = TimeSpan.FromSeconds(30);
    internal TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(60);
    internal long MaxZipBytes { get; init; } = PluginArchive.PluginBytes;

    internal string CachePath => Path.Combine(folder, "catalog.json");
    internal string Downloads => Path.Combine(folder, "downloads");

    /// <summary>Raised (on any thread) when the list or the refresh state changed.</summary>
    internal event Action? Changed;

    internal StoreState State
    {
        get { lock (gate) return new(items, cache.ReadAt, refresh is not null, problem, httpStatus, retryAfter); }
    }

    internal bool IsStale => cache.ReadAt is not { } at || now() - at > Lifetime || now() < at;

    internal StoreItem? Find(string id) => State.Items.FirstOrDefault(i => i.Id == id);

    /// <summary>What the card's button does for a plugin installed at <paramref name="installed"/> (null: not installed).</summary>
    internal static StoreAction Decide(StoreItem item, string? installed) =>
        !item.Compatible ? StoreAction.Incompatible
        : installed is null ? StoreAction.Install
        : installed == "?" || PluginManifest.CompareVersions(item.Version, installed) > 0 ? StoreAction.Update
        : StoreAction.Installed;

    /// <summary>Reads the list again unless a refresh runs already (then the running one is returned); <paramref name="force"/> false
    /// skips it while the saved list is younger than <see cref="Lifetime"/>.</summary>
    internal Task RefreshAsync(bool force)
    {
        Task running;
        lock (gate)
        {
            if (refresh is not null) return refresh;
            if (!force && !IsStale) return Task.CompletedTask;
            running = refresh = Task.Run(RunRefreshAsync);
        }
        Changed?.Invoke();
        return running;
    }

    private async Task RunRefreshAsync()
    {
        ReadResult found;
        IReadOnlyList<StoreItem>? built = null;
        try
        {
            found = await ReadAsync().ConfigureAwait(false);
            if (found.Problem == StoreProblem.None) built = Build(found.Cache!);
        }
        catch (Exception ex) { found = new(StoreProblem.Server, null, 0, null, ex.GetType().Name + ": " + ex.Message); }
        try
        {
            if (built is not null) WriteCache(found.Cache!);
        }
        finally
        {
            lock (gate)
            {
                if (built is not null) { cache = found.Cache!; items = built; }
                problem = found.Problem; httpStatus = found.Status; retryAfter = found.RetryAfter;
                refresh = null;
            }
        }
        if (found.Problem != StoreProblem.None)
            Vela.Application.Diagnostics.AppLog.Warning("plugins", "online plugin list not read: " + found.Problem + " " + found.Status + " " + found.Detail);
        Changed?.Invoke();
    }

    // ---- reading the list ----

    private sealed record ReadResult(StoreProblem Problem, Cache? Cache, int Status = 0, DateTimeOffset? RetryAfter = null, string? Detail = null);

    private sealed class Failed(StoreProblem problem, int status = 0, DateTimeOffset? retry = null, string? detail = null) : Exception(detail)
    {
        internal StoreProblem Problem { get; } = problem;
        internal int Status { get; } = status;
        internal DateTimeOffset? Retry { get; } = retry;
    }

    private async Task<ReadResult> ReadAsync()
    {
        var old = cache;
        var next = new Cache { ReadAt = now() };
        try
        {
            var repos = new List<JsonElement>();
            var documents = new List<JsonDocument>();
            try
            {
                for (var page = 1; page <= MaxPages; page++)
                {
                    var url = "https://api.github.com/orgs/" + Organisation + "/repos?per_page=100&page=" + page.ToString(CultureInfo.InvariantCulture);
                    var body = await ApiAsync(url, old, next).ConfigureAwait(false) ?? throw new Failed(StoreProblem.Server, 404, null, "organisation not found");
                    var document = JsonDocument.Parse(body);
                    documents.Add(document);
                    if (document.RootElement.ValueKind != JsonValueKind.Array) throw new Failed(StoreProblem.Server, 0, null, "repository list is not an array");
                    repos.AddRange(document.RootElement.EnumerateArray());
                    if (document.RootElement.GetArrayLength() < 100) break;
                }
                foreach (var repo in repos)
                {
                    var name = Str(repo, "name");
                    if (!PluginManifest.ValidId(name) || Bool(repo, "archived") || Bool(repo, "fork") || Bool(repo, "private")) continue;
                    var release = await ApiAsync("https://api.github.com/repos/" + Organisation + "/" + name + "/releases/latest", old, next).ConfigureAwait(false);
                    if (release is null) continue;   // no release
                    var plugin = Listing(name!, Str(repo, "html_url"), release);
                    if (plugin is null) continue;
                    if (!await ReadFilesAsync(plugin, old, next).ConfigureAwait(false)) continue;
                    next.Plugins.Add(plugin);
                }
            }
            finally { foreach (var d in documents) d.Dispose(); }
            return new(StoreProblem.None, next);
        }
        catch (Failed f) { return new(f.Problem, null, f.Status, f.Retry, f.Message); }
        catch (JsonException ex) { return new(StoreProblem.Server, null, 0, null, ex.Message); }
    }

    /// <summary>The release of repository <paramref name="name"/> when it is a plugin release: tag v&lt;version&gt; with
    /// &lt;id&gt;-&lt;version&gt;.zip and its .sha256; otherwise null (logged).</summary>
    internal static CachedPlugin? Listing(string name, string? repoUrl, string releaseJson)
    {
        using var document = JsonDocument.Parse(releaseJson);
        var root = document.RootElement;
        var tag = Str(root, "tag_name");
        if (tag is null || !tag.StartsWith('v') || Bool(root, "draft") || Bool(root, "prerelease")) { Skip(name, "latest release tag " + tag + " is not v<version>"); return null; }
        var version = tag[1..];
        var zipName = name + "-" + version + ".zip";
        StoreAsset? zip = null, sha = null;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            foreach (var a in assets.EnumerateArray())
            {
                var asset = new StoreAsset(Str(a, "name") ?? "", Str(a, "browser_download_url") ?? "",
                    a.ValueKind == JsonValueKind.Object && a.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var n) ? n : -1, Str(a, "digest"));
                if (asset.Name == zipName) zip = asset;
                else if (asset.Name == zipName + ".sha256") sha = asset;
            }
        if (zip is null || sha is null || !AssetOf(name, tag, zip) || !AssetOf(name, tag, sha)) { Skip(name, "release " + tag + " lacks " + zipName + " and its .sha256"); return null; }
        var expectedRepo = OrganisationUrl + "/" + name;
        return new CachedPlugin
        {
            Id = name, Tag = tag, Version = version, RepoUrl = repoUrl is not null && Trusted(repoUrl) ? repoUrl : expectedRepo,
            ReleaseUrl = Str(root, "html_url") is { } page && Trusted(page) ? page : expectedRepo + "/releases/tag/" + tag,
            Zip = zip, Checksum = sha,
        };
    }

    /// <summary>The release file is &lt;id&gt;-&lt;version&gt;.zip[.sha256] at the organisation's own download address for that tag.</summary>
    internal static bool AssetOf(string id, string tag, StoreAsset asset)
    {
        var version = tag.Length > 1 && tag[0] == 'v' ? tag[1..] : "";
        var zip = id + "-" + version + ".zip";
        return (asset.Name == zip || asset.Name == zip + ".sha256")
            && asset.Url == OrganisationUrl + "/" + id + "/releases/download/" + Uri.EscapeDataString(tag) + "/" + Uri.EscapeDataString(asset.Name);
    }

    private static void Skip(string name, string why) => Vela.Application.Diagnostics.AppLog.Info("plugins", "online list: " + name + " skipped: " + why);

    /// <summary>plugin.json and the language files at the release tag (raw host, not counted by the API). Files of a tag already read
    /// come from the cache. False when plugin.json is missing or names another id or version.</summary>
    private async Task<bool> ReadFilesAsync(CachedPlugin plugin, Cache old, Cache next)
    {
        var raw = "https://raw.githubusercontent.com/" + Organisation + "/" + plugin.Id + "/" + Uri.EscapeDataString(plugin.Tag) + "/";
        string? manifest;
        try { manifest = await RawAsync(raw + PluginManifest.FileName, MaxManifestBytes, old, next).ConfigureAwait(false); }
        catch (Failed f) when (f.Problem == StoreProblem.TooLarge) { manifest = null; }
        if (manifest is null) { Skip(plugin.Id, "no plugin.json at " + plugin.Tag); return false; }
        plugin.Manifest = manifest;
        string? id = null, version = null;
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var document = JsonDocument.Parse(manifest);
            id = Str(document.RootElement, "id"); version = Str(document.RootElement, "version");
            if (document.RootElement.TryGetProperty("strings", out var strings) && strings.ValueKind == JsonValueKind.Object)
                foreach (var p in strings.EnumerateObject().Take(MaxStringFiles))
                    if (p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is { } file && PluginManifest.SafeRelative(file)) files[p.Name] = file;
        }
        catch (JsonException) { }
        if (id != plugin.Id || version != plugin.Version) { Skip(plugin.Id, "plugin.json at " + plugin.Tag + " is " + id + " " + version); return false; }
        foreach (var (language, file) in files)
        {
            string? text;
            try { text = await RawAsync(raw + string.Join('/', file.Replace('\\', '/').Split('/').Select(Uri.EscapeDataString)), MaxStringBytes, old, next).ConfigureAwait(false); }
            catch (Failed f) when (f.Problem is StoreProblem.Server or StoreProblem.TooLarge) { text = null; }
            if (text is null) continue;
            try { if (JsonSerializer.Deserialize<Dictionary<string, string>>(text) is { } map) plugin.Strings[language] = map; }
            catch (JsonException) { }
        }
        return true;
    }

    /// <summary>A conditional API GET: 304 replays the saved body. Null on 404.</summary>
    private async Task<string?> ApiAsync(string url, Cache old, Cache next)
    {
        old.Responses.TryGetValue(url, out var saved);
        using var timeout = new CancellationTokenSource(ListTimeout);
        try
        {
            using var response = await SendAsync(url, saved?.ETag, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotModified && saved is not null) { next.Responses[url] = saved; return saved.Body; }
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            await CheckAsync(response, timeout.Token).ConfigureAwait(false);
            var body = await ReadTextAsync(response, MaxListBytes, timeout.Token).ConfigureAwait(false);
            next.Responses[url] = new CachedResponse { ETag = response.Headers.ETag?.ToString(), Body = body };
            return body;
        }
        catch (OperationCanceledException) { throw new Failed(StoreProblem.Timeout, 0, null, url); }
        catch (HttpRequestException ex) { throw new Failed(StoreProblem.Offline, 0, null, ex.Message); }
    }

    /// <summary>A file at a tag: kept while the plugin is listed (a tag's files do not change). Null on 404.</summary>
    private async Task<string?> RawAsync(string url, long max, Cache old, Cache next)
    {
        if (old.Files.TryGetValue(url, out var known)) { next.Files[url] = known; return known; }
        using var timeout = new CancellationTokenSource(ListTimeout);
        try
        {
            using var response = await SendAsync(url, null, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            await CheckAsync(response, timeout.Token).ConfigureAwait(false);
            var body = await ReadTextAsync(response, max, timeout.Token).ConfigureAwait(false);
            next.Files[url] = body;
            return body;
        }
        catch (OperationCanceledException) { throw new Failed(StoreProblem.Timeout, 0, null, url); }
        catch (HttpRequestException ex) { throw new Failed(StoreProblem.Offline, 0, null, ex.Message); }
    }

    private async Task CheckAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var status = (int)response.StatusCode;
        // Primary limit: 403/429 with no requests left; secondary limit: 403/429 with Retry-After or a message saying so
        // (GitHub's REST rate-limit pages).
        var secondary = false;
        if (status == 403 && Header(response, "X-RateLimit-Remaining") != "0" && response.Headers.RetryAfter is null)
            try { secondary = (await ReadTextAsync(response, 64 * 1024, ct).ConfigureAwait(false)).Contains("rate limit", StringComparison.OrdinalIgnoreCase); }
            catch (Failed) { }
            catch (Exception ex) when (ex is HttpRequestException or IOException) { }
        if (status is 403 or 429 && (Header(response, "X-RateLimit-Remaining") == "0" || response.Headers.RetryAfter is not null || status == 429 || secondary))
        {
            DateTimeOffset? retry = response.Headers.RetryAfter?.Delta is { } delta ? now() + delta
                : response.Headers.RetryAfter?.Date is { } date ? date
                : Header(response, "X-RateLimit-Remaining") == "0" && long.TryParse(Header(response, "X-RateLimit-Reset"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var reset)
                    ? DateTimeOffset.FromUnixTimeSeconds(reset).ToLocalTime()
                : now() + TimeSpan.FromMinutes(1);   // a secondary limit without Retry-After: GitHub asks for at least a minute
            throw new Failed(StoreProblem.RateLimited, status, retry, "rate limited");
        }
        throw new Failed(StoreProblem.Server, status, null, response.ReasonPhrase);
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private static async Task<string> ReadTextAsync(HttpResponseMessage response, long max, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > max) throw new Failed(StoreProblem.TooLarge, (int)response.StatusCode, null, "answer larger than " + max);
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > max) throw new Failed(StoreProblem.TooLarge, (int)response.StatusCode, null, "answer larger than " + max);
            buffer.Write(chunk, 0, read);
        }
        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length).TrimStart('\uFEFF');
    }

    // ---- transport ----

    /// <summary>HTTPS only, to <see cref="TrustedHosts"/> only.</summary>
    internal static bool Trusted(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort
        && TrustedHosts.Contains(uri.IdnHost, StringComparer.OrdinalIgnoreCase) && string.IsNullOrEmpty(uri.UserInfo);

    /// <summary>GET with redirects followed by hand (each hop must be <see cref="Trusted"/>); the response headers only.</summary>
    private async Task<HttpResponseMessage> SendAsync(string url, string? etag, CancellationToken ct)
    {
        var target = url;
        for (var hop = 0; ; hop++)
        {
            if (!Trusted(target)) throw new Failed(StoreProblem.Untrusted, 0, null, "not a GitHub address: " + target);
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            if (target.StartsWith("https://api.github.com/", StringComparison.Ordinal))
            {
                request.Headers.Accept.ParseAdd("application/vnd.github+json");
                request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
                if (hop == 0 && etag is not null && EntityTagHeaderValue.TryParse(etag, out var tag)) request.Headers.IfNoneMatch.Add(tag);
            }
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308)
            {
                var location = response.Headers.Location;
                response.Dispose();
                if (location is null || hop >= MaxRedirects) throw new Failed(StoreProblem.Server, status, null, "redirect without target or too many redirects");
                target = (location.IsAbsoluteUri ? location : new Uri(new Uri(target), location)).AbsoluteUri;
                continue;
            }
            return response;
        }
    }

    // ---- download ----

    /// <summary>
    /// Downloads <paramref name="item"/>'s .sha256 and zip into a new folder under <see cref="Downloads"/> and checks the zip: at most
    /// <see cref="MaxZipBytes"/>, the size the release lists, the SHA-256 in the .sha256 file and the digest GitHub lists. On any
    /// failure the folder is deleted. <paramref name="progress"/> gets (bytes, total).
    /// </summary>
    internal async Task<StoreDownload> DownloadAsync(StoreItem item, IProgress<(long Done, long Total)>? progress, CancellationToken ct)
    {
        var target = Path.Combine(Downloads, Guid.NewGuid().ToString("N")[..12]);
        StoreDownload Fail(StoreProblem p, string? detail = null)
        {
            PluginArchive.TryDelete(target);
            Vela.Application.Diagnostics.AppLog.Warning("plugins", "download of " + item.Id + " " + item.Version + " failed: " + p + " " + detail);
            return new(p, null, null, detail);
        }
        if (item.Zip.Size > MaxZipBytes) return Fail(StoreProblem.TooLarge, "listed size " + item.Zip.Size);
        try
        {
            Directory.CreateDirectory(target);
            var checksumText = await FetchAsync(item.Checksum.Url, null, MaxChecksumBytes, progress: null, ct).ConfigureAwait(false);
            var expected = ParseChecksum(Encoding.UTF8.GetString(checksumText.Bytes!), item.Zip.Name);
            if (expected is null) return Fail(StoreProblem.Mismatch, "the .sha256 file does not name " + item.Zip.Name);
            // A fixed local name: the release's file name is only compared, never used as a path.
            var path = Path.Combine(target, "package.zip");
            var fetched = await FetchAsync(item.Zip.Url, path, Math.Min(MaxZipBytes, item.Zip.Size < 0 ? MaxZipBytes : item.Zip.Size), progress, ct).ConfigureAwait(false);
            if (item.Zip.Size >= 0 && fetched.Length != item.Zip.Size) return Fail(StoreProblem.Mismatch, "size " + fetched.Length + " differs from the listed " + item.Zip.Size);
            if (!string.Equals(fetched.Sha256, expected, StringComparison.Ordinal)) return Fail(StoreProblem.Mismatch, "sha256 " + fetched.Sha256 + " differs from " + expected);
            if (item.Zip.Digest is { } digest && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(digest[7..].ToLowerInvariant(), fetched.Sha256, StringComparison.Ordinal))
                return Fail(StoreProblem.Mismatch, "sha256 differs from GitHub's digest " + digest);
            return new(StoreProblem.None, path, target);
        }
        catch (Failed f) { return Fail(f.Problem, f.Message); }
        catch (OperationCanceledException) { return Fail(ct.IsCancellationRequested ? StoreProblem.Cancelled : StoreProblem.Timeout); }
        catch (HttpRequestException ex) { return Fail(StoreProblem.Offline, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Fail(StoreProblem.Disk, ex.Message); }
    }

    private sealed record Fetched(long Length, string Sha256, byte[]? Bytes);

    /// <summary>GET into <paramref name="path"/> (or memory when null), hashing as it goes; <see cref="AnswerTimeout"/> for the
    /// answer, then <see cref="StallTimeout"/> without a byte ends it. More than <paramref name="max"/> bytes is refused.</summary>
    private async Task<Fetched> FetchAsync(string url, string? path, long max, IProgress<(long, long)>? progress, CancellationToken ct)
    {
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(ct);
        watch.CancelAfter(AnswerTimeout);
        using var response = await SendAsync(url, null, watch.Token).ConfigureAwait(false);
        await CheckAsync(response, watch.Token).ConfigureAwait(false);
        var total = response.Content.Headers.ContentLength ?? -1;
        if (total > max) throw new Failed(StoreProblem.TooLarge, 0, null, url + " is " + total + " bytes");
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var output = path is null ? (Stream)new MemoryStream() : new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        watch.CancelAfter(StallTimeout);
        await using (var input = await response.Content.ReadAsStreamAsync(watch.Token).ConfigureAwait(false))
        {
            var buffer = new byte[81920];
            long done = 0;
            int read;
            while ((read = await ReadNetworkAsync(input, buffer, watch.Token).ConfigureAwait(false)) > 0)
            {
                done += read;
                if (done > max) throw new Failed(StoreProblem.TooLarge, 0, null, url + " is larger than " + max + " bytes");
                sha.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), watch.Token).ConfigureAwait(false);
                watch.CancelAfter(StallTimeout);
                progress?.Report((done, total));
            }
            var hash = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
            return new(done, hash, output is MemoryStream m ? m.ToArray() : null);
        }
    }

    /// <summary>A failed read of the answer is the network's fault (Offline), a failed write the disk's.</summary>
    private static async Task<int> ReadNetworkAsync(Stream input, byte[] buffer, CancellationToken ct)
    {
        try { return await input.ReadAsync(buffer, ct).ConfigureAwait(false); }
        catch (IOException ex) { throw new Failed(StoreProblem.Offline, 0, null, ex.Message); }
    }

    /// <summary>The hash in a .sha256 file ("&lt;hex&gt; *&lt;file&gt;", "&lt;hex&gt;  &lt;file&gt;" or the hex alone; CRLF and
    /// upper case accepted), lower case; null when the file names another file or holds no SHA-256.</summary>
    internal static string? ParseChecksum(string text, string fileName)
    {
        var line = text.TrimStart('﻿').Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
        if (line is null) return null;
        var cut = line.IndexOfAny([' ', '\t']);
        var hex = cut < 0 ? line : line[..cut];
        if (!Hex64.IsMatch(hex)) return null;
        if (cut >= 0)
        {
            var name = line[cut..].Trim();
            if (name.StartsWith('*')) name = name[1..];
            if (!string.Equals(name, fileName, StringComparison.Ordinal)) return null;
        }
        return hex.ToLowerInvariant();
    }

    // ---- cache ----

    internal sealed class CachedResponse { public string? ETag { get; set; } public string Body { get; set; } = ""; }

    internal sealed class CachedPlugin
    {
        public string Id { get; set; } = "";
        public string Tag { get; set; } = "";
        public string Version { get; set; } = "";
        public string RepoUrl { get; set; } = "";
        public string ReleaseUrl { get; set; } = "";
        public StoreAsset Zip { get; set; } = new("", "", -1, null);
        public StoreAsset Checksum { get; set; } = new("", "", -1, null);
        public string Manifest { get; set; } = "";
        public Dictionary<string, Dictionary<string, string>> Strings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    internal sealed class Cache
    {
        public int Schema { get; set; } = 1;
        public DateTimeOffset? ReadAt { get; set; }
        public Dictionary<string, CachedResponse> Responses { get; set; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> Files { get; set; } = new(StringComparer.Ordinal);
        public List<CachedPlugin> Plugins { get; set; } = [];
    }

    private static readonly JsonSerializerOptions CacheJson = new() { WriteIndented = false };

    private Cache ReadCache()
    {
        try
        {
            if (!File.Exists(CachePath) || new FileInfo(CachePath).Length > 32L * 1024 * 1024) return new();
            var read = JsonSerializer.Deserialize<Cache>(File.ReadAllText(CachePath), CacheJson);
            return read is { Schema: 1 } ? Sanitised(read) : new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("plugins", "online plugin list cache not read: " + ex.Message);
            return new();
        }
    }

    /// <summary>A cache file is data from disk: entries whose addresses are not GitHub's or whose id is not valid are dropped.</summary>
    private static Cache Sanitised(Cache c)
    {
        c.Responses ??= new(StringComparer.Ordinal);
        c.Files ??= new(StringComparer.Ordinal);
        c.Plugins = (c.Plugins ?? []).Where(p => p is not null && PluginManifest.ValidId(p.Id) && p.Tag is not null && p.Tag == "v" + p.Version
            && p.Zip is not null && p.Checksum is not null && p.Zip.Name == p.Id + "-" + p.Version + ".zip" && p.Checksum.Name == p.Zip.Name + ".sha256"
            && AssetOf(p.Id, p.Tag, p.Zip) && AssetOf(p.Id, p.Tag, p.Checksum) && Trusted(p.RepoUrl) && Trusted(p.ReleaseUrl) && p.Manifest is not null).ToList();
        foreach (var p in c.Plugins) p.Strings ??= new(StringComparer.OrdinalIgnoreCase);
        return c;
    }

    private void WriteCache(Cache c)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var temp = CachePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(c, CacheJson));
            File.Move(temp, CachePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Vela.Application.Diagnostics.AppLog.Warning("plugins", "online plugin list cache not saved: " + ex.Message); }
    }

    /// <summary>The shown list; a plugin whose saved data cannot be read is left out (logged), never the whole list.</summary>
    private static IReadOnlyList<StoreItem> Build(Cache c)
    {
        var list = new List<StoreItem>();
        foreach (var p in c.Plugins)
            try
            {
                var parsed = PluginManifest.Parse(p.Manifest, null);
                list.Add(new StoreItem(p.Id, p.Tag, p.Version, p.RepoUrl, p.ReleaseUrl, p.Zip, p.Checksum, parsed.Value,
                    new KernelResult(parsed.ErrorCode, parsed.Message), PluginStrings.FromMaps(p.Strings)));
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or JsonException or FormatException)
            { Skip(p.Id, "listing not readable: " + ex.Message); }
        return list.OrderBy(i => i.Id, StringComparer.Ordinal).ToList();
    }

    private static string? Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool Bool(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
