using System.Globalization;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Vela.Contracts;
namespace Vela.Desktop.Cli;

/// <summary>One command call, on the UI thread. Commands reach a workspace only through <see cref="Workspace"/> and change it only after
/// <see cref="Admit"/>: the command line is blocked exactly where the user is.</summary>
internal sealed class CliContext(DesktopUiHost host, CliRequest request, CliCommandInfo command)
{
    public DesktopUiHost Host { get; } = host;
    public CliRequest Request { get; } = request;
    public CliCommandInfo Command { get; } = command;

    public CliReply? Validate()
    {
        var known = Command.Args.Select(a => a.Name).Append("session").Append("answer").ToHashSet(StringComparer.Ordinal);
        if (Request.Options.Keys.FirstOrDefault(k => !known.Contains(k)) is { } unknown)
            return Usage("Unknown option --" + unknown + " for " + Command.Id + ".");
        var positional = Command.Args.Where(a => a.Positional).ToArray();
        if (Request.Positional.Count > positional.Length)
            return Usage(Command.Id + " takes " + positional.Length + " word(s), got " + Request.Positional.Count + ".");
        if (Command.Args.FirstOrDefault(a => a.Flag && Arg(a.Name) is { } given && CliProtocol.FlagValue(given) is null) is { } flag)
            return Usage(CliProtocol.FlagUsage(flag.Name, Arg(flag.Name)!));
        if (Command.Args.FirstOrDefault(a => a.Required && !(a.Flag ? Flag(a.Name) : Arg(a.Name) is not null)) is { } missing)
            return Usage("Missing " + (missing.Positional ? "<" + missing.Name + ">" : "--" + missing.Name) + " for " + Command.Id + ".");
        return null;
    }

    public string? Arg(string name)
    {
        if (Request.Options.TryGetValue(name, out var value)) return value;
        var positional = Command.Args.Where(a => a.Positional).Select(a => a.Name).ToList();
        var index = positional.IndexOf(name);
        return index >= 0 && index < Request.Positional.Count ? Request.Positional[index] : null;
    }

    /// <summary>Whether a flag says yes. "=false" is the same as no flag; <see cref="Validate"/> has refused any value that is neither.</summary>
    public bool Flag(string name) => Arg(name) is { } value && CliProtocol.FlagValue(value) == true;

    public KernelResult<int?> Int(string name)
    {
        if (Arg(name) is not { } text) return new(ErrorCode.Success, null);
        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? new(ErrorCode.Success, value) : new(ErrorCode.InvalidArgument, null, "--" + name + " must be an integer.");
    }

    public KernelResult<double?> Number(string name)
    {
        if (Arg(name) is not { } text) return new(ErrorCode.Success, null);
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? new(ErrorCode.Success, value) : new(ErrorCode.InvalidArgument, null, "--" + name + " must be a number.");
    }

    /// <summary>The workspace of <c>--session</c>, or the one in front when the command arrives.</summary>
    public (MainWindow? Window, CliReply? Error) Workspace()
    {
        if (Arg("session") is { } text)
        {
            if (!Guid.TryParse(text, out var id)) return (null, Usage("--session must be a session id."));
            return Host.Windows.FirstOrDefault(w => w.WorkspaceSessionId == id) is { } window
                ? (window, null) : (null, Refused(ErrorCode.Cancelled, "session_closed", "Session " + id + " is not open."));
        }
        return Host.ActiveWorkspace is { } active ? (active, null) : (null, Refused(ErrorCode.Busy, "no_workspace", "No project tab is shown."));
    }

    public static Window? OpenDialog() =>
        (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Windows
            .LastOrDefault(w => w.IsDialog && w.IsVisible);

    public static string DialogName(Window dialog) =>
        !string.IsNullOrEmpty(dialog.Name) ? dialog.Name : !string.IsNullOrEmpty(dialog.Title) ? dialog.Title : dialog.GetType().Name;

    /// <summary>Admission for a change: a modal dialog blocks it (exit 5), a busy workspace refuses it (exit 2). Call it right before the UI
    /// entry, with no await in between.</summary>
    public static CliReply? Admit(MainWindow window)
    {
        if (OpenDialog() is { } dialog)
            return Refused(ErrorCode.Busy, "blocked_by_dialog", "A dialog is open: " + DialogName(dialog) + ".", new JsonObject { ["dialog"] = DialogName(dialog) });
        if (window.CliBusy) return Busy("The project is busy" + (window.CliBusyText is { Length: > 0 } text ? ": " + text : "") + ".");
        return null;
    }

    public static CliReply Ok(JsonNode? data = null) => CliReply.Success(data ?? new JsonObject());
    public static CliReply Usage(string message) => CliReply.Failure(CliExit.Usage, ErrorCode.InvalidArgument, "usage", message);
    public static CliReply Busy(string message) => CliReply.Failure(CliExit.Busy, ErrorCode.Busy, "busy", message);
    public static CliReply Refused(ErrorCode code, string reason, string message, JsonNode? detail = null) =>
        CliReply.Failure(CliExit.Refused, code, reason, message, detail);
    public static CliReply Failed(KernelResult result, string? reason = null) =>
        result.ErrorCode == ErrorCode.Busy ? Busy(result.Message ?? "Busy.")
            : CliReply.Failure(CliExit.Failed, result.ErrorCode, reason, result.Message);
    public static CliReply Failed(ErrorCode code, string reason, string message, JsonNode? detail = null) =>
        CliReply.Failure(CliExit.Failed, code, reason, message, detail);
}
