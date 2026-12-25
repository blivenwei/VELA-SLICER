using Avalonia;
using Avalonia.Threading;
using Vela.Application;
using Vela.Contracts;
using Vela.Desktop.Startup;
namespace Vela.Desktop;
internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if(args is [Updates.UpdateStartup.ProbeArgument])return Updates.UpdateStartup.Probe(); // the updater's check of a freshly applied version
        LegacyEnvironment.Apply(); // old ORCA_* names still count
        DeploymentPaths.ApplyPortableDefaults(); // portable layout: the engine in slicecore\ beside this program, no start script
        if(args.Length is 2 or 3&&args[0]==SelfCheck.Argument&&(args.Length==2||args[2]==SelfCheck.SliceSmokeArgument))
        {
            try{return SelfCheck.Run(args[1],sliceSmoke:args.Length==3);}
            finally{AppTemp.ReleaseRun();} // its scratch folders go with its run
        }
        UiHostLaunchOutcome? launch=null;
        var restart=false;
        // --no-plugins, --datadir <dir> and --restart-after <pid> are taken before NormalizeArguments.
        var parsed=Vela.Application.Startup.StartupArguments.Parse(args,Environment.CurrentDirectory);
        if(!parsed.IsSuccess)return StartupDialogs.Fail(parsed.ErrorCode,parsed.Message,StartupText.Format(StartupDialogs.ArgumentsText,(int)parsed.ErrorCode));
        var startup=parsed.Value!;
        // --no-plugins starts without the plugin runtime (safe mode); it is not a startup file.
        NoPlugins=startup.NoPlugins;
        // Restart: the new run waits until the old one has ended (and released the single-instance lease).
        if(startup.RestartAfter is { } previous&&int.TryParse(previous,System.Globalization.NumberStyles.None,System.Globalization.CultureInfo.InvariantCulture,out var pid))
            try{using var old=System.Diagnostics.Process.GetProcessById(pid);old.WaitForExit(30000);}
            catch(Exception ex) when(ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception){}
        try
        {
            // Data root, write check, then the remaining arguments, the lease and (inside the factory) the migration.
            if(!DataRootStartup.Prepare(startup.DataDirectory))return 1;
            // D-PKG-003: an interrupted update is undone by the updater (this run ends); a version applied while the app was closed is watched.
            if(Updates.UpdateStartup.AtProcessStart())return 0;
            var input=UiHostLauncher.NormalizeArguments(startup.Remaining,Environment.CurrentDirectory);
            if(!input.IsSuccess)return StartupDialogs.Fail(input.ErrorCode,input.Message,StartupText.Format(StartupDialogs.ArgumentsText,(int)input.ErrorCode));
            var stateDirectory=DataRoot.Root;
            var elected=UiHostLauncher.StartOrForwardAsync(stateDirectory,AppTemp.Name,
                ()=>
                {
                    DataRootStartup.MigrateIfNeeded();
                    return new KernelResult<WorkerLaunchOptions>(ErrorCode.Success,DeploymentPaths.Resolve() with {NozzleRulesSource=StoredNozzleRules(stateDirectory),
                        AutoGenerateGradientsSource=new Vela.Localization.AutoGradientPreferenceStore(Path.Combine(stateDirectory,"preferences.json")).Load,
                        DecalSelfCheckSource=()=>DebugSettings.Enabled});
                },
                input.Value!).GetAwaiter().GetResult();
            if(!elected.IsSuccess)
                return StartupDialogs.Fail(elected.ErrorCode,elected.Message,elected.ErrorCode switch
                {
                    // The elected host has not opened its pipe yet (it may be migrating old data).
                    ErrorCode.WorkerExited=>StartupText.Get(StartupDialogs.StartingText),
                    ErrorCode.ProtocolMismatch=>StartupText.Get(StartupDialogs.OtherVersionText),
                    _=>null,
                });
            launch=elected.Value!;
            if(!launch.IsPrimary)return 0;
            Updates.UpdateStartup.AfterElection(); // D-PKG-003: watch the first start of a version applied while the app was closed
            if(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VELA_PREVIEW_WEBGPU")))
                Environment.SetEnvironmentVariable("VELA_PREVIEW_WEBGPU","1");
            Vela.Application.Diagnostics.AppLog.Initialize(Path.Combine(stateDirectory,Vela.Application.Diagnostics.AppLog.DirectoryName));
            if(DataRootStartup.PendingLog is { } migrated)Vela.Application.Diagnostics.AppLog.Info("startup",migrated);
            Vela.Application.Diagnostics.AppLog.Info("startup","data root "+DataRoot.Root+" ("+DataRoot.Source+"), temp run "+AppTemp.Run);
            DataRootStartup.StartTemporaryCleanup();
            DataRootStartup.RegisterProtocol();
            var code=ConfigureApp(()=>new App(launch))
                .StartWithClassicDesktopLifetime([],Avalonia.Controls.ShutdownMode.OnExplicitShutdown);
            restart=Vela.Desktop.Plugins.PluginHost.RestartRequested&&Updates.AppUpdateService.PendingApply is null;
            return code;
        }
        catch(Exception ex){return StartupDialogs.Fail(ErrorCode.InternalError,ex.Message);}
        finally
        {
            try
            {
                if(launch?.Runtime is { } runtime)
                {
                    try
                    {
                        var cleanup=App.Current is App app?app.CleanupAfterFrameworkFailureAsync():runtime.DisposeAsync().AsTask();
                        if(!cleanup.IsCompleted)
                        {
                            using var stop=new CancellationTokenSource();
                            _=cleanup.ContinueWith(_=>Dispatcher.UIThread.Post(stop.Cancel),TaskScheduler.Default);
                            Dispatcher.UIThread.MainLoop(stop.Token);
                        }
                        cleanup.GetAwaiter().GetResult();
                    }
                    catch(Exception ex){System.Diagnostics.Trace.WriteLine(ErrorCode.InternalError+": final owned cleanup: "+ex);}
                    // The primary's run directory and lock go on a normal exit (live Worker folders stay).
                    AppTemp.ReleaseRun();
                }
                // "Restart and update" / "Update when I close" (D-PKG-003): the updater applies the downloaded version after this process has ended.
                if(launch?.IsPrimary==true&&Updates.AppUpdateService.PendingApply is { } pending)Updates.UpdateStartup.HandOver(pending);
                if(restart&&Environment.ProcessPath is { } exe)
                {
                    try
                    {
                        var start=new System.Diagnostics.ProcessStartInfo(exe){UseShellExecute=false};
                        start.ArgumentList.Add(RestartArgument);start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
                        if(NoPlugins)start.ArgumentList.Add(Vela.Desktop.Plugins.PluginHost.NoPluginsArgument);
                        // A root given by --datadir is given again; otherwise the same rule finds the same root.
                        if(DataRoot.Source==Vela.Application.DataRootSource.CommandLine){start.ArgumentList.Add(Vela.Application.Startup.StartupArguments.DataDirArgument);start.ArgumentList.Add(DataRoot.Root);}
                        System.Diagnostics.Process.Start(start)?.Dispose();
                    }
                    catch(Exception ex) when(ex is System.ComponentModel.Win32Exception or InvalidOperationException){System.Diagnostics.Trace.WriteLine("restart failed: "+ex.Message);}
                }
            }
            // Last, whatever the steps above did: this thread's hooks go before the process ends (NoActivateHook.Unblock says why).
            // The clean-up above still pumps messages, so they stay until here. Only the primary created the App that installs them.
            finally{if(launch?.IsPrimary==true)NoActivateHook.Unblock();}
        }
    }
    internal const string RestartArgument=Vela.Application.Startup.StartupArguments.RestartArgument;
    internal static bool NoPlugins { get; private set; }
    private static Func<NozzleRules> StoredNozzleRules(string stateDirectory)
    {
        var store=new Vela.Localization.NozzleRulePreferenceStore(Path.Combine(stateDirectory,"preferences.json"));
        return ()=>{var (process,filament)=store.Load();return new(process,filament);};
    }
    /// <summary>Avalonia's design-time entry, found by this name.</summary>
    public static AppBuilder BuildAvaloniaApp()=>ConfigureApp(()=>new App());
    /// <summary>The only place that builds the app: platform, the app font's fallbacks (<see cref="SymbolFontFallback"/>), trace log.
    /// The real start in <see cref="Main"/> and the design-time entry both go through it. Until 2026-12-23 the real start had a chain
    /// of its own without the fallbacks, so what the tests and the design-time entry configured never reached the running app
    /// (StartupFontFallbackTests).</summary>
    internal static AppBuilder ConfigureApp(Func<App> app)=>AppBuilder.Configure(app).UsePlatformDetect().WithSymbolFontFallback().LogToTrace();
}
