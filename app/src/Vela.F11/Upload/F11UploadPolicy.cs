namespace Vela.F11.Upload;
public static class F11UploadPolicy
{
    public const int Capacity = 8;
    public const int MaximumRetries = 2;
    public static TimeSpan ConnectTimeout => TimeSpan.FromSeconds(10);
    public const int ExplicitFailuresToOpen = 3;
    public static TimeSpan InitialOpenDuration => TimeSpan.FromSeconds(60);
    public static TimeSpan MaximumOpenDuration => TimeSpan.FromMinutes(10);
    public static TimeSpan TransferTimeout(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytes);
        return TimeSpan.FromSeconds(Math.Min(900d,bytes / 2_000_000d + 30d));
    }
    public static TimeSpan RetryDelay(int retryNumber) => retryNumber switch
    {1=>TimeSpan.FromSeconds(5),2=>TimeSpan.FromSeconds(20),_=>throw new ArgumentOutOfRangeException(nameof(retryNumber))};
    internal static bool IsExplicitFailure(UploadAttemptOutcome result)
        => result.Disposition is UploadAttemptDisposition.RetryableFailure or UploadAttemptDisposition.PermanentFailure
        && result.Failure != UploadFailureKind.None;
    internal static bool IsRetryable(UploadAttemptOutcome result)
        => result.Disposition == UploadAttemptDisposition.RetryableFailure
        && result.Failure is UploadFailureKind.ConnectionRefused or UploadFailureKind.Server5xx
            or UploadFailureKind.DisconnectedBeforeSend or UploadFailureKind.ReconciledNotDelivered;
}
