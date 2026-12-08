namespace Vela.Application.Decals;

/// <summary>When the text and shapes tool generates: <see cref="Close"/> once when the tool closes or
/// switches to another decal (the default), <see cref="Pause"/> after each pause (kept to switch back to).</summary>
public static class DecalCommitMode
{
    public const string Key = "decal_commit";
    public const string Close = "close";
    public const string Pause = "pause";

    /// <summary>The stored value: only "pause" selects the old path; missing, unreadable or anything else is "close".</summary>
    public static bool IsClose(string? stored) => !string.Equals(stored, Pause, StringComparison.Ordinal);
}

/// <summary>The undo list of one tool session: the first step is the session base, each pause and release records the panel
/// values after the cursor (later steps dropped), at most <see cref="Limit"/> steps; an equal value is not recorded. Undo and
/// redo only move the cursor and hand back values for the panel. Values are compared by <see cref="EqualityComparer{T}.Default"/>.</summary>
public sealed class DecalSessionHistory<T> where T : class
{
    public const int Limit = 100;
    private readonly List<T> steps = [];
    private int cursor;

    public DecalSessionHistory(T sessionBase) => Reset(sessionBase);

    public T Base => steps[0];
    public int Count => steps.Count;
    public int Cursor => cursor;

    public void Reset(T sessionBase) { steps.Clear(); steps.Add(sessionBase); cursor = 0; }

    private static bool Same(T a, T b) => EqualityComparer<T>.Default.Equals(a, b);

    /// <summary>The values differ from the session base (content, not edit numbers).</summary>
    public bool Changed(T current) => !Same(current, Base);

    /// <summary>Records <paramref name="current"/> after the cursor; false when it equals the step at the cursor.</summary>
    public bool Record(T current)
    {
        if (Same(current, steps[cursor])) return false;
        steps.RemoveRange(cursor + 1, steps.Count - cursor - 1);
        steps.Add(current);
        cursor = steps.Count - 1;
        while (steps.Count > Limit) { steps.RemoveAt(1); cursor--; }
        return true;
    }

    /// <summary>An undo has a step to go to: the cursor is past the base, or the panel holds values not recorded yet.</summary>
    public bool CanUndo(T current) => cursor > 0 || !Same(current, steps[cursor]);
    /// <summary>A redo has a step to go to: a later step exists and nothing new was entered since (a new entry drops them).</summary>
    public bool CanRedo(T current) => cursor < steps.Count - 1 && Same(current, steps[cursor]);

    public T? Undo(T current)
    {
        Record(current);
        if (cursor == 0) return null;
        return steps[--cursor];
    }

    public T? Redo(T current)
    {
        Record(current);
        if (cursor >= steps.Count - 1) return null;
        return steps[++cursor];
    }
}
