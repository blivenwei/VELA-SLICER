using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Vela.Contracts;
using static Vela.Application.OnlineModels.OnlineModelHelpers;

namespace Vela.Application.OnlineModels;

/// <summary>
/// MakerWorld through the endpoints its web page uses (undocumented). Lists, search and details are public; the 3MF download needs
/// the Bambu account token (cookie <c>token</c> of the MakerWorld page, sent as bearer and cookie). 401 / 403 forget it.
/// </summary>
public sealed class MakerWorldClient : IOnlineModelSource
{
    public const string Site = "https://makerworld.com";
    public const string StaffPicks = "https://api.bambulab.com/v1/design-service/design/staffpick/";
    private const int PageSize = IOnlineModelSource.PageSize;
    private readonly HttpClient http;

    public MakerWorldClient(HttpClient http) => this.http = http;

    public string Name => "MakerWorld";

    public IReadOnlyList<OnlineList> Lists { get; } =
        [new("staffpick", "Featured"), new("hotScore", "Hot"), new("downloadCount", "Most downloads"), new("likeCount", "Most likes")];

    public bool SearchNeedsSignIn => false;

    public string Language { get; set; } = "en";

    public string? Token { get; set; }

    public string SignInUrl => Site + "/" + Language;

    public Task<KernelResult<OnlineModelPage>> ListAsync(string list, int page, CancellationToken ct) => list == "staffpick"
        ? PageAsync(StaffPicks + "?" + Range(page), page, staffPicks: true, ct)
        : PageAsync(Site + "/api/v1/search-service/select/design2?keyword=&orderBy=" + Uri.EscapeDataString(list) + "&" + Range(page), page, staffPicks: false, ct);

    public Task<KernelResult<OnlineModelPage>> SearchAsync(string keyword, int page, CancellationToken ct) =>
        PageAsync(Site + "/api/v1/search-service/select/design2?keyword=" + Uri.EscapeDataString(keyword.Trim()) + "&orderBy=score&" + Range(page), page, staffPicks: false, ct);

    public async Task<KernelResult<OnlineModelDetail>> DetailAsync(string id, CancellationToken ct)
    {
        var got = await GetAsync(Site + "/api/v1/design-service/design/" + Uri.EscapeDataString(id), auth: false, ct).ConfigureAwait(false);
        if (!got.IsSuccess) return new(got.ErrorCode, null, got.Message);
        var d = got.Value;
        var creator = Child(d, "designCreator");
        var images = new List<string>();
        if (Text(d, "coverUrl") is { Length: > 0 } cover) images.Add(cover);
        foreach (var p in Array(Child(d, "designExtension"), "design_pictures")) if (Text(p, "url") is { Length: > 0 } u && !images.Contains(u)) images.Add(u);
        var profiles = Array(d, "instances").Select(i =>
        {
            var compatibility = Child(Child(Child(i, "extention"), "modelInfo"), "compatibility");
            var nozzle = Number(compatibility, "nozzleDiameter");
            return new OnlinePrintProfile(Text(i, "id"), Title(i), "", Long(Child(Child(Child(i, "extention"), "modelInfo"), "f3mf"), "size"),
                Array(i, "pictures").Select(x => Text(x, "url")).Where(x => x.Length > 0).ToArray(),
                Number(i, "weight"), (int)Long(i, "prediction"), nozzle > 0 ? [nozzle] : [],
                Filaments(i, "instanceFilaments"), Array(Child(Child(i, "extention"), "modelInfo"), "plates").Select((x, n) => new OnlinePlate(
                    (int)(Long(x, "index") is > 0 and var k ? k : n + 1), Text(x, "name"), (int)Long(x, "prediction"), Number(x, "weight"), Filaments(x, "filaments"),
                    Text(Child(x, "thumbnail"), "url"))).ToArray());
        }).Where(p => p.Id.Length > 0).ToArray();
        return new(ErrorCode.Success, new OnlineModelDetail(Text(d, "id"), Title(d), Text(creator, "name"), Text(creator, "avatar"),
            PlainText(Text(d, "summaryTranslated") is { Length: > 0 } translated && Language != "en" ? translated : Text(d, "summary")), images,
            (int)Long(d, "downloadCount"), (int)Long(d, "likeCount"), (int)Long(d, "collectionCount"), profiles));
    }

    public async Task<KernelResult<OnlineDownload>> DownloadAsync(string modelId, string profileId, CancellationToken ct)
    {
        var got = await GetAsync(Site + "/api/v1/design-service/instance/" + Uri.EscapeDataString(profileId) + "/f3mf?type=download", auth: true, ct).ConfigureAwait(false);
        if (!got.IsSuccess) return new(got.ErrorCode, null, got.Message);
        var node = Child(got.Value, "data").ValueKind == JsonValueKind.Object ? Child(got.Value, "data") : got.Value;
        var url = Text(node, "url");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return new(ErrorCode.InvalidArgument, null, "MakerWorld returned no download address.");
        return new(ErrorCode.Success, new OnlineDownload(url, Text(node, "name")));
    }

    public async Task<KernelResult<OnlineAccount>> AccountAsync(string token, CancellationToken ct)
    {
        // The token is a parameter: the shared Token must not change under concurrent requests or a sign-out meanwhile.
        var got = await GetAsync(Site + "/api/v1/user-service/my/profile", auth: true, ct, token).ConfigureAwait(false);
        if (!got.IsSuccess) return new(got.ErrorCode, null, got.Message);
        var name = Text(got.Value, "name") is { Length: > 0 } n ? n : Text(got.Value, "handle");
        return new(ErrorCode.Success, new OnlineAccount(token, name, Text(got.Value, "avatar")));
    }

    private static OnlineFilament[] Filaments(JsonElement node, string name) =>
        Array(node, name).Select(f => new OnlineFilament(Text(f, "type"), Text(f, "color"), Number(f, "usedG"), Number(f, "usedM"))).ToArray();

    private string Title(JsonElement node) => Text(node, "titleTranslated") is { Length: > 0 } translated && Language != "en" ? translated : Text(node, "title");

    private async Task<KernelResult<OnlineModelPage>> PageAsync(string url, int page, bool staffPicks, CancellationToken ct)
    {
        var got = await GetAsync(url, auth: false, ct).ConfigureAwait(false);
        if (!got.IsSuccess) return new(got.ErrorCode, null, got.Message);
        var items = Array(got.Value, "hits").Select(h => staffPicks ? Child(h, "design") : h).Where(d => d.ValueKind == JsonValueKind.Object).Select(d =>
        {
            var creator = Child(d, "designCreator");
            return new OnlineModelSummary(Text(d, "id"), Title(d), Text(creator, "name"), Text(creator, "avatar"), Text(d, "cover"),
                (int)Long(d, "downloadCount"), (int)Long(d, "likeCount"), (int)Long(d, "collectionCount"));
        }).Where(m => m.Id.Length > 0).ToArray();
        var total = Long(got.Value, "total");
        var hasMore = items.Length > 0 && (total <= 0 ? items.Length >= PageSize : (long)page * PageSize < total);
        return new(ErrorCode.Success, new OnlineModelPage(items, page, hasMore));
    }

    private async Task<KernelResult<JsonElement>> GetAsync(string url, bool auth, CancellationToken ct, string? tokenOverride = null)
    {
        var sent = tokenOverride ?? Token;
        if (auth && string.IsNullOrEmpty(sent)) return new(ErrorCode.ConfigurationInvalid, default, IOnlineModelSource.SignInRequired);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.AcceptLanguage.Add(new StringWithQualityHeaderValue(Language));
            if (auth && sent is { Length: > 0 } token)
            {
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
                request.Headers.TryAddWithoutValidation("Cookie", "token=" + token);
            }
            using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            JsonDocument json;
            // A page that is not the API's JSON (Cloudflare's check, a gateway) is never about the sign-in (D-HOME-002).
            try { json = JsonDocument.Parse(body); }
            catch (JsonException ex) { return new(FailureCode(status), default, Tagged(status, "MakerWorld answered HTTP " + status + " with no JSON: " + ex.Message)); }
            // 401 / 403 from the API: possibly the sign-in; SignInGuard asks the account before anything is forgotten.
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden && auth)
            {
                json.Dispose();
                return new(ErrorCode.ConfigurationInvalid, default, IOnlineModelSource.SignInRequired);
            }
            using (json)
            {
                var root = json.RootElement;
                if (!response.IsSuccessStatusCode) return new(FailureCode(status), default, Tagged(status, "MakerWorld: HTTP " + status + " " + Text(root, "error")));
                if (root.ValueKind != JsonValueKind.Object) return new(ErrorCode.InvalidArgument, default, "MakerWorld answered HTTP " + status + " without an object.");
                return new(ErrorCode.Success, root.Clone());
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return new(ErrorCode.Cancelled, default); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException) { return new(ErrorCode.IoError, default, Tagged(ex)); }
    }

    private static string Range(int page) => "limit=" + PageSize + "&offset=" + (page - 1) * PageSize;
}
