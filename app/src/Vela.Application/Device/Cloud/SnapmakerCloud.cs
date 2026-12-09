using System.Globalization;
using System.Text.Json;

namespace Vela.Application.Device.Cloud;

/// <summary>Which Snapmaker cloud the account lives in. Snapmaker Orca 2.4.0 picks it from the app region: "Chinese Mainland" is CN,
/// everything else the international service (<c>AppConfig.cpp:1348-1363</c>, <c>WebSMUserLoginDialog.cpp:54-69</c>).</summary>
public enum SnapmakerRegion { International, China }

/// <summary>The fixed addresses of the Snapmaker account and device services (D-DEV-004 §2.2).</summary>
public static class SnapmakerCloudEndpoints
{
    /// <summary>The page the OAuth callback answers with the token as JSON text instead of a <c>token=</c> redirect
    /// (2.4.0 <c>WebSMUserLoginDialog.cpp:145-161</c>).</summary>
    public const string CallbackPath = "/api/oauth2/callback/";

    /// <summary>Account and device services share one base: <c>id.snapmaker.com/api</c> abroad, <c>api.snapmaker.cn/api</c> in China
    /// (2.4.0 <c>WebSMUserLoginDialog.cpp:56-68</c>; 2.4.1 Flutter production config, <c>main.b347974c91352c2f.js:34291</c>).</summary>
    public static Uri ApiBase(SnapmakerRegion region) =>
        new(region == SnapmakerRegion.China ? "https://api.snapmaker.cn/api/" : "https://id.snapmaker.com/api/");

    public static Uri SignInPage(SnapmakerRegion region) =>
        new(region == SnapmakerRegion.China ? "https://id.snapmaker.cn?from=orca" : "https://id.snapmaker.com?from=orca");

    /// <summary>The app region of the preferences ("Chinese Mainland" and the older spellings) to the cloud region.</summary>
    public static SnapmakerRegion FromAppRegion(string? appRegion) =>
        appRegion is "Chinese Mainland" or "China" or "CHN" or "CN" ? SnapmakerRegion.China : SnapmakerRegion.International;

    public static string Key(SnapmakerRegion region) => region == SnapmakerRegion.China ? "CN" : "international";

    public static SnapmakerRegion Parse(string? key) => key == "CN" ? SnapmakerRegion.China : SnapmakerRegion.International;

    /// <summary>Cloud addresses are https; plain http is accepted only on this computer (the tests' fake service).</summary>
    public static bool Allowed(Uri address) =>
        address.IsAbsoluteUri && (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp && address.IsLoopback);
}

/// <summary>Takes the Snapmaker ID token out of the sign-in page, as Snapmaker Orca 2.4.0 does (<c>WebSMUserLoginDialog.cpp:219-235,
/// 386-412</c>) and the model library plugin's <c>token_from</c> (<c>plugins/snapmaker.space/main.py:77-113</c>).</summary>
public static class SnapmakerTokenCapture
{
    /// <summary>A parameter named exactly <c>token</c> (query or fragment) of an https Snapmaker address. Third-party sign-in pages carry
    /// id_token / access_token in their addresses while the OAuth round trip runs; those are not the Snapmaker token.</summary>
    public static string? FromAddress(string? address)
    {
        if (string.IsNullOrEmpty(address) || !Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return null;
        var host = uri.Host.ToLowerInvariant();
        if (!(host is "snapmaker.com" or "snapmaker.cn" || host.EndsWith(".snapmaker.com", StringComparison.Ordinal) || host.EndsWith(".snapmaker.cn", StringComparison.Ordinal)))
            return null;
        foreach (var part in (uri.Query.TrimStart('?') + "&" + uri.Fragment.TrimStart('#')).Split('&'))
        {
            var eq = part.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0 || !string.Equals(part[..eq], "token", StringComparison.Ordinal)) continue;
            var value = Uri.UnescapeDataString(part[(eq + 1)..]).Trim();
            if (value.Length > 0) return value;
        }
        return null;
    }

    /// <summary>The OAuth callback page text: JSON with <c>access_token</c> or <c>token</c>, at the top or under <c>data</c>.</summary>
    public static string? FromCallbackBody(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var document = JsonDocument.Parse(body.Trim());
            var root = document.RootElement;
            foreach (var node in new[] { root, root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var d) ? d : default })
            {
                if (node.ValueKind != JsonValueKind.Object) continue;
                foreach (var name in new[] { "access_token", "token" })
                    if (node.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s) return s.Trim();
            }
        }
        catch (JsonException) { }
        return null;
    }
}

/// <summary>The signed-in Snapmaker account. <see cref="Token"/> is secret: never logged, kept encrypted at rest.</summary>
public sealed record SnapmakerAccount(SnapmakerRegion Region, string Token, string UserId, string Nickname, string Account, string Icon)
{
    /// <summary>What the app shows: the nickname, else the account (e-mail or phone).</summary>
    public string DisplayName => Nickname.Length > 0 ? Nickname : Account;

    public override string ToString() => "SnapmakerAccount(" + SnapmakerCloudEndpoints.Key(Region) + ", user " + UserId + ")";
}

/// <summary>A printer bound to the account (<c>/user/device/list</c>, <c>/user/device/bind</c> answer: name, sn, deviceId, productName,
/// deviceModel, online, ip; 2.4.1 Flutter <c>main.b347974c91352c2f.js:143839</c>).</summary>
public sealed record SnapmakerCloudDevice(string DeviceId, string Sn, string Name, string ProductName, string Model, bool? Online, string Ip)
{
    public string DisplayName => Name.Length > 0 ? Name : ProductName.Length > 0 ? ProductName : Model.Length > 0 ? Model : Sn;

    internal static SnapmakerCloudDevice? From(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.Object) return null;
        var device = new SnapmakerCloudDevice(Text(e, "deviceId", "id"), Text(e, "sn"), Text(e, "name", "nickname"), Text(e, "productName"),
            Text(e, "deviceModel", "model"), OnlineOf(e), Text(e, "ip"));
        return device.DeviceId.Length > 0 || device.Sn.Length > 0 ? device : null;
    }

    internal static string Text(JsonElement e, params string[] names)
    {
        foreach (var name in names)
        {
            if (!e.TryGetProperty(name, out var v)) continue;
            if (v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s) return s.Trim();
            if (v.ValueKind == JsonValueKind.Number) return v.GetRawText();
        }
        return "";
    }

    private static bool? OnlineOf(JsonElement e)
    {
        if (!e.TryGetProperty("online", out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.True => true, JsonValueKind.False => false,
            JsonValueKind.Number when v.TryGetInt32(out var n) => n != 0,
            JsonValueKind.String => v.GetString() is "1" or "true" or "online",
            _ => null,
        };
    }
}

/// <summary>One cloud answer: <see cref="Ok"/> when HTTP 2xx and code 0 / 200. <see cref="Status"/> is the HTTP status (0: no answer),
/// <see cref="Code"/> the service's code. <see cref="Message"/> never holds the token.</summary>
public sealed record SnapmakerCloudAnswer<T>(bool Ok, T? Value, int Status, int Code, string Message)
{
    /// <summary>The token was refused: HTTP 401 / 403 or the codes 2.4.1 re-authorises on (401, 110002, 110003; <c>main.dart.js</c>).</summary>
    public bool SignInExpired => Status is 401 or 403 || Code is 401 or 110002 or 110003;

    /// <summary>No answer or a server error: worth trying again later, not a refusal.</summary>
    public bool Transient => Status == 0 || Status >= 500 || Code >= 500 && Code < 600;

    public override string ToString() => (Ok ? "ok" : "failed") + " HTTP " + Status.ToString(CultureInfo.InvariantCulture)
        + " code " + Code.ToString(CultureInfo.InvariantCulture) + (Message.Length > 0 ? " " + Message : "");
}
