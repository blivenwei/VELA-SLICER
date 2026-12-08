using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application;
using Vela.Application.Calibration;
using Vela.Application.DimensionCalibration;
using Vela.Contracts;

namespace Vela.Desktop.Calibration;

/// <summary>What a calibration suite view needs from its window: the dimension calibration host (busy card, new project tab) plus the
/// dialog and link launchers.</summary>
internal sealed class CalibrationSuiteHost
{
    public required DimCalViewHost Common { get; init; }
    public required Func<Window, Task> ShowDialog { get; init; }
    public required Action<string> OpenUrl { get; init; }
}

/// <summary>
/// One calibration of the suite: what it is for, "Start…" (the parameter dialog, then a new project tab with the calibration model and
/// settings) and the original's guide link.
/// </summary>
internal sealed class CalibrationSuiteView : StackPanel
{
    private readonly CalibrationSuiteHost host;
    private readonly CalibrationTest kind;
    private readonly TextBlock status = DimensionCalibrationView.Note("");
    private bool running;

    /// <summary>The guide pages of the original's dialogs (each dialog's Wiki button).</summary>
    internal static string GuideUrl(CalibrationTest kind) => "https://www.orcaslicer.com/wiki/" + kind switch
    {
        CalibrationTest.Temperature => "temp_calib",
        CalibrationTest.MaxVolumetricSpeed => "volumetric_speed_calib",
        CalibrationTest.PressureAdvance => "pressure_advance_calib",
        CalibrationTest.FlowRatio => "flow_ratio_calib",
        CalibrationTest.Retraction => "retraction_calib",
        CalibrationTest.Cornering => "cornering_calib",
        CalibrationTest.Vfa => "vfa_calib",
        _ => "input_shaping_calib",
    };

    internal const string GuideIndexUrl = "https://www.orcaslicer.com/wiki/calibration_guide";

    public CalibrationSuiteView(CalibrationSuiteHost host, CalibrationTest kind, string title, string description)
    {
        this.host = host;
        this.kind = kind;
        Name = "CalibrationSuite_" + kind;
        Spacing = 12;
        Margin = new Thickness(24, 16, 24, 24);
        MaxWidth = 720;
        HorizontalAlignment = HorizontalAlignment.Left;
        Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeight.SemiBold, Foreground = ShellStyles.Ink });
        Children.Add(new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap, Foreground = ShellStyles.Ink });
        Children.Add(DimensionCalibrationView.Note(Tr("The calibration model is placed in a new project tab with the settings the test needs; slice and print it there.")));
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        var start = DimensionCalibrationView.Primary(Tr("Start…"), "CalibrationSuiteStart_" + kind);
        start.Click += async (_, _) => await StartAsync(start);
        row.Children.Add(start);
        var guide = new Button { Content = Tr("Guide"), Name = "CalibrationSuiteGuide_" + kind, Padding = new Thickness(12, 4) };
        guide.Click += (_, _) => host.OpenUrl(GuideUrl(kind));
        row.Children.Add(guide);
        Children.Add(row);
        status.Name = "CalibrationSuiteStatus_" + kind;
        Children.Add(status);
    }

    private static string Tr(string text) => LocalText.Get(text);

    private async Task StartAsync(Button start)
    {
        if (running) return;
        running = true;
        start.IsEnabled = false;
        try
        {
            var request = await CalibrationDialogs.AskAsync(kind, host.Common.Editor, host.ShowDialog);
            if (request is null) return;
            var common = host.Common;
            if (common.ProjectTabsFull()) { status.Text = Tr("All project tabs are in use; close one first."); return; }
            using var cancel = new CancellationTokenSource();
            var busy = common.BeginBusy(Tr("Generating the calibration project…"), cancel.Cancel);
            var created = await common.CreatePieceSession();
            if (!created.IsSuccess) { common.FailBusy(busy, created.Message ?? created.ErrorCode.ToString()); return; }
            var (piece, finish) = created.Value;
            CalibrationOutcome outcome;
            try { outcome = await CalibrationSuite.GenerateAsync(common.Editor, piece, request, cancel.Token); }
            catch (OperationCanceledException) { outcome = new(new(ErrorCode.Cancelled), false); }
            Vela.Application.Diagnostics.AppLog.Info("calibration", kind + ": " + outcome.Result.ErrorCode + " " + outcome.Result.Message + " calib=" + outcome.CalibText);
            if (!outcome.TabKept)
            {
                await finish(false);
                common.EndBusy(busy);
                if (outcome.Result.ErrorCode != ErrorCode.Cancelled) status.Text = outcome.Result.Message ?? outcome.Result.ErrorCode.ToString();
                return;
            }
            await finish(true);
            common.EndBusy(busy);
            status.Text = outcome.Result.IsSuccess
                ? Tr("The calibration project is in a new project tab.")
                : string.Format(CultureInfo.CurrentCulture, Tr("The new project tab stays, but it is not complete: {0}"), outcome.Result.Message ?? outcome.Result.ErrorCode.ToString());
        }
        finally
        {
            running = false;
            start.IsEnabled = true;
        }
    }
}
