using Vela.Contracts;
namespace Vela.F11.Upload;

public enum UploadAttemptDisposition { Delivered, RetryableFailure, PermanentFailure, AwaitingConfirmation, Cancelled }
public enum UploadFailureKind { None, ConnectionRefused, Server5xx, DisconnectedBeforeSend, ReconciledNotDelivered, Client4xx, DamagedDelivery }
/// <param name="RemoteItem">A delivered HTTP upload's file entry read from Moonraker's answer on a side path after this outcome
/// was returned (the outcome never waits for it); null otherwise.</param>
public sealed record UploadAttemptOutcome(ErrorCode ErrorCode, UploadAttemptDisposition Disposition,
    UploadFailureKind Failure = UploadFailureKind.None, bool UnknownDeliveryObserved = false, string? Message = null,
    Task<RemoteFileItem?>? RemoteItem = null);
public sealed record RemoteFileItem(string Path, long Size, double Modified);
public sealed record UploadAttemptContext(int AttemptNumber, TimeSpan ConnectTimeout, TimeSpan TransferTimeout,
    bool DeliveryWasPreviouslyUncertain = false);
/// <summary>Exactly one attempt; return only after the actual transport/reconciliation terminal.</summary>
public interface IUploadAttemptDispatcher<TRequest>
{
    Task<UploadAttemptOutcome> DispatchAsync(TRequest request, UploadAttemptContext context, CancellationToken cancellationToken);
}
public interface IUploadQueueClock
{
    TimeSpan Elapsed { get; }
    Task DelayAsync(TimeSpan delay, CancellationToken cancellationToken);
}
public enum PrinterCircuitState { Closed, Open, HalfOpen }
public sealed record PrinterUploadSnapshot(int OutstandingCount, bool AttemptActive, PrinterCircuitState Circuit,
    int ConsecutiveExplicitFailures, TimeSpan OpenDuration);
public sealed record UploadQueueTicket(Guid RequestId, string PrinterKey, Task<UploadAttemptOutcome> Completion);
