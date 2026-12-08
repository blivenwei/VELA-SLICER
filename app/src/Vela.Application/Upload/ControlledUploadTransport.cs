using System.Text.Json;
using Vela.Application.Tco.Safety;
using Vela.Contracts;
using Vela.F11.Upload;

namespace Vela.Application.Upload;

/// <summary>Stream-free queue metadata for one captured slice. Content is only reachable through
/// <see cref="SendThroughGateAsync"/>, i.e. through the central safe-output gate.</summary>
public interface IControlledUploadSource
{
    Guid SliceJobId { get; }
    string ProjectName { get; }
    long Length { get; }
    KernelResult CheckCurrent();
    /// <summary>Runs the full gate for the captured slice and, only after it passes, hands the held validated stream to
    /// <paramref name="transport"/>. Returns the gate/transport terminal plus the gate verdict (null when none was reached).</summary>
    Task<SafeOutputOutcome> SendThroughGateAsync(IControlledOutputTransport transport, CancellationToken cancellationToken);
}

/// <summary>The upload endpoint of the gate: one Moonraker attempt with the held validated stream. Multipart always carries
/// print=false; this type has no way to start a print.</summary>
public sealed class MoonrakerControlledOutputTransport(MoonrakerUploadDispatcher http, Uri printerBaseUri,
    string projectName, Guid sliceJobId, UploadAttemptContext context, IProgress<long>? progress = null) : IControlledOutputTransport
{
    /// <summary>The printer this attempt goes to, as <see cref="PrinterAddress.PrinterKey"/>.</summary>
    public string PrinterKey => printerBaseUri.GetLeftPart(UriPartial.Authority).ToLowerInvariant() + "/";

    /// <summary>The file name this attempt writes on the printer (the queue row's own base name: the print dialog's name differs
    /// from the editor's project name).</summary>
    public string RemoteName => RemoteFileName(projectName, sliceJobId);

    public UploadAttemptOutcome? Outcome { get; private set; }

    public async Task<KernelResult> SendAsync(SafeOutputValidatedOutput output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        var request = new MoonrakerUploadRequest(printerBaseUri, projectName, sliceJobId, output.HeldContent,
            output.Binding.FinalGcodeLength, output.Binding.Slice.GcodeSha256, PrintAfterUpload: false, Progress: progress);
        var outcome = await http.DispatchAsync(request, context, cancellationToken).ConfigureAwait(false);
        Outcome = outcome;
        return outcome.Disposition == UploadAttemptDisposition.Delivered ? new(ErrorCode.Success)
            : new(outcome.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : outcome.ErrorCode, outcome.Message);
    }

    public static string RemoteFileName(string projectName, Guid sliceJobId) => projectName + "_" + sliceJobId.ToString("N")[..8] + ".gcode";
}

internal sealed class MoonrakerApiKeyHandler(IReadOnlyDictionary<string, string> keys) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is { } uri && keys.TryGetValue(uri.GetLeftPart(UriPartial.Authority).ToLowerInvariant(), out var key))
            request.Headers.TryAddWithoutValidation("X-Api-Key", key);
        return base.SendAsync(request, cancellationToken);
    }
}

internal sealed class MoonrakerReadOnlyFileList(Func<IReadOnlyDictionary<string, string>> keys) : IReadOnlyMoonrakerFileList
{
    public static TimeSpan QueryTimeout { get; } = TimeSpan.FromSeconds(10);
    public async Task<KernelResult<JsonElement>> ListGcodesAsync(Uri printerBaseUri, CancellationToken cancellationToken)
    {
        try
        {
            var network = new MoonrakerApiKeyHandler(keys())
            { InnerHandler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = QueryTimeout } };
            using var client = new MoonrakerReadOnlyClient(printerBaseUri, QueryTimeout, network);
            return new(ErrorCode.Success, await client.ListGcodeFilesAsync(cancellationToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException ex) { return new(ErrorCode.Cancelled, default, ex.Message); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or JsonException or InvalidOperationException or ArgumentException)
        { return new(ErrorCode.IoError, default, ex.Message); }
    }
}

public static class MoonrakerConnectionProbe
{
    public static async Task<KernelResult<string>> ProbeAsync(PrinterAddress address, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        try
        {
            var keys = new Dictionary<string, string>(StringComparer.Ordinal);
            if (address.ApiKey is { } key) keys[address.BaseUri.GetLeftPart(UriPartial.Authority).ToLowerInvariant()] = key;
            var network = new MoonrakerApiKeyHandler(keys)
            { InnerHandler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(5) } };
            using var client = new MoonrakerReadOnlyClient(address.BaseUri, TimeSpan.FromSeconds(5), network);
            var info = await client.GetServerInfoAsync(cancellationToken).ConfigureAwait(false);
            var version = info.ValueKind == JsonValueKind.Object && info.TryGetProperty("moonraker_version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var state = info.ValueKind == JsonValueKind.Object && info.TryGetProperty("klippy_state", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            return new(ErrorCode.Success, "Moonraker " + (version ?? "?") + (state is null ? "" : ", klippy " + state));
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or JsonException or InvalidOperationException or ArgumentException)
        { return new(ErrorCode.IoError, null, ex.Message); }
    }
}
