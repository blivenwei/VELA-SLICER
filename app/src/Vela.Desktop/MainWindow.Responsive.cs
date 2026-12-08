using Avalonia.Controls;
using Avalonia.VisualTree;

namespace Vela.Desktop;

public sealed partial class MainWindow
{
    private sealed record ParameterDraft(string? Text, int Caret, int Start, int End, bool Focused);
    private (long Revision, Dictionary<string, ParameterDraft> Values)? languageDrafts;

    private Dictionary<string, ParameterDraft> CaptureParameterDrafts()
    {
        var focused = DialogOwner.FocusManager?.GetFocusedElement();
        return sidebar.GetVisualDescendants().OfType<TextBox>().Where(x => x.Name?.StartsWith("Parameter_", StringComparison.Ordinal) == true)
            .GroupBy(x => x.Name!, StringComparer.Ordinal).ToDictionary(g => g.Key, g =>
            {
                var box = g.First();
                return new ParameterDraft(box.Text, box.CaretIndex, box.SelectionStart, box.SelectionEnd, ReferenceEquals(focused, box));
            }, StringComparer.Ordinal);
    }
    private void RestoreParameterDrafts(Dictionary<string, ParameterDraft> drafts)
    {
        var wasRebuilding = rebuildingSidebar; rebuildingSidebar = true;
        try
        {
            foreach (var box in sidebar.GetVisualDescendants().OfType<TextBox>())
                if (box.Name is { } name && drafts.TryGetValue(name, out var draft))
                {
                    box.Text = draft.Text;
                    box.CaretIndex = draft.Caret; box.SelectionStart = draft.Start; box.SelectionEnd = draft.End;
                    if (draft.Focused) box.Focus();
                }
        }
        finally { rebuildingSidebar = wasRebuilding; }
    }
    private void RestoreLanguageDrafts()
    {
        if (languageDrafts is not { } pending) return;
        languageDrafts = null;
        if (pending.Revision == editor.Document.Revision) RestoreParameterDrafts(pending.Values);
    }
}
