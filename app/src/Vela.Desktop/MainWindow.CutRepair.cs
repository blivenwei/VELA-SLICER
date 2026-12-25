using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop;

// A cut whose result has parts with open edges (Bambu GLGizmoAdvancedCut.cpp 1447-1502, D-CUT-002 7.6). The result is shown as
// it is; then the original's question, once: Yes repairs the parts that have open edges through the "Fix model" flow, No changes
// nothing. A repair that fails or is cancelled leaves the cut as it is. The cut and its repair are one undo step, as Bambu's one
// "Cut by Plane" step holds both.
public sealed partial class MainWindow
{
    internal const string CutRepairQuestionText = "Open edges may be caused by the cut tool, do you want to fix it now?";
    /// <summary>The question's dialog name; its buttons are this name with "Yes" / "No" appended.</summary>
    internal const string CutRepairQuestionName = "CutRepairQuestion";

    /// <summary>What the last cut made and what was done about its open edges (object.cut reports it). <c>Question</c>: "not_needed"
    /// (no open edges), "unavailable" (open edges, but this system or the engine cannot repair, so nothing was asked), "no" or "yes".
    /// <c>Repair</c>: the repair's result after a Yes; <c>After</c>: the parts counted again after a repair that changed a mesh.
    /// <c>OneUndoStep</c>: that repair became one undo step with the cut (false: it made no step, or its step stayed one of its own).</summary>
    internal sealed record CutAftermath(IReadOnlyList<CutResultPart> Parts, string Question, KernelResult<RepairOutcome>? Repair = null,
        IReadOnlyList<CutResultPart>? After = null, bool OneUndoStep = false);

    internal CutAftermath? LastCutAftermath { get; private set; }

    /// <summary>Stand-in for the question (title, text) in tests; null: the dialog.</summary>
    internal Func<string, string, Task<bool>>? CutRepairPrompt { get; set; }
    /// <summary>Stand-in for the engine's repair of the given parts (object and part index) in tests.</summary>
    internal Func<IReadOnlyList<(int Object, int Volume)>, CancellationToken, Task<KernelResult<RepairOutcome>>>? CutRepairer { get; set; }

    private async Task<CutAftermath> OfferCutRepairAsync(IReadOnlyList<CutResultPart> parts, EditorSession.CutUndoMark beforeCut)
    {
        var open = parts.Where(p => p.OpenEdges > 0).ToArray();
        if (open.Length == 0) return new(parts, "not_needed");
        Vela.Application.Diagnostics.AppLog.Info("cut", "the result has open edges: "
            + string.Join(", ", open.Select(p => p.ObjectName + " part " + (p.VolumeIndex + 1) + ": " + p.OpenEdges)));
        // asked on the condition the "Fix model" row is offered on: this system has the repair service and the engine serves the command
        if (!EditorSession.RepairShown || !editor.RepairServed) return new(parts, "unavailable");
        var revision = editor.Document.Revision;
        if (!await AskCutRepairAsync() || closing) return new(parts, "no");
        static CutAftermath NotStarted(IReadOnlyList<CutResultPart> parts) => new(parts, "yes", new(ErrorCode.Cancelled, null, "The repair did not start."));
        if (repairRunning || !await RepairTurnAsync(() => editor.Document.Revision == revision) || editor.Document.Revision != revision) return NotStarted(parts);
        if (!(await PrepareWorkspaceNavigationAsync()).IsSuccess || busy || closing || editor.Document.Revision != revision) return NotStarted(parts);
        var targets = open.Select(p => (p.ObjectIndex, p.VolumeIndex)).ToArray();
        var objects = parts.Select(p => p.ObjectIndex).Distinct().ToArray();
        var result = await RunRepairAsync(ct => CutRepairer is { } repairer ? repairer(targets, ct) : editor.RepairPartsAsync(targets, ct),
            [.. open.Select(p => p.ObjectName).Distinct()], quietWhenAllRepaired: true);
        // The repair's step comes right on the cut's result: the two are one undo step, as in the original. A complete project has
        // that step also when no part could be repaired (the engine commits the request, S-WRK-001 9.7.80): folded too, else the
        // first undo would show no change. Not folded (as a clone whose steps can not be folded leaves them): when anything else
        // touched the document in between, or the history no longer starts at the state before the cut.
        var changed = result is { IsSuccess: true, Value.Changed: true };
        var stepped = result.IsSuccess && editor.Document.Revision != revision;
        var oneStep = stepped && editor.Document.Revision == revision + 1 && editor.FoldCutRepair(beforeCut);
        if (stepped && !oneStep) Vela.Application.Diagnostics.AppLog.Info("cut", "the repair stays an undo step of its own: the history does not hold the cut and the repair alone");
        if (closing) return new(parts, "yes", result, OneUndoStep: oneStep);
        // the selection is the cut's result again
        if (!editor.Selection.Objects.SetEquals(objects) || editor.Selection.Mode != SelectionMode.Instance) editor.SelectObjects(objects);
        return new(parts, "yes", result, changed ? await editor.SelectedPartOpenEdgesAsync() : null, oneStep);
    }

    /// <summary>The original's question under the title "&lt;product name&gt; info". Inside a command the answer is No unless the
    /// command names the Yes button (<c>--answer CutRepairQuestion=CutRepairQuestionYes</c>): the cut is done by then, and stopping
    /// the command for an answer would keep its result from the caller (docs/slicer-cli.md, "Dialogs and questions").</summary>
    private Task<bool> AskCutRepairAsync()
    {
        var title = LocalText.Get("%s info").Replace("%s", AboutWindow.ProductName, StringComparison.Ordinal);
        var text = CutText(CutRepairQuestionText);
        if (CutRepairPrompt is { } prompt) return prompt(title, text);
        if (Cli.CliCall.Current is { } call && !(call.Answers.TryGetValue(CutRepairQuestionName, out var answer) && answer == CutRepairQuestionName + "Yes"))
            return Task.FromResult(false);
        return AskYesNoAsync(title, text, CutRepairQuestionName);
    }
}
