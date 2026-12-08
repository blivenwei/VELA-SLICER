using System.Collections.Immutable;
using System.Text.Json;
using Vela.Application.Tco.Safety;
using Vela.Application.Upload;

namespace Vela.Application.Device;

/// <summary>A storage listing and the root it came from ("gcodes", "timelapse" or "camera").</summary>
public sealed record StorageListing(string Root, ImmutableArray<GcodeFileEntry> Files);

public sealed class DeviceStorageReader : Agents.IDeviceStorageReader
{
    private readonly MoonrakerReadOnlyClient client;
    public DeviceStorageReader(PrinterAddress address)
    {
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        if (address.ApiKey is { } key) keys[address.BaseUri.GetLeftPart(UriPartial.Authority).ToLowerInvariant()] = key;
        client = new(address.BaseUri, TimeSpan.FromSeconds(8), new MoonrakerApiKeyHandler(keys)
        { InnerHandler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(8) } });
    }

    /// <summary>Models, or the recordings: the "timelapse" root when the printer has one, else the U1's "camera" root. Null when
    /// the printer has neither.</summary>
    public async Task<StorageListing?> ListAsync(bool timelapse, CancellationToken ct)
    {
        if (!timelapse) return new("gcodes", DeviceInfo.ParseFiles(await client.ListGcodeFilesAsync(ct).ConfigureAwait(false)));
        JsonElement roots;
        try { roots = await client.ListStorageRootsAsync(ct).ConfigureAwait(false); }
        catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.MethodNotAllowed) { return null; }
        if (roots.ValueKind != JsonValueKind.Array) throw new JsonException("Storage roots are not an array.");
        var names = roots.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.Object && r.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
            .Select(r => r.GetProperty("name").GetString()).ToHashSet(StringComparer.Ordinal);
        var root = names.Contains("timelapse") ? "timelapse" : names.Contains("camera") ? "camera" : null;
        if (root is null) return null;
        return new(root, DeviceInfo.ParseFiles(await client.ListRecordingFilesAsync(root, ct).ConfigureAwait(false)));
    }

    public async Task<byte[]?> ThumbnailAsync(GcodeFileEntry file, string root, IReadOnlyList<GcodeFileEntry> files, CancellationToken ct)
    {
        string? path;
        if (root == "camera")
        {
            var cover = file.Path[..^Path.GetExtension(file.Path).Length] + "_cover.jpg";
            path = files.FirstOrDefault(f => f.Path == cover)?.Path;
            if (path is null || !MoonrakerReadOnlyPolicy.IsRecordingCoverPath(MoonrakerReadOnlyPolicy.EncodeFileName(path))) return null;
            return await client.DownloadStorageThumbnailAsync(root, path, ct).ConfigureAwait(false);
        }
        if (root == "timelapse")
        {
            var slash = file.Path.LastIndexOf('/');
            var directory = slash < 0 ? "" : file.Path[..(slash + 1)];
            var stem = Path.GetFileNameWithoutExtension(file.Path);
            path = files.FirstOrDefault(f => f.Path == directory + ".thumbs/" + stem + ".jpg" || f.Path == directory + ".thumbs/" + stem + ".png")?.Path;
        }
        else path = DeviceInfo.PickThumbnail(DeviceInfo.ParseMetadata(file.Path, await client.GetFileMetadataAsync(file.Path, ct).ConfigureAwait(false)));
        if (path is null || !MoonrakerReadOnlyPolicy.IsThumbnailPath(MoonrakerReadOnlyPolicy.EncodeFileName(path))) return null;
        return await client.DownloadStorageThumbnailAsync(root, path, ct).ConfigureAwait(false);
    }
    public void Dispose() => client.Dispose();
}
