using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application.Tco;
using Vela.Desktop.Tco;
namespace Vela.Desktop;

// The only TCO presentation is the results panel of the retained slice job, shown as a card over the preview.
public sealed partial class MainWindow
{
    private TcoResultsViewModel? tcoResults;
    private TcoResultsPanel? tcoResultsView;
    private CancellationTokenSource? tcoPresentationLifetime;
    private bool tcoPresentationDisposed;
    internal TcoResultsViewModel? TcoResults=>tcoResults;
    internal Task? TcoRefreshOperation{get;private set;}

    private void InitializeTcoPanel()
    {
        Dispatcher.UIThread.VerifyAccess();
        if(tcoResults is not null||tcoPresentationDisposed)return;
        tcoPresentationLifetime=new();
        tcoResults=new(()=>editor.CurrentTcoJobKey,()=>editor.CurrentSlice?.TcoJob,editor.TcoJobResults);
        tcoResultsView=new(tcoResults,()=>DebugSettings.Enabled);   // lane tower comparison only in debug mode
    }

    private Border? tcoResultsCard;
    internal Control? TcoResultsCard => tcoResultsCard;
    internal PreviewOverlay? PreviewOverlayView => previewOverlay;

    /// <summary>Slice-time TCO results as a floating card in the top-left corner of the preview; shown only in preview mode with
    /// a TCO job; scrolls inside the viewport height.</summary>
    private Control CreateTcoResultsCard()
    {
        Dispatcher.UIThread.VerifyAccess();InitializeTcoPanel();
        tcoResultsCard=new Border{Name="TcoResultsCard",Width=380,HorizontalAlignment=HorizontalAlignment.Left,VerticalAlignment=VerticalAlignment.Top,
            Margin=new Thickness(8,8,0,48),Padding=new Thickness(4),CornerRadius=new CornerRadius(8),Background=ThemePalette.Brush("#E6FFFFFF","#E62D2D31"),
            BorderBrush=ThemePalette.Brush("#DCDCDC"),BorderThickness=new Thickness(1),IsVisible=false,
            Child=new ScrollViewer{Content=tcoResultsView,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled}};
        if(tcoResultsView is not null)tcoResultsView.IsExpanded=false;
        tcoResultsCard.PropertyChanged+=(_,e)=>{if(e.Property==IsVisibleProperty)LayoutTcoResultsCard();};
        if(tcoResults is not null)tcoResults.Changed+=()=>{if(Dispatcher.UIThread.CheckAccess())UpdateTcoResultsCard();else Dispatcher.UIThread.Post(UpdateTcoResultsCard);};
        return tcoResultsCard;
    }

    internal const double TcoCardMargin=8,TcoCardMaxWidth=380,TcoCardMinWidth=160;

    /// <summary>The card stays left of the legend and of the viewport centre, so the preview overlays do not cover each other or the model.</summary>
    internal static double TcoCardLayout(double sceneWidth,double legendLeft)
    {
        var room=Math.Min(double.IsNaN(legendLeft)?sceneWidth:legendLeft,sceneWidth/2)-2*TcoCardMargin;
        // The preferred minimum cannot create room the viewport lacks: the card shrinks on narrow windows rather than cover the legend or the model.
        return Math.Clamp(room,0,TcoCardMaxWidth);
    }

    private void LayoutTcoResultsCard()
    {
        if(tcoResultsCard is not {IsVisible:true} card||previewOverlay is null||card.Parent is not Control scene||scene.Bounds.Width<=0)return;
        card.Width=TcoCardLayout(scene.Bounds.Width,previewOverlay.LegendLeft);
    }

    private void UpdateTcoResultsCard()
    {
        if(tcoResultsCard is null||tcoPresentationDisposed||!IsPresentationActive)return;
        // owner 12-11: hidden for now outside debug mode (users do not know these terms); the card and its data stay.
        tcoResultsCard.IsVisible=!closing&&IsPreviewMode&&DebugSettings.Enabled&&tcoResults is{State:not TcoResultsState.NoJob};
    }

    private void QueueTcoContextRefresh()=>_=RefreshTcoContextAsync();

    // Called after scene/config/slice changes: frees a retained job the current slice no longer owns and refreshes the panel,
    // which greys out stale results.
    private Task RefreshTcoContextAsync()
    {
        Dispatcher.UIThread.VerifyAccess();InitializeTcoPanel();
        if(tcoPresentationDisposed||!IsPresentationActive||tcoResults is null)return Task.CompletedTask;
        return TcoRefreshOperation=RefreshTcoContextCoreAsync(tcoResults,tcoPresentationLifetime!.Token);
    }

    private async Task RefreshTcoContextCoreAsync(TcoResultsViewModel results,CancellationToken ct)
    {
        try{await editor.ReleaseStaleTcoJobAsync();await results.RefreshAsync(ct);}
        catch(OperationCanceledException){}
        catch(ObjectDisposedException){}
    }

    private void RefreshTcoLanguage()
    {
        // The results card rebuilds its texts in the new language.
        Dispatcher.UIThread.VerifyAccess();
        tcoResultsView?.RefreshLanguage();
    }

    private void DisposeTcoPanel()
    {
        Dispatcher.UIThread.VerifyAccess();if(tcoPresentationDisposed)return;
        tcoPresentationDisposed=true;
        try{tcoPresentationLifetime?.Cancel();}catch(AggregateException){}
        tcoResultsView?.Dispose();
    }

    private async Task StopTcoPanelAsync()
    {
        Dispatcher.UIThread.VerifyAccess();DisposeTcoPanel();
        if(TcoRefreshOperation is{} pending)await pending;
        tcoPresentationLifetime?.Dispose();tcoPresentationLifetime=null;
    }
}
