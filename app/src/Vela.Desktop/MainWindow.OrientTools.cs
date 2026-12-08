using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Vela.Contracts;
namespace Vela.Desktop;
public sealed partial class MainWindow
{
    private Button? orientToolButton;
    private CancellationTokenSource? orientToolCancellation;
    private string? OrientToolReason()
    {
        if (busy || closing || editor.IsSlicing) return "Wait for the current operation to finish.";
        if (IsPreviewMode || PaintModeActive || CutToolActive) return "Return to Prepare and finish the active tool first.";
        return editor.OrientUnavailableReason();
    }
    private Button CreateOrientToolButton()
    {
        orientToolButton = new Button { Name = "ModelAutoOrient", Content = ShellStyles.Icon("toolbar_orient", 28) };
        ModelTool(orientToolButton, "Auto orient");
        orientToolButton.Click += async (_, _) => await (ModelEditOperation = RunOrientToolAsync());
        RefreshOrientToolAvailability();
        return orientToolButton;
    }
    private void RefreshOrientToolAvailability()
    {
        if (orientToolButton is null) return;
        var reason = OrientToolReason();
        orientToolButton.IsEnabled = reason is null;
        ToolTip.SetTip(orientToolButton, LocalText.Get(reason ?? "Auto orient selected objects; with no selection, orient all unlocked plates."));
    }
    private async Task RunOrientToolAsync()
    {
        if (!CloseOtherModelTools(retry: () => ModelEditOperation = RunOrientToolAsync())) return;
        if (OrientToolReason() is not null) return;
        var drafts = await PrepareWorkspaceNavigationAsync();
        if (!drafts.IsSuccess) { ReportPresentationError(drafts); return; }
        using var cancellation = new CancellationTokenSource();
        orientToolCancellation = cancellation;
        busy = true; WorkspaceTaskFailed = false; workspaceTaskProgress = 0;
        workspaceTaskStatus = WorkspaceTabTitle + " · " + LocalText.Get("Auto-orienting...");
        UpdateAvailability(); NotifyWorkspaceState(); BeginPlateProgress(workspaceTaskStatus);
        var cancel = new Button { Content = LocalText.Get("Cancel"), HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center };
        cancel.Click += (_, _) => { cancellation.Cancel(); cancel.IsEnabled = false; };
        var body = plateProgressPanel?.Child as StackPanel;
        body?.Children.Add(cancel);
        void Progress(double value) => Dispatcher.UIThread.Post(() =>
        {
            if (orientToolCancellation != cancellation || closing) return;
            workspaceTaskProgress = Math.Clamp(value, 0, 100); NotifyWorkspaceState();
            if (IsPresentationActive) SetPlateProgressValue(Math.Round(value));
        });
        editor.OrientProgress += Progress;
        KernelResult result;
        try { result = await SceneWorkAsync(null, () => editor.OrientSelectionOrAllAsync(cancellation.Token)); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        finally
        {
            editor.OrientProgress -= Progress; orientToolCancellation = null;
            body?.Children.Remove(cancel); EndPlateProgress(); busy = false;
        }
        if (closing) return;
        WorkspaceTaskFailed = !result.IsSuccess && result.ErrorCode != ErrorCode.Cancelled;
        workspaceTaskProgress = result.IsSuccess ? 100 : 0;
        workspaceTaskStatus = WorkspaceTabTitle + " · " + (result.IsSuccess ? LocalText.Get("Auto-orienting done.") : OperationFailureText.Line(SceneOperation.Orient, result.ErrorCode, result.Message));
        if (result.IsSuccess) ApplySceneChange();
        if (IsPresentationActive)
        {
            status.Text = workspaceTaskStatus;
            if (!result.IsSuccess && result.ErrorCode != ErrorCode.Cancelled) await ShowError(result.ErrorCode, result.Message, operation: SceneOperation.Orient);
        }
        UpdateAvailability(); NotifyWorkspaceState();
    }
}
