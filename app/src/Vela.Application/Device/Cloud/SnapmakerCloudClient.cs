using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Vela.Application.Device.Cloud;

/// <summary>
/// The Snapmaker account and device services, as Snapmaker Orca calls them (D-DEV-004 §2.2): account info as 2.4.0's login dialog
/// (bare token), device list / bind / unbind as the 2.4.1 tag's Flutter device page (Bearer token, JSON body, old <c>connect/auth</c>
/// endpoint when the new one answers 5xx or not at all), sign-out as 2.4.0 (<c>oauth2/revoke</c>). https only, normal certificate checks;
/// nothing here logs the token or the PIN.
/// </summary>
public sealed class SnapmakerCloudClient
{
    private readonly HttpClient http;
    private readonly Uri apiBase;
    private readonly string language;

    /// <param name="apiBase">The service base (<see cref="SnapmakerCloudEndpoints.ApiBase"/>); tests give a loopback fake.</param>
    /// <param name="language">The UI language for Accept-Language ("zh-CN", "en-US").</param>
    public SnapmakerCloudClient(HttpClient http, Uri apiBase, string language = "en-US")
    {
        if (!SnapmakerCloudEndpoints.Allowed(apiBase)) throw new ArgumentException("The Snapmaker service address must be https.", nameof(apiBase));
        this.http = http;
        this.apiBase = apiBase.AbsoluteUri.EndsWith('/') ? apiBase : new Uri(apiBase.AbsoluteUri + "/");
        this.language = language;
    }

    public Uri ApiBase => apiBase;

    /// <summary>Success codes of the 2.4.1 response parser (<c>B.biw = [0, 200]</c>).</summary>
    private static bool SuccessCode(int code) => code is 0 or 200;

    /// <summary>Codes 2.3.x treats as "already unbound" (<c>main.b347974c91352c2f.js:36746, 146910</c>).</summary>
    private static bool AlreadyUnbound(int code) => code is 602000 or 602003;

    /// <summary><c>GET common/accounts/current</c> with the bare token (2.4.0 <c>WebSMUserLoginDialog.cpp:238-277</c>): id, nickname, icon,
    /// account. A 200 without <c>data</c> is a failure, a refusal only with code 110002 / 401 / 403 (D-HOME-002: the gateway answers
    /// "200, code 500" on hiccups).</summary>
    public async Task<SnapmakerCloudAnswer<SnapmakerAccount>> GetAccountAsync(SnapmakerRegion region, string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(apiBase, "common/accounts/current"));
        request.Headers.TryAddWithoutValidation("Authorization", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var answer = await SendAsync(request, ct).ConfigureAwait(false);
        if (!answer.Ok || answer.Data is not { ValueKind: JsonValueKind.Object } data)
            return new(false, null, answer.Status, answer.Ok ? (answer.Code == 0 ? 500 : answer.Code) : answer.Code, answer.Message);
        var account = new SnapmakerAccount(region, token, SnapmakerCloudDevice.Text(data, "id", "userid", "uid"), SnapmakerCloudDevice.Text(data, "nickname"),
            SnapmakerCloudDevice.Text(data, "account", "email"), SnapmakerCloudDevice.Text(data, "icon", "avatar"));
        return new(true, account, answer.Status, answer.Code, "");
    }

    /// <summary><c>POST user/device/list</c> with every filter null (<c>main.b347974c91352c2f.js:36784</c>); <c>data</c> is the array.</summary>
    public async Task<SnapmakerCloudAnswer<IReadOnlyList<SnapmakerCloudDevice>>> ListDevicesAsync(string token, CancellationToken ct)
    {
        var body = new JsonObject { ["name"] = null, ["mac"] = null, ["sn"] = null, ["productName"] = null, ["productCode"] = null, ["pageIndex"] = null, ["pageRows"] = null };
        var answer = await PostAsync("user/device/list", token, body, ct).ConfigureAwait(false);
        if (!answer.Ok) return new(false, null, answer.Status, answer.Code, answer.Message);
        if (answer.Data is not { ValueKind: JsonValueKind.Array } list) return new(false, null, answer.Status, answer.Code, "response.data is not a list");
        var devices = list.EnumerateArray().Select(SnapmakerCloudDevice.From).OfType<SnapmakerCloudDevice>().ToArray();
        return new(true, devices, answer.Status, answer.Code, "");
    }

    /// <summary>Binds the printer whose screen shows <paramref name="pin"/>: <c>POST user/device/bind {authCode, nickname}</c>, on 5xx or no
    /// answer the old <c>user/device/connect/auth {operate:0, nickname, authCode}</c> (<c>main.b347974c91352c2f.js:36675, 143839</c>).
    /// The value is the bound printer when the answer describes it.</summary>
    public async Task<SnapmakerCloudAnswer<SnapmakerCloudDevice>> BindAsync(string token, string pin, string nickname, CancellationToken ct)
    {
        var first = await PostAsync("user/device/bind", token, new JsonObject { ["authCode"] = pin, ["nickname"] = nickname }, ct).ConfigureAwait(false);
        var answer = first.Status == 0 || first.Status >= 500
            ? await PostAsync("user/device/connect/auth", token, new JsonObject { ["operate"] = 0, ["nickname"] = nickname, ["authCode"] = pin }, ct).ConfigureAwait(false)
            : first;
        var device = answer.Ok && answer.Data is { } data ? SnapmakerCloudDevice.From(data) : null;
        return new(answer.Ok, device, answer.Status, answer.Code, answer.Message);
    }

    /// <summary><c>POST user/device/unbind {deviceId}</c>; 602000 / 602003 count as done; on 5xx or no answer the old
    /// <c>user/device/connect/auth {deviceId, operate:1}</c> (<c>main.b347974c91352c2f.js:36746, 146910</c>).</summary>
    public async Task<SnapmakerCloudAnswer<bool>> UnbindAsync(string token, string deviceId, CancellationToken ct)
    {
        var first = await PostAsync("user/device/unbind", token, new JsonObject { ["deviceId"] = deviceId }, ct).ConfigureAwait(false);
        var answer = first.Status == 0 || first.Status >= 500
            ? await PostAsync("user/device/connect/auth", token, new JsonObject { ["deviceId"] = deviceId, ["operate"] = 1 }, ct).ConfigureAwait(false)
            : first;
        var done = answer.Ok || answer.Status is >= 200 and < 300 && AlreadyUnbound(answer.Code);
        return new(done, done, answer.Status, answer.Code, answer.Message);
    }

    /// <summary><c>POST oauth2/revoke</c> with the form field <c>token</c> (2.4.0 <c>GUI_App.cpp:4389-4400</c>). Best effort.</summary>
    public async Task<SnapmakerCloudAnswer<bool>> RevokeAsync(string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(apiBase, "oauth2/revoke"))
        {
            Content = new MultipartFormDataContent { { new StringContent(token), "token" } },
        };
        var answer = await SendAsync(request, ct).ConfigureAwait(false);
        return new(answer.Status is >= 200 and < 300, answer.Status is >= 200 and < 300, answer.Status, answer.Code, answer.Message);
    }

    private async Task<Raw> PostAsync(string path, string token, JsonObject body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(apiBase, path))
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.TryAddWithoutValidation("Accept-Language", language);
        // The 2.4.1 Flutter default headers (main.b347974c91352c2f.js:137262) without the statistics ones (D-DEV-004 K3).
        request.Headers.TryAddWithoutValidation("X-Custom-Site", "Lava-Orca");
        return await SendAsync(request, ct).ConfigureAwait(false);
    }

    private sealed record Raw(bool Ok, int Status, int Code, string Message, JsonElement? Data);

    /// <summary>Sends and reads the <c>{code, msg, data}</c> envelope (nested <c>data</c> unwrapped). Network failures and time-outs
    /// come back as status 0; cancellation by <paramref name="ct"/> throws.</summary>
    private async Task<Raw> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        HttpResponseMessage response;
        try { response = await http.SendAsync(request, ct).ConfigureAwait(false); }
        catch (HttpRequestException ex) { return new(false, 0, 0, "network: " + ex.HttpRequestError, null); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { return new(false, 0, 0, "timeout", null); }
        using (response)
        {
            var status = (int)response.StatusCode;
            string text;
            try { text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false); }
            catch (HttpRequestException) { return new(false, status, 0, "body not read", null); }
            var httpOk = status is >= 200 and < 300;
            JsonElement root;
            try { using var document = JsonDocument.Parse(text.Length == 0 ? "null" : text); root = document.RootElement.Clone(); }
            catch (JsonException) { return new(false, status, httpOk ? 0 : status, httpOk ? "not JSON" : "HTTP " + status.ToString(CultureInfo.InvariantCulture), null); }
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("code", out var codeElement))
            {
                var message = root.ValueKind == JsonValueKind.Object ? First(root, "msg", "message", "error_description", "error") : "";
                return new(httpOk, status, status, message, root);
            }
            var code = codeElement.ValueKind == JsonValueKind.Number && codeElement.TryGetInt32(out var c) ? c
                : codeElement.ValueKind == JsonValueKind.String && int.TryParse(codeElement.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : status;
            var node = root;
            var nested = false;
            var data = root.TryGetProperty("data", out var d) ? d : (JsonElement?)null;
            // {code, data:{code, data:…}}: the inner envelope decides (2.4.1 response parser)
            while (data is { ValueKind: JsonValueKind.Object } inner && inner.TryGetProperty("code", out var innerCode) && inner.TryGetProperty("data", out var innerData))
            {
                node = inner; nested = true;
                if (innerCode.ValueKind == JsonValueKind.Number && innerCode.TryGetInt32(out var ic)) code = ic;
                data = innerData;
            }
            var message2 = First(node, "msg", "message");
            if (message2.Length == 0 && nested) message2 = First(root, "msg", "message");
            return new(httpOk && SuccessCode(code), status, code, message2, data);
        }
    }

    private static string First(JsonElement e, params string[] names)
    {
        foreach (var n in names)
            if (e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s) return s;
        return "";
    }
}
