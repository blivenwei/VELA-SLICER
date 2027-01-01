using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
namespace Vela.Desktop.Cli;

/// <summary>Work started by a command never shows a modal dialog. While a command runs, this marker flows with its async calls. A
/// dialog the flow would show is answered with the command's <c>--answer Dialog=Button</c> (the button's click handler runs; the dialog
/// is never shown; <c>Dialog.List=index</c> picks a list entry first), or the flow is cancelled and the command reports
/// <c>needs_answer</c>. Dialog requests that come back through the dispatcher carry the marker explicitly (<see cref="Flow{T}"/>).</summary>
internal sealed class CliCall
{
    private static readonly AsyncLocal<CliCall?> current = new();
    /// <summary>Buttons that make the printer move or receive a file: never pressed by the command line.</summary>
    internal static readonly HashSet<string> DeviceButtons = new(StringComparer.Ordinal) { "PrintSendButton", "HeadChangeApply", "HeadChangeResume", "HeadChangeRetry" };

    public static CliCall? Current => current.Value;
    public Dictionary<string, string> Answers { get; }
    public JsonObject? NeedsAnswer { get; private set; }
    public string? Refused { get; private set; }
    public List<string> Notices { get; } = [];
    public string? SavePath { get; set; }

    public CliCall(Dictionary<string, string> answers) => Answers = answers;

    public void Block(string question, string message) => NeedsAnswer = new JsonObject { ["question"] = question, ["message"] = message };

    public void Ask(string question, string message)
    {
        NeedsAnswer = new JsonObject { ["question"] = question, ["message"] = message };
        throw new OperationCanceledException("needs_answer");
    }

    public static void Enter(CliCall call) => current.Value = call;

    /// <summary>Runs <paramref name="action"/> outside any command's flow: the async work it starts shows its dialogs as a user's click
    /// would. Needed for a command that replies before that work ends (ui.click), else a later dialog would cancel the work unseen.</summary>
    public static void Detached(Action action)
    {
        var previous = current.Value; current.Value = null;
        try { action(); }
        finally { current.Value = previous; }
    }

    public static Task<T> Flow<T>(CliCall? call, Func<Task<T>> callback)
    {
        if (call is null) return callback();
        var previous = current.Value; current.Value = call;
        try { return callback(); }
        finally { current.Value = previous; }
    }

    public static Dictionary<string, string>? ParseAnswers(string? text)
    {
        var answers = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(text)) return answers;
        foreach (var pair in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0 || eq == pair.Length - 1) return null;
            answers[pair[..eq]] = pair[(eq + 1)..];
        }
        return answers;
    }

    public void Answer(Window dialog)
    {
        var name = CliContext.DialogName(dialog);
        if (dialog is ErrorRecoveryDialog && !Answers.ContainsKey(name))
        {
            Notices.Add(string.Join(" | ", dialog.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).Where(t => !string.IsNullOrWhiteSpace(t))));
            return;
        }
        foreach (var (key, value) in Answers)
            if (key.StartsWith(name + ".", StringComparison.Ordinal) && int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index)
                && dialog.GetLogicalDescendants().OfType<ComboBox>().FirstOrDefault(c => c.Name == key[(name.Length + 1)..]) is { } list && index < list.ItemCount)
                list.SelectedIndex = index;
        var buttons = dialog.GetLogicalDescendants().OfType<Button>().Where(b => !string.IsNullOrEmpty(b.Name)).ToArray();
        if (Answers.TryGetValue(name, out var answer) && buttons.FirstOrDefault(b => b.Name == answer) is { } button)
        {
            if (DeviceButtons.Contains(answer)) { Refused = answer; throw new OperationCanceledException("refused_device"); }
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            return;
        }
        NeedsAnswer = new JsonObject
        {
            ["dialog"] = name,
            ["title"] = dialog.Title,
            ["text"] = string.Join("\n", dialog.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).Where(t => !string.IsNullOrWhiteSpace(t)).Take(8)),
            ["buttons"] = new JsonArray(buttons.Where(b => !DeviceButtons.Contains(b.Name!)).Select(b => (JsonNode?)b.Name).ToArray()),
            ["given"] = answer,
        };
        // Visible in the log even when the command has already replied (the flow just stops here).
        Vela.Application.Diagnostics.AppLog.Info("cli", "dialog " + name + " needs an answer (--answer " + name + "=<button>); its flow stops");
        throw new OperationCanceledException("needs_answer");
    }
}
