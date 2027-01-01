using System.Collections.Immutable;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Vela.Application.Tco.Safety;

public sealed class MoonrakerForbiddenRequestException(string message) : InvalidOperationException(message);

/// <summary>Read-only whitelist: only GET of printer / server info, queries of listed printer objects (configfile only with the settings
/// attribute), file lists and metadata of the gcodes / timelapse / camera roots, gcode_store, the webcam list, and thumbnail / cover images.
/// Everything else (other method, path, object, root, host, userinfo or fragment) throws. Uploads use a separate, explicit path, never
/// this client.</summary>
public static partial class MoonrakerReadOnlyPolicy
{
    public const string PrinterInfo = "/printer/info", ServerInfo = "/server/info", ObjectsQuery = "/printer/objects/query", FileList = "/server/files/list", FileRoots = "/server/files/roots";
    public const string WebcamList = "/server/webcams/list", FileMetadata = "/server/files/metadata", GcodeStore = "/server/gcode_store", GcodeFiles = "/server/files/gcodes/";
    /// <summary>Job history, only as <c>limit=N&amp;order=desc</c> with N 1..50.</summary>
    public const string JobHistory = "/server/history/list";
    public const int MaximumHistoryLimit = 50;
    public const string ConfigFile = "configfile";
    public static ImmutableHashSet<string> FixedObjects { get; } =
        ImmutableHashSet.Create(StringComparer.Ordinal, "print_stats", "heater_bed", "toolhead", "gcode_move", "virtual_sdcard", "webhooks",
            "display_status", "print_task_config", "fan", "idle_timeout", "machine_state_manager",
            // cancelled objects (read only; the EXCLUDE_OBJECT commands stay refused)
            "exclude_object",
            // the head's actual position for the live view (read only)
            "motion_report",
            // what the printer keeps for going on after a pause (read only)
            "gcode_macro INNER_RESUME", "gcode_macro SET_PRINT_STATS_INFO", "gcode_macro AUTO_FEEDING_BATCH", "pause_resume",
            // what the feeders hold (read only)
            "filament_feed left", "filament_feed right");

    [GeneratedRegex("^extruder([1-9][0-9]?)?$", RegexOptions.CultureInvariant)] private static partial Regex ExtruderName();
    [GeneratedRegex("^(fan_generic|heater_fan|led|temperature_sensor) [a-z0-9_]{1,48}$", RegexOptions.CultureInvariant)] private static partial Regex NamedObject();
    [GeneratedRegex("^[a-z_][a-z0-9_]{0,63}(,[a-z_][a-z0-9_]{0,63}){0,31}$", RegexOptions.CultureInvariant)] private static partial Regex AttributeList();

    public static bool IsAllowedObject(string name) => FixedObjects.Contains(name) || ExtruderName().IsMatch(name) || NamedObject().IsMatch(name);

    public static string EncodeObjectName(string name) => name.Replace(" ", "%20", StringComparison.Ordinal);

    /// <param name="gcodePiece">The request asks for one bounded byte range (<see cref="IsPiece"/>): only then a G-code file itself may be
    /// read, never as a whole.</param>
    public static void Check(HttpMethod method, Uri uri, Uri baseAddress, bool gcodePiece = false)
    {
        ArgumentNullException.ThrowIfNull(method); ArgumentNullException.ThrowIfNull(uri); ArgumentNullException.ThrowIfNull(baseAddress);
        if (method != HttpMethod.Get) throw new MoonrakerForbiddenRequestException("Moonraker method " + method + " is not allowed; the client is read-only.");
        if (!uri.IsAbsoluteUri || Uri.Compare(uri, baseAddress, UriComponents.SchemeAndServer, UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) != 0)
            throw new MoonrakerForbiddenRequestException("Moonraker request leaves the configured printer address.");
        if (uri.UserInfo.Length != 0 || uri.Fragment.Length != 0) throw new MoonrakerForbiddenRequestException("Moonraker request has user info or a fragment.");
        // Compare the raw (escaped) path so that %2e%2e or encoded slashes cannot pass as another endpoint.
        string path = uri.AbsolutePath, query = uri.Query.Length > 0 ? uri.Query[1..] : "";
        if (uri.OriginalString.Contains("..", StringComparison.Ordinal) || path.Contains("//", StringComparison.Ordinal))
            throw new MoonrakerForbiddenRequestException("Moonraker path is not canonical.");
        if (path.StartsWith(GcodeFiles, StringComparison.Ordinal) || path.StartsWith("/server/files/timelapse/", StringComparison.Ordinal))
        {
            var prefix = path.StartsWith(GcodeFiles, StringComparison.Ordinal) ? GcodeFiles : "/server/files/timelapse/";
            if (gcodePiece && query.Length == 0 && prefix == GcodeFiles && DecodeFileName(path[prefix.Length..]) is { } file && file.EndsWith(".gcode", StringComparison.OrdinalIgnoreCase)) return;
            if (query.Length != 0 || !IsThumbnailPath(path[prefix.Length..])) throw new MoonrakerForbiddenRequestException("Only thumbnail images may be read from storage roots.");
            return;
        }
        if (path.StartsWith(CameraFiles, StringComparison.Ordinal))
        {
            if (query.Length != 0 || !IsRecordingCoverPath(path[CameraFiles.Length..])) throw new MoonrakerForbiddenRequestException("Only recording covers may be read from the camera root.");
            return;
        }
        if (path.Contains('%')) throw new MoonrakerForbiddenRequestException("Moonraker path is not canonical.");
        switch (path)
        {
            case PrinterInfo or ServerInfo or WebcamList or FileRoots:
                if (query.Length != 0) throw new MoonrakerForbiddenRequestException(path + " takes no query.");
                return;
            case FileMetadata:
                if (!query.StartsWith("filename=", StringComparison.Ordinal) || DecodeFileName(query["filename=".Length..]) is null)
                    throw new MoonrakerForbiddenRequestException("File metadata needs exactly one canonical filename.");
                return;
            case JobHistory:
                if (!(query.StartsWith("limit=", StringComparison.Ordinal) && query.EndsWith("&order=desc", StringComparison.Ordinal)
                    && int.TryParse(query["limit=".Length..^"&order=desc".Length], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var limit)
                    && limit is >= 1 and <= MaximumHistoryLimit
                    && query == "limit=" + limit.ToString(System.Globalization.CultureInfo.InvariantCulture) + "&order=desc"))
                    throw new MoonrakerForbiddenRequestException("Job history is only read as limit=1..50&order=desc.");
                return;
            case GcodeStore:
                if (query.Length != 0 && !(query.StartsWith("count=", StringComparison.Ordinal) && int.TryParse(query[6..], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var count) && count is >= 1 and <= 1000 && query[6..] == count.ToString(System.Globalization.CultureInfo.InvariantCulture)))
                    throw new MoonrakerForbiddenRequestException("gcode_store takes only count=1..1000.");
                return;
            case ObjectsQuery:
                CheckObjects(query);
                return;
            case FileList:
                if (query.Length != 0 && query != "root=gcodes" && query != "root=timelapse" && query != "root=camera") throw new MoonrakerForbiddenRequestException("Only model and timelapse roots may be listed.");
                return;
            default:
                throw new MoonrakerForbiddenRequestException("Moonraker endpoint " + path + " is not in the read-only whitelist.");
        }
    }

    public const int MaximumPieceBytes = 2 * 1024 * 1024;

    public static bool IsPiece(RangeHeaderValue? range) =>
        range is { Unit: "bytes", Ranges.Count: 1 } && range.Ranges.First() is { From: >= 0 and var from, To: { } to } && to >= from && to - from < MaximumPieceBytes;

    /// <summary>A gcodes file name as Moonraker takes it: the decoded name, or null unless it is canonical (re-encodes to the same text),
    /// relative, without empty, "." or ".." segments, backslashes or control characters.</summary>
    public static string? DecodeFileName(string encoded)
    {
        if (encoded.Length is 0 or > 1024) return null;
        string decoded;
        try { decoded = Uri.UnescapeDataString(encoded); } catch (UriFormatException) { return null; }
        if (EncodeFileName(decoded) != encoded) return null;
        var segments = decoded.Split('/');
        if (segments.Any(s => s.Length == 0 || s is "." or ".." || s.Contains('\\') || s.Any(char.IsControl))) return null;
        return decoded;
    }

    public static string EncodeFileName(string name) => string.Join('/', name.Split('/').Select(Uri.EscapeDataString));

    public const string CameraFiles = "/server/files/camera/";

    public static bool IsRecordingCoverPath(string escapedPath) =>
        DecodeFileName(escapedPath) is { } decoded && !decoded.Split('/').Any(s => s.StartsWith('.'))
        && decoded.EndsWith("_cover.jpg", StringComparison.OrdinalIgnoreCase);

    public static bool IsThumbnailPath(string escapedPath)
    {
        if (DecodeFileName(escapedPath) is not { } decoded) return false;
        var segments = decoded.Split('/');
        return segments.Length >= 2 && segments[^2] == ".thumbs" && Path.GetExtension(segments[^1]).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg";
    }

    private static void CheckObjects(string query)
    {
        if (query.Length == 0) throw new MoonrakerForbiddenRequestException("An objects query needs at least one object.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in query.Split('&'))
        {
            int eq = part.IndexOf('=');
            string name = eq < 0 ? part : part[..eq];
            // Named objects carry exactly one %20; any other escape is refused by the name patterns.
            int space = name.IndexOf("%20", StringComparison.Ordinal);
            if (space > 0 && name.IndexOf('%', space + 3) < 0 && name.IndexOf('%') == space) name = name[..space] + " " + name[(space + 3)..];
            if (name == ConfigFile)
            {
                // configfile only with its parsed settings (the tool change speeds); config and warnings stay out.
                if (eq < 0 || part[(eq + 1)..] != "settings") throw new MoonrakerForbiddenRequestException("configfile may only be queried for settings.");
                if (!seen.Add(name)) throw new MoonrakerForbiddenRequestException("Printer object '" + name + "' is repeated.");
                continue;
            }
            if (!IsAllowedObject(name)) throw new MoonrakerForbiddenRequestException("Printer object '" + name + "' is not in the read-only whitelist.");
            if (!seen.Add(name)) throw new MoonrakerForbiddenRequestException("Printer object '" + name + "' is repeated.");
            if (eq >= 0 && !AttributeList().IsMatch(part[(eq + 1)..])) throw new MoonrakerForbiddenRequestException("Invalid attribute list for '" + name + "'.");
        }
    }
}

/// <summary>Enforces <see cref="MoonrakerReadOnlyPolicy"/> on every request that reaches the network handler,
/// so a request cannot bypass the whitelist even through redirects or future helper methods.</summary>
internal sealed class MoonrakerReadOnlyGuardHandler(Uri baseAddress, HttpMessageHandler inner) : DelegatingHandler(inner)
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        MoonrakerReadOnlyPolicy.Check(request.Method, request.RequestUri ?? throw new MoonrakerForbiddenRequestException("Request has no URI."), baseAddress,
            MoonrakerReadOnlyPolicy.IsPiece(request.Headers.Range));
        if (request.Content is not null) throw new MoonrakerForbiddenRequestException("Read-only Moonraker requests carry no body.");
        return base.SendAsync(request, cancellationToken);
    }
    protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) =>
        throw new MoonrakerForbiddenRequestException("Synchronous Moonraker requests are not supported.");
}

/// <summary>Read-only Moonraker HTTP client: GET only, whitelisted endpoints only, per-request timeout, no retries, no redirects,
/// bounded responses. Returns the <c>result</c> object of the Moonraker envelope.</summary>
public sealed class MoonrakerReadOnlyClient : IDisposable
{
    public const int MaximumResponseBytes = 4 * 1024 * 1024;
    public static TimeSpan DefaultTimeout { get; } = TimeSpan.FromSeconds(5);
    private readonly HttpClient http;
    public Uri BaseAddress { get; }
    public TimeSpan Timeout { get; }

    /// <param name="baseAddress">http(s)://host[:port]/ of the printer; no path, query, user info.</param>
    /// <param name="innerHandler">Network handler; null creates one without redirects or cookies. Owned by the client.</param>
    public MoonrakerReadOnlyClient(Uri baseAddress, TimeSpan? timeout = null, HttpMessageHandler? innerHandler = null)
    {
        ArgumentNullException.ThrowIfNull(baseAddress);
        if (!baseAddress.IsAbsoluteUri || (baseAddress.Scheme != Uri.UriSchemeHttp && baseAddress.Scheme != Uri.UriSchemeHttps)
            || baseAddress.UserInfo.Length != 0 || baseAddress.AbsolutePath != "/" || baseAddress.Query.Length != 0 || baseAddress.Fragment.Length != 0)
            throw new ArgumentException("A plain http(s)://host[:port]/ printer address is required.", nameof(baseAddress));
        Timeout = timeout ?? DefaultTimeout;
        if (Timeout <= TimeSpan.Zero || Timeout > TimeSpan.FromMinutes(2)) throw new ArgumentOutOfRangeException(nameof(timeout));
        BaseAddress = baseAddress;
        var network = innerHandler ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = Timeout };
        http = new HttpClient(new MoonrakerReadOnlyGuardHandler(baseAddress, network), disposeHandler: true)
        { BaseAddress = baseAddress, Timeout = Timeout, MaxResponseContentBufferSize = MaximumResponseBytes };
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    public Task<JsonElement> GetPrinterInfoAsync(CancellationToken ct = default) => GetAsync(MoonrakerReadOnlyPolicy.PrinterInfo, ct);
    public Task<JsonElement> GetServerInfoAsync(CancellationToken ct = default) => GetAsync(MoonrakerReadOnlyPolicy.ServerInfo, ct);
    public Task<JsonElement> ListGcodeFilesAsync(CancellationToken ct = default) => GetAsync(MoonrakerReadOnlyPolicy.FileList + "?root=gcodes", ct);
    public Task<JsonElement> ListStorageRootsAsync(CancellationToken ct = default) => GetAsync(MoonrakerReadOnlyPolicy.FileRoots, ct);
    public Task<JsonElement> ListRecordingFilesAsync(string root, CancellationToken ct = default) => root is "timelapse" or "camera"
        ? GetAsync(MoonrakerReadOnlyPolicy.FileList + "?root=" + root, ct) : throw new ArgumentException("Unsupported storage root.", nameof(root));
    public Task<JsonElement> ListWebcamsAsync(CancellationToken ct = default) => GetAsync(MoonrakerReadOnlyPolicy.WebcamList, ct);
    public Task<JsonElement> GetJobHistoryAsync(int limit, CancellationToken ct = default) =>
        GetAsync(MoonrakerReadOnlyPolicy.JobHistory + "?limit=" + Math.Clamp(limit, 1, MoonrakerReadOnlyPolicy.MaximumHistoryLimit).ToString(System.Globalization.CultureInfo.InvariantCulture) + "&order=desc", ct);
    public Task<JsonElement> GetGcodeStoreAsync(int count, CancellationToken ct = default) =>
        GetAsync(MoonrakerReadOnlyPolicy.GcodeStore + "?count=" + Math.Clamp(count, 1, 1000).ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
    public Task<JsonElement> GetFileMetadataAsync(string filename, CancellationToken ct = default) =>
        GetAsync(MoonrakerReadOnlyPolicy.FileMetadata + "?filename=" + MoonrakerReadOnlyPolicy.EncodeFileName(filename), ct);

    public Task<JsonElement> QueryObjectsAsync(IReadOnlyDictionary<string, IReadOnlyList<string>?> objects, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(objects);
        var parts = objects.Select(o => MoonrakerReadOnlyPolicy.EncodeObjectName(o.Key) + (o.Value is { Count: > 0 } attributes ? "=" + string.Join(',', attributes) : ""));
        return GetAsync(MoonrakerReadOnlyPolicy.ObjectsQuery + "?" + string.Join('&', parts), ct);
    }

    public const int MaximumThumbnailBytes = 2 * 1024 * 1024;

    public Task<byte[]> DownloadThumbnailAsync(string relativePath, CancellationToken ct = default) => DownloadStorageThumbnailAsync("gcodes", relativePath, ct);

    public async Task<byte[]> DownloadStorageThumbnailAsync(string root, string relativePath, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(relativePath);
        if (root is not ("gcodes" or "timelapse" or "camera")) throw new ArgumentException("Unsupported storage root.", nameof(root));
        var uri = new Uri(BaseAddress, "/server/files/" + root + "/" + MoonrakerReadOnlyPolicy.EncodeFileName(relativePath));
        MoonrakerReadOnlyPolicy.Check(HttpMethod.Get, uri, BaseAddress);
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw new HttpRequestException("Moonraker thumbnail answered " + (int)response.StatusCode + ".", null, response.StatusCode);
            if (response.Content.Headers.ContentLength is > MaximumThumbnailBytes) throw new HttpRequestException("Thumbnail exceeds the byte budget.");
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var copy = new MemoryStream();
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
            {
                if (copy.Length + read > MaximumThumbnailBytes) throw new HttpRequestException("Thumbnail exceeds the byte budget.");
                copy.Write(buffer, 0, read);
            }
            return copy.ToArray();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new TimeoutException("Moonraker thumbnail did not answer within " + Timeout.TotalSeconds + " s."); }
    }

    /// <summary>Bytes <paramref name="offset"/> .. <paramref name="offset"/> + <paramref name="count"/> - 1 of a G-code file. The printer
    /// must answer with exactly that piece (206); anything else throws.</summary>
    public async Task<byte[]> ReadGcodePieceAsync(string filename, long offset, int count, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(filename);
        ArgumentOutOfRangeException.ThrowIfNegative(offset); ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count);
        var uri = new Uri(BaseAddress, MoonrakerReadOnlyPolicy.GcodeFiles + MoonrakerReadOnlyPolicy.EncodeFileName(filename));
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.Range = new RangeHeaderValue(offset, offset + count - 1);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode != System.Net.HttpStatusCode.PartialContent || response.Content.Headers.ContentRange?.From != offset)
                throw new HttpRequestException("Moonraker answered " + (int)response.StatusCode + " to a piece of a file.", null, response.StatusCode);
            var piece = new byte[count];
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            int read = await stream.ReadAtLeastAsync(piece, count, throwOnEndOfStream: false, timeout.Token).ConfigureAwait(false);
            return read == count ? piece : piece[..read];
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new TimeoutException("Moonraker did not send the file piece within " + Timeout.TotalSeconds + " s."); }
    }

    public Task<JsonElement> QueryStatusAsync(CancellationToken ct = default) => QueryObjectsAsync(
        new[] { "print_stats", "extruder", "extruder1", "extruder2", "extruder3", "heater_bed", "toolhead", "gcode_move", "virtual_sdcard", "webhooks" }
            .ToDictionary(n => n, _ => (IReadOnlyList<string>?)null, StringComparer.Ordinal), ct);

    public async Task<JsonElement> SendAsync(HttpMethod method, string relativeUri, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentException.ThrowIfNullOrEmpty(relativeUri);
        if (!relativeUri.StartsWith('/') || relativeUri.StartsWith("//", StringComparison.Ordinal))
            throw new MoonrakerForbiddenRequestException("Moonraker requests use a path relative to the printer address.");
        var uri = new Uri(BaseAddress, relativeUri);
        MoonrakerReadOnlyPolicy.Check(method, uri, BaseAddress);
        using var request = new HttpRequestMessage(method, uri);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw new HttpRequestException("Moonraker " + uri.AbsolutePath + " answered " + (int)response.StatusCode + ".", null, response.StatusCode);
            var body = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
            if (body.Length > MaximumResponseBytes) throw new HttpRequestException("Moonraker response exceeds the byte budget.");
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 64 });
            if (document.RootElement.ValueKind != JsonValueKind.Object || !document.RootElement.TryGetProperty("result", out var result))
                throw new JsonException("Moonraker response has no result.");
            return result.Clone();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new TimeoutException("Moonraker " + uri.AbsolutePath + " did not answer within " + Timeout.TotalSeconds + " s."); }
    }

    private Task<JsonElement> GetAsync(string relativeUri, CancellationToken ct) => SendAsync(HttpMethod.Get, relativeUri, ct);

    public void Dispose() => http.Dispose();
}
