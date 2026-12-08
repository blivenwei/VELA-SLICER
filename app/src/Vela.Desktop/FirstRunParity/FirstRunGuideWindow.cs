using Avalonia.Controls;
using Avalonia.Input;
using Vela.Localization;

namespace Vela.Desktop.FirstRunParity;

public sealed class FirstRunGuideWindow : Window, IDisposable
{
    private readonly FirstRunDraft draft;
    private readonly FirstRunGuideHost? host;
    private readonly LanguageSession? languages;
    private bool disposed;
    public FirstRunGuideView Guide { get; }
    internal event Action? GuideDisposed;

    public FirstRunGuideWindow(FirstRunDraft draft, FirstRunResourceCatalog resources, string language, string? title = null)
        : this(draft, new FirstRunGuideView(draft, resources, language), title ?? (draft.Mode == FirstRunMode.Setup ? "Setup Wizard" : "")) { }

    public FirstRunGuideWindow(FirstRunGuideHost host, LanguageSession? languages = null, string? title = null)
        : this(RequireActiveHost(host).Coordinator.Draft, host.View!, title ?? (languages?.Get("Setup Wizard") ?? "Setup Wizard"))
    {
        this.host = host; this.languages = languages;
        if (languages is not null) languages.Changed += OnLanguageChanged;
        OnLanguageChanged();
    }

    private static FirstRunGuideHost RequireActiveHost(FirstRunGuideHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        if (host.Coordinator.State != FirstRunGuideState.Active || host.View is null)
            throw new ArgumentException("An initialized active Host with a View is required.", nameof(host));
        return host;
    }
    private FirstRunGuideWindow(FirstRunDraft draft, FirstRunGuideView view, string title)
    {
        this.draft = draft; Guide = view;
        Classes.Add(ShellStyles.OwnLook);   // the guide's own pages, not a dialog
        Title = title; Width = 820; Height = 660; CanResize = false; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = Guide; draft.Changed += OnDraftChanged;
        KeyDown += OnGuideKeyDown; Closing += OnGuideClosing; Closed += OnGuideClosed;
    }
    private void OnLanguageChanged()
    {
        if (disposed || languages is null || host is null) return;
        host.SetLanguage(languages.Language); Title = languages.Get("Setup Wizard");
    }
    private void OnDraftChanged() { if (!disposed && draft.Cancelled && IsVisible) Close(); }
    private void OnGuideKeyDown(object? sender, KeyEventArgs e)
    { if (!disposed && e.Key == Key.Escape) { e.Handled = true; draft.HandleGuideEscape(); } }
    private void OnGuideClosing(object? sender, WindowClosingEventArgs e) => Dispose();
    private void OnGuideClosed(object? sender, EventArgs e) => Dispose();
    public void Dispose()
    {
        if (disposed) return; disposed = true;
        if (languages is not null) languages.Changed -= OnLanguageChanged;
        draft.Changed -= OnDraftChanged; KeyDown -= OnGuideKeyDown; Closing -= OnGuideClosing; Closed -= OnGuideClosed;
        Content = null;
        if (host is not null) host.Dispose(); else Guide.Dispose();
        GuideDisposed?.Invoke(); GuideDisposed = null;
    }
}
