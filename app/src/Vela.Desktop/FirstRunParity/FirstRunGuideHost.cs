using System.Text.Json;
using Avalonia.Threading;
using Vela.Contracts;
using Vela.Localization;

namespace Vela.Desktop.FirstRunParity;

/// <summary>Read-only native guide metadata; it does not install presets or certify completion.</summary>
public delegate Task<KernelResult<JsonElement>> FirstRunMetadataProvider(CancellationToken cancellationToken);

/// <summary>UI-thread facade. The caller owns window creation/showing and calls Dispose on Closing.</summary>
public sealed class FirstRunGuideHost : IDisposable
{
    private readonly PreferencesTransactionStore preferences;
    private readonly FirstRunResourceCatalog resources;
    private readonly FirstRunGuideEntry entry;
    private readonly FirstRunMetadataProvider? provider;
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationToken lifetimeToken;
    private int opening;
    private bool disposed;
    public FirstRunGuideCoordinator Coordinator { get; }
    public FirstRunGuideView? View { get; private set; }

    public FirstRunGuideHost(PreferencesTransactionStore preferences, FirstRunResourceCatalog resources,
        string language, FirstRunGuideEntry entry = FirstRunGuideEntry.Startup,
        FirstRunMetadataProvider? provider = null)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        ArgumentNullException.ThrowIfNull(resources);
        this.preferences = preferences; this.resources = resources; this.entry = entry; this.provider = provider;
        Coordinator = new(preferences, resources, language, entry);
        lifetimeToken = lifetime.Token;
    }

    public async Task<KernelResult> InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (!Dispatcher.UIThread.CheckAccess()) return new(ErrorCode.InvalidArgument, "Guide host requires the UI dispatcher.");
        if (disposed) return new(ErrorCode.Cancelled);
        if (Coordinator.State != FirstRunGuideState.Uninitialized || Interlocked.CompareExchange(ref opening, 1, 0) != 0)
            return new(ErrorCode.Busy);
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetimeToken);
            // Same preferences authority as language saving; no additional configuration or writer.
            var read = await preferences.ReadAsync(linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            if (!read.IsSuccess || read.Value is null) return new(read.ErrorCode, read.Message);
            var document = read.Value.Document;
            if (entry == FirstRunGuideEntry.Startup && document.TryGetProperty("firstguide", out var guide)
                && guide.TryGetProperty("finish", out var finish) && finish.GetString() == "1")
                return await Coordinator.InitializeAsync(default, linked.Token);
            if (provider is null) return new(ErrorCode.Unsupported, "Native guide metadata provider is unavailable.");
            var metadata = await provider(linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            if (!metadata.IsSuccess) return new(metadata.ErrorCode, metadata.Message);
            var initialized = await Coordinator.InitializeAsync(metadata.Value, linked.Token);
            linked.Token.ThrowIfCancellationRequested();
            if (!initialized.IsSuccess || Coordinator.State != FirstRunGuideState.Active) return initialized;
            if (!Dispatcher.UIThread.CheckAccess()) return new(ErrorCode.InvalidArgument, "Guide initialization must resume on the UI dispatcher.");
            // Initialize publishes the prepared Draft. Binding before that would retain the obsolete Draft.
            View = new(Coordinator.Draft, resources, Coordinator.Language);
            Coordinator.LanguageChanged += View.SetLanguage;
            return initialized;
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled); }
        catch (Exception ex) { return new(ErrorCode.InternalError, ex.Message); }
        finally { Volatile.Write(ref opening, 0); }
    }

    public KernelResult SetLanguage(string language) => Coordinator.SetLanguage(language);

    public void Dispose()
    {
        // Window Closing and explicit disposal are UI-dispatcher operations.
        Dispatcher.UIThread.VerifyAccess();
        if (disposed) return;
        disposed = true;
        lifetime.Cancel();
        if (View is { } view) { Coordinator.LanguageChanged -= view.SetLanguage; view.Dispose(); View = null; }
        Coordinator.Dispose(); lifetime.Dispose();
    }
}
