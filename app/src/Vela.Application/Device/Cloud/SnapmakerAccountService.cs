namespace Vela.Application.Device.Cloud;

public enum SnapmakerResult { Ok, SignedOut, Failed }

/// <summary>How a cloud step ended. <see cref="SnapmakerResult.SignedOut"/>: no account, or the token was refused and a silent sign-in
/// did not bring a new one (the local sign-in is gone then). <see cref="Code"/> / <see cref="Message"/> are the service's.</summary>
public sealed record SnapmakerOutcome(SnapmakerResult Result, int Code = 0, string Message = "", int Status = 0)
{
    public bool Ok => Result == SnapmakerResult.Ok;
    internal static SnapmakerOutcome From<T>(SnapmakerCloudAnswer<T> a) =>
        new(a.Ok ? SnapmakerResult.Ok : a.SignInExpired ? SnapmakerResult.SignedOut : SnapmakerResult.Failed, a.Code, a.Message, a.Status);
}

/// <summary>
/// The app's Snapmaker account (D-DEV-004): the sign-in kept by <see cref="SnapmakerAccountStore"/>, the printers bound to it, PIN binding,
/// unbinding and signing out. A refused token gets one silent sign-in (<see cref="SilentSignIn"/>, the desktop opens the sign-in page off
/// screen as Snapmaker Orca 2.4.0 refreshes its token) and the call is repeated once; otherwise the local sign-in is dropped. Thread-safe;
/// <see cref="Changed"/> is raised on the calling thread.
/// </summary>
public sealed class SnapmakerAccountService
{
    private readonly SnapmakerAccountStore store;
    private readonly Func<SnapmakerRegion, SnapmakerCloudClient> clients;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly object gate = new();
    private bool loaded;
    private SnapmakerAccount? account;
    private IReadOnlyList<SnapmakerCloudDevice> devices = [];

    public SnapmakerAccountService(SnapmakerAccountStore store, Func<SnapmakerRegion, SnapmakerCloudClient> clients, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        this.store = store; this.clients = clients;
        this.delay = delay ?? Task.Delay;
    }

    /// <summary>Opens the sign-in page without showing it and returns the token it gives (null: none). Set by the desktop.</summary>
    public Func<SnapmakerRegion, CancellationToken, Task<string?>>? SilentSignIn { get; set; }

    public event Action? Changed;

    public SnapmakerAccount? Account
    {
        get { lock (gate) { if (!loaded) { account = store.Load(); loaded = true; } return account; } }
    }

    public bool SignedIn => Account is not null;

    /// <summary>The printers of the last list (empty when signed out).</summary>
    public IReadOnlyList<SnapmakerCloudDevice> Devices { get { lock (gate) return devices; } }

    /// <summary>Whether the bound printers were listed since the sign-in.</summary>
    public bool DevicesListed { get; private set; }

    /// <summary>Takes a token from the sign-in page: reads the account behind it and keeps both (nothing is kept when that fails).</summary>
    public async Task<SnapmakerOutcome> SignInAsync(SnapmakerRegion region, string token, CancellationToken ct)
    {
        var answer = await clients(region).GetAccountAsync(region, token, ct).ConfigureAwait(false);
        if (!answer.Ok || answer.Value is null) return SnapmakerOutcome.From(answer) with { Result = SnapmakerResult.Failed };
        Keep(answer.Value);
        Diagnostics.AppLog.Info("snapmaker-account", "signed in (" + SnapmakerCloudEndpoints.Key(region) + ")");
        return new(SnapmakerResult.Ok);
    }

    /// <summary>Signs out: revokes the token (best effort, as 2.4.0) and deletes the stored sign-in.</summary>
    public async Task SignOutAsync(CancellationToken ct)
    {
        if (Account is not { } current) return;
        DropLocal();
        try
        {
            var revoked = await clients(current.Region).RevokeAsync(current.Token, ct).ConfigureAwait(false);
            Diagnostics.AppLog.Info("snapmaker-account", "signed out; revoke HTTP " + revoked.Status);
        }
        catch (OperationCanceledException) { }
    }

    public async Task<SnapmakerOutcome> RefreshDevicesAsync(CancellationToken ct)
    {
        var answer = await WithAccountAsync((c, token) => c.ListDevicesAsync(token, ct), ct).ConfigureAwait(false);
        if (answer.Ok && answer.Value is { } list)
        {
            lock (gate) { devices = list; DevicesListed = true; }
            Changed?.Invoke();
        }
        else if (!answer.Ok) Diagnostics.AppLog.Warning("snapmaker-account", "device list: " + answer);
        return SnapmakerOutcome.From(answer);
    }

    /// <summary>Sends the PIN of the printer screen. The value is the bound printer when the service named it.</summary>
    public async Task<(SnapmakerOutcome Outcome, SnapmakerCloudDevice? Device)> BindAsync(string pin, CancellationToken ct)
    {
        var nickname = Account is { } a ? a.Nickname.Length > 0 ? a.Nickname : a.Account.Length > 0 ? a.Account : "Vela" : "Vela";
        var answer = await WithAccountAsync((c, token) => c.BindAsync(token, pin, nickname, ct), ct).ConfigureAwait(false);
        if (!answer.Ok) Diagnostics.AppLog.Warning("snapmaker-account", "bind: " + answer);
        return (SnapmakerOutcome.From(answer), answer.Value);
    }

    /// <summary>After a bind: lists the printers every <paramref name="interval"/> until the bound one is there (by device id or SN, or a
    /// printer that was not in <paramref name="before"/> when the answer named none), at most <paramref name="timeout"/>.</summary>
    public async Task<SnapmakerCloudDevice?> WaitForBoundAsync(SnapmakerCloudDevice? bound, IReadOnlyCollection<string> before, TimeSpan timeout, TimeSpan interval, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        for (;;)
        {
            var outcome = await RefreshDevicesAsync(ct).ConfigureAwait(false);
            if (outcome.Result == SnapmakerResult.SignedOut) return null;
            if (outcome.Ok && Devices.FirstOrDefault(d => Matches(d, bound, before)) is { } found) return found;
            if (DateTime.UtcNow + interval > deadline) return null;
            await delay(interval, ct).ConfigureAwait(false);
        }
    }

    private static bool Matches(SnapmakerCloudDevice d, SnapmakerCloudDevice? bound, IReadOnlyCollection<string> before) => bound is not null
        ? bound.DeviceId.Length > 0 && d.DeviceId == bound.DeviceId || bound.Sn.Length > 0 && d.Sn == bound.Sn
        : !before.Contains(Identity(d));

    /// <summary>The key a printer keeps across lists: device id, else SN.</summary>
    public static string Identity(SnapmakerCloudDevice d) => d.DeviceId.Length > 0 ? "id:" + d.DeviceId : "sn:" + d.Sn;

    public async Task<SnapmakerOutcome> UnbindAsync(string deviceId, CancellationToken ct)
    {
        var answer = await WithAccountAsync((c, token) => c.UnbindAsync(token, deviceId, ct), ct).ConfigureAwait(false);
        if (answer.Ok)
        {
            lock (gate) devices = devices.Where(d => d.DeviceId != deviceId).ToArray();
            Changed?.Invoke();
        }
        else Diagnostics.AppLog.Warning("snapmaker-account", "unbind: " + answer);
        return SnapmakerOutcome.From(answer);
    }

    /// <summary>Calls with the stored token; a refused token gets one silent sign-in and one repeat, then the sign-in is dropped.</summary>
    private async Task<SnapmakerCloudAnswer<T>> WithAccountAsync<T>(Func<SnapmakerCloudClient, string, Task<SnapmakerCloudAnswer<T>>> call, CancellationToken ct)
    {
        if (Account is not { } current) return new(false, default, 401, 401, "not signed in");
        var client = clients(current.Region);
        var answer = await call(client, current.Token).ConfigureAwait(false);
        if (!answer.SignInExpired) return answer;
        if (SilentSignIn is { } silent && await silent(current.Region, ct).ConfigureAwait(false) is { Length: > 0 } token && token != current.Token)
        {
            var profile = await client.GetAccountAsync(current.Region, token, ct).ConfigureAwait(false);
            if (profile.Ok && profile.Value is { } renewed && (current.UserId.Length == 0 || renewed.UserId == current.UserId))
            {
                Keep(renewed);
                Diagnostics.AppLog.Info("snapmaker-account", "sign-in renewed");
                answer = await call(client, token).ConfigureAwait(false);
                if (!answer.SignInExpired) return answer;
            }
        }
        Diagnostics.AppLog.Warning("snapmaker-account", "sign-in refused (HTTP " + answer.Status + ", code " + answer.Code + "); signed out");
        DropLocal();
        return answer;
    }

    private void Keep(SnapmakerAccount value)
    {
        var saved = store.Save(value);
        if (!saved.IsSuccess) Diagnostics.AppLog.Warning("snapmaker-account", "sign-in not saved: " + saved.Message);
        lock (gate)
        {
            var sameUser = account is { } old && old.UserId == value.UserId && old.Region == value.Region;
            account = value; loaded = true;
            if (!sameUser) { devices = []; DevicesListed = false; }
        }
        Changed?.Invoke();
    }

    private void DropLocal()
    {
        var cleared = store.Clear();
        if (!cleared.IsSuccess) Diagnostics.AppLog.Warning("snapmaker-account", "sign-in not deleted: " + cleared.Message);
        lock (gate) { account = null; loaded = true; devices = []; DevicesListed = false; }
        Changed?.Invoke();
    }
}
