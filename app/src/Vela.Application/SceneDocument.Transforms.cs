using System.Collections.Immutable;
using Vela.Contracts;
namespace Vela.Application;

// Move / rotate / scale held by the application. The pending targets are part of each history state, so every state is
// self-contained and the undo stack keeps the user's order across gestures and engine edits. A gesture is a history step that
// keeps the revision (complete-project edits bind to it) and the content key (engine edits check it before publishing); the
// synchronisation replaces the current state in place (no history step) with the engine's result.
public sealed partial class SceneDocument
{
    private static bool SameBase(Contents a, Contents b) =>
        (Bare(a) with { Transforms = TransformOverlay.Empty, ContentKey = default }) == (Bare(b) with { Transforms = TransformOverlay.Empty, ContentKey = default });

    /// <summary>A gesture: one history step with <paramref name="transforms"/> as the pending targets over the same confirmed scene.
    /// False when the confirmed scene is no longer <paramref name="expectedBase"/> or the pending targets are no longer
    /// <paramref name="expectedTransforms"/> (a synchronisation or an undo came between: the caller recomputes).</summary>
    internal bool CommitTransforms(SceneGeometry expectedBase, ImmutableDictionary<TransformKey, TransformTarget> expectedTransforms,
        ImmutableDictionary<TransformKey, TransformTarget> transforms)
    {
        lock (sync)
        {
            if (!ReferenceEquals(current.Geometry, expectedBase) || !ReferenceEquals(current.Transforms, expectedTransforms)
                || ReferenceEquals(current.Transforms, transforms)) return false;
            undo.Push(current); redo.Clear();
            current = current with { Transforms = transforms };
            return true;
        }
    }

    /// <summary>True when the undo / redo target differs from the current state only in its pending targets: it is applied here
    /// without the engine and keeps the revision.</summary>
    public bool IsTransformStep(SceneHistoryCommand command)
    {
        lock (sync)
        {
            var stack = command == SceneHistoryCommand.Undo ? undo : redo;
            return stack.TryPeek(out var target) && SameBase(target, current);
        }
    }

    public bool ApplyTransformStep(SceneHistoryCommand command)
    {
        lock (sync)
        {
            var from = command == SceneHistoryCommand.Undo ? undo : redo;
            var to = command == SceneHistoryCommand.Undo ? redo : undo;
            if (!from.TryPeek(out var target) || !SameBase(target, current)) return false;
            from.Pop(); to.Push(current);
            current = current with { Transforms = target.Transforms };
            return true;
        }
    }

    /// <summary>Publishes a model-mode synchronisation in place: the engine's scene and owned source become the confirmed scene;
    /// what changed meanwhile stays pending. False when the confirmed scene is no longer <paramref name="expectedBase"/>.</summary>
    internal bool PublishModelTransformFlush(SceneGeometry expectedBase, ImmutableDictionary<TransformKey, TransformTarget> sent,
        string path, SceneGeometry geometry, ProjectPipelineIdentity identity, Action publish, Action<long, long>? moved = null, bool assembleOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var frozen = FreezeGeometry(geometry);
        lock (sync)
        {
            if (!ReferenceEquals(current.Geometry, expectedBase) || current.ProjectAuthority is not null) return false;
            var remaining = TransformOverlay.Remaining(current.Transforms, sent, expectedBase.Json);
            current = current with { KernelInputPath = path, Geometry = frozen, InputIdentity = identity, Transforms = TransformOverlay.Prune(frozen.Json, remaining),
                ContentKey = Guid.NewGuid(), NativeRestorePoint = Guid.Empty };
            var from = revision;
            revision = checked(revision + 1);
            if (assembleOnly) assembleOnlyPublishes++;
            moved?.Invoke(from, revision);
            publish();
            return true;
        }
    }

    /// <summary>Publishes a complete-project synchronisation in place, as EditReadAuthority without the history step. False when the
    /// confirmed scene is no longer the one sent from. <paramref name="derivedOnly"/>: the engine reported that the step changed
    /// nothing in the project (an assembly view step that only derived or synchronised data). The revision still follows the
    /// engine's, but the content key stays, so the document is as saved as it was, and the slice revision does not move.
    /// <paramref name="keepRestorePoint"/>: the prepare model is as it was, so the current state keeps its native restore point.</summary>
    internal bool PublishProjectTransformFlush(SceneGeometry? expectedBase, ProjectReadAuthority expectedAuthority,
        ImmutableDictionary<TransformKey, TransformTarget> sent, ProjectReadAuthority next, SceneGeometry? geometry,
        PaintMap? paint, bool replacePaint, PaintMap? effectivePaint, Action<long, long>? moved = null, bool assembleOnly = false, bool derivedOnly = false,
        bool keepRestorePoint = false)
    {
        ArgumentNullException.ThrowIfNull(next);
        var selected = next.Plates.Single(x => x.EntityId == next.ActivePlateId);
        ValidateConfiguration(selected.ConfigurationJson);
        var frozen = geometry is null ? null : FreezeGeometry(geometry);
        lock (sync)
        {
            if (!ReferenceEquals(current.Geometry, expectedBase) || !ReferenceEquals(current.ProjectAuthority, expectedAuthority)
                || expectedAuthority.AuthorityId != next.AuthorityId || checked(revision + 1) != next.PublishedSceneRevision) return false;
            var remaining = expectedBase is null ? current.Transforms : TransformOverlay.Remaining(current.Transforms, sent, expectedBase.Json);
            current = current with { ProjectAuthority = next, ConfigurationJson = selected.ConfigurationJson, Geometry = frozen ?? current.Geometry,
                Paint = replacePaint ? paint : current.Paint, EffectivePaint = replacePaint ? effectivePaint : current.EffectivePaint,
                Transforms = TransformOverlay.Prune((frozen ?? current.Geometry)?.Json ?? default, remaining),
                ContentKey = derivedOnly ? current.ContentKey : Guid.NewGuid(),
                NativeRestorePoint = keepRestorePoint ? current.NativeRestorePoint : Guid.Empty };
            var from = revision;
            revision = next.PublishedSceneRevision;
            if (assembleOnly || derivedOnly) assembleOnlyPublishes += revision - from;
            moved?.Invoke(from, revision);
            return true;
        }
    }

    /// <summary>A refused synchronisation: the targets in <paramref name="sent"/> that are still pending unchanged go, in place,
    /// while the confirmed scene is still <paramref name="expectedBase"/>; what changed after they were sent stays pending. No history
    /// step.</summary>
    internal bool RevertTransforms(SceneGeometry? expectedBase, ImmutableDictionary<TransformKey, TransformTarget> sent)
    {
        lock (sync)
        {
            if (!ReferenceEquals(current.Geometry, expectedBase) || current.Transforms.IsEmpty) return false;
            var kept = current.Transforms.Where(x => !sent.TryGetValue(x.Key, out var was) || !TransformOverlay.Same(was, x.Value))
                .ToImmutableDictionary(x => x.Key, x => x.Value);
            if (kept.Count == current.Transforms.Count) return false;
            current = current with { Transforms = kept.IsEmpty ? TransformOverlay.Empty : kept };
            return true;
        }
    }

    /// <summary>Test engine (EditorSession.TransformFlushEngine, EditorSession.AssemblyEditEngine): <paramref name="geometry"/>
    /// becomes the confirmed scene in place, as a synchronisation; a complete project keeps its authority and revision (no native
    /// state). <paramref name="assembleOnly"/> and <paramref name="derivedOnly"/> as in <see cref="PublishProjectTransformFlush"/>.</summary>
    internal bool PublishTestTransformFlush(SceneGeometry expectedBase, ImmutableDictionary<TransformKey, TransformTarget> sent, SceneGeometry geometry,
        Action<long, long>? moved = null, bool assembleOnly = false, bool derivedOnly = false)
    {
        var frozen = FreezeGeometry(geometry);
        lock (sync)
        {
            if (!ReferenceEquals(current.Geometry, expectedBase)) return false;
            var remaining = TransformOverlay.Remaining(current.Transforms, sent, expectedBase.Json);
            current = current with { Geometry = frozen, Transforms = TransformOverlay.Prune(frozen.Json, remaining),
                ContentKey = derivedOnly ? current.ContentKey : Guid.NewGuid() };
            if (current.ProjectAuthority is null)
            {
                var from = revision;
                revision = checked(revision + 1);
                if (assembleOnly || derivedOnly) assembleOnlyPublishes++;
                moved?.Invoke(from, revision);
            }
            return true;
        }
    }

    // States of the same confirmed scene share its native restore point: attaching (or withdrawing) one on the current state does
    // the same for the history states over the same scene that had the current one's previous point.
    private void ShareRestorePoint(Guid previous, Guid next) =>
        RewriteHistory(item => item.NativeRestorePoint == previous && SameBase(item, current) ? item with { NativeRestorePoint = next, RestorePointBehind = false } : null);

    // A history step that put native back on a state (or a rollback that rebound it) binds that state to a new authority object.
    // The history states over the same native state (gestures made on it, pending targets aside) take the same binding, so undo /
    // redo between them stays local and never publishes a stale binding.
    private void RebindHistory(Contents old, Contents now)
    {
        if (old.ProjectAuthority is null || now.ProjectAuthority is null || ReferenceEquals(old.ProjectAuthority, now.ProjectAuthority)) return;
        RewriteHistory(item => ReferenceEquals(item.ProjectAuthority, old.ProjectAuthority) && ReferenceEquals(item.Geometry, old.Geometry)
            && item.ConfigurationJson == old.ConfigurationJson
            ? item with { ProjectAuthority = now.ProjectAuthority, ConfigurationJson = now.ConfigurationJson, Geometry = now.Geometry,
                NativeRestorePoint = item.NativeRestorePoint == Guid.Empty ? now.NativeRestorePoint : item.NativeRestorePoint,
                RestorePointBehind = item.NativeRestorePoint == Guid.Empty ? now.RestorePointBehind : item.RestorePointBehind }
            : null);
    }

    private void RewriteHistory(Func<Contents, Contents?> rewrite)
    {
        void Rewrite(Stack<Contents> stack)
        {
            var items = stack.ToArray();
            var changed = false;
            for (var i = 0; i < items.Length; i++)
                if (rewrite(items[i]) is { } next) { items[i] = next; changed = true; }
            if (!changed) return;
            stack.Clear();
            for (var i = items.Length - 1; i >= 0; i--) stack.Push(items[i]);
        }
        Rewrite(undo); Rewrite(redo);
    }
}
