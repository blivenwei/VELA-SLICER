using System.Text;
using System.Text.Json;
using Vela.Contracts;

namespace Vela.Application;

public sealed partial class WorkerClient
{
    public async Task<KernelResult<JsonElement>> GetGuideProfileAsync(string vendor, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return new(ErrorCode.Cancelled, default);
        if (string.IsNullOrWhiteSpace(vendor) || vendor.Length > 1024 || vendor.Contains('\0'))
            return new(ErrorCode.InvalidArgument, default, "Vendor must be a bounded UTF-8 identifier.");
        try
        {
            _ = new UTF8Encoding(false, true).GetByteCount(vendor);
            var response = await RequestAsync("guide-profile", new { vendor }, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (response.ProtocolVersion != WorkerProtocol.Version || response.Kind != "result" || !Enum.IsDefined(response.ErrorCode))
                return new(ErrorCode.ProtocolMismatch, default, "Invalid guide profile response envelope.");
            if (response.ErrorCode != ErrorCode.Success) return new(response.ErrorCode, default, response.Message);
            if (response.Data is not { ValueKind: JsonValueKind.Object } profile)
                return new(ErrorCode.ProtocolMismatch, default, "Guide metadata response is missing.");
            ValidateGuideMetadata(profile);
            return new(ErrorCode.Success, profile.Clone());
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, default); }
        catch (EncoderFallbackException) { return new(ErrorCode.InvalidArgument, default, "Vendor is not valid UTF-8 text."); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException || ex is InvalidOperationException and not ObjectDisposedException)
        { return new(ErrorCode.ProtocolMismatch, default, ex.Message); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        { return new(ErrorCode.WorkerExited, default, ex.Message); }
    }

    private static void ValidateGuideMetadata(JsonElement profile)
    {
        if (Encoding.UTF8.GetByteCount(profile.GetRawText()) + 1 > 4 * 1024 * 1024)
            throw new InvalidDataException("Guide metadata exceeds native byte budget.");
        CheckGuideKeys(profile, 0);
        if (!profile.TryGetProperty("model", out var models) || models.ValueKind != JsonValueKind.Array
            || !profile.TryGetProperty("filament", out var filaments) || filaments.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Guide metadata requires model array and filament object.");
        foreach (var model in models.EnumerateArray())
            foreach (string key in new[] { "model", "name", "vendor", "nozzle_diameter", "nozzle_selected", "materials", "cover" })
                RequireGuideString(model, key);
        foreach (var filament in filaments.EnumerateObject())
            foreach (string key in new[] { "vendor", "type", "models" }) RequireGuideString(filament.Value, key);
    }
    private static void RequireGuideString(JsonElement value, string key)
    {
        if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(key, out var field) || field.ValueKind != JsonValueKind.String)
            throw new InvalidDataException("Invalid guide metadata field: " + key);
    }
    private static void CheckGuideKeys(JsonElement value, int depth)
    {
        if (depth > 64) throw new InvalidDataException("Guide metadata nesting exceeds limit.");
        if (value.ValueKind == JsonValueKind.Object)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in value.EnumerateObject())
            { if (!keys.Add(property.Name)) throw new InvalidDataException("Duplicate guide metadata key."); CheckGuideKeys(property.Value, depth + 1); }
        }
        else if (value.ValueKind == JsonValueKind.Array) foreach (var element in value.EnumerateArray()) CheckGuideKeys(element, depth + 1);
    }
}
