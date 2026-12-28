namespace Vela.Application;

// A command made of several engine edits that the user sees as one step (e.g. Clone: copy once, paste N times, then maybe
// arrange). The command marks the history before its first edit, folds the steps it made into one when it ends, or goes back to
// the mark when it fails or is cancelled.
public sealed partial class SceneDocument
{
    internal sealed class HistoryMark
    {
        internal HistoryMark(object state, int depth) { State = state; Depth = depth; }
        internal object State { get; }
        internal int Depth { get; }
    }

    internal HistoryMark MarkHistory() { lock (sync) return new(current, undo.Count); }

    /// <summary>The marked state, recognised also after a restore point was attached to it (AttachRestorePoint replaces the state
    /// object, changing only NativeRestorePoint) and after its prime tower found its place (<see cref="Amended"/>).</summary>
    private static bool IsMarked(Contents state, HistoryMark mark) => ReferenceEquals(state, mark.State)
        || mark.State is Contents marked && (Bare(marked) == Bare(state)
            || state.AmendedFrom != Guid.Empty && (state.AmendedFrom == marked.ContentKey || state.AmendedFrom == marked.AmendedFrom));

    private static Contents Bare(Contents state) => state with { NativeRestorePoint = default, RestorePointBehind = false, Towers = TowerMarks.None, AmendedFrom = default };

    /// <summary>The state an undo would go back to (null: none). The assemble tool knows by it whether an undo goes back to the
    /// state before the moves of a session it folded.</summary>
    internal object? PeekUndoState() { lock (sync) return undo.Count > 0 ? undo.Peek() : null; }

    internal bool HasStepsSince(HistoryMark mark) { lock (sync) return undo.Count > mark.Depth; }

    internal bool FoldHistorySince(HistoryMark mark)
    {
        ArgumentNullException.ThrowIfNull(mark);
        lock (sync)
        {
            var steps = undo.Count - mark.Depth;
            if (steps <= 0) return IsMarked(current, mark);
            if (!IsMarked(undo.ElementAt(steps - 1), mark)) return false;   // Stack enumerates from the top
            for (var i = 0; i < steps - 1; i++) undo.Pop();
            return true;
        }
    }

    /// <summary>As <see cref="FoldHistorySince(HistoryMark)"/>, but only when exactly <paramref name="steps"/> steps were made since
    /// the mark (a command that knows how many it made: the cut and the repair of its open edges are two).</summary>
    internal bool FoldHistorySince(HistoryMark mark, int steps)
    {
        ArgumentNullException.ThrowIfNull(mark);
        lock (sync) return undo.Count - mark.Depth == steps && FoldHistorySince(mark);
    }

    /// <summary>The restore point of the marked state as the history holds it now (it may have been attached after the mark was
    /// taken). Guid.Empty: it has none, or the history no longer starts from the mark.</summary>
    internal Guid MarkedRestorePoint(HistoryMark mark)
    {
        ArgumentNullException.ThrowIfNull(mark);
        lock (sync)
        {
            var steps = undo.Count - mark.Depth;
            if (steps <= 0) return Guid.Empty;
            var state = undo.ElementAt(steps - 1);   // Stack enumerates from the top
            return IsMarked(state, mark) ? state.NativeRestorePoint : Guid.Empty;
        }
    }

    /// <summary>Back to the marked state, the steps since it dropped (no redo). False when the history no longer starts from the
    /// mark; nothing changes then.</summary>
    internal bool RevertTo(HistoryMark mark)
    {
        ArgumentNullException.ThrowIfNull(mark);
        lock (sync)
        {
            var steps = undo.Count - mark.Depth;
            if (steps <= 0) return IsMarked(current, mark);
            if (!IsMarked(undo.ElementAt(steps - 1), mark)) return false;
            for (var i = 0; i < steps; i++) undo.Pop();
            current = (Contents)mark.State; redo.Clear();
            revision = checked(revision + 1); historyMoves++;
            return true;
        }
    }
}
