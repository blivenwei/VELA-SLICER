namespace Vela.Desktop;

// Before a painted object is cut (Bambu GLGizmoAdvancedCut.cpp 1262-1268, GUI_App.cpp 2756-2766): the original's question, Yes or
// No with No as the default. It is asked for the planar cut and the Dovetail cut alike (one perform_cut). No leaves everything as it
// is: the question comes before the tool closes, so the tool stays open.
public sealed partial class MainWindow
{
    internal const string CutPaintQuestionTitle = "Painting may change";
    internal const string CutPaintQuestionText = "This operation rebuilds the model's mesh. Painted color, supports, seam and fuzzy-skin will be "
        + "transferred to the new mesh by a best-effort approximation, so the result may be slightly off and, in rare cases, some painting may be lost."
        + "\n\nDo you want to continue?";
    /// <summary>The question's dialog name; its buttons are this name with "Yes" / "No" appended.</summary>
    internal const string CutPaintQuestionName = "CutPaintQuestion";
    /// <summary>What object.cut tells after the question was answered No.</summary>
    internal const string CutPaintDeclinedText = "Nothing was cut: the question about the painting (CutPaintQuestion) was answered No.";

    /// <summary>The object the cut tool is open on carries paint of any kind: colour, supports, seam or fuzzy skin (Bambu
    /// is_mm_painted, is_fdm_support_painted, is_seam_painted, is_fuzzy_skin_painted).</summary>
    internal bool CutObjectPainted =>
        CutPanelActive && cutSelection is { IsEmpty: false } selection
        && editor.Document.Snapshot().Paint?.Volumes.Any(v => v.ObjectIndex == selection.Items[0].ObjectIndex && v.FacetCount > 0) == true;

    /// <summary>The question as it is shown: title and text in the language of the app.</summary>
    internal static (string Title, string Text) CutPaintQuestionShown => (CutText(CutPaintQuestionTitle), CutText(CutPaintQuestionText));

    private Task<bool> AskCutPaintAsync()
    {
        var (title, text) = CutPaintQuestionShown;
        return AskYesNoAsync(title, text, CutPaintQuestionName, defaultNo: true);
    }
}
