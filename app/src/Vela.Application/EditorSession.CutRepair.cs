using System.Text.Json;
using Vela.Contracts;

namespace Vela.Application;

/// <summary>One part of a cut result: its object and part index in the scene summary, its object's name and its open edges
/// (<see cref="MeshOpenEdges"/>).</summary>
public sealed record CutResultPart(int ObjectIndex, int VolumeIndex, string ObjectName, int OpenEdges);

// After a cut: the open edges of what it made and the repair of the parts that have some (Bambu GLGizmoAdvancedCut.cpp 1447-1502,
// D-CUT-002 7.6). A cut selects its result objects, so the selected objects are the result.
public sealed partial class EditorSession
{
    /// <summary>Every part, of every type, of the selected objects with its open edges, in object and part order. Counted on the
    /// thread pool, on the meshes the engine handed back (indices as they are, nothing merged).</summary>
    public Task<IReadOnlyList<CutResultPart>> SelectedPartOpenEdgesAsync()
    {
        if (SelectionGeometry(Document.Snapshot()) is not { } geometry) return Task.FromResult<IReadOnlyList<CutResultPart>>([]);
        var selected = Selection.Objects;
        var objects = geometry.Json.TryGetProperty("objects", out var list) && list.ValueKind == JsonValueKind.Array ? list : default;
        string Name(int o) => objects.ValueKind == JsonValueKind.Array && o >= 0 && o < objects.GetArrayLength() && objects[o].TryGetProperty("name", out var n)
            && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
        // one mesh per part: every instance of a part shows the same mesh
        var parts = geometry.Meshes.Where(m => selected.Contains(m.ObjectIndex) && m.VolumeIndex >= 0).GroupBy(m => (m.ObjectIndex, m.VolumeIndex))
            .OrderBy(g => g.Key.ObjectIndex).ThenBy(g => g.Key.VolumeIndex).Select(g => (g.Key.ObjectIndex, g.Key.VolumeIndex, Name: Name(g.Key.ObjectIndex), g.First().Mesh)).ToArray();
        return Task.Run<IReadOnlyList<CutResultPart>>(() => [.. parts.Select(p => new CutResultPart(p.ObjectIndex, p.VolumeIndex, p.Name, MeshOpenEdges.Count(p.Mesh.Indices.AsSpan())))]);
    }

    /// <summary>Repairs these parts alone (object and part index of the scene summary), as <see cref="RepairAsync(CancellationToken)"/>
    /// repairs a selection of parts: one request, one undo step, the selection left as it is.</summary>
    public Task<KernelResult<RepairOutcome>> RepairPartsAsync(IReadOnlyList<(int Object, int Volume)> parts, CancellationToken ct = default) =>
        RepairSelectionAsync(new SceneSelection(SelectionMode.Volume, [.. parts.Select(p => Item(p.Object, 0, p.Volume))]), ct);

    /// <summary>The history as it is right before a cut (<see cref="MarkBeforeCut"/>).</summary>
    public sealed class CutUndoMark
    {
        internal CutUndoMark(SceneDocument.HistoryMark history) => History = history;
        internal SceneDocument.HistoryMark History { get; }
    }

    /// <summary>Taken right before a cut, for <see cref="FoldCutRepair"/>.</summary>
    public CutUndoMark MarkBeforeCut() => new(Document.MarkHistory());

    /// <summary>The cut made right after <paramref name="cut"/> and the repair of its open edges that followed become one undo step,
    /// as Bambu keeps both in its one "Cut by Plane" step (GLGizmoAdvancedCut.cpp 1296, 1449-1500: the repair works on the cut's
    /// result before that enters the model). The caller has seen the two steps happen one right after the other. False, and
    /// the history left as it is (two steps): the history does not hold exactly these two steps since the mark; or, in a complete
    /// project, the engine no longer holds the snapshot of the state before the cut, through which that one step would be undone
    /// (the repair alone can then still be undone; folded, nothing could). Undo and redo go by the state they reach, so the engine
    /// follows a folded step as any other: back to the snapshot before the cut, forward to the one after the repair. The snapshot
    /// of the state between the two stays in the engine's budget until it is the oldest, as the ones between the pastes of a clone.</summary>
    public bool FoldCutRepair(CutUndoMark cut)
    {
        ArgumentNullException.ThrowIfNull(cut);
        if (Document.Snapshot().ProjectAuthority is not null && !RestorePointHeld(Document.MarkedRestorePoint(cut.History))) return false;
        return Document.FoldHistorySince(cut.History, steps: 2);
    }
}
