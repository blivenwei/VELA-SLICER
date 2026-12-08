using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Vela.Contracts;
using static Vela.Application.OnlineModels.OnlineModelHelpers;

namespace Vela.Application.OnlineModels;

/// <summary>
/// Snapmaker Space client: the endpoints the reference home page uses. Lists, details and search (the list with keyword=) are
/// public; download and the account need the Snapmaker ID token. <see cref="ErrorCode.ConfigurationInvalid"/> with
/// <see cref="SignInRequired"/> means the token is missing or expired.
/// </summary>
public sealed class SnapmakerSpaceClient : IOnlineModelSource
{
    public const string SignInRequired = IOnlineModelSource.SignInRequired;
    public const string ModelsBase = "https://api-models.snapmaker.com/api";
    public const string AccountUrl = "https://id.snapmaker.com/api/common/accounts/current";
    public const string SignInUrl = "https://id.snapmaker.com?from=orca";
    private const int PageSize = IOnlineModelSource.PageSize;
    private const int MissingAuthorization = 110002;
    private readonly HttpClient http;

    public SnapmakerSpaceClient(HttpClient http) => this.http = http;

    public string Name => "Snapmaker Space";

    /// <summary>The plain list is not ordered by date, so it is "All models".</summary>
    public IReadOnlyList<OnlineList> Lists { get; } = [new("featured", "Featured"), new("all", "All models"), new("hot", "Hot")];

    // Search is /model/list?keyword= since the server dropped /model/search (HTTP 404); it needs no sign-in.
    public bool SearchNeedsSignIn => false;

    public string Language { get; set; } = "en";

    public string? Token { get; set; }

    public Task<KernelResult<OnlineModelPage>> ListAsync(string list, int page, CancellationToken ct) => PageAsync(list switch
    {
        "featured" => "/model/featured?",
        "hot" => "/model/list?sort=hot&",
        _ => "/model/list?",
    } + Query(page), page, auth: false, ct);

    public Task<KernelResult<OnlineModelPage>> SearchAsync(string keyword, int page, CancellationToken ct) =>
        PageAsync("/model/list?keyword=" + Uri.EscapeDataString(keyword.Trim()) + "&" + Query(page), page, auth: false, ct);

    public async Task<KernelResult<OnlineModelDetail>> DetailAsync(string id, CancellationToken ct)
    {
        var got = await GetAsync(ModelsBase + "/model/detail/" + Uri.EscapeDataString(id), auth: false, ct).ConfigureAwait(false);
        if (!got.IsSuccess) return new(got.ErrorCode, null, got.Message);
        try
        {
            var d = got.Value;
            var profiles = Array(d, "printProfiles").Select(p => new OnlinePrintProfile(Text(p, "id"), Text(p, "title"), Text(p, "fileName"), Long(p, "fileSize"),
                Array(p, "pictures").Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray(), Number(p, "weight"), (int)Long(p, "secs"),
                Array(p, "nozzle").Where(x => x.ValueKind == JsonValueKind.Number).Select(x => x.GetDouble()).ToArray(),
                Filaments(p), Array(p, "partitions").Select((x, i) => new OnlinePlate((int)(Long(x, "id") is > 0 and var n ? n : i + 1), Text(x, "name"), (int)Long(x, "secs"),
                    Number(x, "weight"), Filaments(x), Array(x, "pics").Select(u => u.GetString() ?? "").FirstOrDefault(u => u.Length > 0) ?? "")).ToArray())).ToArray();
            var title = Text(d, "translatedTitle") is { Length: > 0 } translated && Text(d, "translatedLang") == Language ? translated : Text(d, "title");
            return new(ErrorCode.Success, new OnlineModelDetail(Text(d, "id"), title, Text(d, "creatorName"), Text(d, "creatorAvatar"), PlainText(Text(d, "description")),
                Array(d, "images").Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray(),
                (int)Long(d, "downloadCount"), (int)Long(d, "likeCount"), (int)Long(d, "collectCount"), profiles));
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException) { return new(ErrorCode.InvalidArgument, null, "Unexpected model detail: " + ex.Message); }
    }

    private static OnlineFilament[] Filaments(JsonElement node) =>
        Array(node, "filaments").Select(f => new OnlineFilament(Text(f, "type"), Text(f, "color"), Number(f, "used_g"), Number(f, "used_mm") / 1000)).ToArray();

    public async Task<KernelResult<OnlineDownload>> DownloadAsync(string modelId, string profileId, CancellationToken ct)
    {
        var got = await GetAsync(ModelsBase + "/model/download/" + Uri.EscapeDataString(modelId) + "?fileType=profile&profileId=" + Uri.EscapeDataString(profileId), auth: true, ct).ConfigureAwait(false);
        if (!got.IsSuccess) return new(got.ErrorCode, null, got.Message);
        var first = Array(got.Value, "printProfiles").FirstOrDefault();
        var url = first.ValueKind == JsonValueKind.Object ? Text(first, "downloadUrl") : "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return new(ErrorCode.InvalidArgument, null, "The model has no downloadable print profile.");
        try
        {
            using var record = Request(HttpMethod.Post, ModelsBase + "/model/history/profile-download", auth: true);
            record.Content = new StringContent(JsonSerializer.Serialize(new { profileId }), Encoding.UTF8, "application/json");
            using var _ = await http.SendAsync(record, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { Diagnostics.AppLog.Warning("space", "download record failed: " + ex.Message); }
        return new(ErrorCode.Success, new OnlineDownload(url, Text(first, "fileName")));
    }

    public async Task<KernelResult<OnlineAccount>> AccountAsync(string token, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, AccountUrl);
            request.Headers.TryAddWithoutValidation("Authorization", token);
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return new(ErrorCode.ConfigurationInvalid, null, SignInRequired);
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                // No account: only an answer that says so is a refusal. The gateway's "HTTP 200, code 500 connection timed out" used to sign the
                // user out on every hiccup.
                var status = (int)response.StatusCode;
                var code = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("code", out var c) && c.TryGetInt32(out var value) ? value : status;
                if (code is MissingAuthorization or 401 or 403) return new(ErrorCode.ConfigurationInvalid, null, SignInRequired);
                return new(IsTransientStatus(code) || IsTransientStatus(status) ? ErrorCode.IoError : ErrorCode.InvalidArgument, null,
                    Tagged(code, "Snapmaker ID account: HTTP " + status + ", code " + code + " without an account"));
            }
            var name = Text(data, "nickname") is { Length: > 0 } nick ? nick : Text(data, "account") is { Length: > 0 } account ? account : Text(data, "email");
            return new(ErrorCode.Success, new OnlineAccount(token, name, Text(data, "icon") is { Length: > 0 } icon ? icon : Text(data, "avatar")));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException) { return new(ErrorCode.IoError, null, Tagged(ex)); }
    }

    /// <summary>
    /// The token in a sign-in page address (<c>token=</c>) or in the OAuth callback page body (JSON with <c>access_token</c> or
    /// <c>token</c>, possibly under <c>data</c>); null when neither holds one.
    /// </summary>
    public static string? TokenFrom(string? address, string? pageText)
    {
        // Only a parameter named exactly "token" on a Snapmaker host: third-party sign-in pages carry id_token / access_token
        // / response_type=id_token in their addresses while the OAuth round trip is still running.
        if (address is not null && Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            && (uri.Host.Equals("snapmaker.com", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".snapmaker.com", StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var part in (uri.Query.TrimStart('?') + "&" + uri.Fragment.TrimStart('#')).Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                if (eq > 0 && part[..eq] == "token" && Uri.UnescapeDataString(part[(eq + 1)..]) is { Length: > 0 } value) return value;
            }
        }
        if (string.IsNullOrWhiteSpace(pageText)) return null;
        try
        {
            using var json = JsonDocument.Parse(pageText.Trim());
            foreach (var node in new[] { json.RootElement, json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("data", out var d) ? d : default })
            {
                if (node.ValueKind != JsonValueKind.Object) continue;
                if (Text(node, "access_token") is { Length: > 0 } access) return access;
                if (Text(node, "token") is { Length: > 0 } token) return token;
            }
        }
        catch (JsonException) { }
        return null;
    }

    private async Task<KernelResult<OnlineModelPage>> PageAsync(string path, int page, bool auth, CancellationToken ct)
    {
        var got = await GetAsync(ModelsBase + path, auth, ct).ConfigureAwait(false);
        if (!got.IsSuccess) return new(got.ErrorCode, null, got.Message);
        var items = Array(got.Value, "list").Select(m => new OnlineModelSummary(Text(m, "id"),
            Text(m, "translatedTitle") is { Length: > 0 } translated && Text(m, "translatedLang") == Language ? translated : Text(m, "title"),
            Text(m, "creator_name"), Text(m, "creator_avatar"), Text(m, "cover_url"),
            (int)Long(m, "download_count"), (int)Long(m, "like_count"), (int)Long(m, "collect_count")))
            .Where(m => m.Id.Length > 0).ToArray();
        var total = Long(got.Value, "total");
        var hasMore = items.Length > 0 && (total <= 0 ? items.Length >= PageSize : (long)page * PageSize < total);
        return new(ErrorCode.Success, new OnlineModelPage(items, page, hasMore));
    }

    /// <summary>
    /// GET a Space endpoint; the <c>data</c> element of a <c>code</c> 200 answer (cloned). Transient failures (network, time-out,
    /// 5xx / 408 / 429 by HTTP status or answer <c>code</c>) are <see cref="ErrorCode.IoError"/>, other refusals
    /// <see cref="ErrorCode.InvalidArgument"/>. Only the <see cref="OnlineModelHelpers.Tagged(int, string)"/> tag of a message may be shown.
    /// </summary>
    private async Task<KernelResult<JsonElement>> GetAsync(string url, bool auth, CancellationToken ct)
    {
        if (auth && string.IsNullOrEmpty(Token)) return new(ErrorCode.ConfigurationInvalid, default, SignInRequired);
        try
        {
            using var request = Request(HttpMethod.Get, url, auth);
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (response.StatusCode == HttpStatusCode.Unauthorized) return new(ErrorCode.ConfigurationInvalid, default, SignInRequired);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            JsonDocument json;
            try { json = JsonDocument.Parse(body); }
            catch (JsonException ex)
            {
                // Not JSON: a proxy or gateway page. Only a 4xx page is a refusal; anything else may pass on the next try.
                return new(FailureCode(status), default, Tagged(status, "Snapmaker Space answered HTTP " + status + " with no JSON: " + ex.Message));
            }
            using (json)
            {
                var root = json.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return new(FailureCode(status), default, Tagged(status, "Snapmaker Space answered HTTP " + status + " without an object."));
                var code = root.TryGetProperty("code", out var c) && c.TryGetInt32(out var value) ? value : status;
                if (code == MissingAuthorization) return new(ErrorCode.ConfigurationInvalid, default, SignInRequired);
                if (code != 200)
                    return new(IsTransientStatus(code) || IsTransientStatus(status) ? ErrorCode.IoError : ErrorCode.InvalidArgument, default,
                        Tagged(code, "Snapmaker Space: HTTP " + status + ", code " + code + " " + Text(root, "msg")));
                if (!response.IsSuccessStatusCode) return new(FailureCode(status), default, Tagged(status, "Snapmaker Space answered HTTP " + status + "."));
                return root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object
                    ? new(ErrorCode.Success, data.Clone()) : new(ErrorCode.InvalidArgument, default, "Snapmaker Space answered without data.");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return new(ErrorCode.Cancelled, default); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return new(ErrorCode.IoError, default, Tagged(ex)); }
    }

    private HttpRequestMessage Request(HttpMethod method, string url, bool auth)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.AcceptLanguage.Add(new StringWithQualityHeaderValue(Language));
        if (auth && Token is { Length: > 0 } token) request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        return request;
    }

    private static string Query(int page) => "page=" + page + "&pageSize=" + PageSize;
}
