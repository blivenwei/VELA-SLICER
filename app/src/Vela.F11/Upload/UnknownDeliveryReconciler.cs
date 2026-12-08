using System.Text.Json;
using Vela.Contracts;

namespace Vela.F11.Upload;

public interface IReadOnlyMoonrakerFileList
{
    Task<KernelResult<JsonElement>> ListGcodesAsync(Uri printerBaseUri, CancellationToken cancellationToken);
}

public sealed class UnknownDeliveryReconciler(IReadOnlyMoonrakerFileList readOnlyFiles)
{
    public async Task<UploadAttemptOutcome> ReconcileAsync(MoonrakerUploadRequest request, string remoteFileName, CancellationToken cancellationToken)
    {
        try
        {
            var query = await readOnlyFiles.ListGcodesAsync(request.PrinterBaseUri, cancellationToken).ConfigureAwait(false);
            if (!query.IsSuccess) return AwaitConfirmation(query.ErrorCode, query.Message);
            if (query.Value.ValueKind != JsonValueKind.Array) return AwaitConfirmation(ErrorCode.ProtocolMismatch, "Invalid Moonraker file-list result.");
            JsonElement? found = null;
            foreach (var row in query.Value.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object) return AwaitConfirmation(ErrorCode.ProtocolMismatch, "Invalid Moonraker file entry.");
                var fields = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in row.EnumerateObject())
                    if (!fields.Add(property.Name)) return AwaitConfirmation(ErrorCode.ProtocolMismatch, "Duplicate Moonraker file entry field.");
                if (!row.TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.String
                    || !row.TryGetProperty("size", out var size) || !size.TryGetInt64(out var byteLength) || byteLength < 0)
                    return AwaitConfirmation(ErrorCode.ProtocolMismatch, "Missing Moonraker file name or byte length.");
                if (path.GetString() != remoteFileName) continue;
                if (found is not null) return AwaitConfirmation(ErrorCode.ProtocolMismatch, "Ambiguous remote filename.");
                found = row;
            }
            if (found is not { } match)
                return new(ErrorCode.IoError, UploadAttemptDisposition.RetryableFailure, UploadFailureKind.ReconciledNotDelivered, true,
                    "The authoritative file list does not contain this upload; a retry may deliver it, but printing still requires user confirmation.");
            if (match.GetProperty("size").GetInt64() != request.Length)
                return Damaged("Remote file length differs from the held local file.");
            if (match.TryGetProperty("checksum", out var checksum) && checksum.ValueKind != JsonValueKind.Null
                && (checksum.ValueKind != JsonValueKind.String || !string.Equals(checksum.GetString(), request.Sha256, StringComparison.OrdinalIgnoreCase)))
                return Damaged("Remote file checksum differs from the held local SHA-256.");
            return new(ErrorCode.Success, UploadAttemptDisposition.Delivered, UnknownDeliveryObserved: true,
                Message: request.PrintAfterUpload ? "File delivery confirmed; print start requires user confirmation after an uncertain upload." : "File delivery confirmed by read-only file list.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or JsonException or InvalidOperationException)
        { return AwaitConfirmation(ex is OperationCanceledException ? ErrorCode.Cancelled : ErrorCode.IoError, ex.Message); }
    }

    private static UploadAttemptOutcome AwaitConfirmation(ErrorCode code, string? message)
        => new(code, UploadAttemptDisposition.AwaitingConfirmation, UnknownDeliveryObserved: true, Message: message);
    private static UploadAttemptOutcome Damaged(string message)
        => new(ErrorCode.ProtocolMismatch, UploadAttemptDisposition.PermanentFailure, UploadFailureKind.DamagedDelivery, true, message);
}
