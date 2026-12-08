using Vela.Application;
using Vela.Contracts;
using Vela.Localization;

namespace Vela.Desktop;

// The two nozzle size preferences (on by default): read at start into EditorSession.NozzleRules (every preset selection and
// project open carries them). A change applies to the model at once by selecting the same presets again with the new rules, edits
// kept; a complete project keeps the rules it was opened with.
public sealed partial class MainWindow
{
    internal const string NozzleRuleProjectText = "The opened project keeps this setting until it is opened again.";
    internal NozzleRulePreferenceStore NozzleRuleStore { get; set; } =
        new(Path.Combine(DataRoot.Root, "preferences.json"));
    internal Task? NozzleRuleOperation { get; private set; }

    // A session started without a source (tests, a window over its own session) reads this window's store. Every window hears of a
    // change made in another one (the preferences are shared): its model follows too.
    private void InitializeNozzleRules()
    {
        editor.NozzleRulesSource ??= () => Rules(NozzleRuleStore.Load());
        NozzleRulesStored += OnNozzleRulesStored;
        Closed += (_, _) => NozzleRulesStored -= OnNozzleRulesStored;
    }

    /// <summary>Raised (UI thread) after a window stored a rule and applied it to its own model.</summary>
    internal static event Action<MainWindow>? NozzleRulesStored;
    private bool nozzleRulesPending;   // another window changed them while this one was busy
    internal Task? NozzleRuleFollowOperation { get; private set; }

    private void OnNozzleRulesStored(MainWindow source)
    {
        if (source == this || closing) return;
        if (busy || !IsPresentationActive) { nozzleRulesPending = true; return; }
        NozzleRuleFollowOperation = FollowStoredNozzleRulesAsync();
    }

    private void ApplyPendingNozzleRules()
    {
        if (!nozzleRulesPending || busy || !IsPresentationActive) return;
        nozzleRulesPending = false;
        Avalonia.Threading.Dispatcher.UIThread.Post(() => NozzleRuleFollowOperation = FollowStoredNozzleRulesAsync());
    }

    private async Task FollowStoredNozzleRulesAsync()
    {
        if (busy || !IsPresentationActive) { nozzleRulesPending = true; return; }
        if (closing || !editor.ModelOffNozzleRules()) return;
        await FollowNozzleRulesAsync();
    }

    internal const string NozzleRuleFollowFailedText = "The model could not take the nozzle size preferences; it stays as it was.";
    internal Func<Task<KernelResult<FilamentSlotsOutcome>>>? NozzleRuleFollower { get; set; }

    // The model's presets selected again under the current rules, in place of the current state (not a history step). A failure
    // changes nothing and says so.
    private async Task<bool> FollowNozzleRulesAsync()
    {
        if (busy || closing) { RefreshScene(); return false; }
        busy = true; UpdateAvailability();
        KernelResult<FilamentSlotsOutcome> result;
        try { result = await (NozzleRuleFollower ?? (() => editor.FollowNozzleRulesAsync()))(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { result = new(ErrorCode.WorkerExited, null, ex.Message); }
        finally { busy = false; UpdateAvailability(); }
        if (closing) return false;
        RefreshScene();
        if (!result.IsSuccess)
        {
            status.Text = LocalText.Get(NozzleRuleFollowFailedText) + " (" + result.ErrorCode + (string.IsNullOrWhiteSpace(result.Message) ? "" : ": " + result.Message) + ")";
            return false;
        }
        status.Text = LocalText.Get("Preferences") + (result.Value!.Warning is { } warning ? "。" + warning : "");
        return true;
    }

    private static NozzleRules Rules((bool Process, bool Filament) stored) => new(stored.Process, stored.Filament);

    /// <summary>A preferences checkbox: the model takes the new rule (its presets selected again, edits kept), then it is
    /// stored and the other windows follow. False: nothing changed (busy, the selection or the store failed).</summary>
    internal Task<bool> ChangeNozzleRule(string key, bool value)
    {
        var operation = ChangeNozzleRuleAsync(key, value);
        NozzleRuleOperation = operation;
        return operation;
    }

    // Every window of the process shares the preferences file: one change at a time, store to rollback (a rollback must not
    // overwrite another window's later change).
    private static readonly SemaphoreSlim NozzleRuleGate = new(1, 1);

    private async Task<bool> ChangeNozzleRuleAsync(string key, bool value)
    {
        await NozzleRuleGate.WaitAsync();
        try { return await ChangeNozzleRuleLockedAsync(key, value); }
        finally { NozzleRuleGate.Release(); }
    }

    // The new rules are this session's alone until its model took them; only then are they stored and the other windows follow (no
    // other session reads a value that may still be taken back).
    private async Task<bool> ChangeNozzleRuleLockedAsync(string key, bool value)
    {
        if (busy || closing) { status.Text = ErrorCode.Busy + ": " + LocalText.Get("Preferences"); return false; }
        var stored = Rules(NozzleRuleStore.Load());
        var candidate = key == NozzleRulePreferenceStore.ProcessKey ? stored with { ProcessFollowsNozzle = value } : stored with { FilamentFollowsNozzle = value };
        var snapshot = editor.Document.Snapshot();
        long? applied = null;   // the revision of the model in place under the new rules
        var before = editor.CaptureNozzleRulePoint();
        // The stored slots are the presets native resolved (FilamentSlots.AdoptNativeSlots): a slot that already follows its nozzle
        // keeps that preset when the rule goes off.
        if (snapshot.ProjectAuthority is null && snapshot.Presets?.Request is { } current)
        {
            var source = editor.NozzleRulesSource;
            editor.NozzleRules = candidate;
            try
            {
                if (!await FollowNozzleRulesAsync()) return false;
                applied = editor.Document.Revision;
            }
            finally { editor.NozzleRulesSource = source; }
        }
        var saved = NozzleRuleStore.Save(key, value);
        if (!saved.IsSuccess)
        {
            // The model took rules that could not be stored: it is put back in place, exactly what it was, and undo and redo are untouched
            // (the change never was a history step). Reported.
            status.Text = saved.ErrorCode + ": " + saved.Message;
            if (applied is { } step && editor.RestoreNozzleRulePoint(before, step)) RefreshScene();
            return false;
        }
        if (snapshot.ProjectAuthority is not null) status.Text = LocalText.Get(NozzleRuleProjectText);
        NozzleRulesStored?.Invoke(this);
        return true;
    }
}
