namespace Vela.Desktop.Notifications;

/// <summary>States of the slicing progress card (as Lix).</summary>
public enum SlicingProgressState
{
    NoSlicing,
    /// <summary>Still hidden; only from here may progress show (a cancelled slice does not come back).</summary>
    Began,
    /// <summary>Bar, percent, cancel button; never fades.</summary>
    Progress,
    /// <summary>"Slicing Canceled", fades after 3 s.</summary>
    Cancelled,
    /// <summary>"Slice complete", fades after 3 s.</summary>
    Completed
}

/// <summary>The slicing progress card's state machine, without the drawing.</summary>
public sealed class SlicingProgress
{
    private readonly Func<DateTime> clock;
    private DateTime start;
    public SlicingProgress(Func<DateTime>? clock = null) => this.clock = clock ?? (() => DateTime.UtcNow);

    public event Action? Changed;
    public SlicingProgressState State { get; private set; } = SlicingProgressState.NoSlicing;
    public double Percentage { get; private set; } = -1;
    public string Text { get; private set; } = "";
    public bool IsShown => State is SlicingProgressState.Progress or SlicingProgressState.Cancelled or SlicingProgressState.Completed;

    /// <summary>The finished states fade after 3 s; the progress never does.</summary>
    private int DurationSeconds => State is SlicingProgressState.Cancelled or SlicingProgressState.Completed ? 3 : 0;

    public void Began() => Set(SlicingProgressState.Began, -1, "");

    /// <summary>True while the card shows the preparing stage (before the engine's first progress of a plate): the bar runs without a
    /// percentage. Not in Lix.</summary>
    public bool IsPreparing { get; private set; }
    /// <summary>True while the finished slice's preview loads (after the engine, before "Slice complete"): the bar runs
    /// without a percentage and engine progress is ignored. Not in Lix, whose preview loads in the same process.</summary>
    public bool IsLoadingPreview { get; private set; }
    public bool IsIndeterminate => IsPreparing || (IsLoadingPreview && Percentage < 0);

    /// <summary>Shows the card at 0 % with <paramref name="text"/> as it is; the next progress replaces it. Also the start
    /// of each plate of a Slice all, which resets the card's floor so the plate's own progress shows.</summary>
    public void Preparing(string text) => Set(SlicingProgressState.Progress, 0, text, preparing: true);

    /// <summary>The engine has finished; the preview loads. Only from a running slice. Without <paramref name="percentage"/> (0..1) the
    /// bar runs without one; with it the bar shows the load stage and never moves back.</summary>
    public bool LoadingPreview(string text, double percentage = -1)
    {
        if (State is not (SlicingProgressState.Began or SlicingProgressState.Progress)) return false;
        if (percentage >= 0 && IsLoadingPreview && percentage < Percentage) return false;
        Set(SlicingProgressState.Progress, percentage >= 0 ? Math.Min(percentage, 1) : -1, text, loadingPreview: true);
        return true;
    }

    public bool PreviewLoadStage(string text, double percentage)
    {
        if (!IsLoadingPreview || State != SlicingProgressState.Progress || percentage < Percentage) return false;
        Set(SlicingProgressState.Progress, Math.Min(percentage, 1), text, loadingPreview: true);
        return true;
    }

    /// <summary>1 or more completes (<paramref name="completeAtFull"/> false: shows 100 % and leaves completing to the caller); a lower
    /// percentage than shown, or no slice begun, is ignored (false) together with its text.</summary>
    public bool SetPercentage(string text, double percentage, bool completeAtFull = true)
    {
        if (percentage < 0) return true;
        if (IsLoadingPreview) return false;
        if (percentage >= 1)
        {
            if (completeAtFull) return Complete();
            percentage = 1;
        }
        if (State is not (SlicingProgressState.Began or SlicingProgressState.Progress) || percentage < Percentage) return false;
        // the progress text ends with a full stop.
        Set(SlicingProgressState.Progress, percentage, text + ".");
        return true;
    }

    /// <summary>Only from a running slice; the text is "Slice complete".</summary>
    public bool Complete()
    {
        if (State is not (SlicingProgressState.Began or SlicingProgressState.Progress)) return false;
        Set(SlicingProgressState.Completed, 1, LocalText.Get("Slice complete"));
        return true;
    }

    public void Cancelled(string text) => Set(SlicingProgressState.Cancelled, -1, text);

    /// <summary>A failed slice, a serious warning.</summary>
    public void Hide() => Set(SlicingProgressState.NoSlicing, -1, "");

    /// <summary>A hovered notification restarts the countdown.</summary>
    public void Hovered() { start = clock(); }

    public double Opacity
    {
        get
        {
            if (DurationSeconds == 0) return 1;
            var fading = clock() - start - TimeSpan.FromSeconds(DurationSeconds);
            return fading <= TimeSpan.Zero ? 1 : Math.Max(0, 1 - fading / NotificationCenter.FadingOut);
        }
    }

    /// <summary>A faded finished card goes back to hidden. True while counting down.</summary>
    public bool Tick()
    {
        if (DurationSeconds == 0) return false;
        if (Opacity > 0) return true;
        Hide();
        return false;
    }

    private void Set(SlicingProgressState state, double percentage, string text, bool preparing = false, bool loadingPreview = false)
    {
        State = state; Percentage = percentage; Text = text; IsPreparing = preparing; IsLoadingPreview = loadingPreview; start = clock();
        Changed?.Invoke();
    }
}
