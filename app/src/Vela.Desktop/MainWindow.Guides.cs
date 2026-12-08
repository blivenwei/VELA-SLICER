using Avalonia.Controls;
using Vela.Application;
using Vela.Contracts;
using Vela.Desktop.FirstRunParity;
using Vela.Localization;
using System.Text.Json;

namespace Vela.Desktop;

public sealed partial class MainWindow
{
    private FirstRunGuideWindow? preparedGuideWindow;
    private bool preparingGuide;
    private FirstRunResourceCatalog? launchGuideCatalog;
    private MenuItem? setupGuideMenu;
    private KernelResult guideCatalogStatus = new(ErrorCode.Unsupported, "Guide resources have not been bound to the accepted Worker launch.");
    internal KernelResult GuideCatalogStatus => guideCatalogStatus;

    internal KernelResult InitializeGuideCatalogFromLaunchPath(string? acceptedResourcesPath)
    {
        if (closing) return new(ErrorCode.Cancelled);
        if (preparingGuide || preparedGuideWindow is not null) return new(ErrorCode.Busy);
        if (string.IsNullOrWhiteSpace(acceptedResourcesPath) || !Path.IsPathFullyQualified(acceptedResourcesPath))
            return PublishGuideCatalogFailure(new(ErrorCode.InvalidArgument, "Guide resources require the actual absolute Worker launch path."));
        string path;
        try { path = Path.GetFullPath(acceptedResourcesPath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        { return PublishGuideCatalogFailure(new(ErrorCode.InvalidArgument, ex.Message)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return PublishGuideCatalogFailure(new(ErrorCode.IoError, ex.Message)); }
        try
        {
            if (launchGuideCatalog is not null)
                return string.Equals(path, launchGuideCatalog.ResourceRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                    ? guideCatalogStatus : new(ErrorCode.InvalidArgument, "A guide catalog is already bound to another Worker launch.");
            launchGuideCatalog = new FirstRunResourceCatalog(path);
            guideCatalogStatus = new(ErrorCode.Success);
            if (setupGuideMenu is not null) setupGuideMenu.IsEnabled = true;
            return guideCatalogStatus;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return PublishGuideCatalogFailure(new(ErrorCode.IoError, ex.Message)); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or ArgumentException)
        { return PublishGuideCatalogFailure(new(ErrorCode.ConfigurationInvalid, ex.Message)); }
        catch (NotSupportedException ex)
        { return PublishGuideCatalogFailure(new(ErrorCode.ConfigurationInvalid, ex.Message)); }
    }
    private KernelResult PublishGuideCatalogFailure(KernelResult error)
    {
        // Failed rebinding must not replace the accepted live catalog or disable its existing menu.
        if (launchGuideCatalog is not null) return error;
        guideCatalogStatus = error;
        if (setupGuideMenu is not null) setupGuideMenu.IsEnabled = false;
        return error;
    }
    internal Task<KernelResult<FirstRunGuideWindow>> PrepareLaunchGuideWindowAsync(FirstRunGuideEntry entry,
        CancellationToken cancellationToken = default) => launchGuideCatalog is { } catalog
        ? PrepareGuideWindowAsync(entry, catalog, cancellationToken: cancellationToken)
        : Task.FromResult(new KernelResult<FirstRunGuideWindow>(guideCatalogStatus.ErrorCode, null, guideCatalogStatus.Message));

    internal MenuItem CreateSetupGuideMenuItem()
    {
        if (setupGuideMenu is not null) return setupGuideMenu;
        setupGuideMenu = localized.Bind(new MenuItem { Name = "SetupWizardMenu", IsEnabled = launchGuideCatalog is not null,
            IsVisible = FirstRunGuideCoordinator.InstallationSupported }, "Setup Wizard", LocalizedTarget.Header);
        setupGuideMenu.Click += async (_, _) =>
        {
            if (closing || busy) return;
            var prepared = await PrepareLaunchGuideWindowAsync(FirstRunGuideEntry.SetupMenu);
            if (!prepared.IsSuccess) { if (!closing) await ShowError(prepared.ErrorCode, prepared.Message); return; }
            if (prepared.Value is { } window)
                try { if (!closing) await ShowWorkspaceDialogAsync(window); }
                finally { window.Dispose(); }
        };
        return setupGuideMenu;
    }

    internal async Task<KernelResult<FirstRunGuideWindow>> PrepareGuideWindowAsync(FirstRunGuideEntry entry,
        FirstRunResourceCatalog resources, string vendor = "Snapmaker", CancellationToken cancellationToken = default)
    {
        if (resources is null || !Enum.IsDefined(entry)) return new(ErrorCode.InvalidArgument, null);
        if (closing || cancellationToken.IsCancellationRequested) return new(ErrorCode.Cancelled, null);
        if (busy || preparingGuide || preparedGuideWindow is not null) return new(ErrorCode.Busy, null);
        preparingGuide = true;
        var host = new FirstRunGuideHost(new PreferencesTransactionStore(Path.Combine(DataRoot.Root, "preferences.json")),
            resources, LocalText.Current.Language, entry, ct => editor.GetGuideProfileAsync(vendor, ct));
        void StopGuide(object? sender, WindowClosingEventArgs args)
        { var window = preparedGuideWindow; host.Dispose(); window?.Dispose(); if (window?.IsVisible == true) window.Close(); }
        Closing += StopGuide;
        bool transferred = false;
        try
        {
            var initialized = await host.InitializeAsync(cancellationToken);
            if (!initialized.IsSuccess) return new(initialized.ErrorCode, null, initialized.Message);
            if (closing || cancellationToken.IsCancellationRequested) return new(ErrorCode.Cancelled, null);
            if (host.Coordinator.State == FirstRunGuideState.Inactive) return new(ErrorCode.Success, null);
            var window = new FirstRunGuideWindow(host, LocalText.Current);
            preparedGuideWindow = window;
            window.GuideDisposed += () => { Closing -= StopGuide; if (ReferenceEquals(preparedGuideWindow, window)) preparedGuideWindow = null; };
            transferred = true;
            return new(ErrorCode.Success, window);
        }
        finally
        {
            preparingGuide = false;
            if (!transferred) { Closing -= StopGuide; host.Dispose(); }
        }
    }
}
