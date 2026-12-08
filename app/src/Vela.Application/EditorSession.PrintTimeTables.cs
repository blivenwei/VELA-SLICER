using Vela.Application.Device;
using Vela.Contracts;
namespace Vela.Application;

public sealed partial class EditorSession
{
    private Task lastTimeTableRecord = Task.CompletedTask;

    /// <summary>Where uploaded slices' time tables are kept for the device tab. Null = not recorded.</summary>
    public PrintTimeTableStore? PrintTimeTables { get; set; }

    public Task LastPrintTimeTableRecord => Volatile.Read(ref lastTimeTableRecord);

    public event Action<KernelResult>? PrintTimeTableRecorded;

    /// <summary>Called after a delivered upload. If the retained job was already replaced the Worker refuses the old key and nothing
    /// is recorded. The device tab looks records up by the job key in the name the transport wrote.</summary>
    private void RecordUploadedTimeTable(SliceSnapshot slice, string remoteFileName)
    {
        if (PrintTimeTables is not { } store) return;
        var task = RecordTimeTableAsync(store, slice, remoteFileName);
        Volatile.Write(ref lastTimeTableRecord, task);
    }

    private async Task RecordTimeTableAsync(PrintTimeTableStore store, SliceSnapshot slice, string remoteFileName)
    {
        KernelResult result;
        try
        {
            if (slice.TcoJob is not { } job) result = new(ErrorCode.Unsupported, "The slice has no retained TCO job.");
            else
            {
                var table = await TcoJobResults.TimeTableAsync(job.KeyFor(SessionId), lifetime.Token).ConfigureAwait(false);
                if (!table.IsSuccess) result = new(table.ErrorCode, table.Message);
                else
                {
                    var rows = table.Value;
                    var record = new PrintTimeTableRecord(PrintTimeTableStore.JobKeyOf(slice.Preview.JobId), slice.Preview.JobId, job.JobId,
                        remoteFileName, job.GcodeSha256, job.GcodeLength,
                        rows[^1].ModelTimeSeconds, rows, DateTimeOffset.UtcNow);
                    result = store.Save(record);
                }
            }
        }
        catch (OperationCanceledException) { result = new(ErrorCode.Cancelled); }
        catch (ObjectDisposedException) { result = new(ErrorCode.Cancelled); }
        try { PrintTimeTableRecorded?.Invoke(result); } catch (InvalidOperationException) { }
    }
}
