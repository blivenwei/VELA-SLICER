using Avalonia.Threading;
namespace Vela.Desktop;

// Slice-time multi-colour jobs: the retained job of a slice the document moved on from is released. Nothing is shown of them here (the
// results card was removed, owner 2026-12-27).
public sealed partial class MainWindow
{
    private bool tcoPresentationDisposed;
    internal Task? TcoRefreshOperation{get;private set;}
    internal PreviewOverlay? PreviewOverlayView => previewOverlay;

    private void QueueTcoContextRefresh()=>_=RefreshTcoContextAsync();

    // Called after scene/config/slice changes: frees a retained job the current slice no longer owns.
    private Task RefreshTcoContextAsync()
    {
        Dispatcher.UIThread.VerifyAccess();
        if(tcoPresentationDisposed||!IsPresentationActive)return Task.CompletedTask;
        return TcoRefreshOperation=ReleaseStaleTcoJobAsync();
    }

    private async Task ReleaseStaleTcoJobAsync()
    {
        try{await editor.ReleaseStaleTcoJobAsync();}
        catch(OperationCanceledException){}
        catch(ObjectDisposedException){}
    }

    private void DisposeTcoPanel(){Dispatcher.UIThread.VerifyAccess();tcoPresentationDisposed=true;}

    private async Task StopTcoPanelAsync()
    {
        DisposeTcoPanel();
        if(TcoRefreshOperation is{} pending)await pending;
    }
}
