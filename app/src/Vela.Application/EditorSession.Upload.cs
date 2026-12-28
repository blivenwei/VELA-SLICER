using Vela.Application.Upload;
using Vela.Contracts;
namespace Vela.Application;

public sealed partial class EditorSession
{
    /// <summary>Captures the current slice as stream-free upload metadata. Each later attempt re-runs the full gate on exactly this
    /// slice and is refused once another slice/scene revision becomes current.</summary>
    public KernelResult<IControlledUploadSource> CaptureUploadSource()
    {
        if (lifetime.IsCancellationRequested || worker.IsClosed) return new(ErrorCode.WorkerExited, null);
        var slice = CurrentSlice;
        if (slice is null) return new(ErrorCode.InvalidArgument, null, "No current owned slice is available.");
        if (slice.Preview.JobId == Guid.Empty) return new(ErrorCode.ProtocolMismatch, null, "Current source job identity is missing.");
        long length;
        try { length = new FileInfo(slice.GcodePath).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, null, ex.Message); }
        if (length <= 0) return new(ErrorCode.IoError, null, "The sliced G-code file is empty or missing.");
        return new(ErrorCode.Success, new EditorUploadSource(this, slice, UploadProjectName(Document.Snapshot().ProjectPath) + PlateFileSuffix(), length));
    }

    /// <summary>The G-code file name of a slice before {print_time} is filled in. A saved project gives its own name and the plate
    /// (<see cref="PlateFileSuffix()"/>) where filename_format asks for the input file, so the printer shows the project the user
    /// knows (owner 2026-12-27; the original takes the first object's name there). Unsaved: the engine's name.</summary>
    public string? GcodeFileName(PreviewSnapshot? preview) =>
        GcodeFileName(preview?.OutputName, preview?.OutputNamePattern, Document.SaveState.CurrentLocation, PlateFileSuffix());

    internal static string? GcodeFileName(string? engineName, string? pattern, string? projectLocation, string plateSuffix) =>
        pattern is null || string.IsNullOrWhiteSpace(projectLocation) ? engineName
            : pattern.Replace("{input_filename_base}", UploadProjectName(projectLocation) + plateSuffix, StringComparison.Ordinal);

    /// <summary>The active plate in a file name: "_" + the plate name when it has one, else "_plate_" + its number when there is
    /// more than one plate, else nothing.</summary>
    public string PlateFileSuffix()
    {
        var plates = Plates;
        if (plates.Count == 0) return "";
        var plate = plates[Math.Clamp(ActivePlateIndex, 0, plates.Count - 1)];
        return PlateFileSuffix(plate, plates.Count);
    }

    internal static string PlateFileSuffix(PlateView plate, int plateCount)
    {
        if (!string.IsNullOrWhiteSpace(plate.Name))
        {
            var name = new string(plate.Name.Trim().Select(c => char.IsControl(c) || c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' ? '_' : c).ToArray());
            return "_" + (name.Length > 40 ? name[..40] : name);
        }
        return plateCount > 1 ? "_plate_" + (plate.Index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
    }

    internal static string UploadProjectName(string? projectPath)
    {
        var name = string.IsNullOrWhiteSpace(projectPath) ? "plate" : Path.GetFileNameWithoutExtension(projectPath);
        var cleaned = new string(name.Select(c => PrintFileName.IsUnsafe(c) ? '_' : c).ToArray()).Trim().TrimEnd('.').Trim();
        if (cleaned.Length > 80) cleaned = cleaned[..80].Trim();
        return cleaned.Length == 0 || cleaned is "." or ".." ? "plate" : cleaned;
    }

    private sealed class EditorUploadSource(EditorSession owner, SliceSnapshot slice, string projectName, long length) : IControlledUploadSource
    {
        public Guid SliceJobId => slice.Preview.JobId;
        public string ProjectName => projectName;
        public long Length => length;

        public KernelResult CheckCurrent()
        {
            if (owner.lifetime.IsCancellationRequested || owner.worker.IsClosed) return new(ErrorCode.WorkerExited, "The editor session is closed.");
            return owner.CurrentSliceOfJob(slice.Preview.JobId) is { } current && current.GcodePath == slice.GcodePath ? new(ErrorCode.Success)
                : new(ErrorCode.Cancelled, "The captured slice is no longer current; slice again before uploading.");
        }

        public async Task<SafeOutputOutcome> SendThroughGateAsync(IControlledOutputTransport transport, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(transport);
            // The calibrated preset files are read right before each send (pool thread): a change of a preset this plate uses since the
            // dialog opened outdates the slice and the gate below refuses it.
            await Task.Run(owner.RereadDimensionCalibration, cancellationToken).ConfigureAwait(false);
            // A new attempt of this (printer, file) retires the older record before anything is sent.
            var moonraker = transport as MoonrakerControlledOutputTransport;
            var remote = moonraker?.RemoteName ?? MoonrakerControlledOutputTransport.RemoteFileName(projectName, slice.Preview.JobId);
            var printerKey = moonraker?.PrinterKey;
            var attempt = printerKey is not null ? owner.BeginUploadAttempt(printerKey, remote) : 0;
            var outcome = await owner.RunSafeOutputCoreAsync(slice, () => null,
                (current, _) => new CurrentCheckedTransport(transport, current), recordVerdict: false, cancellationToken).ConfigureAwait(false);
            // A blocking upload verdict is published like an export's so LastUploadVerdict/fallback see it. Allowed (or absent) verdicts
            // from background attempts never overwrite: they would hide a newer export's blocked or warning verdict.
            if (outcome.Verdict is { Allowed: false } blocked) Volatile.Write(ref owner.lastUploadVerdict, blocked);
            if (outcome.Result.IsSuccess) owner.RecordUploadedTimeTable(slice, remote);
            // only a delivery known for certain is recorded (not an uncertain or a manually confirmed one)
            if (outcome.Result.IsSuccess && printerKey is not null && moonraker!.Outcome is { UnknownDeliveryObserved: false } delivered
                && owner.RecordUploadedPrint(slice, printerKey, remote, length, attempt) is { } recorded && delivered.RemoteItem is { } answer)
                // The stamp comes from the upload answer, read on its side path; not waited for here.
                _ = answer.ContinueWith(read =>
                {
                    if (read.IsCompletedSuccessfully && read.Result is { } item && item.Path == remote && Device.DeviceInfo.FileTime(item.Modified) is { } modified)
                        owner.SetUploadedPrintStamp(recorded, new(item.Path, item.Size, modified));
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            return outcome;
        }
    }

    private sealed class CurrentCheckedTransport(IControlledOutputTransport inner, Func<SafeOutputBinding, bool> current) : IControlledOutputTransport
    {
        public Task<KernelResult> SendAsync(SafeOutputValidatedOutput output, CancellationToken cancellationToken)
            => current(output.Binding) ? inner.SendAsync(output, cancellationToken)
                : Task.FromResult(new KernelResult(ErrorCode.Cancelled, "Source changed before upload."));
    }
}
