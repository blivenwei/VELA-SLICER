using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Vela.Desktop.Plugins;

namespace Vela.Desktop.Net;

/// <summary>A failed GitHub request: the problem the caller turns into a plain sentence, the HTTP status and, when rate limited, when to
/// try again.</summary>
internal sealed class GitHubHttpException(StoreProblem problem, int status = 0, DateTimeOffset? retry = null, string? detail = null) : Exception(detail)
{
    internal StoreProblem Problem { get; } = problem;
    internal int Status { get; } = status;
    internal DateTimeOffset? Retry { get; } = retry;
}

/// <summary>A download: bytes received, their SHA-256 and (when kept in memory) the bytes.</summary>
internal sealed record GitHubFetched(long Length, string Sha256, byte[]? Bytes);

/// <summary>
/// The HTTP side shared by the online plugin list (D-PLG-007) and the in-app update (D-PKG-003): HTTPS to GitHub's own hosts only,
/// redirects followed by hand (each hop checked, at most <see cref="MaxRedirects"/>), the REST API's headers and ETags, GitHub's rate-limit
/// answers, downloads with a time limit for the answer and for every pause between bytes, a size limit, SHA-256 and progress, and range
/// requests (the update takes single files out of the portable zip).
/// </summary>
internal sealed class GitHubHttp : IDisposable
{
    internal static readonly string[] TrustedHosts = ["api.github.com", "github.com", "raw.githubusercontent.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com"];
    internal const int MaxRedirects = 5;

    private readonly HttpClient http;
    private readonly Func<DateTimeOffset> now;
    private readonly Func<Uri, bool>? alsoTrusted;

    /// <param name="handler">Tests: a fake GitHub. Null: a socket handler with a 30 s connect limit and no automatic redirects.</param>
    /// <param name="alsoTrusted">Test builds of the update only: a local release feed (http://127.0.0.1:port).</param>
    internal GitHubHttp(string userAgent, HttpMessageHandler? handler = null, Func<DateTimeOffset>? clock = null, Func<Uri, bool>? alsoTrusted = null)
    {
        now = clock ?? (() => DateTimeOffset.Now);
        this.alsoTrusted = alsoTrusted;
        http = new HttpClient(handler ?? new SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(30), AutomaticDecompression = DecompressionMethods.All },
            disposeHandler: handler is null) { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
    }

    public void Dispose() => http.Dispose();

    /// <summary>HTTPS only, to <see cref="TrustedHosts"/> only.</summary>
    internal static bool Trusted(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort
        && TrustedHosts.Contains(uri.IdnHost, StringComparer.OrdinalIgnoreCase) && string.IsNullOrEmpty(uri.UserInfo);

    internal bool IsTrusted(string? url) => Trusted(url) || (alsoTrusted is not null && Uri.TryCreate(url, UriKind.Absolute, out var uri) && alsoTrusted(uri));

    /// <summary>GET with redirects followed by hand (each hop must be trusted); the response headers only. <paramref name="etag"/> goes on
    /// the first API request; <paramref name="range"/> on every hop (GitHub's download redirect keeps it).</summary>
    internal async Task<HttpResponseMessage> SendAsync(string url, string? etag, CancellationToken ct, RangeHeaderValue? range = null)
    {
        var target = url;
        for (var hop = 0; ; hop++)
        {
            if (!IsTrusted(target)) throw new GitHubHttpException(StoreProblem.Untrusted, 0, null, "not a GitHub address: " + target);
            using var request = new HttpRequestMessage(HttpMethod.Get, target);
            if (target.StartsWith("https://api.github.com/", StringComparison.Ordinal) || (hop == 0 && etag is not null))
            {
                request.Headers.Accept.ParseAdd("application/vnd.github+json");
                request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
                if (hop == 0 && etag is not null && EntityTagHeaderValue.TryParse(etag, out var tag)) request.Headers.IfNoneMatch.Add(tag);
            }
            if (range is not null) request.Headers.Range = range;
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (status is 301 or 302 or 303 or 307 or 308)
            {
                var location = response.Headers.Location;
                response.Dispose();
                if (location is null || hop >= MaxRedirects) throw new GitHubHttpException(StoreProblem.Server, status, null, "redirect without target or too many redirects");
                target = (location.IsAbsoluteUri ? location : new Uri(new Uri(target), location)).AbsoluteUri;
                continue;
            }
            return response;
        }
    }

    /// <summary>Throws for an unsuccessful answer: rate limits (primary: 403/429 with no requests left; secondary: 403/429 with Retry-After or
    /// a message saying so, GitHub's REST rate-limit pages) as <see cref="StoreProblem.RateLimited"/> with the time to retry, others as
    /// <see cref="StoreProblem.Server"/>.</summary>
    internal async Task CheckAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var status = (int)response.StatusCode;
        var secondary = false;
        if (status == 403 && Header(response, "X-RateLimit-Remaining") != "0" && response.Headers.RetryAfter is null)
            try { secondary = (await ReadTextAsync(response, 64 * 1024, ct).ConfigureAwait(false)).Contains("rate limit", StringComparison.OrdinalIgnoreCase); }
            catch (GitHubHttpException) { }
            catch (Exception ex) when (ex is HttpRequestException or IOException) { }
        if (status is 403 or 429 && (Header(response, "X-RateLimit-Remaining") == "0" || response.Headers.RetryAfter is not null || status == 429 || secondary))
        {
            DateTimeOffset? retry = response.Headers.RetryAfter?.Delta is { } delta ? now() + delta
                : response.Headers.RetryAfter?.Date is { } date ? date
                : Header(response, "X-RateLimit-Remaining") == "0" && long.TryParse(Header(response, "X-RateLimit-Reset"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var reset)
                    ? DateTimeOffset.FromUnixTimeSeconds(reset).ToLocalTime()
                : now() + TimeSpan.FromMinutes(1);   // a secondary limit without Retry-After: GitHub asks for at least a minute
            throw new GitHubHttpException(StoreProblem.RateLimited, status, retry, "rate limited");
        }
        throw new GitHubHttpException(StoreProblem.Server, status, null, response.ReasonPhrase);
    }

    internal static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    internal static async Task<string> ReadTextAsync(HttpResponseMessage response, long max, CancellationToken ct)
    {
        var bytes = await ReadBytesAsync(response, max, ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(bytes).TrimStart('﻿');
    }

    internal static async Task<byte[]> ReadBytesAsync(HttpResponseMessage response, long max, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > max) throw new GitHubHttpException(StoreProblem.TooLarge, (int)response.StatusCode, null, "answer larger than " + max);
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > max) throw new GitHubHttpException(StoreProblem.TooLarge, (int)response.StatusCode, null, "answer larger than " + max);
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    /// <summary>GET into <paramref name="path"/> (or memory when null), hashing as it goes; <paramref name="answerTimeout"/> for the answer,
    /// then <paramref name="stallTimeout"/> without a byte ends it. More than <paramref name="max"/> bytes is refused.</summary>
    internal async Task<GitHubFetched> FetchAsync(string url, string? path, long max, IProgress<(long, long)>? progress, TimeSpan answerTimeout, TimeSpan stallTimeout, CancellationToken ct)
    {
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(ct);
        watch.CancelAfter(answerTimeout);
        using var response = await SendAsync(url, null, watch.Token).ConfigureAwait(false);
        await CheckAsync(response, watch.Token).ConfigureAwait(false);
        var total = response.Content.Headers.ContentLength ?? -1;
        if (total > max) throw new GitHubHttpException(StoreProblem.TooLarge, 0, null, url + " is " + total + " bytes");
        await using var output = path is null ? (Stream)new MemoryStream() : new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var (done, hash) = await CopyAsync(response, output, max, url, progress, total, watch, stallTimeout).ConfigureAwait(false);
        return new(done, hash, output is MemoryStream m ? m.ToArray() : null);
    }

    /// <summary>Bytes <paramref name="offset"/>..+<paramref name="count"/> of a release file into <paramref name="destination"/>. False when the
    /// server sent the whole file instead of the range (a proxy may drop range requests): nothing was written then.</summary>
    internal async Task<bool> FetchRangeAsync(string url, long offset, long count, Stream destination, TimeSpan answerTimeout, TimeSpan stallTimeout, CancellationToken ct)
    {
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(ct);
        watch.CancelAfter(answerTimeout);
        using var response = await SendAsync(url, null, watch.Token, new RangeHeaderValue(offset, offset + count - 1)).ConfigureAwait(false);
        await CheckAsync(response, watch.Token).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.PartialContent) return false;
        var range = response.Content.Headers.ContentRange;
        if (range is null || range.From != offset || range.To != offset + count - 1)
            throw new GitHubHttpException(StoreProblem.Server, 206, null, "the server sent another range than asked: " + range);
        var (done, _) = await CopyAsync(response, destination, count, url, null, count, watch, stallTimeout).ConfigureAwait(false);
        if (done != count) throw new GitHubHttpException(StoreProblem.Offline, 206, null, "range ended after " + done + " of " + count + " bytes");
        return true;
    }

    private static async Task<(long Done, string Sha256)> CopyAsync(HttpResponseMessage response, Stream output, long max, string url, IProgress<(long, long)>? progress,
        long total, CancellationTokenSource watch, TimeSpan stallTimeout)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        watch.CancelAfter(stallTimeout);
        await using var input = await response.Content.ReadAsStreamAsync(watch.Token).ConfigureAwait(false);
        var buffer = new byte[81920];
        long done = 0;
        int read;
        while ((read = await ReadNetworkAsync(input, buffer, watch.Token).ConfigureAwait(false)) > 0)
        {
            done += read;
            if (done > max) throw new GitHubHttpException(StoreProblem.TooLarge, 0, null, url + " is larger than " + max + " bytes");
            sha.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), watch.Token).ConfigureAwait(false);
            watch.CancelAfter(stallTimeout);
            progress?.Report((done, total));
        }
        return (done, Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant());
    }

    /// <summary>A failed read of the answer is the network's fault (Offline), a failed write the disk's.</summary>
    private static async Task<int> ReadNetworkAsync(Stream input, byte[] buffer, CancellationToken ct)
    {
        try { return await input.ReadAsync(buffer, ct).ConfigureAwait(false); }
        catch (IOException ex) { throw new GitHubHttpException(StoreProblem.Offline, 0, null, ex.Message); }
    }
}
