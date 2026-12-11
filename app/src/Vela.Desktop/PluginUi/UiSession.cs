using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Threading;
using Vela.Contracts;
using Vela.Desktop.Plugins;

namespace Vela.Desktop.PluginUi;

/// <summary>One running handler call of a page or dialog: its event sequence number, the generation it was started in (moved on
/// by its own successful reset), its cancellation, and the card it came from.</summary>
internal sealed class PluginUiCall
{
    internal PluginUiCall(long id, long sequence, int generation, string handler, CancellationTokenSource cancel)
    {
        Id = id; Sequence = sequence; Generation = generation; Handler = handler; Cancel = cancel; Token = cancel.Token;
    }

    private readonly TaskCompletionSource returned = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task Returned => returned.Task;
    internal void MarkReturned() => returned.TrySetResult();

    /// <summary>Cancels the call; safe at any time (the source is disposed only after the call returned and left the session).</summary>
    internal void Stop()
    {
        try { Cancel.Cancel(); }
        catch (ObjectDisposedException) { }
        catch (AggregateException) { }
    }

    internal long Id { get; }
    internal long Sequence { get; }
    internal int Generation { get; set; }
    internal string Handler { get; }
    internal CancellationTokenSource Cancel { get; }
    internal CancellationToken Token { get; }
    internal Control? From { get; init; }
    /// <summary>Told the result of a dialog this call opened once it closed (not when the call was cancelled meanwhile).</summary>
    internal Action<string?>? DialogClosed { get; init; }
}

internal interface IUiSessionHost
{
    TopLevel? Owner { get; }
    IPluginHomeServices Services { get; }
    Task<KernelResult<string?>> OpenDialogAsync(UiSession parent, PluginUiCall call, string layout, string stateJson, bool fromItem);
    void CloseDialog(string resultJson);
    KernelResult Post(string view, string dataJson);
}

/// <summary>
/// The runtime of one page or dialog: its state, the generation and event sequence, the handler calls with their run rules
/// (latest / drop / queue), and the checks every request of a call passes on the UI thread: the call is not cancelled and its
/// generation is the current one. Stale requests are dropped (UI requests raise Cancelled) and logged.
/// </summary>
internal sealed class UiSession : IPluginUiServices
{
    private readonly PluginHost host;
    private readonly CancellationTokenSource life = new();
    private readonly List<PluginUiCall> running = [];
    private readonly Dictionary<string, Queue<Action>> queued = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Action<UiChangeKind, JsonArray?>>> watchers = new(StringComparer.Ordinal);
    private static long callSerial, pageSerial;
    private int generation;
    private long sequence, lastResetSequence = -1, lastResetCall;
    private bool closed;

    internal UiSession(PluginHost host, PluginInstance instance, HomeSourceSpec component, string layout, bool dialog, IUiSessionHost window)
    {
        this.host = host; Instance = instance; Component = component; Layout = layout; IsDialog = dialog; Window = window;
        PageId = "p" + Interlocked.Increment(ref pageSerial).ToString(System.Globalization.CultureInfo.InvariantCulture);
        Source = PluginSourceContext.For(instance, host.UserData);
        State.Changed += (key, kind, added) =>
        {
            if (!watchers.TryGetValue(key, out var list)) return;
            foreach (var w in list.ToArray()) w(kind, added);
        };
        Source.AccountChanged += OnAccountChanged;
        State.Set(UiState.AccountKey, Source.AccountJson());
        Web.HomeCardSettings.Changed += OnAppChanged;
        State.Set(UiState.AppKey, AppJson());
    }

    internal static JsonObject AppJson() => new() { ["small_cards"] = SmallCards, ["card_scale"] = SmallCards ? 0.5 : 1.0 };
    /// <summary>Large cards always (owner 12-09: the size buttons are hidden); the stored choice is kept but only applied when tests turn
    /// <see cref="CardSizeChoice"/> on.</summary>
    internal static bool SmallCards => CardSizeChoice && Web.HomeCardSettings.Small;
    internal static bool CardSizeChoice { get; set; }

    private void OnAppChanged() { if (!closed) State.Set(UiState.AppKey, AppJson()); }

    internal PluginInstance Instance { get; }
    internal string UserData => host.UserData;
    internal string PluginDataDirectory => host.DataDirectory(Instance.Entry.Id);
    internal HomeSourceSpec Component { get; }
    internal string Layout { get; }
    internal bool IsDialog { get; }
    internal string PageId { get; }
    internal IUiSessionHost Window { get; }
    internal PluginSourceContext Source { get; }
    internal UiState State { get; } = new();
    internal IReadOnlyDictionary<string, object?> ExtraInfo { get; init; } = new Dictionary<string, object?>();
    internal PluginStrings Strings => Instance.Strings;
    internal int Generation => generation;
    internal bool Closed => closed;
    internal int Running => running.Count;
    internal int Dropped { get; private set; }
    internal event Action<string, string>? Failed;
    internal event Action<string>? Raised;
    /// <summary>A handler call has ended (UI thread): a control whose event was dropped meanwhile (run="drop") can ask again.</summary>
    internal event Action<string>? Ended;

    internal string Translate(string text) => Instance.Strings.Text(text);

    private void OnAccountChanged()
    {
        if (Dispatcher.UIThread.CheckAccess()) State.Set(UiState.AccountKey, Source.AccountJson());
        else Dispatcher.UIThread.Post(() => { if (!closed) State.Set(UiState.AccountKey, Source.AccountJson()); });
    }

    /// <summary>Calls <paramref name="changed"/> when the top-level key changes; returns what stops it.</summary>
    internal Action Watch(string key, Action<UiChangeKind, JsonArray?> changed)
    {
        if (!watchers.TryGetValue(key, out var list)) watchers[key] = list = [];
        list.Add(changed);
        return () => { if (watchers.TryGetValue(key, out var l)) l.Remove(changed); };
    }

    internal int WatcherCount => watchers.Values.Sum(l => l.Count);

    internal void ClearWatchers() => watchers.Clear();

    internal void WriteLocal(string key, JsonNode? value) { if (!closed) State.Set(key, value); }

    // ---- events ----

    /// <summary>
    /// A user event (UI thread): numbered in order of occurrence, then the handler runs on a background thread under its run rule.
    /// False when the event was dropped: the page is closed, or run="drop" and a call of the handler still runs.
    /// </summary>
    internal bool Raise(string handler, string run, JsonNode? value = null, bool hasValue = false, JsonNode? item = null, Control? from = null,
        Action<string?>? dialogClosed = null)
    {
        if (closed || string.IsNullOrEmpty(handler) || Instance.Retired) return false;
        var seq = ++sequence;
        Raised?.Invoke(handler);
        var mine = running.Where(c => c.Handler == handler && !c.Token.IsCancellationRequested).ToArray();
        switch (run)
        {
            case "drop" when mine.Length > 0:
                return false;
            case "queue" when mine.Length > 0 || queued.GetValueOrDefault(handler)?.Count > 0:
                if (!queued.TryGetValue(handler, out var q)) queued[handler] = q = new Queue<Action>();
                q.Enqueue(() => Start(handler, seq, value, hasValue, item, from, dialogClosed));
                return true;
            case "latest":
                foreach (var c in mine) c.Stop();
                break;
        }
        Start(handler, seq, value, hasValue, item, from, dialogClosed);
        return true;
    }

    private void Start(string handler, long seq, JsonNode? value, bool hasValue, JsonNode? item, Control? from, Action<string?>? dialogClosed)
    {
        if (closed || Instance.Retired) return;
        CancellationTokenSource cancel;
        try { cancel = CancellationTokenSource.CreateLinkedTokenSource(life.Token, Instance.Life.Token); }
        catch (ObjectDisposedException) { return; }
        var call = new PluginUiCall(Interlocked.Increment(ref callSerial), seq, generation, handler, cancel) { From = from, DialogClosed = dialogClosed };
        running.Add(call);
        var info = new Dictionary<string, object?>
        {
            ["language"] = PluginSourceContext.Language, ["plugin_id"] = Instance.Entry.Id, ["component"] = Component.Id,
            ["data_dir"] = host.DataDirectory(Instance.Entry.Id), ["layout"] = Layout, ["dialog"] = IsDialog, ["page"] = PageId,
            ["generation"] = generation,
        };
        foreach (var (k, v) in ExtraInfo) info[k] = v;
        var args = new JsonObject { ["handler"] = handler, ["state"] = JsonNode.Parse(State.SnapshotJson()) };
        if (hasValue) args["value"] = value?.DeepClone();
        if (item is not null) args["item"] = item.DeepClone();
        _ = RunAsync(call, info, args);
    }

    private async Task RunAsync(PluginUiCall call, Dictionary<string, object?> info, JsonObject args)
    {
        PythonAnswer answer;
        try { answer = await host.InvokeAsync(Instance, "ui", Component.Id, info, args, new CallServices(this, call), null, call.Token, this, call); }
        catch (Exception ex) { answer = PythonAnswer.Failed(ErrorCode.InternalError, ex.Message); }
        await OnUi(() =>
        {
            running.Remove(call);
            if (!answer.Ok && answer.Code != ErrorCode.Cancelled && Valid(call))
                Failed?.Invoke(call.Handler, Vela.Application.OnlineModels.OnlineModelHelpers.ReasonOf(answer.Detail) is null ? "[" + (int)answer.Code + "] " + answer.Detail : answer.Detail);
            if (queued.TryGetValue(call.Handler, out var q) && q.Count > 0 && running.All(c => c.Handler != call.Handler || c.Token.IsCancellationRequested)) q.Dequeue()();
            if (!closed) Ended?.Invoke(call.Handler);
            return Task.FromResult(true);
        });
        _ = call.Returned.ContinueWith(_ => call.Cancel.Dispose(), TaskScheduler.Default);
    }

    /// <summary>The page is hidden (or the dialog closes): every running call is cancelled and the generation moves on, so nothing
    /// they still send reaches the page (on_hide's own call runs in the new generation).</summary>
    internal event Action? Hidden;

    internal void Hide()
    {
        foreach (var c in running.ToArray()) c.Stop();
        foreach (var q in queued.Values) q.Clear();
        generation++;
        Hidden?.Invoke();
    }

    internal void Close()
    {
        if (closed) return;
        closed = true;
        Hide();
        try { life.Cancel(); } catch (AggregateException) { }
        Source.AccountChanged -= OnAccountChanged;
        Web.HomeCardSettings.Changed -= OnAppChanged;
    }

    internal bool IsCurrent(PluginUiCall call) => Valid(call);

    internal void Dropping(PluginUiCall call, string what) => Drop(call, what, 0);

    private bool Valid(PluginUiCall call) => !closed && !call.Token.IsCancellationRequested && !Instance.Retired && call.Generation == generation;

    private T Drop<T>(PluginUiCall call, string what, T answer)
    {
        Dropped++;
        Instance.Entry.Log.Detail("dropped an outdated result (" + what + " of " + call.Handler + ")");
        return answer;
    }

    // ---- requests of a call (from plugin threads) ----

    private static Task<T> OnUi<T>(Func<Task<T>> action)
    {
        if (Dispatcher.UIThread.CheckAccess()) return action();
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.Post(async () =>
        {
            try { done.TrySetResult(await action()); }
            catch (Exception ex) { done.TrySetException(ex); }
        });
        return done.Task;
    }

    private static readonly KernelResult<JsonNode?> NotApplied = new(ErrorCode.Success, new JsonObject { ["applied"] = false });

    public Task<KernelResult<JsonNode?>> CommitAsync(PluginUiCall call, JsonArray ops) => OnUi(() =>
    {
        if (!Valid(call)) return Task.FromResult(Drop(call, "state change", NotApplied));
        foreach (var key in State.Apply(ops)) Instance.Entry.Log.Warning(Plugins.PluginLog.L("The plugin tried to change state key {0}, which belongs to the app; it was not changed.", key));
        return Task.FromResult(new KernelResult<JsonNode?>(ErrorCode.Success, new JsonObject { ["applied"] = true, ["generation"] = generation }));
    });

    public Task<KernelResult<JsonNode?>> ResetAsync(PluginUiCall call, IReadOnlyList<string> keys) => OnUi(() =>
    {
        // Reset: not cancelled, and a newer event than the last successful reset (or the same call again); the generation is not
        // compared. It clears the keys and moves the generation on, for this call too.
        var newer = call.Sequence > lastResetSequence || call.Sequence == lastResetSequence && lastResetCall == call.Id;
        if (closed || call.Token.IsCancellationRequested || Instance.Retired || !newer) return Task.FromResult(Drop(call, "reset", NotApplied));
        foreach (var key in keys.Where(k => !UiState.Reserved.Contains(k))) State.Delete(key);
        generation++;
        call.Generation = generation;
        lastResetSequence = call.Sequence;
        lastResetCall = call.Id;
        return Task.FromResult(new KernelResult<JsonNode?>(ErrorCode.Success, new JsonObject { ["applied"] = true, ["generation"] = generation }));
    });

    private Task<KernelResult<T>> Ui<T>(PluginUiCall call, string what, Func<Task<KernelResult<T>>> action) => OnUi(() =>
        Valid(call) ? action() : Task.FromResult(Drop(call, what, new KernelResult<T>(ErrorCode.Cancelled, default))));

    public Task<KernelResult<string?>> OpenAsync(PluginUiCall call, string layout, string stateJson, bool fromItem) => Ui(call, "ctx.ui.open", async () =>
    {
        return await Window.OpenDialogAsync(this, call, layout, stateJson, fromItem);
    });

    public Task<KernelResult<bool>> CloseAsync(PluginUiCall call, string resultJson) => Ui(call, "ctx.ui.close", () =>
    {
        if (!IsDialog) return Task.FromResult(new KernelResult<bool>(ErrorCode.Unsupported, false, "ctx.ui.close works in dialogs only."));
        Window.CloseDialog(resultJson);
        return Task.FromResult(new KernelResult<bool>(ErrorCode.Success, true));
    });

    public Task<KernelResult<bool>> PostAsync(PluginUiCall call, string view, string dataJson) => Ui(call, "ctx.ui.post", () =>
    {
        var posted = Window.Post(view, dataJson);
        return Task.FromResult(posted.IsSuccess ? new KernelResult<bool>(ErrorCode.Success, true) : new KernelResult<bool>(posted.ErrorCode, false, posted.Message));
    });

    public Task<KernelResult<bool>> ConfirmAsync(PluginUiCall call, string text, string yes) => Ui(call, "ctx.ui.confirm", async () =>
    {
        var answer = await SignInTemplates.ConfirmAsync(Window.Owner, Translate(text), Translate(yes), call.Token);
        return new KernelResult<bool>(ErrorCode.Success, answer);
    });

    public Task<KernelResult<string?>> SignInWebAsync(PluginUiCall call, JsonObject options, string callback) => Ui(call, "ctx.ui.sign_in_web", async () =>
    {
        var token = await SignInTemplates.WebAsync(this, options, callback, call.Token);
        return call.Token.IsCancellationRequested ? new KernelResult<string?>(ErrorCode.Cancelled, null) : new KernelResult<string?>(ErrorCode.Success, token);
    });

    public Task<KernelResult<string?>> SignInFormAsync(PluginUiCall call, JsonObject options, string callback) => Ui(call, "ctx.ui.sign_in_form", async () =>
    {
        var token = await SignInTemplates.FormAsync(this, options, callback, call.Token);
        return call.Token.IsCancellationRequested ? new KernelResult<string?>(ErrorCode.Cancelled, null) : new KernelResult<string?>(ErrorCode.Success, token);
    });

    public Task<KernelResult<bool>> SetAppAsync(PluginUiCall call, string key, JsonNode? value) => Ui(call, "ctx.ui.set_app", () =>
    {
        if (key != "small_cards" || value is not JsonValue v || v.GetValueKind() is not (System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False))
            return Task.FromResult(new KernelResult<bool>(ErrorCode.InvalidArgument, false, "ctx.ui.set_app knows small_cards (true / false) only."));
        var small = v.GetValueKind() == System.Text.Json.JsonValueKind.True;
        if (Web.HomeCardSettings.Small != small) _ = Web.HomeCardSettings.SetSmallAsync(small);
        return Task.FromResult(new KernelResult<bool>(ErrorCode.Success, true));
    });

    public Task<KernelResult> NotifyAsync(PluginUiCall call, string text) => OnUi(() =>
    {
        if (!Valid(call)) return Task.FromResult(Drop(call, "ctx.notify", new KernelResult(ErrorCode.Cancelled)));
        Window.Services.Notify(text);
        return Task.FromResult(new KernelResult(ErrorCode.Success));
    });

    public Task<KernelResult<IReadOnlyList<string>>> ChooseAsync(PluginUiCall call, IReadOnlyList<string> items, string title) => Ui(call, "ctx.choose", async () =>
    {
        var chosen = await Window.Services.ChooseAsync(items, title, call.Token);
        return chosen is null || call.Token.IsCancellationRequested ? new KernelResult<IReadOnlyList<string>>(ErrorCode.Cancelled, null) : new(ErrorCode.Success, chosen);
    });

    /// <summary>ctx.download of a page handler: there is no page browser, so it downloads through the source's HTTP client.</summary>
    public Task<KernelResult> DownloadAsync(PluginUiCall call, string url, string name, IReadOnlyDictionary<string, string> headers) => OnUi(() =>
    {
        if (!Valid(call)) return Task.FromResult(Drop(call, "ctx.download", new KernelResult(ErrorCode.Cancelled)));
        var started = PluginLibraryDownloads.Start(this, new PluginDownloadRequest(url, name, headers, "file"));
        return Task.FromResult(started.Result);
    });

    private sealed class CallServices(UiSession session, PluginUiCall call) : IPluginCallServices
    {
        public Task<KernelResult> DownloadAsync(PluginInstance instance, string url, string name, IReadOnlyDictionary<string, string> headers, CancellationToken ct) =>
            session.DownloadAsync(call, url, name, headers);
        public Task<KernelResult> NotifyAsync(string text, CancellationToken ct) => session.NotifyAsync(call, text);
        public Task<KernelResult<IReadOnlyList<string>>> ChooseAsync(IReadOnlyList<string> items, string title, CancellationToken ct) => session.ChooseAsync(call, items, title);
    }
}
