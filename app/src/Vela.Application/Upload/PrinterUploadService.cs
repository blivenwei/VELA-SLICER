using System.Collections.Concurrent;
using Vela.Application.Tco;
using Vela.Contracts;
using Vela.F11.Upload;

namespace Vela.Application.Upload;

public enum UploadJobState { Queued, Uploading, Uploaded, Failed, AwaitingConfirmation, Cancelled }

/// <summary>Immutable row for the UI. <see cref="Reason"/> is the latest technical detail (English); the UI maps
/// <see cref="State"/> to Chinese text.</summary>
public sealed record UploadJobView(Guid JobId, string PrinterKey, string RemoteFileName, UploadJobState State,
    ErrorCode ErrorCode, UploadFailureKind Failure, string? Reason, int Attempt, bool UnknownDeliveryObserved, bool ManuallyConfirmed,
    TcoUploadVerdict? BlockedVerdict = null);

/// <summary>Product upload service: per-printer queue (8 slots, one transfer at a time, definite-failure retries, breaker) whose
/// every attempt passes the central safe-output gate before a held stream reaches Moonraker. Uploads never start a print. Unknown
/// delivery is reconciled read-only and otherwise left for the user.</summary>
public sealed class PrinterUploadService : IAsyncDisposable
{
    private readonly object sync = new();
    private readonly PrinterUploadQueue<Metadata> queue;
    private readonly HttpClient uploadClient;
    private readonly MoonrakerUploadDispatcher http;
    private readonly ConcurrentDictionary<string, string> apiKeys = new(StringComparer.Ordinal);
    private readonly List<Row> rows = [];
    private readonly HashSet<Task> watchers = [];
    private bool disposed;

    public event Action? Changed;

    private sealed record Metadata(Row Row, PrinterAddress Address, IControlledUploadSource Source);
    private sealed class Row(Guid id, PrinterAddress address, IControlledUploadSource source, IProgress<double>? progress)
    {
        public readonly Guid Id = id;
        public readonly PrinterAddress Address = address;
        public readonly IControlledUploadSource Source = source;
        public readonly IProgress<double>? Progress = progress;
        public TaskCompletionSource<UploadJobView> Settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public UploadJobState State = UploadJobState.Queued;
        public ErrorCode Code;
        public UploadFailureKind Failure;
        public string? Reason;
        public int Attempt;
        public bool Unknown, Confirmed, LastProvenAbsent;
        public TcoUploadVerdict? Blocked;
        public CancellationTokenSource? Cancellation;
        public UploadJobView View() => new(Id, Address.PrinterKey,
            MoonrakerControlledOutputTransport.RemoteFileName(Source.ProjectName, Source.SliceJobId), State, Code, Failure, Reason, Attempt, Unknown, Confirmed, Blocked);
    }

    public PrinterUploadService(IUploadQueueClock? clock = null)
    {
        var keys = new MoonrakerApiKeyHandler(apiKeys)
        { InnerHandler = new SocketsHttpHandler { ConnectTimeout = F11UploadPolicy.ConnectTimeout, AllowAutoRedirect = false, UseCookies = false } };
        uploadClient = new HttpClient(keys) { Timeout = Timeout.InfiniteTimeSpan };
        http = new MoonrakerUploadDispatcher(uploadClient, new UnknownDeliveryReconciler(new MoonrakerReadOnlyFileList(() => apiKeys)));
        queue = new PrinterUploadQueue<Metadata>(new GatedDispatcher(this), Gate, clock);
    }

    public IReadOnlyList<UploadJobView> Jobs { get { lock (sync) return rows.Select(r => r.View()).ToArray(); } }
    public int ActiveCount { get { lock (sync) return rows.Count(r => r.State is UploadJobState.Queued or UploadJobState.Uploading); } }
    public PrinterUploadSnapshot Snapshot(PrinterAddress address) => queue.Snapshot(address.PrinterKey);

    public Task<KernelResult<Guid>> EnqueueAsync(PrinterAddress address, IControlledUploadSource source, CancellationToken cancellationToken = default)
        => EnqueueAsync(address, source, null, cancellationToken);

    /// <summary>As <see cref="EnqueueAsync(PrinterAddress, IControlledUploadSource, CancellationToken)"/>; <paramref name="progress"/>
    /// receives the transferred fraction 0..1 of each attempt (display only).</summary>
    public async Task<KernelResult<Guid>> EnqueueAsync(PrinterAddress address, IControlledUploadSource source, IProgress<double>? progress, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address); ArgumentNullException.ThrowIfNull(source);
        var row = new Row(Guid.NewGuid(), address, source, progress);
        lock (sync) { if (disposed) return new(ErrorCode.Cancelled, Guid.Empty); rows.Add(row); }
        var admitted = await AdmitAsync(row, cancellationToken).ConfigureAwait(false);
        return new(admitted.ErrorCode, row.Id, admitted.Message);
    }

    /// <summary>The row's view once its current admission reached 已上传/失败/待确认/已取消 (the print dialog waits on it before it may
    /// start a print). Unknown job: InvalidArgument.</summary>
    public async Task<KernelResult<UploadJobView>> WaitSettledAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        Task<UploadJobView> settled;
        lock (sync)
        {
            var row = rows.Find(r => r.Id == jobId);
            if (row is null) return new(ErrorCode.InvalidArgument, null, "Unknown upload job.");
            settled = row.Settled.Task;
        }
        try { return new(ErrorCode.Success, await settled.WaitAsync(cancellationToken).ConfigureAwait(false)); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
    }

    /// <summary>User retry of a 失败/待确认/已取消 row. A retry after unknown delivery is an explicit user decision;
    /// the remote name is the same, so a delivered copy is overwritten, never duplicated.</summary>
    public async Task<KernelResult> RetryAsync(Guid jobId)
    {
        Row? row;
        lock (sync)
        {
            row = rows.Find(r => r.Id == jobId);
            if (row is null || disposed) return new(ErrorCode.InvalidArgument, "Unknown upload job.");
            if (row.State is not (UploadJobState.Failed or UploadJobState.AwaitingConfirmation or UploadJobState.Cancelled))
                return new(ErrorCode.Busy, "The upload job is still active.");
        }
        queue.RequestManualRetry(row.Address.PrinterKey);
        return await AdmitAsync(row, CancellationToken.None).ConfigureAwait(false);
    }

    public KernelResult ConfirmDelivered(Guid jobId)
    {
        lock (sync)
        {
            var row = rows.Find(r => r.Id == jobId);
            if (row is null) return new(ErrorCode.InvalidArgument, "Unknown upload job.");
            if (row.State != UploadJobState.AwaitingConfirmation) return new(ErrorCode.InvalidArgument, "Only an unconfirmed upload can be confirmed.");
            row.State = UploadJobState.Uploaded; row.Confirmed = true; row.Code = ErrorCode.Success; row.Failure = UploadFailureKind.None;
        }
        RaiseChanged();
        return new(ErrorCode.Success);
    }

    public KernelResult Cancel(Guid jobId)
    {
        CancellationTokenSource? cancel = null;
        lock (sync)
        {
            var row = rows.Find(r => r.Id == jobId);
            if (row is null) return new(ErrorCode.InvalidArgument, "Unknown upload job.");
            if (row.State is UploadJobState.Queued or UploadJobState.Uploading) cancel = row.Cancellation;
            else rows.Remove(row);
        }
        try { cancel?.Cancel(); } catch (ObjectDisposedException) { }
        RaiseChanged();
        return new(ErrorCode.Success);
    }

    private async Task<KernelResult> AdmitAsync(Row row, CancellationToken cancellationToken)
    {
        var cancellation = new CancellationTokenSource();
        lock (sync)
        {
            row.Cancellation?.Dispose();
            if (row.Settled.Task.IsCompleted) row.Settled = new(TaskCreationOptions.RunContinuationsAsynchronously);
            row.Cancellation = cancellation; row.State = UploadJobState.Queued; row.Code = ErrorCode.Success; row.Failure = UploadFailureKind.None;
            row.Reason = null; row.Attempt = 0; row.Confirmed = false; row.Blocked = null;
        }
        RaiseChanged();
        var authority = row.Address.BaseUri.GetLeftPart(UriPartial.Authority).ToLowerInvariant();
        if (row.Address.ApiKey is { } key) apiKeys[authority] = key; else apiKeys.TryRemove(authority, out _);
        using var admission = cancellationToken.Register(() => { try { cancellation.Cancel(); } catch (ObjectDisposedException) { } });
        KernelResult<UploadQueueTicket> ticket;
        try
        {
            ticket = await queue.EnqueueAsync(row.Address.PrinterKey, Guid.NewGuid(), new Metadata(row, row.Address, row.Source), row.Source.Length, cancellation.Token).ConfigureAwait(false);
        }
        catch (Exception ex) { ticket = new(ErrorCode.InternalError, null, ex.Message); }
        if (!ticket.IsSuccess || ticket.Value is null)
        {
            Settle(row, new(ticket.ErrorCode == ErrorCode.Success ? ErrorCode.InternalError : ticket.ErrorCode,
                // A gate refusal (slice changed) also reports Cancelled; only a user/lifetime cancel is 已取消.
                ticket.ErrorCode == ErrorCode.Cancelled && cancellation.IsCancellationRequested ? UploadAttemptDisposition.Cancelled : UploadAttemptDisposition.PermanentFailure,
                Message: AdmissionReason(ticket)));
            return new(ticket.ErrorCode, ticket.Message);
        }
        var watcher = WatchAsync(row, ticket.Value.Completion);
        lock (sync) watchers.Add(watcher);
        _ = watcher.ContinueWith(t => { lock (sync) watchers.Remove(t); }, TaskScheduler.Default);
        return new(ErrorCode.Success);
    }

    private static string? AdmissionReason(KernelResult<UploadQueueTicket> ticket) => ticket.ErrorCode switch
    {
        ErrorCode.Busy when ticket.Message?.Contains("circuit", StringComparison.Ordinal) == true => "circuit-open: " + ticket.Message,
        ErrorCode.Busy => "queue-full: " + ticket.Message,
        _ => ticket.Message
    };

    private async Task WatchAsync(Row row, Task<UploadAttemptOutcome> completion)
    {
        UploadAttemptOutcome outcome;
        try { outcome = await completion.ConfigureAwait(false); }
        catch (Exception ex) { outcome = new(ErrorCode.InternalError, UploadAttemptDisposition.AwaitingConfirmation, UnknownDeliveryObserved: true, Message: ex.Message); }
        Settle(row, outcome);
    }

    private void Settle(Row row, UploadAttemptOutcome outcome)
    {
        TaskCompletionSource<UploadJobView> settled; UploadJobView view;
        lock (sync)
        {
            row.Unknown |= outcome.UnknownDeliveryObserved;
            row.Code = outcome.ErrorCode; row.Failure = outcome.Failure;
            row.Reason = outcome.Message ?? (outcome.Failure == UploadFailureKind.None ? null : outcome.Failure.ToString());
            row.State = outcome.Disposition switch
            {
                UploadAttemptDisposition.Delivered => UploadJobState.Uploaded,
                UploadAttemptDisposition.AwaitingConfirmation => UploadJobState.AwaitingConfirmation,
                // A cancelled transfer whose delivery was uncertain still needs a human look.
                // A file list that already proved the file absent makes the cancel definite.
                UploadAttemptDisposition.Cancelled => outcome.UnknownDeliveryObserved && !row.LastProvenAbsent ? UploadJobState.AwaitingConfirmation : UploadJobState.Cancelled,
                _ => UploadJobState.Failed
            };
            settled = row.Settled; view = row.View();
        }
        settled.TrySetResult(view);
        RaiseChanged();
    }

    private void MarkAttempt(Row row, int attempt)
    {
        lock (sync) { row.State = UploadJobState.Uploading; row.Attempt = attempt; row.LastProvenAbsent = false; }
        RaiseChanged();
    }

    private void NoteAttemptResult(Row row, UploadAttemptOutcome outcome)
    {
        if (outcome.Disposition != UploadAttemptDisposition.RetryableFailure) return;
        lock (sync) { row.LastProvenAbsent = outcome.Failure == UploadFailureKind.ReconciledNotDelivered; row.Code = outcome.ErrorCode; row.Failure = outcome.Failure; row.Reason = outcome.Message; row.Unknown |= outcome.UnknownDeliveryObserved; }
        RaiseChanged();
    }

    private Task<KernelResult> Gate(Metadata metadata, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return Task.FromResult(new KernelResult(ErrorCode.Cancelled));
        try { return Task.FromResult(metadata.Source.CheckCurrent()); }
        catch (Exception ex) { return Task.FromResult(new KernelResult(ErrorCode.InternalError, ex.Message)); }
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine(ErrorCode.InternalError + ": upload view: " + ex); }
    }

    public async ValueTask DisposeAsync()
    {
        CancellationTokenSource?[] cancellations;
        lock (sync)
        {
            if (disposed) return;
            disposed = true;
            cancellations = rows.Select(r => r.Cancellation).ToArray();
        }
        foreach (var cancellation in cancellations) try { cancellation?.Cancel(); } catch (ObjectDisposedException) { }
        await queue.DisposeAsync().ConfigureAwait(false);
        Task[] pending; lock (sync) pending = watchers.ToArray();
        await Task.WhenAll(pending).ConfigureAwait(false);
        uploadClient.Dispose();
    }

    private sealed class BytesProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) { try { report(value); } catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException) { } }
    }

    private sealed class GatedDispatcher(PrinterUploadService owner) : IUploadAttemptDispatcher<Metadata>
    {
        public async Task<UploadAttemptOutcome> DispatchAsync(Metadata request, UploadAttemptContext context, CancellationToken cancellationToken)
        {
            owner.MarkAttempt(request.Row, context.AttemptNumber);
            var length = Math.Max(1, request.Source.Length);
            var transport = new MoonrakerControlledOutputTransport(owner.http, request.Address.BaseUri,
                request.Source.ProjectName, request.Source.SliceJobId, context,
                request.Row.Progress is { } progress ? new BytesProgress(bytes => progress.Report(Math.Clamp((double)bytes / length, 0, 1))) : null);
            KernelResult gated;
            try
            {
                var gateOutcome = await request.Source.SendThroughGateAsync(transport, cancellationToken).ConfigureAwait(false);
                gated = gateOutcome.Result;
                if (gateOutcome.Verdict is { Allowed: false } blocked) lock (owner.sync) request.Row.Blocked = blocked;
            }
            catch (Exception) when (transport.Outcome is not null) { gated = new(ErrorCode.InternalError); }
            if (transport.Outcome is { } outcome) { owner.NoteAttemptResult(request.Row, outcome); return outcome; }
            if (gated.ErrorCode == ErrorCode.Cancelled && cancellationToken.IsCancellationRequested)
                return new(ErrorCode.Cancelled, UploadAttemptDisposition.Cancelled, UnknownDeliveryObserved: context.DeliveryWasPreviouslyUncertain);
            return new(gated.IsSuccess ? ErrorCode.ProtocolMismatch : gated.ErrorCode, UploadAttemptDisposition.PermanentFailure,
                UnknownDeliveryObserved: context.DeliveryWasPreviouslyUncertain, Message: "gate: " + (gated.Message ?? gated.ErrorCode.ToString()));
        }
    }
}
