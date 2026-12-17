using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Vela.Application;
using Vela.Desktop.Net;
using Vela.Desktop.Plugins;
using Vela.Update;
namespace Vela.Desktop.Updates;

/// <summary>Where releases are read: the GitHub repository's latest release, its download addresses and its page.</summary>
internal sealed record UpdateEndpoints(string LatestApi, string DownloadPrefix, string ReleasesPage, Func<Uri, bool>? AlsoTrusted = null)
{
    internal const string Repository = "blivenwei/VELA-SLICER";
    internal static readonly UpdateEndpoints GitHub = new("https://api.github.com/repos/" + Repository + "/releases/latest",
        "https://github.com/" + Repository + "/releases/download/", "https://github.com/" + Repository + "/releases/latest");

#if VELA_UPDATE_TEST_HOOKS
    /// <summary>Test builds only: a local fake of the GitHub release API (http://127.0.0.1:&lt;port&gt;/), see build-packages.ps1 -UpdateTestHooks.</summary>
    internal const string TestFeedVariable = "VELA_UPDATE_TEST_FEED";
#endif

    internal static UpdateEndpoints Current
    {
        get
        {
#if VELA_UPDATE_TEST_HOOKS
            if (Environment.GetEnvironmentVariable(TestFeedVariable) is { Length: > 0 } feed && Uri.TryCreate(feed.TrimEnd('/') + "/", UriKind.Absolute, out var b)
                && b.IsLoopback && b.Scheme == Uri.UriSchemeHttp)
                return new(b + "repos/" + Repository + "/releases/latest", b + Repository + "/releases/download/", b + Repository + "/releases/latest",
                    u => u.IsLoopback && u.Scheme == Uri.UriSchemeHttp && u.Port == b.Port);
#endif
            return GitHub;
        }
    }
}

/// <summary>The latest release as GitHub lists it.</summary>
internal sealed record ReleaseInfo(UpdateVersion Version, string Tag, string PageUrl, DateTimeOffset? Published, string Body, IReadOnlyDictionary<string, StoreAsset> Assets);

internal enum CheckKind { UpToDate, Available, Skipped, Failed, NotChecked }

internal sealed record CheckResult(CheckKind Kind, ReleaseInfo? Release, StoreProblem Problem = StoreProblem.None, int Status = 0, DateTimeOffset? RetryAfter = null, string? Detail = null);

/// <summary>How a found release can be installed: in place from the changed files, or only by downloading it from the release page
/// (the reason says why, in words for the log and the dialog).</summary>
internal enum OfferKind { Files, PageOnly }

internal enum PageOnlyReason { None, InstallerRequired, NotInstalledRelease, NoManifest, BadSignature, TooOld, NoUpdater, Unsupported, Problem }

/// <summary>A release prepared for the dialog: what it needs (files to fetch and how many bytes), or why it can only be downloaded by hand.</summary>
internal sealed record UpdateOffer(ReleaseInfo Release, OfferKind Kind, PageOnlyReason Reason, ReleaseManifest? Manifest, byte[]? ManifestBytes, string? Signature,
    UpdatePlan? Plan, IReadOnlyList<UpdateDownload.Group>? Groups, bool WholePackage, long DownloadBytes, bool AlreadyStaged, string? Detail = null);

internal sealed record UpdateDownloadResult(bool Success, StoreProblem Problem, string? Detail = null);

/// <summary>What the app does at exit: start the updater, which applies the staged release and (with <see cref="Relaunch"/>) starts the new version.</summary>
internal sealed record PendingUpdate(UpdateVersion Version, bool Relaunch);

/// <summary>
/// The in-app update (D-PKG-003): reads the latest GitHub release (ETag, at most once a day automatically), decides whether the changed
/// files can be installed in place (manifest from the project's release, signed when this build trusts a key; installed release with its own manifest, reachable version, no installer change)
/// or only the release page can be offered (as Bambu Studio / OrcaSlicer do), downloads the changed files out of the portable zip with
/// range requests into the state folder, and hands over to Vela.Updater.exe when the app exits.
/// </summary>
internal sealed class AppUpdateService
{
    private static AppUpdateService? current;
    internal static AppUpdateService Current => current ??= new AppUpdateService(AppContext.BaseDirectory, DataRoot.Root);
    internal static void ResetForTests(AppUpdateService? service) => current = service;

    internal const long MaxReleaseJson = 2L * 1024 * 1024, MaxSignature = 4096;
    private readonly GitHubHttp http;
    private readonly string program;
    private readonly string dataRoot;
    private readonly Func<DateTimeOffset> now;
    private readonly IReadOnlyList<string> keys;
    private string? stateFolder;
    private bool? writable;

    internal AppUpdateService(string programFolder, string dataRoot, HttpMessageHandler? handler = null, Func<DateTimeOffset>? clock = null,
        UpdateEndpoints? endpoints = null, IReadOnlyList<string>? trustedKeys = null, UpdateVersion? currentVersion = null)
    {
        program = Path.TrimEndingDirectorySeparator(Path.GetFullPath(programFolder));
        this.dataRoot = dataRoot;
        now = clock ?? (() => DateTimeOffset.Now);
        Endpoints = endpoints ?? UpdateEndpoints.Current;
        keys = trustedKeys ?? UpdateKeys.Trusted;
        http = new GitHubHttp("VelaSlicer-Update/1.0", handler, now, Endpoints.AlsoTrusted);
        Installed = ProgramFolder.Installed(program);
        CurrentVersion = currentVersion ?? Installed?.Version ?? AssemblyProductVersion();
        Preferences = new UpdatePreferences(Path.Combine(dataRoot, "preferences.json"));
    }

    internal UpdateEndpoints Endpoints { get; }
    internal UpdateVersion CurrentVersion { get; }
    /// <summary>The program folder's own manifest; null for a development build (never updated in place).</summary>
    internal ReleaseManifest? Installed { get; }
    internal UpdatePreferences Preferences { get; }
    internal string ProgramFolderPath => program;
    internal TimeSpan AnswerTimeout { get; init; } = TimeSpan.FromSeconds(30);
    internal TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>While the app stays open, the automatic check runs again after this long (D-PKG-003 v0.4: every start checks once).</summary>
    internal static readonly TimeSpan RecheckInterval = TimeSpan.FromHours(24);

    /// <summary>Set by "Restart and update" / "Update when I close"; Program.Main starts the updater with it after the app has exited.</summary>
    internal static PendingUpdate? PendingApply { get; set; }

    /// <summary>Windows only: a macOS program folder sits inside the signed .app bundle, where no file may be added (the bundle's seal
    /// breaks), so its update state lives in the per-user folder.</summary>
    internal bool ProgramWritable => writable ??= OperatingSystem.IsWindows() && ProgramFolder.IsWritable(program);
    internal string StateFolder => stateFolder ??= UpdateLayout.StateFolder(program, ProgramWritable);
    private string CachePath => Path.Combine(dataRoot, "update", "latest-release.json");

    internal static UpdateVersion AssemblyProductVersion() =>
        UpdateVersion.TryParse(ProductRelease.AssemblyVersion, out var v) ? v : new UpdateVersion(0, 0, 0);

    // ---- check ----

    /// <summary>Whether the automatic check runs: "Check for updates at start-up" is on. It runs at every start and then every
    /// <see cref="RecheckInterval"/> while the app stays open (D-PKG-003 v0.4, owner 12-16: the once-a-day limit hid a release published
    /// after a same-day start). The time of the last check is still recorded, not used to skip one.</summary>
    internal bool AutomaticCheckEnabled() => Preferences.Load().CheckAtStartup;

    /// <summary>Reads the latest release. <paramref name="manual"/>: "Check for updates" (a skipped version is still offered, as Bambu Studio
    /// does when the user asks).</summary>
    internal async Task<CheckResult> CheckAsync(bool manual, CancellationToken ct)
    {
        CheckResult result;
        try
        {
            var release = await ReadLatestAsync(ct).ConfigureAwait(false);
            if (release is null) result = new(CheckKind.UpToDate, null);
            else if (release.Version <= CurrentVersion) result = new(CheckKind.UpToDate, release);
            // macOS is only offered a release that carries its disk image: the release page is all a Mac copy can use.
            else if (!PlatformBuildPublished(release)) result = new(CheckKind.UpToDate, null);
            else if (!manual && Preferences.Load().SkipVersion is { } skip && UpdateVersion.TryParse(skip, out var skipped) && release.Version <= skipped)
                result = new(CheckKind.Skipped, release);
            else result = new(CheckKind.Available, release);
        }
        catch (GitHubHttpException ex) { result = new(CheckKind.Failed, null, ex.Problem, ex.Status, ex.Retry, ex.Message); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { result = new(CheckKind.Failed, null, StoreProblem.Timeout); }
        catch (OperationCanceledException) { return new(CheckKind.NotChecked, null, StoreProblem.Cancelled); }   // the app is closing
        catch (HttpRequestException ex) { result = new(CheckKind.Failed, null, StoreProblem.Offline, 0, null, ex.Message); }
        catch (JsonException ex) { result = new(CheckKind.Failed, null, StoreProblem.Server, 0, null, ex.Message); }
        if (result.Kind != CheckKind.Failed)
        {
            var saved = Preferences.SetLastCheck(now());
            if (!saved.IsSuccess) Vela.Application.Diagnostics.AppLog.Warning("update", "last check time not saved: " + saved.Message);
        }
        Vela.Application.Diagnostics.AppLog.Info("update", "check (" + (manual ? "manual" : "automatic") + "): " + result.Kind + " " + result.Release?.Version
            + " current " + CurrentVersion + (result.Problem != StoreProblem.None ? " " + result.Problem + " " + result.Status + " " + result.Detail : ""));
        return result;
    }

    /// <summary>Windows: always (the release page or the in-place update covers it). macOS: the release lists
    /// <see cref="ReleaseManifest.MacDiskImageAssetName"/>. Other systems: never (no build is published for them).</summary>
    internal static bool PlatformBuildPublished(ReleaseInfo release) =>
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() && release.Assets.ContainsKey(ReleaseManifest.MacDiskImageAssetName(release.Version));

    private sealed record CachedRelease(string? ETag, string Body);

    private async Task<ReleaseInfo?> ReadLatestAsync(CancellationToken ct)
    {
        var cached = ReadCache();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(AnswerTimeout);
        string body;
        using (var response = await http.SendAsync(Endpoints.LatestApi, cached?.ETag, timeout.Token).ConfigureAwait(false))
        {
            if (response.StatusCode == HttpStatusCode.NotModified && cached is not null) body = cached.Body;
            else if (response.StatusCode == HttpStatusCode.NotFound) return null;   // no release yet
            else
            {
                await http.CheckAsync(response, timeout.Token).ConfigureAwait(false);
                body = await GitHubHttp.ReadTextAsync(response, MaxReleaseJson, timeout.Token).ConfigureAwait(false);
                WriteCache(new(response.Headers.ETag?.ToString(), body));
            }
        }
        return ParseRelease(body, Endpoints);
    }

    /// <summary>The release when it is a product release: tag v&lt;version&gt;, not a draft or prerelease, assets at the repository's own
    /// download address for that tag; null otherwise.</summary>
    internal static ReleaseInfo? ParseRelease(string json, UpdateEndpoints endpoints)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;
        var tag = Str(root, "tag_name");
        if (tag is null || !tag.StartsWith('v') || Bool(root, "draft") || Bool(root, "prerelease") || !UpdateVersion.TryParse(tag, out var version) || tag != "v" + version) return null;
        var assets = new Dictionary<string, StoreAsset>(StringComparer.Ordinal);
        if (root.TryGetProperty("assets", out var list) && list.ValueKind == JsonValueKind.Array)
            foreach (var a in list.EnumerateArray())
            {
                var name = Str(a, "name") ?? "";
                var url = Str(a, "browser_download_url") ?? "";
                var size = a.ValueKind == JsonValueKind.Object && a.TryGetProperty("size", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var n) ? n : -1;
                // Only the repository's own address for this tag and name: never a file elsewhere.
                if (url != endpoints.DownloadPrefix + Uri.EscapeDataString(tag) + "/" + Uri.EscapeDataString(name)) continue;
                assets[name] = new StoreAsset(name, url, size, Str(a, "digest"));
            }
        var page = Str(root, "html_url");
        if (page is null || !(GitHubHttp.Trusted(page) || (endpoints.AlsoTrusted is { } t && Uri.TryCreate(page, UriKind.Absolute, out var pu) && t(pu))))
            page = endpoints.ReleasesPage;
        DateTimeOffset? published = DateTimeOffset.TryParse(Str(root, "published_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var p) ? p : null;
        return new ReleaseInfo(version, tag, page, published, Str(root, "body") ?? "", assets);
    }

    private CachedRelease? ReadCache()
    {
        try
        {
            if (!File.Exists(CachePath) || new FileInfo(CachePath).Length > MaxReleaseJson * 2) return null;
            using var document = JsonDocument.Parse(File.ReadAllBytes(CachePath));
            var r = document.RootElement;
            return Str(r, "body") is { } body ? new CachedRelease(Str(r, "etag"), body) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    private void WriteCache(CachedRelease c)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
            var temp = CachePath + ".tmp";
            using (var file = File.Create(temp))
            using (var w = new Utf8JsonWriter(file))
            {
                w.WriteStartObject();
                if (c.ETag is not null) w.WriteString("etag", c.ETag);
                w.WriteString("body", c.Body);
                w.WriteEndObject();
            }
            File.Move(temp, CachePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Vela.Application.Diagnostics.AppLog.Warning("update", "release cache not saved: " + ex.Message); }
    }

    // ---- prepare ----

    /// <summary>Works out how <paramref name="release"/> can be installed. Any reason the changed files cannot be installed in place turns
    /// the offer into "open the release page" (logged), never into an error for the user.</summary>
    internal async Task<UpdateOffer> PrepareAsync(ReleaseInfo release, CancellationToken ct)
    {
        UpdateOffer PageOnly(PageOnlyReason reason, string? detail = null, ReleaseManifest? manifest = null)
        {
            Vela.Application.Diagnostics.AppLog.Info("update", release.Version + ": release page only (" + reason + (detail is null ? "" : ": " + detail) + ")");
            return new(release, OfferKind.PageOnly, reason, manifest, null, null, null, null, false, 0, false, detail);
        }
        if (!OperatingSystem.IsWindows()) return PageOnly(PageOnlyReason.Unsupported);
        if (Installed is null) return PageOnly(PageOnlyReason.NotInstalledRelease, "no " + ReleaseManifest.InstalledFileName + " in " + program);
        if (!File.Exists(Path.Combine(program, ReleaseManifest.UpdaterExe))) return PageOnly(PageOnlyReason.NoUpdater);
        // The signature is fetched only when this build trusts a key (D-PKG-003 3, owner 12-15: releases are not signed while
        // UpdateKeys.Release is empty; the manifest still comes only from the project's own release download address, ParseRelease).
        var signed = UpdateSignature.Required(keys);
        StoreAsset? signatureAsset = null;
        if (!release.Assets.TryGetValue(ReleaseManifest.ManifestAssetName(release.Version), out var manifestAsset)
            || signed && !release.Assets.TryGetValue(ReleaseManifest.SignatureAssetName(release.Version), out signatureAsset))
            return PageOnly(PageOnlyReason.NoManifest);
        try
        {
            var manifestBytes = (await http.FetchAsync(manifestAsset.Url, null, ReleaseManifest.MaxBytes, null, AnswerTimeout, StallTimeout, ct).ConfigureAwait(false)).Bytes!;
            var signature = signatureAsset is null ? null
                : System.Text.Encoding.UTF8.GetString((await http.FetchAsync(signatureAsset.Url, null, MaxSignature, null, AnswerTimeout, StallTimeout, ct).ConfigureAwait(false)).Bytes!);
            if (!UpdateSignature.Accepts(manifestBytes, signature, keys, out var keyId)) return PageOnly(PageOnlyReason.BadSignature);
            if (!ReleaseManifest.TryParse(manifestBytes, out var manifest, out var problem)) return PageOnly(PageOnlyReason.BadSignature, problem);
            if (manifest!.Version != release.Version) return PageOnly(PageOnlyReason.BadSignature, "manifest is for " + manifest.Version);
            if (manifest.InstallerRequired) return PageOnly(PageOnlyReason.InstallerRequired, null, manifest);
            if (CurrentVersion < manifest.MinFrom) return PageOnly(PageOnlyReason.TooOld, "needs " + manifest.MinFrom, manifest);
            if (manifest.Portable is not { } portable || !release.Assets.TryGetValue(portable.Name, out var zipAsset) || zipAsset.Size != portable.Size)
                return PageOnly(PageOnlyReason.NoManifest, "the portable package is missing or its size differs", manifest);
            Vela.Application.Diagnostics.AppLog.Info("update", release.Version + (signed ? ": manifest signed by key " + keyId : ": manifest not signed (this build trusts no key)") + ", " + manifest.Files.Count + " files");

            var staging = UpdateLayout.Staging(StateFolder, release.Version);
            var (plan, missing) = await Task.Run(() =>
            {
                var p = ProgramFolder.Plan(program, manifest, Installed, ct);
                return (p, UpdateDownload.Missing(staging, p.Blobs, ct));
            }, ct).ConfigureAwait(false);
            if (missing.Count == 0)
            {
                // Ready only when the same manifest was staged completely; otherwise the download writes it (nothing to fetch).
                var staged = File.Exists(Path.Combine(staging, UpdateLayout.ReadyMarker)) && File.Exists(UpdateLayout.StagedManifest(staging))
                    && File.ReadAllBytes(UpdateLayout.StagedManifest(staging)).AsSpan().SequenceEqual(manifestBytes)
                    // Unsigned (no trusted key): a .sig left in the folder is never read.
                    && (signature is null || File.Exists(UpdateLayout.StagedSignature(staging)) && File.ReadAllText(UpdateLayout.StagedSignature(staging)) == signature);
                return new(release, OfferKind.Files, PageOnlyReason.None, manifest, manifestBytes, signature, plan, [], false, 0, staged);
            }
            ZipIndex? index = null;
            try { index = await ZipIndex.ReadAsync(portable.Size, RangeFetcher(zipAsset.Url, strict: true), ct).ConfigureAwait(false); }
            catch (RangeUnsupportedException) { }
            catch (InvalidDataException ex) { return PageOnly(PageOnlyReason.Problem, "portable package index: " + ex.Message, manifest); }
            if (index is null)
                return new(release, OfferKind.Files, PageOnlyReason.None, manifest, manifestBytes, signature, plan, null, true, portable.Size, false);
            var groups = UpdateDownload.Plan(index, missing);
            return new(release, OfferKind.Files, PageOnlyReason.None, manifest, manifestBytes, signature, plan, groups, false, groups.Sum(g => g.Length), false);
        }
        catch (GitHubHttpException ex) { return PageOnly(PageOnlyReason.Problem, ex.Problem + " " + ex.Status + " " + ex.Message); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return PageOnly(PageOnlyReason.Problem, "timeout"); }
        catch (HttpRequestException ex) { return PageOnly(PageOnlyReason.Problem, ex.Message); }
        catch (InvalidDataException ex) { return PageOnly(PageOnlyReason.Problem, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return PageOnly(PageOnlyReason.Problem, ex.Message); }
    }

    private sealed class RangeUnsupportedException() : Exception("the server does not answer range requests");

    private RangeFetcher RangeFetcher(string url, bool strict) => async (offset, count, destination, ct) =>
    {
        if (!await http.FetchRangeAsync(url, offset, count, destination, AnswerTimeout, StallTimeout, ct).ConfigureAwait(false))
            throw strict ? new RangeUnsupportedException() : new GitHubHttpException(StoreProblem.Server, 200, null, "range request answered with the whole file");
    };

    // ---- download ----

    /// <summary>Downloads what <paramref name="offer"/> needs into the staging folder: the manifest and its signature, then the changed files
    /// (range requests, or the whole portable package checked against the manifest when ranges are not answered). Ends with the "ready"
    /// marker; <see cref="Staged"/> finds it.</summary>
    internal async Task<UpdateDownloadResult> DownloadAsync(UpdateOffer offer, IProgress<(long Done, long Total)>? progress, CancellationToken ct)
    {
        if (offer.Kind != OfferKind.Files || offer.Manifest is null || offer.ManifestBytes is null || offer.Plan is null
            || offer.Signature is null && UpdateSignature.Required(keys))
            return new(false, StoreProblem.Mismatch, "not a file update");
        var staging = UpdateLayout.Staging(StateFolder, offer.Release.Version);
        string? wholeZip = null;
        try
        {
            Directory.CreateDirectory(staging);
            UpdateDownload.TryDelete(Path.Combine(staging, UpdateLayout.ReadyMarker));
            await File.WriteAllBytesAsync(UpdateLayout.StagedManifest(staging), offer.ManifestBytes, ct).ConfigureAwait(false);
            // An unsigned release (no trusted key) stages no signature; one left by an earlier attempt is removed.
            if (offer.Signature is null) UpdateDownload.TryDelete(UpdateLayout.StagedSignature(staging));
            else await File.WriteAllTextAsync(UpdateLayout.StagedSignature(staging), offer.Signature, ct).ConfigureAwait(false);
            var missing = await Task.Run(() => UpdateDownload.Missing(staging, offer.Plan.Blobs, ct), ct).ConfigureAwait(false);
            if (missing.Count > 0)
            {
                var portable = offer.Manifest.Portable!;
                var url = offer.Release.Assets[portable.Name].Url;
                if (offer.WholePackage || offer.Groups is null)
                {
                    wholeZip = Path.Combine(staging, "portable.zip.part");
                    UpdateDownload.TryDelete(wholeZip);
                    var fetched = await http.FetchAsync(url, wholeZip, portable.Size, progress, AnswerTimeout, StallTimeout, ct).ConfigureAwait(false);
                    if (fetched.Length != portable.Size || fetched.Sha256 != portable.Sha256) return new(false, StoreProblem.Mismatch, "the portable package differs from the manifest");
                    var fromFile = UpdateDownload.FromFile(wholeZip);
                    var index = await ZipIndex.ReadAsync(portable.Size, fromFile, ct).ConfigureAwait(false);
                    var groups = UpdateDownload.Plan(index, missing);
                    await Task.Run(() => UpdateDownload.FetchAsync(staging, groups, fromFile, null, ct), ct).ConfigureAwait(false);
                }
                else
                {
                    // Groups were planned for the blobs missing at prepare time; any of them staged since is fetched again (harmless).
                    var groups = offer.Groups.Where(g => g.Items.Any(i => missing.Any(m => m.Sha256 == i.File.Sha256))).ToList();
                    await UpdateDownload.FetchAsync(staging, groups, RangeFetcher(url, strict: false), progress, ct).ConfigureAwait(false);
                }
            }
            var left = await Task.Run(() => UpdateDownload.Missing(staging, offer.Plan.Blobs, ct), ct).ConfigureAwait(false);
            if (left.Count > 0) return new(false, StoreProblem.Mismatch, left.Count + " files still missing (first: " + left[0].Path + ")");
            await File.WriteAllTextAsync(Path.Combine(staging, UpdateLayout.ReadyMarker), offer.Release.Version.ToString(), ct).ConfigureAwait(false);
            Vela.Application.Diagnostics.AppLog.Info("update", offer.Release.Version + " downloaded to " + staging);
            return new(true, StoreProblem.None);
        }
        catch (GitHubHttpException ex) { return Failed(ex.Problem, ex.Message); }
        catch (OperationCanceledException) { return Failed(ct.IsCancellationRequested ? StoreProblem.Cancelled : StoreProblem.Timeout, null); }
        catch (HttpRequestException ex) { return Failed(StoreProblem.Offline, ex.Message); }
        catch (InvalidDataException ex) { return Failed(StoreProblem.Mismatch, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Failed(StoreProblem.Disk, ex.Message); }
        finally { if (wholeZip is not null) UpdateDownload.TryDelete(wholeZip); }

        UpdateDownloadResult Failed(StoreProblem problem, string? detail)
        {
            Vela.Application.Diagnostics.AppLog.Warning("update", "download of " + offer.Release.Version + " failed: " + problem + " " + detail);
            return new(false, problem, detail);
        }
    }

    /// <summary>A completely downloaded release newer than this version, or null.</summary>
    internal UpdateVersion? Staged()
    {
        try
        {
            var root = Path.Combine(StateFolder, UpdateLayout.StagingFolderName);
            if (!Directory.Exists(root)) return null;
            UpdateVersion? best = null;
            foreach (var dir in Directory.GetDirectories(root))
            {
                if (!UpdateVersion.TryParse(Path.GetFileName(dir), out var v) || v <= CurrentVersion) continue;
                if (!File.Exists(Path.Combine(dir, UpdateLayout.ReadyMarker))) continue;
                var manifest = File.ReadAllBytes(UpdateLayout.StagedManifest(dir));
                // The signature file is read only when this build trusts a key (unsigned releases stage none).
                var signature = UpdateSignature.Required(keys) && File.Exists(UpdateLayout.StagedSignature(dir)) ? File.ReadAllText(UpdateLayout.StagedSignature(dir)) : null;
                if (!UpdateSignature.Accepts(manifest, signature, keys, out _)) continue;
                // Only a manifest that parses and is the folder's own version counts (a damaged one is not offered as downloaded).
                if (!ReleaseManifest.TryParse(manifest, out var parsed, out _) || parsed!.Version != v) continue;
                if (best is null || v > best) best = v;
            }
            return best;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Deletes staged releases this version has reached or passed (left by an earlier update).</summary>
    internal void CleanStaging()
    {
        try
        {
            var root = Path.Combine(StateFolder, UpdateLayout.StagingFolderName);
            if (!Directory.Exists(root)) return;
            foreach (var dir in Directory.GetDirectories(root))
                if (!UpdateVersion.TryParse(Path.GetFileName(dir), out var v) || v <= CurrentVersion) Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Vela.Application.Diagnostics.AppLog.Warning("update", "old downloads not deleted: " + ex.Message); }
    }

    /// <summary>"Skip this version": not offered again until a newer one is out (a check the user asks for still shows it).</summary>
    internal bool Skip(UpdateVersion version)
    {
        var saved = Preferences.SetSkip(version.ToString());
        if (!saved.IsSuccess) Vela.Application.Diagnostics.AppLog.Warning("update", "skip not saved: " + saved.Message);
        return saved.IsSuccess;
    }

    // ---- handing over to the updater ----

    /// <summary>Starts a copy of Vela.Updater.exe from the temporary folder (so it may replace the program's own files) to apply
    /// <paramref name="pending"/> once this process (<paramref name="pid"/>) has exited. <paramref name="relaunchArgs"/>: how to start the
    /// app again (the data folder given on the command line, safe mode).</summary>
    internal bool LaunchUpdater(PendingUpdate pending, int pid, IReadOnlyList<string> relaunchArgs, string language)
    {
        var args = new List<string> { "apply", "--version", pending.Version.ToString(), "--wait-pid", pid.ToString(CultureInfo.InvariantCulture) };
        if (pending.Relaunch) args.Add("--relaunch");
        foreach (var a in relaunchArgs) { args.Add("--relaunch-arg"); args.Add(a); }
        return StartUpdater(args, language);
    }

    /// <summary>Starts the updater in <c>watch</c> mode for this process: it rolls the update back if this version ends with an error
    /// before its window is up (an update applied while the app was closed).</summary>
    internal bool LaunchWatcher(int pid, IReadOnlyList<string> relaunchArgs, string language)
    {
        var args = new List<string> { "watch", "--version", CurrentVersion.ToString(), "--pid", pid.ToString(CultureInfo.InvariantCulture) };
        foreach (var a in relaunchArgs) { args.Add("--relaunch-arg"); args.Add(a); }
        return StartUpdater(args, language);
    }

    /// <summary>Starts the updater in <c>recover</c> mode: an update was interrupted (power cut); it puts the previous version back and
    /// starts it.</summary>
    internal bool LaunchRecovery(int pid, IReadOnlyList<string> relaunchArgs, string language)
    {
        var args = new List<string> { "recover", "--wait-pid", pid.ToString(CultureInfo.InvariantCulture), "--relaunch" };
        foreach (var a in relaunchArgs) { args.Add("--relaunch-arg"); args.Add(a); }
        return StartUpdater(args, language);
    }

    private bool StartUpdater(List<string> args, string language)
    {
        var source = Path.Combine(program, ReleaseManifest.UpdaterExe);
        // An update cut off half way may have moved the updater itself into the backup: take it from there.
        if (!File.Exists(source) && Directory.Exists(UpdateLayout.WorkFolder(program)))
            source = Directory.GetDirectories(UpdateLayout.WorkFolder(program), "backup-*").Select(d => Path.Combine(d, ReleaseManifest.UpdaterExe)).FirstOrDefault(File.Exists) ?? source;
        try
        {
            var folder = Path.Combine(Path.GetTempPath(), TempPrefix + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(folder);
            var copy = Path.Combine(folder, ReleaseManifest.UpdaterExe);
            File.Copy(source, copy);
            var start = new ProcessStartInfo(copy) { UseShellExecute = false, WorkingDirectory = folder };
            foreach (var a in args) start.ArgumentList.Add(a);
            start.ArgumentList.Add("--program"); start.ArgumentList.Add(program);
            start.ArgumentList.Add("--state"); start.ArgumentList.Add(StateFolder);
            start.ArgumentList.Add("--lang"); start.ArgumentList.Add(language);
            using var process = Process.Start(start);
            Vela.Application.Diagnostics.AppLog.Info("update", "updater started (" + args[0] + ", pid " + process?.Id + ")");
            return process is not null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("update", "updater not started: " + ex.Message);
            return false;
        }
    }

    internal const string TempPrefix = "vela-updater-";

    /// <summary>Copies of the updater left in the temporary folder by earlier updates (a running one is locked and stays).</summary>
    internal static void CleanTemporaryCopies()
    {
        try
        {
            foreach (var dir in Directory.GetDirectories(Path.GetTempPath(), TempPrefix + "*"))
                try { if (Directory.GetLastWriteTimeUtc(dir) < DateTime.UtcNow.AddHours(-1)) Directory.Delete(dir, recursive: true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    // ---- after an update ----

    /// <summary>The last update of this folder per its journal: applied to this version and not yet confirmed. Cheap when there was none.</summary>
    internal bool AwaitingConfirmation
    {
        get
        {
            var journal = Path.Combine(UpdateLayout.WorkFolder(program), UpdateLayout.JournalFile);
            if (!File.Exists(journal)) return false;
            var last = new UpdateApplier(program, keys).LastUpdate;
            return last is { State: "applied" } l && l.To == CurrentVersion && !UpdateState.IsConfirmed(StateFolder, CurrentVersion);
        }
    }

    /// <summary>An update or a rollback was interrupted half way (its journal says "applying" or "rolling-back"). An unreadable journal is
    /// not "interrupted" here (the updater could not act on it either; the app starts and the next update refuses to delete the backup).</summary>
    internal bool Interrupted
    {
        get
        {
            var journal = Path.Combine(UpdateLayout.WorkFolder(program), UpdateLayout.JournalFile);
            return File.Exists(journal) && new UpdateApplier(program, keys).LastUpdate is { State: "applying" or "rolling-back" };
        }
    }

    /// <summary>The recovery is tried at most once in <see cref="RecoveryInterval"/>: a recovery that keeps failing must not stop the app
    /// from starting (each start would hand over to the updater and end).</summary>
    internal static readonly TimeSpan RecoveryInterval = TimeSpan.FromMinutes(10);

    internal bool RecoveryTriedRecently()
    {
        var marker = Path.Combine(StateFolder, "recovery-tried");
        try
        {
            if (File.Exists(marker) && DateTime.UtcNow - File.GetLastWriteTimeUtc(marker) < RecoveryInterval) return true;
            Directory.CreateDirectory(StateFolder);
            File.WriteAllText(marker, DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Vela.Application.Diagnostics.AppLog.Warning("update", "recovery marker: " + ex.Message); }
        return false;
    }

    /// <summary>The window is up: this version started after an update.</summary>
    internal void ConfirmStarted()
    {
        if (!AwaitingConfirmation) return;
        try { UpdateState.WriteConfirmed(StateFolder, CurrentVersion); Vela.Application.Diagnostics.AppLog.Info("update", CurrentVersion + " started after the update"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Vela.Application.Diagnostics.AppLog.Warning("update", "start not confirmed: " + ex.Message); }
    }

    /// <summary>What the updater reported after the last run (shown once), or null.</summary>
    internal UpdateOutcome? TakeOutcome() => Directory.Exists(StateFolder) ? UpdateState.TakeOutcome(StateFolder) : null;

    private static string? Str(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private static bool Bool(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
