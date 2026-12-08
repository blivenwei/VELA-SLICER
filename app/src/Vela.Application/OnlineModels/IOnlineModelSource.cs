using System.Net;
using System.Text.Json;
using Vela.Contracts;

namespace Vela.Application.OnlineModels;

public sealed record OnlineModelSummary(string Id, string Title, string Creator, string CreatorAvatar, string CoverUrl, int Downloads, int Likes, int Collects);

public sealed record OnlineModelPage(IReadOnlyList<OnlineModelSummary> Models, int Page, bool HasMore);

public sealed record OnlineFilament(string Type, string Color, double UsedGrams, double UsedMeters = 0);

public sealed record OnlinePlate(int Index, string Name, int Seconds, double WeightGrams, IReadOnlyList<OnlineFilament> Filaments, string Thumbnail = "");

/// <summary>A print profile (3MF) of a model; <see cref="Plates"/> is empty when the source lists no plates.</summary>
public sealed record OnlinePrintProfile(string Id, string Title, string FileName, long FileSize, IReadOnlyList<string> Pictures, double WeightGrams, int Seconds,
    IReadOnlyList<double> Nozzles, IReadOnlyList<OnlineFilament> Filaments, IReadOnlyList<OnlinePlate>? Plates = null)
{
    public IReadOnlyList<OnlinePlate> Plates { get; init; } = Plates ?? [];
}

public static class OnlineColor
{
    /// <summary>"#RRGGBB" unchanged; "#RRGGBBAA" (MakerWorld, e.g. #B8ACD680) to Avalonia's "#AARRGGBB"; anything else unchanged.</summary>
    public static string ToArgb(string color)
    {
        var c = color.Trim();
        return c.Length == 9 && c[0] == '#' && c.Skip(1).All(Uri.IsHexDigit) ? "#" + c[7..9] + c[1..7] : c;
    }
}

public sealed record OnlineModelDetail(string Id, string Title, string Creator, string CreatorAvatar, string Description, IReadOnlyList<string> Images,
    int Downloads, int Likes, int Collects, IReadOnlyList<OnlinePrintProfile> Profiles);

public sealed record OnlineDownload(string Url, string FileName);

public sealed record OnlineAccount(string Token, string Nickname, string AvatarUrl);

public sealed record OnlineList(string Key, string Label);

/// <summary>
/// An online model library: lists, search, detail and signed downloads. Sign-in failures use <see cref="ErrorCode.ConfigurationInvalid"/>
/// with <see cref="SignInRequired"/>; network errors, time-outs and 5xx / 408 / 429 use <see cref="ErrorCode.IoError"/>
/// (<see cref="OnlineModelHelpers.IsTransient{T}"/>); other refusals another code. Failure messages are for the log; never show them.
/// </summary>
public interface IOnlineModelSource
{
    public const string SignInRequired = "Sign-in required.";
    public const int PageSize = 24;

    string Name { get; }

    IReadOnlyList<OnlineList> Lists { get; }

    /// <summary>"zh" or "en": Accept-Language and translated titles (the UI language).</summary>
    string Language { get; set; }

    /// <summary>The token sent with calls that need it; null is signed out.</summary>
    string? Token { get; set; }

    Task<KernelResult<OnlineModelPage>> ListAsync(string list, int page, CancellationToken ct);

    Task<KernelResult<OnlineModelPage>> SearchAsync(string keyword, int page, CancellationToken ct);

    bool SearchNeedsSignIn { get; }

    Task<KernelResult<OnlineModelDetail>> DetailAsync(string id, CancellationToken ct);

    Task<KernelResult<OnlineDownload>> DownloadAsync(string modelId, string profileId, CancellationToken ct);

    Task<KernelResult<OnlineAccount>> AccountAsync(string token, CancellationToken ct);
}

public static class OnlineModelHelpers
{
    public static bool IsTransientStatus(int status) => status is >= 500 and <= 599 or 408 or 429;

    /// <summary>
    /// The failure class of a non-success HTTP status: <see cref="ErrorCode.InvalidArgument"/> for a 4xx refusal,
    /// <see cref="ErrorCode.IoError"/> for everything that may pass on a later try.
    /// </summary>
    public static ErrorCode FailureCode(int status) => status is >= 400 and <= 499 && !IsTransientStatus(status) ? ErrorCode.InvalidArgument : ErrorCode.IoError;

    /// <summary>Whether a failed source call is worth repeating unchanged (<see cref="ErrorCode.IoError"/>); refusals, sign-in and
    /// cancellation are not repeated.</summary>
    public static bool IsTransient<T>(KernelResult<T> result) => result.ErrorCode == ErrorCode.IoError;

    public const string TimeoutReason = "timeout", NetworkReason = "network";

    /// <summary>
    /// A failure message for the log with the one part the UI may show in front: <c>[503] detail</c>. The user sees at most the code
    /// (HTTP status or the answer's code, or <see cref="TimeoutReason"/> / <see cref="NetworkReason"/>), never the detail (server
    /// text, host, address, exception text).
    /// </summary>
    public static string Tagged(int code, string detail) => Tagged(code.ToString(System.Globalization.CultureInfo.InvariantCulture), detail);

    public static string Tagged(Exception ex) => ex switch
    {
        OperationCanceledException or TimeoutException => Tagged(TimeoutReason, ex.Message), // HttpClient.Timeout ends as TaskCanceledException
        HttpRequestException { StatusCode: { } status } => Tagged((int)status, ex.Message),
        HttpRequestException => Tagged(NetworkReason, ex.Message),
        _ => ex.Message,
    };

    private static string Tagged(string reason, string detail) => "[" + reason + "] " + detail;

    public static string? ReasonOf(string? message)
    {
        if (message is not { Length: > 2 } || message[0] != '[') return null;
        var end = message.IndexOf(']', StringComparison.Ordinal);
        if (end < 2) return null;
        var reason = message[1..end];
        return reason is TimeoutReason or NetworkReason || (reason.Length <= 9 && reason.All(char.IsAsciiDigit)) || (reason[0] == '-' && reason.Length > 1 && reason.Length <= 10 && reason[1..].All(char.IsAsciiDigit))
            ? reason : null;
    }

    /// <summary>
    /// Downloads a signed address to <paramref name="path"/>: a private .part file renamed over <paramref name="path"/> at the end
    /// (the caller may have reserved the name with an empty file). No account header is sent to the storage host.
    /// </summary>
    public static async Task<KernelResult> SaveAsync(HttpClient http, string url, string path, IProgress<double>? progress, CancellationToken ct)
    {
        var part = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return new(FailureCode((int)response.StatusCode), Tagged((int)response.StatusCode, "Download failed: HTTP " + (int)response.StatusCode));
            var total = response.Content.Headers.ContentLength;
            await using (var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var target = File.Create(part))
            {
                var buffer = new byte[81920];
                long done = 0;
                int n;
                while ((n = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    done += n;
                    if (total is > 0) progress?.Report((double)done / total.Value);
                }
            }
            File.Move(part, path, overwrite: true);
            return new(ErrorCode.Success);
        }
        catch (OperationCanceledException ex) { TryDelete(part); return ct.IsCancellationRequested ? new(ErrorCode.Cancelled) : new(ErrorCode.IoError, Tagged(ex)); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException) { TryDelete(part); return new(ErrorCode.IoError, Tagged(ex)); }
    }

    public static string PlainText(string html)
    {
        var text = System.Text.RegularExpressions.Regex.Replace(html, @"<\s*(br|/p|/div|/li|/h[1-6])\s*/?>", "\n", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        text = System.Text.RegularExpressions.Regex.Replace(text, "<[^>]+>", "");
        text = WebUtility.HtmlDecode(text);
        return System.Text.RegularExpressions.Regex.Replace(text, @"\n{3,}", "\n\n").Trim();
    }

    public static IEnumerable<JsonElement> Array(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? a.EnumerateArray() : [];

    public static JsonElement Child(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var c) ? c : default;

    public static string Text(JsonElement node, string name) =>
        node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(name, out var v) ? "" : v.ValueKind switch
        {
            JsonValueKind.String => v.GetString() ?? "",
            JsonValueKind.Number => v.GetRawText(),
            _ => "",
        };

    public static long Long(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var s) ? s : 0
            : 0;

    public static double Number(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d
                : v.ValueKind == JsonValueKind.String && double.TryParse(v.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s) ? s : 0
            : 0;

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
