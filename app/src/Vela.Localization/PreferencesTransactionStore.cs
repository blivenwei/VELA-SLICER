using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Contracts;

namespace Vela.Localization;

public sealed record PreferencesSnapshot(string Path, string? Sha256, JsonElement Document);

public sealed class PreferencesTransactionStore
{
    public const int MaximumBytes = 1024 * 1024;
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(PathComparer);
    private sealed record ActivePatch(string Path, ActivePatch? Parent);
    private static readonly AsyncLocal<ActivePatch?> ActivePatches = new();
    private readonly string path;
    private readonly SemaphoreSlim gate;
    public PreferencesTransactionStore(string preferencesPath)
    {
        path = System.IO.Path.GetFullPath(preferencesPath);
        gate = Gates.GetOrAdd(path, static _ => new SemaphoreSlim(1, 1));
    }
    public KernelResult<PreferencesSnapshot> Read(CancellationToken ct = default) => ReadAsync(ct).GetAwaiter().GetResult();
    public async Task<KernelResult<PreferencesSnapshot>> ReadAsync(CancellationToken ct = default)
    {
        if (InsidePatch()) return new(ErrorCode.Busy, null, "A preferences patch cannot re-enter the same authority.");
        bool entered = false;
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(false); entered = true; ct.ThrowIfCancellationRequested();
            var snapshot = ReadCore();
            return new(ErrorCode.Success, snapshot);
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException)
        { return new(ErrorCode.ConfigurationInvalid, null, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        { return new(ErrorCode.IoError, null, ex.Message); }
        catch (Exception ex) { return new(ErrorCode.InternalError, null, ex.Message); }
        finally { if (entered) gate.Release(); }
    }
    public KernelResult<PreferencesSnapshot> Update(Func<JsonObject, KernelResult> patch,
        PreferencesSnapshot? expected = null, CancellationToken ct = default)
        => UpdateAsync(patch, expected, ct).GetAwaiter().GetResult();
    public async Task<KernelResult<PreferencesSnapshot>> UpdateAsync(Func<JsonObject, KernelResult> patch,
        PreferencesSnapshot? expected = null, CancellationToken ct = default)
    {
        if (patch is null || expected is not null && !PathComparer.Equals(path, expected.Path)) return new(ErrorCode.InvalidArgument, null);
        if (InsidePatch()) return new(ErrorCode.Busy, null, "A preferences patch cannot re-enter the same authority.");
        bool entered = false; string? stage = null;
        try
        {
            await gate.WaitAsync(ct).ConfigureAwait(false); entered = true; ct.ThrowIfCancellationRequested();
            var before = ReadCore();
            if (expected is not null && before.Sha256 != expected.Sha256)
                return new(ErrorCode.Busy, null, "Preferences changed since the supplied snapshot.");
            var candidate = JsonNode.Parse(before.Document.GetRawText())!.AsObject();
            KernelResult patched;
            var previousPatch = ActivePatches.Value; ActivePatches.Value = new(path, previousPatch);
            try { patched = patch(candidate); }
            finally { ActivePatches.Value = previousPatch; }
            if (!patched.IsSuccess) return new(patched.ErrorCode, null, patched.Message);
            ct.ThrowIfCancellationRequested();
            byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(candidate, new JsonSerializerOptions { WriteIndented = true });
            if (bytes.Length > MaximumBytes) return new(ErrorCode.ConfigurationInvalid, null, "Preferences exceed supported size.");
            using var parsed = ParseStrict(bytes);
            if (FinishMarker(before.Document) != FinishMarker(parsed.RootElement))
                return new(ErrorCode.Unsupported, null, "First-run completion requires a separate verified installation transaction.");
            // Preallocate the result before publication. A managed allocation failure must not
            // report a failed transaction after the file was successfully replaced.
            var committed = new KernelResult<PreferencesSnapshot>(ErrorCode.Success, new(path, Hash(bytes), parsed.RootElement.Clone()));
            string directory = System.IO.Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(directory);
            stage = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var stream = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
            {
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            if (ReadCore().Sha256 != before.Sha256)
                return new(ErrorCode.Busy, null, "Preferences changed before publication.");
            ct.ThrowIfCancellationRequested();
            // Same-directory publication; this does not claim atomic compare-and-swap against uncooperative processes.
            if (before.Sha256 is null) File.Move(stage, path);
            else File.Replace(stage, path, null);
            stage = null;
            return committed;
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException)
        { return new(ErrorCode.ConfigurationInvalid, null, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        { return new(ErrorCode.IoError, null, ex.Message); }
        catch (Exception ex) { return new(ErrorCode.InternalError, null, ex.Message); }
        finally
        {
            if (stage is not null) try { File.Delete(stage); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { System.Diagnostics.Trace.WriteLine(ex); }
            if (entered) gate.Release();
        }
    }
    private bool InsidePatch()
    {
        for (var active = ActivePatches.Value; active is not null; active = active.Parent)
            if (PathComparer.Equals(path, active.Path)) return true;
        return false;
    }
    private PreferencesSnapshot ReadCore()
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaximumBytes) throw new InvalidDataException("Preferences exceed supported size.");
            byte[] bytes = new byte[checked((int)stream.Length)]; stream.ReadExactly(bytes);
            using var json = ParseStrict(bytes); return new(path, Hash(bytes), json.RootElement.Clone());
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        { return new(path, null, JsonSerializer.SerializeToElement(new JsonObject())); }
    }
    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    private static string? FinishMarker(JsonElement root) => root.TryGetProperty("firstguide", out var guide)
        && guide.TryGetProperty("finish", out var marker) ? marker.GetRawText() : null;
    private static JsonDocument ParseStrict(byte[] bytes)
    {
        int bom = bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
        var document = JsonDocument.Parse(bytes.AsMemory(bom), new JsonDocumentOptions { MaxDepth = 64 });
        try
        {
            void Unique(JsonElement value)
            {
                if (value.ValueKind == JsonValueKind.Object)
                {
                    var keys = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var property in value.EnumerateObject())
                    { if (!keys.Add(property.Name)) throw new InvalidDataException("Duplicate preferences key."); Unique(property.Value); }
                }
                else if (value.ValueKind == JsonValueKind.Array) foreach (var element in value.EnumerateArray()) Unique(element);
            }
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Preferences must be an object.");
            Unique(root);
            foreach (string section in new[] { "app", "firstguide" })
                if (root.TryGetProperty(section, out var value) && value.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException("Preferences section must be an object: " + section);
            if (root.TryGetProperty("app", out var app) && app.TryGetProperty("language", out var language) && language.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("Preferences language must be a string.");
            if (root.TryGetProperty("firstguide", out var guide) && guide.TryGetProperty("finish", out var finish)
                && (finish.ValueKind != JsonValueKind.String || finish.GetString() is not ("" or "0" or "1")))
                throw new InvalidDataException("Invalid first-run completion marker.");
            if (root.TryGetProperty("models", out var models))
            {
                if (models.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Preferences models must be an array.");
                foreach (var model in models.EnumerateArray())
                    foreach (string field in new[] { "vendor", "model", "nozzle_diameter" })
                        if (model.ValueKind != JsonValueKind.Object || !model.TryGetProperty(field, out var value) || value.ValueKind != JsonValueKind.String)
                            throw new InvalidDataException("Invalid installed model entry.");
            }
            if (root.TryGetProperty("filaments", out var filaments) && (filaments.ValueKind != JsonValueKind.Array
                || filaments.EnumerateArray().Any(value => value.ValueKind != JsonValueKind.String)))
                throw new InvalidDataException("Preferences filaments must be a string array.");
            return document;
        }
        catch { document.Dispose(); throw; }
    }
}
