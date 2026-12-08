using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Vela.Application.Tco.Safety;
using Vela.Application.Upload;

namespace Vela.Application.Device;

public sealed record StorageDeleteResult(int Deleted, int InUse, int Failed, int Skipped);

/// <summary>The storage page's explicit write and download channel, separate from the read-only client: downloads whole files and
/// deletes files of the gcodes, timelapse and camera roots on the configured printer only. Never sends G-code or touches the
/// print state; Moonraker refuses to delete the file in print.</summary>
public sealed partial class DeviceStorageEditor : Agents.IDeviceStorageEditor
{
    private readonly PrinterAddress address;
    private readonly HttpClient http;

    public DeviceStorageEditor(PrinterAddress address)
    {
        this.address = address;
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        if (address.ApiKey is { } key) keys[address.BaseUri.GetLeftPart(UriPartial.Authority).ToLowerInvariant()] = key;
        http = new HttpClient(new MoonrakerApiKeyHandler(keys)
        { InnerHandler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(8) } })
        { BaseAddress = address.BaseUri, Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>The 14-digit time a U1 recording name ends with: the date_index of camera.delete_timelapse_instance.</summary>
    [GeneratedRegex(@"_(\d{14})\.[A-Za-z0-9]+$", RegexOptions.CultureInvariant)] private static partial Regex DateIndex();

    public static string? RecordingDateIndex(string path) => DateIndex().Match(path) is { Success: true } m ? m.Groups[1].Value : null;

    public static string FreePath(string folder, string fileName)
    {
        var name = Path.GetFileName(fileName.Replace('/', Path.DirectorySeparatorChar));
        foreach (var bad in Path.GetInvalidFileNameChars()) name = name.Replace(bad, '_');
        if (name.Trim('.', ' ').Length == 0) name = "file";
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        var candidate = Path.Combine(folder, name);
        for (var n = 1; File.Exists(candidate) || File.Exists(candidate + ".part"); n++) candidate = Path.Combine(folder, stem + " (" + n + ")" + extension);
        return candidate;
    }

    /// <summary>Downloads through "destination.part" (removed on failure or cancellation); reports the bytes written so far.</summary>
    public async Task DownloadAsync(string root, string path, string destination, IProgress<long>? progress, CancellationToken ct)
    {
        var uri = FileUri(root, path);
        // A name of this call alone, removed only when this call created it: another writer's file is never touched.
        var part = destination + "." + Guid.NewGuid().ToString("N")[..8] + ".part";
        var created = false;
        try
        {
            using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) throw new HttpRequestException("The printer answered " + (int)response.StatusCode + ".", null, response.StatusCode);
            await using (var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                created = true;
                var buffer = new byte[81920];
                long written = 0;
                int read;
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                while (true)
                {
                    idle.CancelAfter(TimeSpan.FromSeconds(30)); // a stalled transfer ends instead of hanging
                    read = await input.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
                    if (read == 0) break;
                    await output.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    written += read;
                    progress?.Report(written);
                }
                if (response.Content.Headers.ContentLength is { } length && written != length)
                    throw new IOException("The download ended early (" + written + " of " + length + " bytes).");
            }
            File.Move(part, destination, overwrite: false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { if (created) TryDelete(part); throw new TimeoutException("The printer stopped sending the file."); }
        catch { if (created) TryDelete(part); throw; }
    }

    /// <summary>Deletes: one HTTP DELETE per file for gcodes / timelapse, one camera.delete_timelapse_instance call for the U1's
    /// recordings (as Snapmaker Orca).</summary>
    public async Task<StorageDeleteResult> DeleteAsync(string root, IReadOnlyList<string> paths, CancellationToken ct)
    {
        if (root == "camera") return await DeleteRecordingsAsync(paths, ct).ConfigureAwait(false);
        int deleted = 0, inUse = 0, failed = 0;
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            using var request = new HttpRequestMessage(HttpMethod.Delete, FileUri(root, path));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                using var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode) { deleted++; continue; }
                var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.Forbidden && body.Contains("in use", StringComparison.OrdinalIgnoreCase)) inUse++;
                else failed++;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException && !ct.IsCancellationRequested) { failed++; }
        }
        return new(deleted, inUse, failed, 0);
    }

    private async Task<StorageDeleteResult> DeleteRecordingsAsync(IReadOnlyList<string> paths, CancellationToken ct)
    {
        try { return await CallDeleteRecordingsAsync(paths, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException("The printer did not answer the deletion in time."); }
    }

    private async Task<StorageDeleteResult> CallDeleteRecordingsAsync(IReadOnlyList<string> paths, CancellationToken ct)
    {
        var indices = paths.Select(p => (Path: p, Index: RecordingDateIndex(p))).ToList();
        var ids = indices.Where(i => i.Index is not null).Select(i => i.Index!).Distinct(StringComparer.Ordinal).ToList();
        var skipped = indices.Count(i => i.Index is null);
        if (ids.Count == 0) return new(0, 0, 0, skipped);
        foreach (var path in paths) _ = FileUri("camera", path);
        var id = Random.Shared.Next(100000, int.MaxValue);
        var request = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "camera.delete_timelapse_instance",
            // req_id: the firmware's repeater requires it.
            ["params"] = new JsonObject { ["date_index"] = ids[0], ["date_indices"] = new JsonArray(ids.Select(i => (JsonNode)i).ToArray()), ["req_id"] = id },
            ["id"] = id,
        };
        using var socket = new ClientWebSocket();
        if (address.ApiKey is { } key) socket.Options.SetRequestHeader("X-Api-Key", key);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var wsUri = new UriBuilder(address.BaseUri) { Scheme = address.BaseUri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws", Path = "/websocket", Query = "" }.Uri;
        await socket.ConnectAsync(wsUri, timeout.Token).ConfigureAwait(false);
        await socket.SendAsync(Encoding.UTF8.GetBytes(request.ToJsonString()), WebSocketMessageType.Text, true, timeout.Token).ConfigureAwait(false);
        var buffer = new byte[64 * 1024];
        while (true)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult received;
            do
            {
                received = await socket.ReceiveAsync(buffer, timeout.Token).ConfigureAwait(false);
                if (received.MessageType == WebSocketMessageType.Close) throw new IOException("The printer closed the connection.");
                message.Write(buffer, 0, received.Count);
                if (message.Length > 16 * 1024 * 1024) throw new IOException("The printer's answer is too large.");
            } while (!received.EndOfMessage);
            using var json = JsonDocument.Parse(message.ToArray());
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("id", out var answer)
                || answer.ValueKind != JsonValueKind.Number || !answer.TryGetInt32(out var got) || got != id) continue; // notifications
            // The answer is in; the close handshake gets two seconds and the connection is dropped after that.
            using (var closing = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                closing.CancelAfter(TimeSpan.FromSeconds(2));
                try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, closing.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException) { socket.Abort(); }
            }
            if (json.RootElement.TryGetProperty("error", out var error))
                throw new IOException("The printer refused: " + (error.ValueKind == JsonValueKind.Object && error.TryGetProperty("message", out var m) ? m.ToString() : error.ToString()));
            return new(indices.Count - skipped, 0, 0, skipped);
        }
    }

    private Uri FileUri(string root, string path)
    {
        if (root is not ("gcodes" or "timelapse" or "camera")) throw new ArgumentException("Unsupported storage root.", nameof(root));
        var encoded = MoonrakerReadOnlyPolicy.EncodeFileName(path);
        if (MoonrakerReadOnlyPolicy.DecodeFileName(encoded) is null || path.Split('/').Any(s => s.StartsWith('.')))
            throw new ArgumentException("Not a plain storage file: " + path, nameof(path));
        var uri = new Uri(address.BaseUri, "/server/files/" + root + "/" + encoded);
        if (Uri.Compare(uri, address.BaseUri, UriComponents.SchemeAndServer, UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) != 0)
            throw new ArgumentException("The request leaves the configured printer.", nameof(path));
        return uri;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Dispose() => http.Dispose();
}
