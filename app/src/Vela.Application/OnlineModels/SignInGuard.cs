using Vela.Contracts;

namespace Vela.Application.OnlineModels;

public enum SignInVerdict
{
    Valid,
    Renewed,
    SignedOut,
}

public sealed record SignInCheck(SignInVerdict Verdict, string? Token = null);

/// <summary>
/// The one place that decides whether a sign-in of an online model source has really ended (sources used to sign the user out on
/// a gateway hiccup). A rejected call makes the guard ask the account with the same token; an answer or any other failure keeps
/// it. A refusal is asked again after <see cref="Recheck"/>, then a sign-in without a window (<c>renew</c>) is tried; only then
/// <see cref="SignInVerdict.SignedOut"/>. A valid token is not asked again for <see cref="Remember"/>; concurrent rejections share
/// one check. Checks are logged (never the token). Saving or clearing the token is the caller's.
/// </summary>
public sealed class SignInGuard
{
    internal static TimeSpan Recheck { get; set; } = TimeSpan.FromSeconds(2);
    internal static TimeSpan Remember { get; set; } = TimeSpan.FromSeconds(60);

    private readonly string source;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly Func<DateTime> now;
    private readonly object gate = new();
    private readonly Dictionary<string, Task<SignInCheck>> running = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> validSince = new(StringComparer.Ordinal);

    /// <param name="source">Name for the log, e.g. "Snapmaker Space" or a plugin id.</param>
    public SignInGuard(string source, Func<TimeSpan, CancellationToken, Task>? delay = null, Func<DateTime>? now = null)
    {
        this.source = source;
        this.delay = delay ?? Task.Delay;
        this.now = now ?? (() => DateTime.UtcNow);
    }

    public static bool IsRejection<T>(KernelResult<T> result) => result.Message == IOnlineModelSource.SignInRequired;

    /// <param name="token">The token the rejected call was sent with.</param>
    /// <param name="what">The call, for the log (no token, no query).</param>
    /// <param name="account">The source's account call for a token.</param>
    /// <param name="renew">A sign-in without a window: a new token, or null (none, or the site wants the user).</param>
    public Task<SignInCheck> RejectedAsync(string token, string what, Func<string, CancellationToken, Task<KernelResult<OnlineAccount>>> account,
        Func<CancellationToken, Task<string?>>? renew, CancellationToken ct = default)
    {
        lock (gate)
        {
            if (validSince.TryGetValue(token, out var since) && now() - since < Remember)
            {
                Log(what + ": refused, but the account answered " + (int)(now() - since).TotalSeconds + " s ago; sign-in kept");
                return Task.FromResult(new SignInCheck(SignInVerdict.Valid));
            }
            if (running.TryGetValue(token, out var shared)) return shared;
            var check = CheckAsync(token, what, account, renew, ct);
            if (!check.IsCompleted)
            {
                running[token] = check;
                _ = check.ContinueWith(_ => { lock (gate) running.Remove(token); }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            return check;
        }
    }

    private async Task<SignInCheck> CheckAsync(string token, string what, Func<string, CancellationToken, Task<KernelResult<OnlineAccount>>> account,
        Func<CancellationToken, Task<string?>>? renew, CancellationToken ct)
    {
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var got = await Ask(account, token, ct).ConfigureAwait(false);
            if (got.IsSuccess)
            {
                Remembered(token);
                Log(what + ": refused, but the account answers (check " + attempt + "); sign-in kept");
                return new(SignInVerdict.Valid);
            }
            if (!IsRejection(got))
            {
                Log(what + ": refused; the account check failed otherwise (" + got.ErrorCode + ": " + got.Message + "); sign-in kept");
                return new(SignInVerdict.Valid);
            }
            if (attempt == 1)
            {
                try { await delay(Recheck, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return new(SignInVerdict.Valid); }
            }
        }
        if (renew is not null)
        {
            string? fresh = null;
            try { fresh = await renew(ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Log(what + ": sign-in without a window failed: " + ex.Message); }
            if (fresh is { Length: > 0 } && fresh != token)
            {
                var got = await Ask(account, fresh, ct).ConfigureAwait(false);
                if (got.IsSuccess)
                {
                    Remembered(fresh);
                    Log(what + ": the account refused the sign-in twice; a new one was taken without a window");
                    return new(SignInVerdict.Renewed, fresh);
                }
                Log(what + ": the sign-in taken without a window is refused too (" + got.ErrorCode + ")");
            }
            else Log(what + ": no sign-in could be taken without a window");
        }
        Log(what + ": the account refused the sign-in twice; signed out");
        return new(SignInVerdict.SignedOut);
    }

    private static async Task<KernelResult<OnlineAccount>> Ask(Func<string, CancellationToken, Task<KernelResult<OnlineAccount>>> account, string token, CancellationToken ct)
    {
        try { return await account(token, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
    }

    private void Remembered(string token)
    {
        lock (gate) validSince[token] = now();
    }

    private void Log(string text) => Diagnostics.AppLog.Warning("sign-in", source + " " + text);
}
