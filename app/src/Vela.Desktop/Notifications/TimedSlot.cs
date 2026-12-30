namespace Vela.Desktop.Notifications;

/// <summary>The countdown of a stack entry that is not a card of the centre (the path-conflict warning): while it counts, the entry
/// fades out after its time like a card, and a hover restarts it.</summary>
public sealed class TimedSlot
{
    private readonly Func<DateTime> clock;
    private DateTime start;

    public TimedSlot(int durationSeconds, Func<DateTime>? clock = null)
    {
        DurationSeconds = durationSeconds;
        this.clock = clock ?? (() => DateTime.UtcNow);
    }

    public int DurationSeconds { get; }
    public bool Counting { get; private set; }
    /// <summary>The countdown started: the view starts its timer.</summary>
    public event Action? Started;
    /// <summary>The entry has faded out completely.</summary>
    public event Action? Expired;

    /// <summary>The entry was just shown: its full time starts now.</summary>
    public void Start()
    {
        start = clock();
        Counting = true;
        Started?.Invoke();
    }

    public void Stop() => Counting = false;

    public void Hovered() => start = clock();

    public double Opacity
    {
        get
        {
            if (!Counting) return 1;
            var fading = clock() - start - TimeSpan.FromSeconds(DurationSeconds);
            return fading <= TimeSpan.Zero ? 1 : Math.Max(0, 1 - fading / NotificationCenter.FadingOut);
        }
    }

    /// <summary>True while it counts down.</summary>
    public bool Tick()
    {
        if (Counting && Opacity <= 0) { Counting = false; Expired?.Invoke(); }
        return Counting;
    }
}
