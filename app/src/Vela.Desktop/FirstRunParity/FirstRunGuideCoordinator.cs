using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Contracts;
using Vela.Localization;

namespace Vela.Desktop.FirstRunParity;

public enum FirstRunGuideEntry { Startup, SetupMenu }
public enum FirstRunGuideState { Uninitialized, Initializing, Inactive, Active, Closed }
public sealed record FirstRunGuideLayout(double WidthDip, double HeightDip, string HeadingKey, IReadOnlyList<string> ControlNames);

/// <summary>UI-dispatcher state coordination. Reads the sole preferences authority and never writes completion.</summary>
public sealed class FirstRunGuideCoordinator : IDisposable
{
    private readonly PreferencesTransactionStore preferences;
    private readonly FirstRunResourceCatalog resources;
    private readonly FirstRunGuideEntry entry;
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationToken lifetimeToken;
    private int state;
    public FirstRunDraft Draft { get; private set; } = new();
    public PreferencesSnapshot? PreferencesBaseline { get; private set; }
    public FirstRunGuideState State => (FirstRunGuideState)Volatile.Read(ref state);
    public string Language { get; private set; }
    public string WebLanguage => FirstRunGuideLanguage.Resolve(Language, resources.Languages);
    public bool CanJoinProgram => false;
    /// <summary>False until a verified native preset installation transaction exists: the wizard cannot finish, so the
    /// product neither starts it nor offers the Setup Wizard menu.</summary>
    public static bool InstallationSupported => false;
    public bool CanFinish => InstallationSupported;
    public event Action<string>? LanguageChanged;
    public static IReadOnlyList<FirstRunPage> PageSequence { get; } = Array.AsReadOnly(new[]
        { FirstRunPage.Welcome, FirstRunPage.Region, FirstRunPage.Experience, FirstRunPage.Printers, FirstRunPage.Filaments });
    public static IReadOnlyDictionary<FirstRunPage, FirstRunGuideLayout> Layouts { get; } =
        new ReadOnlyDictionary<FirstRunPage, FirstRunGuideLayout>(new Dictionary<FirstRunPage, FirstRunGuideLayout>
        {
            [FirstRunPage.Welcome] = new(820, 660, "t1", Array.AsReadOnly(new[] { "SlicerIcon", "Title", "STip", "StartBtn" })),
            [FirstRunPage.Region] = new(820, 660, "t47", Array.AsReadOnly(new[] { "Title", "EarthIcon", "RegionList", "AcceptBtn" })),
            [FirstRunPage.Experience] = new(820, 660, "t6", Array.AsReadOnly(new[] { "Title", "PolicyTxt", "agreeCheckbox", "PreBtn", "SkipBtn", "AcceptBtn" })),
            [FirstRunPage.Printers] = new(820, 660, "t10", Array.AsReadOnly(new[] { "Title", "PreBtn", "AcceptBtn" })),
            [FirstRunPage.Filaments] = new(820, 660, "t14", Array.AsReadOnly(new[] { "Title", "MaterialBrowser", "MaterialCount", "PreBtn", "AcceptBtn" }))
        });
    public FirstRunGuideCoordinator(PreferencesTransactionStore preferences, FirstRunResourceCatalog resources,
        string language, FirstRunGuideEntry entry = FirstRunGuideEntry.Startup)
    {
        ArgumentNullException.ThrowIfNull(preferences); ArgumentNullException.ThrowIfNull(resources);
        if (string.IsNullOrWhiteSpace(language) || !Enum.IsDefined(entry)) throw new ArgumentException("Invalid guide initialization.");
        this.preferences = preferences; this.resources = resources; this.entry = entry; Language = language; lifetimeToken = lifetime.Token;
    }
    // Construct/bind the View only after this succeeds; initialization publishes a new prepared Draft once.
    public async Task<KernelResult> InitializeAsync(JsonElement authoritativeMetadata, CancellationToken ct = default)
    {
        if (State == FirstRunGuideState.Closed) return new(ErrorCode.Cancelled);
        if (Interlocked.CompareExchange(ref state, (int)FirstRunGuideState.Initializing, (int)FirstRunGuideState.Uninitialized)
            != (int)FirstRunGuideState.Uninitialized) return new(ErrorCode.Busy);
        bool succeeded = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetimeToken);
            var read = await preferences.ReadAsync(linked.Token);
            if (!read.IsSuccess || read.Value is null) return new(read.ErrorCode, read.Message);
            linked.Token.ThrowIfCancellationRequested();
            var settings = read.Value.Document;
            bool finished = settings.TryGetProperty("firstguide", out var guide) && guide.TryGetProperty("finish", out var marker) && marker.GetString() == "1";
            if (entry == FirstRunGuideEntry.Startup && finished)
            {
                PreferencesBaseline = read.Value;
                if (Interlocked.CompareExchange(ref state, (int)FirstRunGuideState.Inactive, (int)FirstRunGuideState.Initializing)
                    != (int)FirstRunGuideState.Initializing) return new(ErrorCode.Cancelled);
                succeeded = true;
                return new(ErrorCode.Success);
            }
            if (authoritativeMetadata.ValueKind != JsonValueKind.Object || authoritativeMetadata.GetRawText().Length > 4 * 1024 * 1024)
                return new(ErrorCode.InvalidArgument, "Guide metadata is not a supported profile object.");
            var profile = JsonNode.Parse(authoritativeMetadata.GetRawText())!.AsObject();
            if (settings.TryGetProperty("app", out var app) && app.TryGetProperty("region", out var region))
            {
                if (region.ValueKind != JsonValueKind.String || !FirstRunDraft.Regions.Contains(region.GetString()!, StringComparer.Ordinal))
                    return new(ErrorCode.ConfigurationInvalid, "Stored guide region is invalid.");
                profile["region"] = region.GetString();
            }
            var prepared = new FirstRunDraft();
            var loaded = prepared.LoadProfile(JsonSerializer.SerializeToElement(profile));
            if (!loaded.IsSuccess) return loaded;
            linked.Token.ThrowIfCancellationRequested();
            Draft = prepared; PreferencesBaseline = read.Value;
            if (Interlocked.CompareExchange(ref state, (int)FirstRunGuideState.Active, (int)FirstRunGuideState.Initializing)
                != (int)FirstRunGuideState.Initializing) return new(ErrorCode.Cancelled);
            succeeded = true; return new(ErrorCode.Success);
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        { return new(ErrorCode.ConfigurationInvalid, ex.Message); }
        finally
        {
            if (!succeeded) Interlocked.CompareExchange(ref state, (int)FirstRunGuideState.Uninitialized, (int)FirstRunGuideState.Initializing);
        }
    }
    private KernelResult Ready(FirstRunPage? page = null)
    {
        if (State == FirstRunGuideState.Closed) return new(ErrorCode.Cancelled);
        if (State is FirstRunGuideState.Uninitialized or FirstRunGuideState.Initializing) return new(ErrorCode.Busy);
        if (State != FirstRunGuideState.Active) return new(ErrorCode.Unsupported);
        return page is not null && Draft.Page != page ? new(ErrorCode.InvalidArgument) : new(ErrorCode.Success);
    }
    private KernelResult At(FirstRunPage page, Func<KernelResult> action)
    { var ready = Ready(page); return ready.IsSuccess ? action() : ready; }
    public KernelResult Start() => At(FirstRunPage.Welcome, Draft.Start);
    public KernelResult ChooseRegion(string region) => At(FirstRunPage.Region, () => Draft.ChooseRegion(region));
    public KernelResult ContinueRegion() => At(FirstRunPage.Region, Draft.ContinueRegion);
    public KernelResult SetAgreement(bool agreed) => At(FirstRunPage.Experience, () => Draft.SetAgreement(agreed));
    public KernelResult JoinProgram() => At(FirstRunPage.Experience, Draft.JoinProgram);
    public KernelResult RefuseProgram() => At(FirstRunPage.Experience, Draft.SkipProgram);
    public KernelResult SelectPrinter(string vendor, string model, bool selected) => At(FirstRunPage.Printers, () => Draft.SelectPrinter(vendor, model, selected));
    public KernelResult ContinuePrinters() => At(FirstRunPage.Printers, Draft.ContinuePrinters);
    public KernelResult SelectMaterial(string key, bool selected) => At(FirstRunPage.Filaments, () => Draft.SelectFilament(key, selected));
    public KernelResult Back()
    { var ready = Ready(); return !ready.IsSuccess ? ready : Draft.Page == FirstRunPage.Welcome ? new(ErrorCode.InvalidArgument) : Draft.Back(); }
    public Task<KernelResult> FinishAsync(CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested) return Task.FromResult(new KernelResult(ErrorCode.Cancelled));
        var ready = Ready(FirstRunPage.Filaments);
        // The actual native installation/receipt/recovery path has not been supplied. Never invoke an arbitrary success callback.
        return Task.FromResult(ready.IsSuccess ? new KernelResult(ErrorCode.Unsupported, "Verified native installation transaction is required.") : ready);
    }
    public KernelResult SetLanguage(string language)
    {
        var ready = Ready(); if (!ready.IsSuccess) return ready;
        if (string.IsNullOrWhiteSpace(language) || language.Length > 128) return new(ErrorCode.InvalidArgument);
        Language = language; KernelResult result = new(ErrorCode.Success);
        foreach (var observer in LanguageChanged?.GetInvocationList() ?? Array.Empty<Delegate>())
            try { ((Action<string>)observer)(language); } catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        return result;
    }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref state, (int)FirstRunGuideState.Closed) == (int)FirstRunGuideState.Closed) return;
        lifetime.Cancel(); lifetime.Dispose(); LanguageChanged = null;
    }
}
