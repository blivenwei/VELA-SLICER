using Vela.Application.Upload;

namespace Vela.Application.Device;

/// <summary>The live print view's periodic check of the printed file's entry (size and modification time against the upload
/// stamp). Read-only: GET /server/files/list through the whitelist client, one request at a time.</summary>
public sealed class LivePrintFileList : Agents.ILivePrintFileLookup
{
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(2);
    private readonly Tco.Safety.MoonrakerReadOnlyClient client;
    private readonly SemaphoreSlim gate = new(1, 1);

    public PrinterAddress Address { get; }

    public LivePrintFileList(PrinterAddress address, Func<HttpMessageHandler>? network = null)
    {
        ArgumentNullException.ThrowIfNull(address);
        Address = address;
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        if (address.ApiKey is { } key) keys[address.BaseUri.GetLeftPart(UriPartial.Authority).ToLowerInvariant()] = key;
        var handler = new MoonrakerApiKeyHandler(keys)
        { InnerHandler = network?.Invoke() ?? new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = RequestTimeout } };
        client = new Tco.Safety.MoonrakerReadOnlyClient(address.BaseUri, RequestTimeout, handler);
    }

    /// <summary>The gcodes-root entry of <paramref name="remoteFileName"/> (null: not listed). Throws as the client does on failure.</summary>
    public async Task<GcodeFileEntry?> FindFileAsync(string remoteFileName, CancellationToken ct = default)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var files = DeviceInfo.ParseFiles(await client.ListGcodeFilesAsync(ct).ConfigureAwait(false));
            foreach (var file in files) if (string.Equals(file.Path, remoteFileName, StringComparison.Ordinal)) return file;
            return null;
        }
        finally { gate.Release(); }
    }

    public async Task<byte[]?> ReadPieceAsync(string remoteFileName, long offset, int count, CancellationToken ct = default) =>
        await client.ReadGcodePieceAsync(remoteFileName, offset, count, ct).ConfigureAwait(false);

    // the gate is not disposed: a check still running when the window closes releases it afterwards
    public void Dispose() => client.Dispose();
}
