namespace Vela.Desktop.Notifications;

/// <summary>The order of importance (as Lix). The stack is sorted by it and drawn bottom-up: the progress card at the bottom, errors
/// on top.</summary>
public enum NotificationLevel
{
    ProgressBar = 1, Hint, Regular, PrintInfo, PrintInfoShort, Important, Warning, SeriousWarning, Error
}

/// <summary>The Lix notification types this application raises.</summary>
public enum NotificationKind
{
    Custom,
    /// <summary>Print::validate warning; hidden in the preview.</summary>
    ValidateWarning,
    /// <summary>Print::validate error / object outside the plate; closed when the scene check passes.</summary>
    ValidateError,
    SlicingWarning,
    SlicingError,
    /// <summary>Object with more than 1M triangles.</summary>
    SimplifySuggestion,
    /// <summary>The selected object's info (as Bambu), hidden outside the 3D Prepare view.</summary>
    ObjectInfo,
    /// <summary>The preview page's plate result went stale: "slice again" with a Slice plate link; closed once the plate is current,
    /// sliced, switched or the page left.</summary>
    SliceOutdated,
    /// <summary>Plate type vs filament (official sync_cold_plate_notification / notify_filament_compatibility_after_apply): the Cool Steel
    /// Plate refusal, its TPU serious warning and the plate notes; replaced by every live check, shown in Prepare and Preview.</summary>
    PlateFilament,
}

/// <summary>One card. Action: the hyperlink callback; true closes the card. ObjectKey ties an object notification to its object, so
/// it closes with the object.</summary>
public sealed class Notification
{
    public long Id { get; internal set; }
    public required NotificationKind Kind { get; init; }
    public required NotificationLevel Level { get; init; }
    public required string Text { get; init; }
    public string Hypertext { get; init; } = "";
    public Func<bool>? Action { get; init; }
    public string? Key { get; init; }
    public string? ObjectKey { get; init; }
    /// <summary>Seconds before fading out; 0 never fades.</summary>
    public int DurationSeconds { get; init; }
    public bool Gray { get; internal set; }
    /// <summary>The full list behind a summarised card (raw engine text for support), shown under a collapsed "Details"
    /// toggle; empty: no toggle. Not part of the visible text while collapsed.</summary>
    public string Details { get; init; } = "";
    public string ToolTip { get; init; } = "";
    public bool WarnColor { get; init; }
    /// <summary>A warning a user cannot understand or act on (D-UI-029): drawn only while debug mode is on (<see
    /// cref="NotificationCenter.ShowDebugOnly"/>), marked as debug information; otherwise it is only in the log.</summary>
    public bool DebugOnly { get; init; }
    internal bool DetailsExpanded { get; set; }
    internal DateTime Start { get; set; }
    internal string DedupeKey => Key ?? Text;
}

/// <summary>Lix's pop-notification list without the drawing: push with activate_existing's rules, close, fade-out timeouts, hover
/// restarting every countdown, importance order and the preview filter.</summary>
public sealed class NotificationCenter
{
    public static readonly TimeSpan FadingOut = TimeSpan.FromSeconds(2);
    // Several at once, compared by text.
    private static readonly HashSet<NotificationKind> MultipleKinds = [NotificationKind.Custom, NotificationKind.ValidateWarning, NotificationKind.ValidateError, NotificationKind.SimplifySuggestion, NotificationKind.PlateFilament];
    private readonly List<Notification> items = [];
    private readonly Func<DateTime> clock;
    private long nextId;

    public NotificationCenter(Func<DateTime>? clock = null) => this.clock = clock ?? (() => DateTime.UtcNow);

    public event Action? Changed;
    public IReadOnlyList<Notification> All => items;

    /// <summary>Whether the debug-only cards are drawn (debug mode on). Null: never.</summary>
    public Func<bool>? ShowDebugOnly { get; set; }

    /// <summary>Debug mode changed: the stack redraws with or without the debug-only cards.</summary>
    public void DebugModeChanged() => Changed?.Invoke();

    public static int StandardDuration(NotificationLevel level) => level switch
    {
        NotificationLevel.Error or NotificationLevel.Warning => 0,
        NotificationLevel.Important => 20,
        NotificationLevel.ProgressBar => 2,
        NotificationLevel.PrintInfoShort => 5,
        NotificationLevel.Hint => 300,
        _ => 10
    };

    /// <summary>One card per kind, or per text for the multiple kinds; a slicing warning per key (its message id). An existing card
    /// takes the new content, restarts and moves to the end (the newest of its level).</summary>
    public Notification Push(Notification notification)
    {
        var byKey = MultipleKinds.Contains(notification.Kind) || notification.Kind == NotificationKind.SlicingWarning;
        var existing = items.FindIndex(n => n.Kind == notification.Kind && (!byKey || n.DedupeKey == notification.DedupeKey));
        if (existing >= 0) { notification.Id = items[existing].Id; items.RemoveAt(existing); }
        else notification.Id = ++nextId;
        notification.Start = clock();
        items.Add(notification);
        Changed?.Invoke();
        return notification;
    }

    public bool Close(long id)
    {
        var removed = items.RemoveAll(n => n.Id == id) > 0;
        if (removed) Changed?.Invoke();
        return removed;
    }

    public void CloseKind(NotificationKind kind)
    {
        if (items.RemoveAll(n => n.Kind == kind) > 0) Changed?.Invoke();
    }

    /// <summary>After a re-validation the cards of <paramref name="kind"/> become exactly <paramref name="next"/>. A card whose warning
    /// is still reported stays where it is (no flicker, no restart, its new action taken); a gone warning closes; a new one is added.</summary>
    public void Replace(NotificationKind kind, IEnumerable<Notification> next)
    {
        var wanted = new List<Notification>();
        foreach (var n in next) if (n.Kind == kind && !wanted.Any(w => w.DedupeKey == n.DedupeKey)) wanted.Add(n);
        var changed = items.RemoveAll(n => n.Kind == kind && !wanted.Any(w => w.DedupeKey == n.DedupeKey)) > 0;
        foreach (var n in wanted)
        {
            var at = items.FindIndex(x => x.Kind == kind && x.DedupeKey == n.DedupeKey);
            if (at >= 0)
            {
                n.Id = items[at].Id; n.Start = items[at].Start; n.Gray = items[at].Gray;
                n.DetailsExpanded = items[at].DetailsExpanded;
                if (items[at].Text != n.Text || items[at].Hypertext != n.Hypertext || items[at].Details != n.Details) changed = true;
                items[at] = n;
            }
            else { n.Id = ++nextId; n.Start = clock(); items.Add(n); changed = true; }
        }
        if (changed) Changed?.Invoke();
    }

    public void SetGray(NotificationKind kind, bool gray)
    {
        var changed = false;
        foreach (var n in items) if (n.Kind == kind && n.Gray != gray) { n.Gray = gray; changed = true; }
        if (changed) Changed?.Invoke();
    }

    /// <summary>Cards of <paramref name="kind"/> whose object is gone close; cards of no object stay.</summary>
    public void CloseReleasedObjects(NotificationKind kind, IReadOnlySet<string> livingObjects)
    {
        if (items.RemoveAll(n => n.Kind == kind && n.ObjectKey is { } key && !livingObjects.Contains(key)) > 0) Changed?.Invoke();
    }

    public void CloseReleasedObjects(IReadOnlySet<string> livingObjects)
    {
        if (items.RemoveAll(n => n.ObjectKey is { } key && !livingObjects.Contains(key)) > 0) Changed?.Invoke();
    }

    public void Click(long id)
    {
        var notification = items.Find(n => n.Id == id);
        if (notification?.Action is { } action && action()) Close(id);
    }

    /// <summary>A hovered notification restarts every countdown.</summary>
    public void Hovered()
    {
        var now = clock();
        foreach (var n in items) n.Start = now;
        // No Changed: only the countdowns restart (the view updates opacities). Redrawing every card here replaced the button
        // under the pointer between press and release, so a click on a card's link did nothing.
    }

    public double Opacity(Notification notification)
    {
        if (notification.DurationSeconds <= 0) return 1;
        var fading = clock() - notification.Start - TimeSpan.FromSeconds(notification.DurationSeconds);
        return fading <= TimeSpan.Zero ? 1 : Math.Max(0, 1 - fading / FadingOut);
    }

    public bool Tick()
    {
        if (items.RemoveAll(n => n.DurationSeconds > 0 && Opacity(n) <= 0) > 0) Changed?.Invoke();
        return items.Any(n => n.DurationSeconds > 0);
    }

    /// <summary>Cards to draw, top to bottom: most important first, equal levels newest on top. The preview hides the validation
    /// warnings.</summary>
    public IReadOnlyList<Notification> Visible(bool preview) =>
        items.Where(n => !(preview && n.Kind is NotificationKind.ValidateWarning or NotificationKind.ObjectInfo))
            .Where(n => !n.DebugOnly || ShowDebugOnly?.Invoke() == true)
            // Within a level the grey cards sort first, i.e. lowest in the stack.
            .Select((n, i) => (n, i)).OrderByDescending(x => (int)x.n.Level).ThenBy(x => x.n.Gray).ThenByDescending(x => x.i).Select(x => x.n).ToList();
}
