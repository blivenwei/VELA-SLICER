using System.Collections.Immutable;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application.Tco;
using Vela.Application.Tco.Safety;
using Vela.Contracts;

namespace Vela.Desktop.Tco.Safety;

/// <summary>Fallback prompt. Offers exactly one action for a blocked slice: re-slice with all B/C switches off (A kept) and
/// validate again. If that still fails the window shows the report; it never offers "upload anyway".</summary>
public sealed class TcoFallbackWindow : Window
{
    public const int MaximumListedFailures = 50;
    private readonly StackPanel body = new() { Spacing = 8 };
    private readonly StackPanel buttons = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
    private readonly Func<TcoFallbackPlan, Task<TcoFallbackRecord>> run;
    private readonly Func<ImmutableSortedSet<string>> sessionForcedOff;
    private readonly Func<Task>? diagnostics;
    public Button? RunButton { get; private set; }
    public TcoFallbackRecord? Result { get; private set; }

    public TcoFallbackWindow(TcoUploadVerdict verdict, KernelResult<TcoFallbackPlan> offer,
        Func<TcoFallbackPlan, Task<TcoFallbackRecord>> run, Func<ImmutableSortedSet<string>> sessionForcedOff, Func<Task>? diagnostics)
    {
        ArgumentNullException.ThrowIfNull(verdict); ArgumentNullException.ThrowIfNull(offer);
        this.run = run ?? throw new ArgumentNullException(nameof(run));
        this.sessionForcedOff = sessionForcedOff ?? throw new ArgumentNullException(nameof(sessionForcedOff));
        this.diagnostics = diagnostics;
        Title = TcoText.Get("Turn off advanced options and slice again"); Name = "TcoFallback"; Width = 540; SizeToContent = SizeToContent.Height; MaxHeight = 680; CanResize = false;
        FontFamily = ShellStyles.SourceFont; FontSize = 12;
        Content = new StackPanel { Spacing = 10, Margin = new Thickness(16), Children = { body, buttons } };
        if (offer.IsSuccess && offer.Value is { } plan) ShowOffer(verdict, plan);
        else ShowBlocked(verdict, offer.ErrorCode == ErrorCode.Unsupported
            ? TcoText.Get("This slice uses no advanced or experimental options, so turning them off cannot help. The output stays blocked.")
            : TcoText.Format("The options of this slice could not be read (%1%). The output stays blocked.", offer.ErrorCode + " " + offer.Message));
    }

    private void ShowOffer(TcoUploadVerdict verdict, TcoFallbackPlan plan)
    {
        body.Children.Clear(); buttons.Children.Clear();
        body.Children.Add(Heading(verdict.Reason == TcoBlockReason.ValidationFailed ? TcoText.Get("Safety check failed")
            : TcoText.Format("Safety check failed: %1%", TcoUploadBlockedWindow.ReasonText(verdict.Reason))));
        body.Children.Add(Text(TcoText.Get("These advanced and experimental options will be turned off, then the model is sliced and checked again:")));
        body.Children.Add(Text(string.Join("\n", plan.Overrides.Select(p => "  " + TcoSwitchNames.Name(p.Key) + " → " + TcoSwitchNames.State(p.Key, p.Value))), "TcoFallbackTurnOff"));
        if (plan.KeptOn.Length != 0) body.Children.Add(Text(TcoText.Format("Estimate-only options stay on: %1%", TcoSwitchNames.Names(plan.KeptOn))));
        body.Children.Add(Text(TcoText.Get("If the new slice still fails, the output stays blocked; there is no \"send anyway\"."), foreground: "#8A6D00"));
        AddSession();
        RunButton = new Button { Name = "TcoFallbackRun", Content = TcoText.Get("Turn them off and slice again") };
        RunButton.Click += async (_, _) => await RunAsync(plan);
        buttons.Children.Add(RunButton);
        buttons.Children.Add(CloseButton(TcoText.Get("Cancel")));
    }

    private async Task RunAsync(TcoFallbackPlan plan)
    {
        if (RunButton is { } b) b.IsEnabled = false;
        body.Children.Add(Text(TcoText.Get("Slicing and checking again…"), "TcoFallbackProgress"));
        TcoFallbackRecord record;
        try { record = await run(plan); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
        { record = new(DateTimeOffset.UtcNow, plan.TriggerReason, plan.TurnedOff, plan.KeptOn, TcoFallbackOutcome.ResliceFailed, null, ex.Message); }
        Dispatcher.UIThread.VerifyAccess();
        Result = record;
        ShowResult(record);
    }

    private void ShowResult(TcoFallbackRecord record)
    {
        body.Children.Clear(); buttons.Children.Clear();
        if (record.Outcome == TcoFallbackOutcome.Passed)
        {
            body.Children.Add(Heading(TcoText.Get("The new slice passed the safety check"), "#2E7D32"));
            body.Children.Add(Text(TcoText.Format("Turned off: %1%. Export or send the file again; it is checked again.", TcoSwitchNames.Names(record.TurnedOff))));
            AddSession();
            buttons.Children.Add(CloseButton(TcoText.Get("Close")));
            return;
        }
        string reason = record.Outcome switch
        {
            TcoFallbackOutcome.StillBlocked => TcoText.Get("The new slice still fails the safety check"),
            TcoFallbackOutcome.NotApplied => TcoText.Get("Not applied: the new file still uses advanced or experimental options"),
            TcoFallbackOutcome.ResliceFailed => TcoText.Get("Slicing again failed"),
            _ => TcoText.Get("Cancelled"),
        };
        string detail = record.Message is { Length: > 0 } m ? TcoText.Format(": %1%", m) : "";
        if (record.Verdict is { Allowed: false } verdict) ShowBlocked(verdict, reason + detail);
        else ShowBlocked(null, reason + detail);
    }

    private void ShowBlocked(TcoUploadVerdict? verdict, string headline)
    {
        body.Children.Clear(); buttons.Children.Clear();
        body.Children.Add(Heading(headline, "#C62828"));
        if (verdict is not null)
        {
            body.Children.Add(Text(TcoUploadBlockedWindow.Explanation(verdict)));
            if (!string.IsNullOrWhiteSpace(verdict.Message)) body.Children.Add(TcoUploadBlockedWindow.Technical(verdict.Message));
            if (verdict.NonOverridableRules.Length != 0)
                body.Children.Add(Text(TcoText.Format("Rules that cannot be overridden: %1%", string.Join(", ", verdict.NonOverridableRules)), "TcoFallbackNonOverridable", "#C62828"));
            if (verdict.Failures.Length != 0)
            {
                var list = new StackPanel { Spacing = 2 };
                foreach (var f in verdict.Failures.Take(MaximumListedFailures))
                    list.Children.Add(Text(TcoUploadBlockedWindow.FindingText(f)));
                if (verdict.Failures.Length > MaximumListedFailures) list.Children.Add(Text(TcoUploadBlockedWindow.MoreText(verdict.Failures.Length - MaximumListedFailures)));
                body.Children.Add(new ScrollViewer { Content = list, MaxHeight = 320 });
            }
        }
        body.Children.Add(Text(TcoText.Get("The output stays blocked; there is no \"send anyway\". You can export a diagnostics package to report the problem.")));
        AddSession();
        if (diagnostics is not null)
        {
            var bundle = new Button { Name = "TcoFallbackDiagnostics", Content = TcoText.Get("Export diagnostics…") };
            bundle.Click += async (_, _) => await diagnostics();
            buttons.Children.Add(bundle);
        }
        buttons.Children.Add(CloseButton(TcoText.Get("Close")));
    }

    private void AddSession()
    {
        var off = sessionForcedOff();
        if (off.Count != 0) body.Children.Add(Text(TcoText.Format("Turned off for this session: %1%", TcoSwitchNames.Names(off)), "TcoFallbackSession", "#555555"));
    }

    private Button CloseButton(string text)
    {
        var close = new Button { Name = "TcoFallbackClose", Content = text };
        close.Click += (_, _) => Close();
        return close;
    }
    // A local Foreground of null would override the inherited brush and hide the text, so only set it when given.
    private static TextBlock Heading(string text, string? color = null) =>
        Colored(new() { Text = text, FontWeight = FontWeight.SemiBold, FontSize = 14, TextWrapping = TextWrapping.Wrap }, color);
    private static TextBlock Text(string text, string? name = null, string? foreground = null) =>
        Colored(new() { Text = text, Name = name, TextWrapping = TextWrapping.Wrap }, foreground);
    private static TextBlock Colored(TextBlock block, string? color)
    {
        if (color is not null) block.Foreground = Brush.Parse(color);
        return block;
    }
}
