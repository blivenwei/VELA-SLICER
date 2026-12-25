using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Simple;
using Avalonia.Threading;
using Vela.Application;
using Vela.Contracts;
using Vela.Desktop.FirstRunParity;
namespace Vela.Desktop;

public sealed class App : Avalonia.Application
{
    private readonly UiHostLaunchOutcome? primaryLaunch;
    private DesktopUiHost? host;
    private Vela.Desktop.Cli.CliHost? cli;
    private Vela.Application.Diagnostics.UiStallMonitor? stallMonitor;
    private DesktopAppLifetime? ownedLifetime;
    private Task? startup;
    private Task? startupGuide;
    private bool shutdownRequested,allowShutdown;
    private int startupExitCode;
    public App() { }
    internal App(UiHostLaunchOutcome primaryLaunch)
    {
        if(!primaryLaunch.IsPrimary)throw new ArgumentException("Only the elected primary may initialize the desktop.",nameof(primaryLaunch));
        this.primaryLaunch=primaryLaunch;
    }
    public override void Initialize()
    {
        // macOS: font sizes on the Mac's scale and no window larger than the screen (PlatformUi); before the first element is made.
        if(PlatformUi.Mac)PlatformUi.InstallFontScale(PlatformUi.MacFontScale);
        PlatformUi.FitWindowsToScreen();
        // macOS reads the app menu's title, Hide / Quit items and the crash report's name from here (it was "Avalonia Application").
        Name=ProductBrand.DisplayName;
        LocalText.Initialize();RequestedThemeVariant=ThemeVariant.Light;
        // Dark mode is read with the language, before the first window, and follows every stored change at once (no restart).
        ThemePalette.FollowNewWindows();
        if(primaryLaunch is not null&&AppPreferences.Current.DarkMode)ThemePalette.Apply(true);
        AppPreferences.Changed+=()=>Dispatcher.UIThread.Post(()=>ThemePalette.Apply(AppPreferences.Current.DarkMode));
        KernelLanguage.Set(LocalText.Current.Language);LocalText.Current.Changed+=()=>KernelLanguage.Set(LocalText.Current.Language);
        Styles.Add(new SimpleTheme());Styles.Add(ShellStyles.Create());
        Resources["ThemeAccentColor"] = ThemePalette.Color("#FF6B1C");   // = ShellStyles.Accent
        Resources["ThemeAccentBrush"] = ShellStyles.Accent;
        Resources["ThemeAccentBrush2"] = ShellStyles.Accent;
        Resources["ThemeAccentBrush3"] = ShellStyles.AccentSoft;
        Resources["ThemeAccentBrush4"] = ShellStyles.AccentSoft;
        Styles.Add(DialogIcon.Style());
        NoActivateHook.Install(this,Environment.GetEnvironmentVariable(DesktopUiHost.NoActivateVariable));
        Vela.Application.Upload.RealPrinterAccess.LogOnce();
        NoActivateHook.InstallGated(Environment.GetEnvironmentVariable(NoActivateHook.StartBehindVariable));
    }
    public override void OnFrameworkInitializationCompleted()
    {
        if(ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop&&primaryLaunch is not null)
        {
            desktop.ShutdownMode=ShutdownMode.OnExplicitShutdown;
            host=new DesktopUiHost(primaryLaunch.Runtime!);
            if(PlatformUi.Mac)MacAppMenu.Install(this,host);
            // Plugins load in the background; the home page shows the old sources first.
            Vela.Desktop.Plugins.PluginHost.Current??=new Vela.Desktop.Plugins.PluginHost(AppContext.BaseDirectory,DataRoot.Root,Program.NoPlugins);
            _=Vela.Desktop.Plugins.PluginHost.Current.StartAsync();
            ownedLifetime=new DesktopAppLifetime(CleanupOwnedAsync,code=>{allowShutdown=true;desktop.Shutdown(code);});
            desktop.ShutdownRequested+=(_,e)=>
            {
                if(allowShutdown)return;
                e.Cancel=true;_=RequestUserShutdownAsync();
            };
            host.LastWindowClosed+=()=>{shutdownRequested=true;_=ownedLifetime.RequestShutdownAsync(startupExitCode);};
            Vela.Desktop.Cli.CliIdleExit.Start(this);   // VELA_TEST_IDLE_EXIT_MINUTES: a forgotten slicer-cli instance quits
            // The dispatcher must be running before worker completion and presentation callbacks return to it.
            Dispatcher.UIThread.Post(()=>startup=StartPrimaryAsync(desktop));
        }
        base.OnFrameworkInitializationCompleted();
    }
    private async Task StartPrimaryAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        KernelResult result;
        // Orca's splash at once while the first session starts its Worker. Closing it quits; the normal shutdown
        // releases the Worker.
        var splash=new StartupSplashWindow();
        splash.ClosedByUser+=()=>{shutdownRequested=true;_=ownedLifetime!.RequestShutdownAsync(0);};
        try{result=await StartupSplashWindow.RunAsync(splash,()=>host!.StartAsync(primaryLaunch!.Input));}
        catch(Exception ex){result=new(ErrorCode.InternalError,ex.Message);}
        if(shutdownRequested)return;
        if(result.IsSuccess)
        {
            desktop.MainWindow=host!.HostWindow;
            // D-PKG-003: the window is up; a version started after an update tells the updater's watch that it works.
            _=Task.Run(()=>{try{Vela.Desktop.Updates.AppUpdateService.Current.ConfirmStarted();}catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){System.Diagnostics.Trace.WriteLine("update confirmation: "+ex.Message);}});
            cli=Vela.Desktop.Cli.CliHost.StartIfEnabled(host);   // on unless turned off
            var shown=host;
            stallMonitor=new(probe=>Dispatcher.UIThread.Post(probe),shown.DescribeForDiagnostics);
            if(host.ActiveWorkspace is { } primaryWindow)
                startupGuide=ShowStartupGuideAsync(primaryWindow);
            startupGuide=OfferWebView2Async(startupGuide);
            // D-PKG-003: after the guide and the WebView2 offer, the update's start-up part (outcome notice, daily check).
            Vela.Desktop.Updates.UpdateCoordinator.Attach(host);
            startupGuide=CheckForUpdatesAsync(startupGuide);
            return;
        }
        startupExitCode=1;
        try{await host!.DisposeAsync();}
        catch(Exception ex){System.Diagnostics.Trace.WriteLine(ErrorCode.InternalError+": failed startup cleanup: "+ex);}
        if(shutdownRequested)return;
        // A failed startup has already released its lease and workers; keep only a localized diagnostic window.
        var error=new Window
        {
            Title=ProductBrand.DisplayName,Width=520,Height=220,CanResize=false,
            WindowStartupLocation=WindowStartupLocation.CenterScreen,FontFamily=ShellStyles.SourceFont,
            Content=new TextBox {Text=LocalText.Get("Error")+": "+result.ErrorCode+" "+result.Message,
                IsReadOnly=true,TextWrapping=TextWrapping.Wrap,Margin=new Thickness(16),
                HorizontalAlignment=HorizontalAlignment.Stretch,VerticalAlignment=VerticalAlignment.Stretch}
        };
        error.Closed+=(_,_)=>{shutdownRequested=true;_=ownedLifetime!.RequestShutdownAsync(1);};
        desktop.MainWindow=error;error.Show();
    }
    /// <summary>After the start-up guide: the offer to install a missing WebView2 Runtime (D-PKG-002).</summary>
    private async Task OfferWebView2Async(Task? guide)
    {
        if(guide is not null)await guide;
        if(shutdownRequested||host?.HostWindow is not { } window||!window.IsVisible)return;
        try{await Vela.Desktop.Web.WebView2Prompt.OfferAtStartupAsync(window);}
        catch(Exception ex) when (ex is InvalidOperationException)
        {System.Diagnostics.Trace.WriteLine(ErrorCode.InternalError+": WebView2 offer: "+ex.Message);}
    }
    private async Task CheckForUpdatesAsync(Task? before)
    {
        if(before is not null)await before;
        if(shutdownRequested||host?.HostWindow is not { IsVisible:true })return;
        try{await Vela.Desktop.Updates.UpdateCoordinator.StartupAsync();}
        catch(Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {System.Diagnostics.Trace.WriteLine(ErrorCode.InternalError+": update check: "+ex.Message);}
    }
    private async Task ShowStartupGuideAsync(MainWindow owner)
    {
        FirstRunGuideWindow? window=null;
        try
        {
            // A startup project/model is opened first; it may bring its own presets.
            if(owner.InputOperation is { } input)
                try{await input;}catch(Exception ex){System.Diagnostics.Trace.WriteLine(ErrorCode.InternalError+": startup input: "+ex.Message);}
            if(shutdownRequested||owner.IsSessionClosing)return;
            var printer=await owner.SelectRecommendedPrinterAsync();
            if(shutdownRequested||owner.IsSessionClosing)return;
            if(!printer.IsSuccess)owner.ReportPresentationError(printer);
            // The first-run wizard cannot install presets in this product (no native installation transaction):
            // it is not offered at all instead of failing on every start. Printers are chosen in the sidebar.
            if(!FirstRunGuideCoordinator.InstallationSupported)
            {
                System.Diagnostics.Trace.WriteLine(ErrorCode.Unsupported+": first-run guide skipped (no verified native preset installation; guide metadata export not built).");
                return;
            }
            var prepared=await owner.PrepareLaunchGuideWindowAsync(FirstRunGuideEntry.Startup);
            window=prepared.Value;
            if(shutdownRequested||owner.IsSessionClosing)return;
            if(!prepared.IsSuccess){owner.ReportPresentationError(new(prepared.ErrorCode,prepared.Message));return;}
            if(window is not null){DialogChrome.Apply(window);await window.ShowDialog(owner.DialogOwner);}
        }
        catch(Exception ex)
        {
            if(!shutdownRequested&&!owner.IsSessionClosing)
                owner.ReportPresentationError(new(ErrorCode.InternalError,ex.Message));
        }
        finally{window?.Dispose();}
    }
    /// <summary>"Restart now": closes the app as the user would (unsaved work asked first) and starts it again. Cancelled when the
    /// user kept it open; another refusal is shown on the main window's message bar and returned.</summary>
    internal async Task<KernelResult> RequestRestartAsync()
    {
        Vela.Desktop.Plugins.PluginHost.RestartRequested=true;
        var result=await RequestUserShutdownAsync();
        if(!shutdownRequested)Vela.Desktop.Plugins.PluginHost.RestartRequested=false;
        if(!result.IsSuccess&&result.ErrorCode!=ErrorCode.Cancelled)host?.ReportRestartRefused(result);
        return result;
    }
    /// <summary>"Restart and update" (D-PKG-003): closes the app as the user would (unsaved work asked first); Program.Main then starts the
    /// updater (<see cref="Vela.Desktop.Updates.AppUpdateService.PendingApply"/>). Cancelled when the user kept it open; another refusal is
    /// shown on the main window's message bar and returned.</summary>
    internal async Task<KernelResult> RequestUpdateRestartAsync()
    {
        var result=await RequestUserShutdownAsync();
        if(!result.IsSuccess&&result.ErrorCode!=ErrorCode.Cancelled)host?.ReportRestartRefused(result);
        return result;
    }
    /// <summary>app.quit: runs the refusable part of the close and returns its result; only the final shutdown runs after the command
    /// has answered, so the shutdown (which waits for the reply) never waits for itself.</summary>
    internal async Task<KernelResult> RequestQuitFromCommandAsync()
    {
        if(shutdownRequested)return new(ErrorCode.Success);
        if(host?.HostWindow is not null)
        {
            var result=await host.RequestCloseAsync();
            if(!result.IsSuccess)return result;
        }
        shutdownRequested=true;
        if(ownedLifetime is { } lifetime)
            Dispatcher.UIThread.Post(()=>_=lifetime.RequestShutdownAsync(startupExitCode),DispatcherPriority.Background);
        return new(ErrorCode.Success);
    }
    private async Task<KernelResult> RequestUserShutdownAsync()
    {
        if(shutdownRequested)return new(ErrorCode.Success);
        if(host?.HostWindow is not null)
        {
            var result=await host.RequestCloseAsync();
            if(!result.IsSuccess)return result;
        }
        shutdownRequested=true;
        if(ownedLifetime is not null)await ownedLifetime.RequestShutdownAsync(startupExitCode);
        return new(ErrorCode.Success);
    }
    private async Task CleanupOwnedAsync()
    {
        Exception? failure=null;
        Vela.Desktop.Updates.UpdateCoordinator.CancelStartupCheck();
        stallMonitor?.Dispose();
        try{if(cli is not null)await cli.DisposeAsync();}
        catch(Exception ex){failure=ex;}
        try
        {
            if(host is not null)await host.DisposeAsync();
            else if(primaryLaunch?.Runtime is { } runtime)await runtime.DisposeAsync();
        }
        catch(Exception ex){failure=failure is null?ex:new AggregateException(failure,ex);}
        // Plugins end the processes and threads they started (their on_unload); bounded, never holds up the exit.
        try{if(Vela.Desktop.Plugins.PluginHost.Current is { } plugins)await plugins.StopAtExitAsync();}
        catch(Exception ex){failure=failure is null?ex:new AggregateException(failure,ex);}
        try { await DesktopDeviceRuntime.Shared.DisposeAsync(); }
        catch(Exception ex) { failure = failure is null ? ex : new AggregateException(failure, ex); }
        if(startup is not null)await startup;
        if(startupGuide is not null)await startupGuide;
        if(failure is not null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
    internal Task CleanupAfterFrameworkFailureAsync()
    {
        shutdownRequested=true;return CleanupOwnedAsync();
    }
}
