namespace Vela.Application.Decals;

/// <summary>The pause that counts as "stopped". One place to tune it.</summary>
public static class DecalQuiet
{
    /// <summary>A change is sent once nothing was held and nothing changed for this long.</summary>
    public static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(300);
}

/// <summary>What closing the tool does now: close, stay open until the read-back is done (the user closes again), or
/// save first and close when the queue is idle.</summary>
public enum DecalCloseAction { Close, WaitForReadBack, SaveThenClose, FixEntries, KeepUnsaved }

/// <summary>Closing the tool.</summary>
public static class DecalClose
{
    /// <summary>The user closes (not Esc, not an internal close). While the last commit is still being read back the tool stays
    /// open and says so (refused edits live only as flags in the state). With a change waiting or a request in flight it saves
    /// first and closes when the queue is idle. Otherwise, and for Esc and internal closes, it closes at once without sending.</summary>
    /// <param name="panelValid">No entry is marked red: otherwise the change cannot be sent.</param>
    /// <param name="unsaved">Edits that were sent and failed, or could not be sent, with nothing left to save them: closing would lose them.</param>
    public static DecalCloseAction Decide(bool userClose, bool changeWaiting, bool inFlight, bool unresolved, bool panelValid = true, bool unsaved = false) =>
        !userClose ? DecalCloseAction.Close
        : !panelValid ? DecalCloseAction.FixEntries
        : unresolved ? DecalCloseAction.WaitForReadBack
        : changeWaiting || inFlight ? DecalCloseAction.SaveThenClose
        : unsaved ? DecalCloseAction.KeepUnsaved
        : DecalCloseAction.Close;

    public const string WaitForReadBack = "Reading back the last result; close again in a moment.";
    public const string Unsaved = "The last change was not saved. Fix it and close again, or press Esc to discard it.";
    public const string SwitchDropped = "The document changed; the switch just requested was not carried out.";
    public const string Saving = "Saving; the tool closes when done.";
}

/// <summary>A tool switch requested while the decal tool waits to close: only the last one is kept; it
/// runs once the tool has really closed (saved, or forced by Esc) and is dropped when the close is abandoned (the tool
/// stays open for a read-back).</summary>
public sealed class DecalDeferredSwitch
{
    private Action? next;
    public bool Waiting => next is not null;
    public void Defer(Action action) => next = action;
    public Action? Take() { var n = next; next = null; return n; }
    public void Drop() => next = null;
}

/// <summary>When to send a decal edit. Pure logic: the panel reports changes, presses and releases of a drag or handle, flushes
/// and cancels; a held drag or handle never sends, its release is a change and starts the pause. A delete bypasses it.
/// Event driven: the caller arms one one-shot UI timer for <see cref="DueAt"/> after each event and calls <see cref="Fire"/> when it ticks.</summary>
public sealed class DecalQuietTimer(Func<TimeSpan> clock, TimeSpan? delay = null)
{
    private TimeSpan lastChange;

    public TimeSpan Delay { get; } = delay ?? DecalQuiet.Delay;
    public bool Pending { get; private set; }
    public bool Held { get; private set; }
    public TimeSpan Now => clock();

    /// <summary>When the waiting change is due (clock time); null while nothing waits or something is held.</summary>
    public TimeSpan? DueAt => Pending && !Held ? lastChange + Delay : null;

    public void Change() { Pending = true; lastChange = clock(); }

    public void Press() => Held = true;

    public void Release(bool changed)
    {
        Held = false;
        if (changed) Change();
    }

    /// <summary>The timer ticked: true (once) when the waiting change is due now; the caller then sends the final state.</summary>
    public bool Fire()
    {
        if (DueAt is not { } due || clock() < due) return false;
        Pending = false;
        return true;
    }

    /// <summary>The tool closes (its button, another tool, another object, another page): true (once) when a change waits,
    /// which the caller sends now instead of losing it; nothing otherwise. Nothing is held afterwards.</summary>
    public bool Flush()
    {
        var pending = Pending;
        Pending = false; Held = false;
        return pending;
    }

    public void Cancel() { Pending = false; Held = false; }
}
