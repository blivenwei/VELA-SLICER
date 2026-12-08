using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Vela.Application.DimensionCalibration;
using Vela.Desktop.Notifications;
namespace Vela.Desktop;

// Dimension calibration in the slice result: when calibration was meant to apply but this slice is uncalibrated, a red banner
// over the preview says so with a plain reason. Objects that did not take calibration, and plate-wide shrinkage outcomes,
// are slicing warning cards. The parameter pages show the values the engine actually used.
public sealed partial class MainWindow
{
    internal const string DimCalNotAppliedTitle = "Dimension calibration was not applied to this slice";
    internal const string DimCalFromCalibration = "From dimension calibration: {0}";
    internal const string DimCalWhenSlicing = "Applied by dimension calibration when slicing";
    private Border? dimCalBanner;
    private TextBlock? dimCalBannerText;
    private Panel? seriousWarnings;
    private Guid? dimCalDismissedJob, shownDimCalJob;
    internal Border? DimensionCalibrationBanner => dimCalBanner;
    internal TextBlock? DimensionCalibrationBannerText => dimCalBannerText;

    private bool dimCalInitialized;

    private void InitializeDimensionCalibration()
    {
        if (dimCalInitialized) return;
        dimCalInitialized = true;
        editor.UseDimensionCalibrationCatalog();
        // A calibration save may have written a new user filament preset ("name 已校准"): the slot boxes read the preset list again.
        editor.DimensionCalibrationChanged += () => Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (!closing) { MarkPresetCatalogStale(); RefreshScene(); } });
    }

    private Control CreateSeriousWarnings()
    {
        var white = Brushes.White;
        var title = new TextBlock { Name = "DimCalBannerTitle", FontSize = 14, Foreground = white, FontWeight = FontWeight.SemiBold,
            Text = LocalText.Get(DimCalNotAppliedTitle), TextWrapping = TextWrapping.Wrap };
        dimCalBannerText = new TextBlock { Name = "DimCalBannerText", FontSize = 14, Foreground = white, TextWrapping = TextWrapping.Wrap };
        var dismiss = new Button { Name = "DimCalBannerDismiss", Content = "×", FontSize = 18, Foreground = white, VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center, Padding = new Thickness(6, 0), Background = Brushes.Transparent, BorderThickness = new Thickness(0) };
        ToolTip.SetTip(dismiss, LocalText.Get("Close"));
        dismiss.Click += (_, _) => { dimCalDismissedJob = shownDimCalJob; if (dimCalBanner is not null) dimCalBanner.IsVisible = false; UpdateSeriousWarningsVisibility(); };
        DimensionCalibrationDismissButton = dismiss;
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 7.5), Children = { title, dimCalBannerText } };
        var sign = new TextBlock { Text = "!", FontWeight = FontWeight.Bold, FontSize = 18, Foreground = white,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("8,47,*,41"), MinHeight = 45 };
        Grid.SetColumn(sign, 1); row.Children.Add(sign);
        Grid.SetColumn(texts, 2); row.Children.Add(texts);
        Grid.SetColumn(dismiss, 3); row.Children.Add(dismiss);
        var red = NotificationStackView.ErrorBrush;
        dimCalBanner = new Border { Name = "DimCalBanner", Child = row, IsVisible = false, BorderThickness = new Thickness(1), Background = red, BorderBrush = red,
            CornerRadius = new CornerRadius(4), Width = NotificationStackView.CardWidth, BoxShadow = BoxShadows.Parse("0 1 4 0 #33000000") };
        var conflict = CreateSliceConflictBanner();
        seriousWarnings = new StackPanel { Name = "SeriousWarnings", Spacing = NotificationStackView.Gap, IsVisible = false, Children = { dimCalBanner, conflict } };
        conflict.PropertyChanged += (_, e) => { if (e.Property == IsVisibleProperty) UpdateSeriousWarningsVisibility(); };
        return seriousWarnings;
    }

    private void UpdateSeriousWarningsVisibility()
    {
        if (seriousWarnings is not null) seriousWarnings.IsVisible = dimCalBanner?.IsVisible == true || sliceConflictBanner?.IsVisible == true;
    }

    private void UpdateDimensionCalibrationBanner()
    {
        var preview = editor.CurrentPreview;
        ApplyDimensionCalibrationBanner(IsPreviewMode, preview?.JobId, preview?.DimensionCalibration);
    }

    internal void ApplyDimensionCalibrationBanner(bool previewMode, Guid? job, DimCalSliceOutcome? outcome)
    {
        if (dimCalBanner is null || dimCalBannerText is null) return;
        var show = !closing && previewMode && outcome is { NotApplied: true } && job is not null && dimCalDismissedJob != job;
        if (show) dimCalBannerText.Text = DimCalNotAppliedReason(outcome!);
        if (show && !dimCalBanner.IsVisible) SlicingProgressCard.Hide();
        dimCalBanner.IsVisible = show;
        shownDimCalJob = show ? job : null;
        UpdateSeriousWarningsVisibility();
    }
    internal Button? DimensionCalibrationDismissButton { get; private set; }

    /// <summary>The plain reason of an uncalibrated slice.</summary>
    internal static string DimCalNotAppliedReason(DimCalSliceOutcome outcome)
    {
        if (outcome.PlateOutcome == "fallback")
            return string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get("Slicing with dimension calibration did not succeed ({0}), so this slice is uncalibrated."),
                LocalText.Get(outcome.FallbackReason switch
                {
                    "E-SLC-SHRINK-OUTSIDE" or "E-SLC-PARTLY-OUTSIDE-BED" or "E-SLC-OUTSIDE-BED" => "the calibrated size no longer fits the print area",
                    { } code when code.StartsWith("E-SLC-TOO-TALL", StringComparison.Ordinal) => "the calibrated size no longer fits the print area",
                    "ELEPHANT_FOOT_LAYERS" => "the elephant foot setting cannot be used",
                    "E-CLI-001" => "the sliced file did not pass the safety check",
                    "internal-mismatch" => "an internal check did not agree",
                    _ => "a slicing error",
                }));
        if (outcome.Table == "table-invalid") return LocalText.Get("The dimension calibration data is wrong, so it was not applied.");
        return LocalText.Get(outcome.AppReason switch
        {
            DimCalAppReason.CapabilityMissing => "The current slicing engine does not support dimension calibration.",
            DimCalAppReason.BuildFailed => "The dimension calibration data could not be prepared.",
            _ => "The slicing engine did not report dimension calibration.",
        });
    }

    internal static IEnumerable<Notification> DimensionCalibrationCards(DimCalSliceOutcome? outcome, Func<int, string> objectName)
    {
        if (outcome is null || outcome.PlateOutcome == "fallback") yield break;
        Notification Card(string key, string text) => new() { Kind = NotificationKind.SlicingWarning, Level = NotificationLevel.Warning, Key = "dimcal-" + key, Text = text };
        // No card for "no-result": an uncalibrated filament and head is the normal state.
        foreach (var group in outcome.Objects.Where(o => !o.Applied && o.Reason is not (null or "not-on-plate" or "fallback" or "no-result")).GroupBy(o => o.Reason!))
        {
            var text = group.Key switch
            {
                "painted" => "Objects with multi-colour painting do not use dimension calibration",
                "inconsistent" => "The calibration values of the parts of these objects disagree; not applied",
                "mixed" => "Objects whose outer wall uses a mixed filament do not use dimension calibration",
                "region-overrides" => "These objects change layer height, line width, wall count or outer wall speed locally; not applied",
                "invalid-value" => "The calibration values of these objects cannot be used; not applied",
                _ => null,
            };
            if (text is null) continue;
            var names = string.Join(", ", group.Select(o => o.SceneIndex >= 0 ? objectName(o.SceneIndex) : "#" + o.Object).Distinct());
            yield return Card(group.Key, LocalText.Get(text) + ": " + names);
        }
        if (outcome.PlateOutcome == "xy-mismatch")
            yield return Card("xy-mismatch", LocalText.Get("The objects on the plate need different XY shrinkage, so XY shrinkage is not compensated this time"));
        else if (outcome.PlateOutcome == "z-preset-mismatch")
            yield return Card("z-preset-mismatch", LocalText.Get("The Z shrinkage presets of the filaments on the plate differ, so neither XY nor Z shrinkage is compensated this time"));
    }

    /// <summary>The parameter page note of <paramref name="key"/>: the value the engine used, or that slicing will apply
    /// calibration while there is no current result. Nothing for a value the user set on the object.</summary>
    internal string? DimensionCalibrationNote(string key)
    {
        if (key is "xy_contour_compensation" or "xy_hole_compensation" or "elefant_foot_compensation")
        {
            if (processParameterTarget is not { VolumeIndex: -1 } target) return null;
            var plate = editor.DimensionCalibrationPlate();
            if (plate is { Requested: true, NotApplied: false } && plate.PlateOutcome is not null)
            {
                var result = editor.DimensionCalibrationFor(target.ObjectIndex);
                return result is { Applied: true } && result.Values.TryGetValue(key, out var value) && !result.Manual.Contains(key)
                    ? string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get(DimCalFromCalibration), value) : null;
            }
            return editor.CurrentPreview is null && editor.HasDimensionCalibrationData && editor.DimensionCalibrationSupported ? LocalText.Get(DimCalWhenSlicing) : null;
        }
        if (key == "filament_shrink")
        {
            var plate = editor.DimensionCalibrationPlate();
            if (plate is { Requested: true, NotApplied: false, PlateOutcome: "applied" or "xy-mismatch", PlateShrink: { } shrink })
                return string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get(DimCalFromCalibration), shrink + "%");
            return editor.CurrentPreview is null && editor.HasDimensionCalibrationData && editor.DimensionCalibrationSupported ? LocalText.Get(DimCalWhenSlicing) : null;
        }
        return null;
    }
}
