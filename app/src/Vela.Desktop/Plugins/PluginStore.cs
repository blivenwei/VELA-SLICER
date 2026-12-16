using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Vela.Contracts;
using Vela.Desktop.Net;

namespace Vela.Desktop.Plugins;

/// <summary>Why reading the list or a download did not work; the manager turns it into a plain sentence.</summary>
internal enum StoreProblem { None, Offline, Timeout, RateLimited, Server, Mismatch, TooLarge, Untrusted, Cancelled, Disk }

/// <summary>A release file: name, download address, size and the digest GitHub lists for it ("sha256:…", may be missing).</summary>
internal sealed record StoreAsset(string Name, string Url, long Size, string? Digest);

/// <summary>One plugin of the online list: the latest release of a repository of <see cref="PluginStore.Organisation"/>.
/// <see cref="Available"/>: false when the release has no package for this app's platform or its plugin.json "platforms" leaves it out
/// (D-PLG-007 9); <see cref="Zip"/> and <see cref="Checksum"/> then may be empty. <see cref="Notes"/>: the release text of this release
/// (D-PLG-007 10), null when GitHub gave none.</summary>
internal sealed record StoreItem(string Id, string Tag, string Version, string RepoUrl, string ReleaseUrl, StoreAsset Zip, StoreAsset Checksum,
    PluginManifest? Manifest, KernelResult Compatibility, PluginStrings Strings, bool Available = true, string? Notes = null, DateTimeOffset? Published = null)
{
    internal bool Compatible => Compatibility.IsSuccess && Manifest is not null;
    internal string Name => Manifest is { } m ? Strings.Text(m.Name) : Id;
    internal string Description => Manifest is { } m ? Strings.Text(m.Description) : "";
    internal string Author => Manifest?.Author ?? "";
    internal string Origin => "GitHub · " + PluginStore.Organisation + "/" + Id + " " + Tag;
}

internal enum StoreAction { Install, Update, Installed, Incompatible, NotAvailable }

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
    internal const string CurrentPlatform = "(current)";
    internal static readonly TimeSpan Lifetime = TimeSpan.FromHours(6);
    internal static string[] TrustedHosts => GitHubHttp.TrustedHosts;
    internal const string OrganisationUrl = "https://github.com/" + Organisation;
    private const int MaxPages = 5, MaxStringFiles = 8;
    private const long MaxListBytes = 4L * 1024 * 1024, MaxManifestBytes = 1024 * 1024, MaxStringBytes = 256 * 1024, MaxChecksumBytes = 4096;
    private static readonly Regex Hex64 = new("^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant);

    private readonly GitHubHttp http;
    private readonly Func<DateTimeOffset> now;
    private readonly object gate = new();
    private readonly string folder;
    private Cache cache;
    private Task? refresh;
    private StoreProblem problem;
    private int httpStatus;
    private DateTimeOffset? retryAfter;
    private IReadOnlyList<StoreItem> items = [];

    /// <summary><paramref name="platform"/>: the release platform whose packages are picked (D-PLG-007 9); <see cref="CurrentPlatform"/>
    /// (the default) is this app's, tests pass another.</summary>
    internal PluginStore(string userData, HttpMessageHandler? handler = null, Func<DateTimeOffset>? clock = null, string? platform = CurrentPlatform)
    {
        Platform = platform == CurrentPlatform ? PluginRuntime.Current : platform;
        folder = Path.Combine(userData, "plugin-store");
        now = clock ?? (() => DateTimeOffset.Now);
        http = new GitHubHttp("VelaSlicer-PluginStore/1.0", handler, now);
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

    internal string? Platform { get; }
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
        !item.Available ? StoreAction.NotAvailable
        : !item.Compatible ? StoreAction.Incompatible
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
                    var body = await ApiAsync(url, old, next).ConfigureAwait(false) ?? throw new GitHubHttpException(StoreProblem.Server, 404, null, "organisation not found");
                    var document = JsonDocument.Parse(body);
                    documents.Add(document);
                    if (document.RootElement.ValueKind != JsonValueKind.Array) throw new GitHubHttpException(StoreProblem.Server, 0, null, "repository list is not an array");
                    repos.AddRange(document.RootElement.EnumerateArray());
                    if (document.RootElement.GetArrayLength() < 100) break;
                }
                foreach (var repo in repos)
                {
                    var name = Str(repo, "name");
                    if (!PluginManifest.ValidId(name) || Bool(repo, "archived") || Bool(repo, "fork") || Bool(repo, "private")) continue;
                    var release = await ApiAsync("https://api.github.com/repos/" + Organisation + "/" + name + "/releases/latest", old, next).ConfigureAwait(false);
                    if (release is null) continue;   // no release
                    var plugin = Listing(name!, Str(repo, "html_url"), release, Platform);
                    if (plugin is null) continue;
                    if (!await ReadFilesAsync(plugin, old, next).ConfigureAwait(false)) continue;
                    next.Plugins.Add(plugin);
                }
            }
            finally { foreach (var d in documents) d.Dispose(); }
            return new(StoreProblem.None, next);
        }
        catch (GitHubHttpException f) { return new(f.Problem, null, f.Status, f.Retry, f.Message); }
        catch (JsonException ex) { return new(StoreProblem.Server, null, 0, null, ex.Message); }
    }

    /// <summary>The release of repository <paramref name="name"/> when it is a plugin release: tag v&lt;version&gt; with a package and its
    /// .sha256 (D-PLG-007 2, 9). The package is &lt;id&gt;-&lt;version&gt;-&lt;<paramref name="platform"/>&gt;.zip when the release has it,
    /// else &lt;id&gt;-&lt;version&gt;.zip; a release with packages only for other platforms is listed without one (shown as not
    /// available here). Otherwise null (logged).</summary>
    internal static CachedPlugin? Listing(string name, string? repoUrl, string releaseJson, string? platform = CurrentPlatform)
    {
        if (platform == CurrentPlatform) platform = PluginRuntime.Current;
        using var document = JsonDocument.Parse(releaseJson);
        var root = document.RootElement;
        var tag = Str(root, "tag_name");
        if (tag is null || !tag.StartsWith('v') || Bool(root, "draft") || Bool(root, "prerelease")) { Skip(name, "latest release tag " + tag + " is not v<version>"); return null; }
        var version = tag[1..];
        var found = new Dictionary<string, StoreAsset>(StringComparer.Ordinal);
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            foreach (var a in assets.EnumerateArray())
            {
                var asset = new StoreAsset(Str(a, "name") ?? "", Str(a, "browser_download_url") ?? "",
                    a.ValueKind == JsonValueKind.Object && a.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var n) ? n : -1, Str(a, "digest"));
                found.TryAdd(asset.Name, asset);
            }
        (StoreAsset Zip, StoreAsset Sha)? Pair(string zipName) =>
            found.TryGetValue(zipName, out var zip) && found.TryGetValue(zipName + ".sha256", out var sha) && AssetOf(name, tag, zip) && AssetOf(name, tag, sha) ? (zip, sha) : null;
        var generic = PackageName(name, version, null);
        var chosen = (platform is not null && PluginRuntime.KnownPlatforms.Contains(platform) ? Pair(PackageName(name, version, platform)) : null) ?? Pair(generic);
        if (chosen is null && !PluginRuntime.KnownPlatforms.Any(p => Pair(PackageName(name, version, p)) is not null))
        { Skip(name, "release " + tag + " lacks " + generic + " (or a package per platform) and its .sha256"); return null; }
        var none = new StoreAsset("", "", -1, null);
        var expectedRepo = OrganisationUrl + "/" + name;
        return new CachedPlugin
        {
            Id = name, Tag = tag, Version = version, RepoUrl = repoUrl is not null && Trusted(repoUrl) ? repoUrl : expectedRepo,
            ReleaseUrl = Str(root, "html_url") is { } page && Trusted(page) ? page : expectedRepo + "/releases/tag/" + tag,
            Zip = chosen?.Zip ?? none, Checksum = chosen?.Sha ?? none,
            Notes = NotesOf(root), Published = DateOf(root),
        };
    }

    /// <summary>The release package name: &lt;id&gt;-&lt;version&gt;.zip, or &lt;id&gt;-&lt;version&gt;-&lt;platform&gt;.zip for a plugin
    /// with native parts (D-PLG-007 9).</summary>
    internal static string PackageName(string id, string version, string? platform) => id + "-" + version + (platform is null ? "" : "-" + platform) + ".zip";

    /// <summary>The release file is a package of the plugin for that version (<see cref="PackageName"/> for no platform or a known one)
    /// or its .sha256, at the organisation's own download address for that tag.</summary>
    internal static bool AssetOf(string id, string tag, StoreAsset asset)
    {
        var version = tag.Length > 1 && tag[0] == 'v' ? tag[1..] : "";
        var zip = asset.Name.EndsWith(".sha256", StringComparison.Ordinal) ? asset.Name[..^".sha256".Length] : asset.Name;
        var named = zip == PackageName(id, version, null) || PluginRuntime.KnownPlatforms.Any(p => zip == PackageName(id, version, p));
        return named && asset.Url == OrganisationUrl + "/" + id + "/releases/download/" + Uri.EscapeDataString(tag) + "/" + Uri.EscapeDataString(asset.Name);
    }

    private static void Skip(string name, string why) => Vela.Application.Diagnostics.AppLog.Info("plugins", "online list: " + name + " skipped: " + why);

    /// <summary>plugin.json and the language files at the release tag (raw host, not counted by the API). Files of a tag already read
    /// come from the cache. False when plugin.json is missing or names another id or version.</summary>
    private async Task<bool> ReadFilesAsync(CachedPlugin plugin, Cache old, Cache next)
    {
        var raw = "https://raw.githubusercontent.com/" + Organisation + "/" + plugin.Id + "/" + Uri.EscapeDataString(plugin.Tag) + "/";
        string? manifest;
        try { manifest = await RawAsync(raw + PluginManifest.FileName, MaxManifestBytes, old, next).ConfigureAwait(false); }
        catch (GitHubHttpException f) when (f.Problem == StoreProblem.TooLarge) { manifest = null; }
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
            catch (GitHubHttpException f) when (f.Problem is StoreProblem.Server or StoreProblem.TooLarge) { text = null; }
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
            using var response = await http.SendAsync(url, saved?.ETag, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotModified && saved is not null) { next.Responses[url] = saved; return saved.Body; }
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            await http.CheckAsync(response, timeout.Token).ConfigureAwait(false);
            var body = await GitHubHttp.ReadTextAsync(response, MaxListBytes, timeout.Token).ConfigureAwait(false);
            next.Responses[url] = new CachedResponse { ETag = response.Headers.ETag?.ToString(), Body = body };
            return body;
        }
        catch (OperationCanceledException) { throw new GitHubHttpException(StoreProblem.Timeout, 0, null, url); }
        catch (HttpRequestException ex) { throw new GitHubHttpException(StoreProblem.Offline, 0, null, ex.Message); }
    }

    /// <summary>A file at a tag: kept while the plugin is listed (a tag's files do not change). Null on 404.</summary>
    private async Task<string?> RawAsync(string url, long max, Cache old, Cache next)
    {
        if (old.Files.TryGetValue(url, out var known)) { next.Files[url] = known; return known; }
        using var timeout = new CancellationTokenSource(ListTimeout);
        try
        {
            using var response = await http.SendAsync(url, null, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            await http.CheckAsync(response, timeout.Token).ConfigureAwait(false);
            var body = await GitHubHttp.ReadTextAsync(response, max, timeout.Token).ConfigureAwait(false);
            next.Files[url] = body;
            return body;
        }
        catch (OperationCanceledException) { throw new GitHubHttpException(StoreProblem.Timeout, 0, null, url); }
        catch (HttpRequestException ex) { throw new GitHubHttpException(StoreProblem.Offline, 0, null, ex.Message); }
    }

    /// <summary>HTTPS only, to <see cref="TrustedHosts"/> only.</summary>
    internal static bool Trusted(string? url) => GitHubHttp.Trusted(url);

    // ---- release notes (D-PLG-007 10) ----

    private const int NotePages = 3, NotesPerPage = 20, MaxNotesCacheEntries = 64;
    private static readonly TimeSpan NotesRetry = TimeSpan.FromMinutes(1);
    private readonly object notesGate = new();
    private readonly Dictionary<string, (Task<ReleaseNotesResult> Task, DateTimeOffset At)> notes = new(StringComparer.Ordinal);
    private NotesCache? notesCache;

    internal string NotesCachePath => Path.Combine(folder, "release-notes.json");

    private static string NotesKey(StoreItem item, string? installed) => item.Id + "|" + item.Tag + "|" + (installed ?? "");

    /// <summary>The notes of the releases newer than <paramref name="installed"/> up to <paramref name="item"/>'s, when they were read
    /// already (also a failed read, until it may be tried again); null otherwise. Never touches the network.</summary>
    internal ReleaseNotesResult? PeekNotes(StoreItem item, string? installed)
    {
        lock (notesGate)
            return notes.TryGetValue(NotesKey(item, installed), out var known) && known.Task.IsCompletedSuccessfully ? known.Task.Result : null;
    }

    /// <summary>
    /// The notes of every release newer than <paramref name="installed"/> up to <paramref name="item"/>'s version, newest first
    /// (<see cref="ReleaseNotesText.Between"/>). Read from GitHub's release list of the plugin's repository only when asked (a page of
    /// <see cref="NotesPerPage"/>, further pages only while every release on it is newer than the installed one, at most
    /// <see cref="NotePages"/>), with ETags and a saved copy younger than <see cref="Lifetime"/> that already lists the release. One read
    /// per plugin, version pair runs at a time; a failure is kept for a minute (or until GitHub allows reading again), then read again.
    /// When the list cannot be read, the release's own text from the plugin list is given (<see cref="ReleaseNotesResult.OnlyLatest"/>).
    /// </summary>
    internal Task<ReleaseNotesResult> ReleaseNotesAsync(StoreItem item, string? installed)
    {
        var key = NotesKey(item, installed);
        lock (notesGate)
        {
            if (notes.TryGetValue(key, out var known))
            {
                if (!known.Task.IsCompleted || known.Task.Result.Problem == StoreProblem.None) return known.Task;
                var until = known.Task.Result.RetryAfter is { } retry && retry > known.At + NotesRetry ? retry : known.At + NotesRetry;
                if (now() < until) return known.Task;
            }
            var task = Task.Run(async () =>
            {
                try { return await ReadNotesAsync(item, installed).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    Vela.Application.Diagnostics.AppLog.Warning("plugins", "release notes of " + item.Id + " not read: " + ex.GetType().Name + ": " + ex.Message);
                    return new ReleaseNotesResult(StoreProblem.Server, []);
                }
            });
            notes[key] = (task, now());
            return task;
        }
    }

    private async Task<ReleaseNotesResult> ReadNotesAsync(StoreItem item, string? installed)
    {
        var known = installed is not null && PluginStoreVersions.Valid(installed);
        if (known && PluginManifest.CompareVersions(item.Version, installed!) <= 0) return new(StoreProblem.None, []);
        var found = new List<ReleaseNote>();
        try
        {
            for (var page = 1; page <= NotePages; page++)
            {
                var url = "https://api.github.com/repos/" + Organisation + "/" + item.Id + "/releases?per_page=" + NotesPerPage.ToString(CultureInfo.InvariantCulture)
                    + "&page=" + page.ToString(CultureInfo.InvariantCulture);
                // The first page must list the release shown in the plugin list; a saved copy that does not is read again.
                var body = await NotesApiAsync(url, page == 1 ? item.Tag : null).ConfigureAwait(false);
                if (body is null) break;
                var listed = ParseReleases(body);
                found.AddRange(listed);
                if (listed.Count < NotesPerPage || !known || listed.Any(r => PluginStoreVersions.Valid(r.Version) && PluginManifest.CompareVersions(r.Version, installed!) <= 0)) break;
            }
            var between = ReleaseNotesText.Between(found, installed, item.Version);
            // The list did not have the release (GitHub's list lags behind "latest"): its own text from the plugin list.
            if (between.All(n => n.Version != item.Version) && item.Notes is not null)
                between = [new ReleaseNote(item.Version, item.Tag, item.Published, item.Notes, item.ReleaseUrl), .. between];
            return new(StoreProblem.None, between);
        }
        catch (Exception ex) when (ex is GitHubHttpException or JsonException)
        {
            var f = ex as GitHubHttpException;
            Vela.Application.Diagnostics.AppLog.Warning("plugins", "release notes of " + item.Id + " not read: " + (f?.Problem.ToString() ?? "json") + " " + f?.Status + " " + ex.Message);
            IReadOnlyList<ReleaseNote> latest = item.Notes is not null ? [new ReleaseNote(item.Version, item.Tag, item.Published, item.Notes, item.ReleaseUrl)] : [];
            return new(f?.Problem ?? StoreProblem.Server, latest, OnlyLatest: latest.Count > 0, f?.Status ?? 0, f?.Retry);
        }
    }

    /// <summary>The releases of a GitHub release list (drafts and pre-releases left out, tags v&lt;version&gt; only).</summary>
    internal static IReadOnlyList<ReleaseNote> ParseReleases(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException("release list is not an array");
        var list = new List<ReleaseNote>();
        foreach (var r in document.RootElement.EnumerateArray())
        {
            var tag = Str(r, "tag_name");
            if (tag is null || !tag.StartsWith('v') || Bool(r, "draft") || Bool(r, "prerelease") || !PluginStoreVersions.Valid(tag[1..])) continue;
            var page = Str(r, "html_url");
            list.Add(new ReleaseNote(tag[1..], tag, DateOf(r), NotesOf(r) ?? "", page is not null && Trusted(page) ? page : ""));
        }
        return list;
    }

    private static string? NotesOf(JsonElement release) =>
        Str(release, "body") is { } body ? (body.Length > ReleaseNotesText.MaxBodyChars ? body[..ReleaseNotesText.MaxBodyChars] : body) : null;

    private static DateTimeOffset? DateOf(JsonElement release) =>
        Str(release, "published_at") is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;

    /// <summary>A release-list page: the saved copy while younger than <see cref="Lifetime"/> (and, for <paramref name="mustList"/>, holding
    /// that tag), else a conditional GET (304 replays the saved copy). Null on 404.</summary>
    private async Task<string?> NotesApiAsync(string url, string? mustList)
    {
        CachedNotes? saved;
        lock (notesGate)
        {
            notesCache ??= ReadNotesCache();
            notesCache.Responses.TryGetValue(url, out saved);
        }
        if (saved is not null && now() - saved.ReadAt < Lifetime && now() >= saved.ReadAt && (mustList is null || Lists(saved.Body, mustList))) return saved.Body;
        using var timeout = new CancellationTokenSource(ListTimeout);
        string? body;
        string? etag;
        try
        {
            using var response = await http.SendAsync(url, saved?.ETag, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound) return null;
            if (response.StatusCode == HttpStatusCode.NotModified && saved is not null) { body = saved.Body; etag = saved.ETag; }
            else
            {
                await http.CheckAsync(response, timeout.Token).ConfigureAwait(false);
                body = await GitHubHttp.ReadTextAsync(response, MaxListBytes, timeout.Token).ConfigureAwait(false);
                etag = response.Headers.ETag?.ToString();
            }
        }
        catch (OperationCanceledException) { throw new GitHubHttpException(StoreProblem.Timeout, 0, null, url); }
        catch (HttpRequestException ex) { throw new GitHubHttpException(StoreProblem.Offline, 0, null, ex.Message); }
        lock (notesGate)
        {
            notesCache!.Responses[url] = new CachedNotes { ETag = etag, Body = body, ReadAt = now() };
            // Oldest first out; the file stays small (a few plugins, one or two pages each).
            foreach (var old in notesCache.Responses.OrderByDescending(p => p.Value.ReadAt).Skip(MaxNotesCacheEntries).Select(p => p.Key).ToList()) notesCache.Responses.Remove(old);
            WriteNotesCache(notesCache);
        }
        return body;
    }

    private static bool Lists(string body, string tag)
    {
        try { return ParseReleases(body).Any(r => r.Tag == tag); }
        catch (JsonException) { return false; }
    }

    internal sealed class CachedNotes { public string? ETag { get; set; } public string Body { get; set; } = ""; public DateTimeOffset ReadAt { get; set; } }

    internal sealed class NotesCache
    {
        public int Schema { get; set; } = 1;
        public Dictionary<string, CachedNotes> Responses { get; set; } = new(StringComparer.Ordinal);
    }

    /// <summary>The saved release-list pages; entries whose address is not this organisation's release list are dropped.</summary>
    private NotesCache ReadNotesCache()
    {
        try
        {
            if (!File.Exists(NotesCachePath) || new FileInfo(NotesCachePath).Length > 16L * 1024 * 1024) return new();
            var read = JsonSerializer.Deserialize<NotesCache>(File.ReadAllText(NotesCachePath), CacheJson);
            if (read is not { Schema: 1 }) return new();
            var prefix = "https://api.github.com/repos/" + Organisation + "/";
            var kept = new NotesCache();
            foreach (var (url, entry) in read.Responses ?? [])
                if (url.StartsWith(prefix, StringComparison.Ordinal) && entry is { Body: not null }) kept.Responses[url] = entry;
            return kept;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("plugins", "release notes cache not read: " + ex.Message);
            return new();
        }
    }

    private void WriteNotesCache(NotesCache c)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var temp = NotesCachePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(c, CacheJson));
            File.Move(temp, NotesCachePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Vela.Application.Diagnostics.AppLog.Warning("plugins", "release notes cache not saved: " + ex.Message); }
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
        if (!item.Available || item.Zip.Name.Length == 0) return Fail(StoreProblem.Untrusted, "no package of this release is for this platform");
        if (item.Zip.Size > MaxZipBytes) return Fail(StoreProblem.TooLarge, "listed size " + item.Zip.Size);
        try
        {
            Directory.CreateDirectory(target);
            var checksumText = await http.FetchAsync(item.Checksum.Url, null, MaxChecksumBytes, null, AnswerTimeout, StallTimeout, ct).ConfigureAwait(false);
            var expected = ParseChecksum(Encoding.UTF8.GetString(checksumText.Bytes!), item.Zip.Name);
            if (expected is null) return Fail(StoreProblem.Mismatch, "the .sha256 file does not name " + item.Zip.Name);
            // A fixed local name: the release's file name is only compared, never used as a path.
            var path = Path.Combine(target, "package.zip");
            var fetched = await http.FetchAsync(item.Zip.Url, path, Math.Min(MaxZipBytes, item.Zip.Size < 0 ? MaxZipBytes : item.Zip.Size), progress, AnswerTimeout, StallTimeout, ct).ConfigureAwait(false);
            if (item.Zip.Size >= 0 && fetched.Length != item.Zip.Size) return Fail(StoreProblem.Mismatch, "size " + fetched.Length + " differs from the listed " + item.Zip.Size);
            if (!string.Equals(fetched.Sha256, expected, StringComparison.Ordinal)) return Fail(StoreProblem.Mismatch, "sha256 " + fetched.Sha256 + " differs from " + expected);
            if (item.Zip.Digest is { } digest && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(digest[7..].ToLowerInvariant(), fetched.Sha256, StringComparison.Ordinal))
                return Fail(StoreProblem.Mismatch, "sha256 differs from GitHub's digest " + digest);
            return new(StoreProblem.None, path, target);
        }
        catch (GitHubHttpException f) { return Fail(f.Problem, f.Message); }
        catch (OperationCanceledException) { return Fail(ct.IsCancellationRequested ? StoreProblem.Cancelled : StoreProblem.Timeout); }
        catch (HttpRequestException ex) { return Fail(StoreProblem.Offline, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Fail(StoreProblem.Disk, ex.Message); }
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
        public string? Notes { get; set; }
        public DateTimeOffset? Published { get; set; }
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
    private Cache Sanitised(Cache c)
    {
        // The package is the generic one or this platform's (another platform's: saved by another build; read again at the next
        // refresh), or none (listed as not available here).
        bool Packaged(CachedPlugin p) => p.Zip.Name.Length == 0
            ? p.Checksum.Name.Length == 0
            : (p.Zip.Name == PackageName(p.Id, p.Version, null) || (Platform is not null && p.Zip.Name == PackageName(p.Id, p.Version, Platform)))
                && p.Checksum.Name == p.Zip.Name + ".sha256" && AssetOf(p.Id, p.Tag, p.Zip) && AssetOf(p.Id, p.Tag, p.Checksum);
        c.Responses ??= new(StringComparer.Ordinal);
        c.Files ??= new(StringComparer.Ordinal);
        c.Plugins = (c.Plugins ?? []).Where(p => p is not null && PluginManifest.ValidId(p.Id) && p.Tag is not null && p.Tag == "v" + p.Version
            && p.Zip is not null && p.Checksum is not null && Packaged(p) && Trusted(p.RepoUrl) && Trusted(p.ReleaseUrl) && p.Manifest is not null).ToList();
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
    private IReadOnlyList<StoreItem> Build(Cache c)
    {
        var list = new List<StoreItem>();
        foreach (var p in c.Plugins)
            try
            {
                var parsed = PluginManifest.Parse(p.Manifest, null);
                // Not available here: no package for this platform, or plugin.json's "platforms" leaves it out.
                var available = p.Zip.Name.Length > 0 && (parsed.Value?.RunsOn(Platform) ?? true);
                list.Add(new StoreItem(p.Id, p.Tag, p.Version, p.RepoUrl, p.ReleaseUrl, p.Zip, p.Checksum, parsed.Value,
                    new KernelResult(parsed.ErrorCode, parsed.Message), PluginStrings.FromMaps(p.Strings), available, p.Notes, p.Published));
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or JsonException or FormatException)
            { Skip(p.Id, "listing not readable: " + ex.Message); }
        return list.OrderBy(i => i.Id, StringComparer.Ordinal).ToList();
    }

    private static string? Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool Bool(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
