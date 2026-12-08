using System.Collections.Immutable;
using Vela.Application.Device;
namespace Vela.Application;

/// <summary>One slice this session uploaded to one printer, for the live print view. It only refers to the session's own files
/// (the G-code and the preview stay in the session's store until it is closed); nothing is copied or saved.
/// <see cref="Stamp"/> is the file entry of Moonraker's upload answer (null until it is read, or when it could not be);
/// <see cref="Generation"/> orders the attempts of one (printer, file name).</summary>
public sealed record UploadedPrintSource(Guid SliceJobId, string PrinterKey, string RemoteFileName, string GcodePath, long GcodeLength,
    PreviewSnapshot Preview, DateTimeOffset UploadedAt, long Generation, GcodeFileEntry? Stamp = null);

public sealed partial class EditorSession
{
    public const int MaximumUploadedPrints = 8;
    private readonly object uploadedPrintsGate = new();
    private ImmutableArray<UploadedPrintSource> uploadedPrints = [];
    private readonly Dictionary<(string, string), long> uploadAttempts = [];
    private long uploadAttemptCounter;

    public ImmutableArray<UploadedPrintSource> UploadedPrints { get { lock (uploadedPrintsGate) return uploadedPrints; } }

    public UploadedPrintSource? UploadedPrint(string printerKey, string? remoteFileName)
    {
        if (remoteFileName is null || lifetime.IsCancellationRequested) return null;
        foreach (var item in UploadedPrints)
            if (item.PrinterKey == printerKey && string.Equals(item.RemoteFileName, remoteFileName, StringComparison.Ordinal)) return item;
        return null;
    }

    /// <summary>The file entry of the upload's own answer; kept only while that upload is still the latest attempt.</summary>
    public bool SetUploadedPrintStamp(UploadedPrintSource item, GcodeFileEntry stamp)
    {
        lock (uploadedPrintsGate)
        {
            if (!uploadAttempts.TryGetValue((item.PrinterKey, item.RemoteFileName), out var latest) || latest != item.Generation) return false;
            var at = uploadedPrints.IndexOf(item);
            if (at < 0) return false;
            uploadedPrints = uploadedPrints.SetItem(at, item with { Stamp = stamp });
            return true;
        }
    }

    private long BeginUploadAttempt(string printerKey, string remoteFileName)
    {
        lock (uploadedPrintsGate)
        {
            var generation = ++uploadAttemptCounter;
            uploadAttempts[(printerKey, remoteFileName)] = generation;
            uploadedPrints = uploadedPrints.RemoveAll(x => x.PrinterKey == printerKey && x.RemoteFileName == remoteFileName);
            return generation;
        }
    }

    private UploadedPrintSource? RecordUploadedPrint(SliceSnapshot slice, string printerKey, string remoteFileName, long length, long generation)
    {
        UploadedPrintSource item;
        lock (uploadedPrintsGate)
        {
            if (!uploadAttempts.TryGetValue((printerKey, remoteFileName), out var latest) || latest != generation) return null;
            item = new(slice.Preview.JobId, printerKey, remoteFileName, slice.GcodePath, length, slice.Preview, DateTimeOffset.UtcNow, generation);
            var next = uploadedPrints.RemoveAll(x => x.PrinterKey == printerKey && x.RemoteFileName == remoteFileName).Insert(0, item);
            uploadedPrints = next.Length > MaximumUploadedPrints ? next.RemoveRange(MaximumUploadedPrints, next.Length - MaximumUploadedPrints) : next;
        }
        return item;
    }
}
