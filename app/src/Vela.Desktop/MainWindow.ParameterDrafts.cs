using System.Text.Json;
using Vela.Application;
using Vela.Contracts;

namespace Vela.Desktop;

public sealed partial class MainWindow
{
    private sealed class ParameterTextDraft(string rowId, string key, int[]? indices, string original, string text, ObjectParameterTarget? target,
        ItemCodec? codec = null)
    {
        /// <summary>The filament page's item rule; null: comma items.</summary>
        public ItemCodec? Codec { get; } = codec;
        public string RowId { get; } = rowId;
        public string Key { get; } = key;
        public int[]? Indices { get; } = indices;
        public string Original { get; set; } = original;
        public string Text { get; set; } = text;
        public string? Error { get; set; }
        public ObjectParameterTarget? Target { get; set; } = target;
        /// <summary>The object or part this draft was typed for left the scene. The draft keeps its old target and refuses to
        /// commit: a null target means "whole project", so a lost object draft must never fall back to it.</summary>
        public bool TargetLost { get; set; }
    }
    internal const string DraftTargetLostText = "The object or part this value was typed for is no longer in the project. Reset the value.";
    private readonly Dictionary<string, ParameterTextDraft> parameterTextDrafts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> parameterRowDraftIds = new(StringComparer.Ordinal);
    private Task<KernelResult>? parameterNavigation;
    private KernelResult lastParameterResult = new(ErrorCode.Success);

    private string ParameterDraftId(string rowId, IReadOnlyList<int>? indices) =>
        (processParameterTarget is { } target ? $"object:{target.ObjectIndex}:{target.VolumeIndex}:" : "global:")
        + rowId + ":" + (indices is null ? "scalar" : string.Join(',', indices));

    private string LiveParameterValue(string key, ObjectParameterTarget? target = null)
    {
        var snapshot = editor.Document.Snapshot();
        using var json = JsonDocument.Parse(target is null ? snapshot.ConfigurationJson : EditorSession.ObjectParameterConfiguration(snapshot, target));
        return json.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
    }

    private void RememberParameterText(string id, string rowId, string key, IReadOnlyList<int>? indices, string original, string text, ObjectParameterTarget? target = null,
        ItemCodec? codec = null)
    {
        if (rebuildingSidebar || closing) return;
        // A user may revert the text while an earlier value is being committed. Keep that newer intent pending too.
        if (text == original && ParameterOperation is not { IsCompleted: false }) { parameterTextDrafts.Remove(id); return; }
        if (parameterTextDrafts.TryGetValue(id, out var draft)) draft.Text = text;
        // Only a changed text starts a draft. A rebuilt box raises TextChanged for its own initial text later (Avalonia defers it); during
        // a commit that created a draft equal to the value, which navigation then submitted, whose rebuild created it again: closing or
        // switching a tab looped forever.
        else if (text != original) parameterTextDrafts[id] = new(rowId, key, indices?.ToArray(), original, text, target, codec);
    }

    private Task<KernelResult> SubmitTextDraftAsync(string id)
    {
        if (ParameterOperation is { IsCompleted: false }) return AwaitCurrentParameterOperationAsync();
        if (!parameterTextDrafts.TryGetValue(id, out var draft)) return Task.FromResult(new KernelResult(ErrorCode.Success));
        if (busy || closing) return Task.FromResult(new KernelResult(ErrorCode.Busy));
        if (draft.TargetLost)
        {
            lastParameterResult = new(ErrorCode.Cancelled, DraftTargetLostText);
            status.Text = draft.Error ??= ErrorCode.Cancelled + ": " + LocalText.Get(DraftTargetLostText);
            RefreshScene();
            return Task.FromResult(lastParameterResult);
        }
        var raw = draft.Text;
        string serialized;
        try
        {
            serialized = draft.Indices is null ? raw.Trim() : draft.Codec is { } codec ? codec.With(LiveParameterValue(draft.Key, draft.Target), draft.Indices, codec.Value(raw))
                : ParameterValues.WithItems(LiveParameterValue(draft.Key, draft.Target), draft.Indices, raw.Trim());
        }
        catch (ArgumentException ex)
        {
            lastParameterResult = new(ErrorCode.InvalidArgument, ex.Message);
            draft.Error = ErrorCode.InvalidArgument + ": " + ex.Message;
            status.Text = draft.Error;
            RefreshScene();
            return Task.FromResult(lastParameterResult);
        }
        return CommitTextDraftAsync(id, draft, raw, serialized);
    }

    private async Task<KernelResult> CommitTextDraftAsync(string id, ParameterTextDraft draft, string raw, string serialized)
    {
        // CommitParametersAsync owns busy/error handling and native validation; remove only exactly the submitted draft.
        var result = await CommitParametersAsync(draft.RowId, new Dictionary<string, string> { [draft.Key] = serialized }, refresh: false, target: draft.Target);
        if (result.IsSuccess)
        {
            if (parameterTextDrafts.TryGetValue(id, out var current) && ReferenceEquals(current, draft) && current.Text == raw)
                parameterTextDrafts.Remove(id);
            else if (current is not null && ReferenceEquals(current, draft))
            {
                RebindDraftTarget(current);
                if (!current.TargetLost)
                {
                    var committed = LiveParameterValue(draft.Key, current.Target);
                    current.Original = draft.Indices is null ? committed : ItemOf(draft.Codec, committed, draft.Indices[0]);
                    current.Error = null;
                }
            }
        }
        else draft.Error = result.ErrorCode + (string.IsNullOrWhiteSpace(result.Message) ? "" : ": " + result.Message);
        if (!closing) RefreshScene();
        return result;
    }

    /// <summary>After an object edit the scene revision moves on, so a draft's target is looked up again by its indices. It is
    /// rebound only when the same object and part are still there; otherwise it is marked lost.</summary>
    private void RebindDraftTarget(ParameterTextDraft draft)
    {
        if (draft.Target is not { } target || draft.TargetLost) return;
        var rebound = EditorSession.ParameterTarget(editor.Document.Snapshot(), target.ObjectIndex, target.VolumeIndex);
        if (rebound is not null && rebound.ObjectId == target.ObjectId && rebound.VolumeId == target.VolumeId) { draft.Target = rebound; return; }
        draft.TargetLost = true;
        draft.Error = ErrorCode.Cancelled + ": " + LocalText.Get(DraftTargetLostText);
    }

    /// <summary>CLI: commits one value like the sidebar does, without the drafts. Same admission as
    /// <see cref="SubmitTextDraftAsync"/> (an edit in progress or busy refuses it) and the same item rule; the commit is
    /// <see cref="CommitParametersAsync"/>. Drafts are neither read, changed, submitted nor removed: the owner's text stays and,
    /// when submitted later, wins.</summary>
    internal Task<KernelResult> SubmitParameterValueAsync(string key, int[]? indices, string value, ObjectParameterTarget? target)
    {
        if (ParameterOperation is { IsCompleted: false } || busy || closing) return Task.FromResult(new KernelResult(ErrorCode.Busy));
        string serialized;
        try { serialized = indices is null ? value.Trim() : ParameterValues.WithItems(LiveParameterValue(key, target), indices, value.Trim()); }
        catch (ArgumentException ex) { return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument, ex.Message)); }
        var commit = CommitParametersAsync(key, new Dictionary<string, string> { [key] = serialized }, target: target);
        ParameterOperation = commit;
        return commit;
    }

    internal string CliLiveParameterValue(string key, ObjectParameterTarget? target) => LiveParameterValue(key, target);

    internal string[] ParameterDraftIdsForTest() => parameterTextDrafts.Keys.ToArray();
    internal Task<KernelResult> SubmitParameterDraftForTest(string id) => SubmitTextDraftAsync(id);

    private async Task<KernelResult> AwaitCurrentParameterOperationAsync()
    {
        if (ParameterOperation is { } pending) await pending;
        return lastParameterResult;
    }

    /// <summary>UI-thread navigation gate. Await existing edits, validate pending raw inputs, and keep this workspace on failure.</summary>
    internal Task<KernelResult> PrepareWorkspaceNavigationAsync()
    {
        if (parameterNavigation is { IsCompleted: false }) return parameterNavigation;
        return parameterNavigation = PrepareParameterDraftsAsync();
    }

    private async Task<KernelResult> PrepareParameterDraftsAsync()
    {
        if (ParameterOperation is { IsCompleted: false })
        {
            var pending = await AwaitCurrentParameterOperationAsync();
            if (!pending.IsSuccess) return pending;
        }
        if (parameterTextDrafts.Count == 0) return new(ErrorCode.Success);
        if (busy || closing) return new(ErrorCode.Busy);
        // A command never submits the owner's typed values; leaving the project waits for the owner.
        if (Cli.CliCall.Current is { } call)
        {
            call.Block("pending_edits", "Values are typed in the sidebar but not submitted (" + string.Join(", ", parameterTextDrafts.Values.Select(d => d.Key).Distinct())
                + "); they are the owner's: submit or reset them in the app first.");
            return new(ErrorCode.Cancelled, "pending_edits");
        }
        while (parameterTextDrafts.Count > 0)
        {
            // Input may change while a native commit is awaiting the worker. Drain the newer intent as well before allowing navigation.
            foreach (var id in parameterTextDrafts.Keys.ToArray())
            {
                var submission = SubmitTextDraftAsync(id);
                ParameterOperation = submission;
                var result = await submission;
                if (!result.IsSuccess) return result;
            }
        }
        return new(ErrorCode.Success);
    }
}
