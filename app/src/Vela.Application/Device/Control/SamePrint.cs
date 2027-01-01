namespace Vela.Application.Device.Control;

/// <summary>Tells one print from the next one of the same file by when the printer's clock of the print began. Seen live, a clock back
/// at zero while the file goes on from where it was is a head change (the file is selected again), not another print.</summary>
internal sealed class SamePrint
{
    public static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(2);
    private double lastDuration;
    private long lastPosition;

    /// <param name="began">When the print began as known so far; null: not seen yet.</param>
    /// <returns>Whether it is the same print, and when it began by the clock it has now.</returns>
    public (bool Same, DateTimeOffset? Began) Check(DateTimeOffset? began, PrinterStatusSnapshot status, DateTimeOffset now)
    {
        if (status.TotalDuration is not { } duration) return (true, began);
        var clock = now - TimeSpan.FromSeconds(duration);
        long position = status.FilePosition ?? 0;
        bool moved = began is { } known && (clock - known).Duration() > Tolerance;
        if (moved && !(lastDuration > 0 && duration < lastDuration && position > 0 && position >= lastPosition)) return (false, began);
        lastDuration = duration; lastPosition = position;
        return (true, began is null || moved ? clock : began);
    }

    public void Forget() { lastDuration = 0; lastPosition = 0; }
}
