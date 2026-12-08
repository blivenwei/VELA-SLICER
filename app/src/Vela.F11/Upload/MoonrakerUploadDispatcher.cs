using Vela.Contracts;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;

namespace Vela.F11.Upload;

/// <summary>HTTP-stage borrowed content only. Never store this request in the upload queue. Constructing it is not upload
/// authorization: the Native-owned controlled-output adapter must borrow the held stream immediately before use.
/// <see cref="Progress"/> receives the bytes of the file part written so far (display only).</summary>
public sealed record MoonrakerUploadRequest(Uri PrinterBaseUri, string ProjectName, Guid SliceJobId,
    Stream HeldContent, long Length, string Sha256, bool PrintAfterUpload = false, IProgress<long>? Progress = null);

public sealed class MoonrakerUploadDispatcher(HttpClient uploadClient, UnknownDeliveryReconciler reconciler)
    : IUploadAttemptDispatcher<MoonrakerUploadRequest>
{
    public static HttpClient CreateUploadClient() => new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(10),
        AllowAutoRedirect = false
    }) { Timeout = Timeout.InfiniteTimeSpan };

    public async Task<UploadAttemptOutcome> DispatchAsync(MoonrakerUploadRequest request, UploadAttemptContext context, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return new(ErrorCode.Cancelled, UploadAttemptDisposition.Cancelled);
        if (!ValidRequest(request) || context.ConnectTimeout != TimeSpan.FromSeconds(10)
            || context.TransferTimeout <= TimeSpan.Zero || context.TransferTimeout > TimeSpan.FromMinutes(15))
            return new(ErrorCode.InvalidArgument, UploadAttemptDisposition.PermanentFailure, Message: "Incomplete HTTP-stage borrowed content or timeout policy.");
        var remoteName = request.ProjectName + "_" + request.SliceJobId.ToString("N")[..8] + ".gcode";
        var serializationStarted = false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(context.TransferTimeout);
        using var multipart = new MultipartFormDataContent();
        multipart.Add(new BorrowedFileContent(request.HeldContent, request.Length, request.Progress), "file", remoteName);
        multipart.Add(new StringContent("gcodes"), "root");
        multipart.Add(new StringContent(request.Sha256), "checksum");
        // Never let upload completion start a print before the client knows delivery. A separate Native-owned start hook may act only
        // after known delivery, a fresh current-identity gate, and no uncertainty in task history.
        multipart.Add(new StringContent("false"), "print");
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(request.PrinterBaseUri, "/server/files/upload"))
        { Content = new ObservedContent(multipart, () => serializationStarted = true) };
        try
        {
            var response = await uploadClient.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            var handedOff = false;
            try
            {
                var status = (int)response.StatusCode;
                if (status is >= 200 and < 300)
                {
                    handedOff = true;
                    return new(ErrorCode.Success, UploadAttemptDisposition.Delivered, UnknownDeliveryObserved: context.DeliveryWasPreviouslyUncertain,
                        Message: request.PrintAfterUpload ? "File delivered; the separately gated print-start hook has not run." : null,
                        RemoteItem: ReadRemoteItemAsync(response, remoteName));
                }
                if (status is >= 400 and < 500)
                    return new(ErrorCode.IoError, UploadAttemptDisposition.PermanentFailure, UploadFailureKind.Client4xx,
                        context.DeliveryWasPreviouslyUncertain, "Moonraker rejected the upload: HTTP " + status);
                if (status is >= 500 and < 600)
                    return new(ErrorCode.IoError, UploadAttemptDisposition.RetryableFailure, UploadFailureKind.Server5xx,
                        context.DeliveryWasPreviouslyUncertain, "Moonraker upload failed explicitly: HTTP " + status);
                return new(ErrorCode.ProtocolMismatch, UploadAttemptDisposition.PermanentFailure, Message: "Unexpected upload HTTP status: " + status);
            }
            finally { if (!handedOff) response.Dispose(); }
        }
        catch (HttpRequestException ex) when (!serializationStarted && SocketErrorOf(ex) == SocketError.ConnectionRefused)
        { return new(ErrorCode.IoError, UploadAttemptDisposition.RetryableFailure, UploadFailureKind.ConnectionRefused, Message: ex.Message); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException)
        {
            // Body progress does not prove whether headers reached the server. Except a proven connection refusal, a disconnect even before
            // serialization is conservatively uncertain. Use the independent F4 query, not the cancelled upload token, and await its terminal
            // before returning the borrowed file lease.
            return await reconciler.ReconcileAsync(request, remoteName, CancellationToken.None).ConfigureAwait(false);
        }
    }

    public static readonly TimeSpan RemoteItemTimeout = TimeSpan.FromSeconds(0.5);
    public const int MaximumRemoteItemBytes = 64 * 1024;

    /// <summary>Reads a delivered upload's answer body in the background (at most <see cref="MaximumRemoteItemBytes"/>, within
    /// <see cref="RemoteItemTimeout"/>, not on the upload's token) and releases the response. Any failure gives null. The budget runs
    /// from the hand-over, so a busy thread pool cannot hold the response longer.</summary>
    private static Task<RemoteFileItem?> ReadRemoteItemAsync(HttpResponseMessage response, string remoteName)
    {
        var timeout = new CancellationTokenSource(RemoteItemTimeout);
        return Task.Run(() => ReadRemoteItemCoreAsync(response, remoteName, timeout));
    }

    private static async Task<RemoteFileItem?> ReadRemoteItemCoreAsync(HttpResponseMessage response, string remoteName, CancellationTokenSource timeout)
    {
        try
        {
            if (timeout.IsCancellationRequested || response.Content.Headers.ContentLength is > MaximumRemoteItemBytes) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var buffer = new byte[MaximumRemoteItemBytes + 1];
            int total = 0, read;
            while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total), timeout.Token).ConfigureAwait(false)) > 0) total += read;
            return total > MaximumRemoteItemBytes ? null : ParseRemoteItem(buffer.AsSpan(0, total), remoteName);
        }
        catch (Exception) { return null; }   // the side path never fails anything
        finally { response.Dispose(); timeout.Dispose(); }
    }

    public static RemoteFileItem? ParseRemoteItem(ReadOnlySpan<byte> body, string remoteName)
    {
        try
        {
            var reader = new System.Text.Json.Utf8JsonReader(body, new System.Text.Json.JsonReaderOptions { MaxDepth = 16 });
            using var document = System.Text.Json.JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object || !root.TryGetProperty("item", out var item) || item.ValueKind != System.Text.Json.JsonValueKind.Object)
                return null;
            if (!item.TryGetProperty("path", out var path) || path.ValueKind != System.Text.Json.JsonValueKind.String || path.GetString() != remoteName) return null;
            if (!item.TryGetProperty("size", out var size) || size.ValueKind != System.Text.Json.JsonValueKind.Number || !size.TryGetInt64(out var bytes) || bytes < 0) return null;
            if (!item.TryGetProperty("modified", out var modified) || modified.ValueKind != System.Text.Json.JsonValueKind.Number
                || !modified.TryGetDouble(out var seconds) || !double.IsFinite(seconds) || seconds <= 0) return null;
            return new(remoteName, bytes, seconds);
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private static bool ValidRequest(MoonrakerUploadRequest request)
    {
        try
        {
            return request is not null && request.PrinterBaseUri is { IsAbsoluteUri: true } uri
                && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
                && uri.AbsolutePath == "/" && request.SliceJobId != Guid.Empty && request.Length > 0
                && request.Sha256 is { Length: 64 } sha && sha.All(char.IsAsciiHexDigit)
                && request.ProjectName is { Length: > 0 } name && name.Trim() == name && name is not ("." or "..")
                && !name.EndsWith('.') && !name.Any(character => char.IsControl(character) || character is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')
                && request.HeldContent is { CanRead: true, CanSeek: true } stream && stream.Position == 0 && stream.Length == request.Length;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or NotSupportedException) { return false; }
    }

    private static SocketError? SocketErrorOf(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
            if (current is SocketException socket) return socket.SocketErrorCode;
        return null;
    }

    private sealed class BorrowedFileContent : HttpContent
    {
        private readonly Stream content;
        private readonly long length;
        private readonly IProgress<long>? progress;
        public BorrowedFileContent(Stream content, long length, IProgress<long>? progress = null)
        { this.content = content; this.length = length; this.progress = progress; Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream"); }
        protected override bool TryComputeLength(out long computed) { computed = length; return true; }
        protected override Task SerializeToStreamAsync(Stream target, TransportContext? context) => CopyAsync(target, CancellationToken.None);
        protected override Task SerializeToStreamAsync(Stream target, TransportContext? context, CancellationToken cancellationToken)
            => CopyAsync(target, cancellationToken);
        private async Task CopyAsync(Stream target, CancellationToken cancellationToken)
        {
            if (progress is null) { await content.CopyToAsync(target, cancellationToken).ConfigureAwait(false); return; }
            var buffer = new byte[81920];
            long written = 0;
            int read;
            while ((read = await content.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                written += read;
                progress.Report(written);
            }
        }
        // The parent owns the validated stream. HttpContent disposal never closes it.
    }

    private sealed class ObservedContent : HttpContent
    {
        private readonly HttpContent content;
        private readonly Action started;
        public ObservedContent(HttpContent content, Action started)
        {
            this.content = content; this.started = started;
            foreach (var header in content.Headers) Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
        protected override bool TryComputeLength(out long length)
        {
            if (content.Headers.ContentLength is { } known) { length = known; return true; }
            length = 0; return false;
        }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        { started(); return content.CopyToAsync(stream); }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        { started(); return content.CopyToAsync(stream, cancellationToken); }
    }
}
