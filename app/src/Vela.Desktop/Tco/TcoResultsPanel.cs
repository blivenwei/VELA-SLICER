using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application.Tco;

namespace Vela.Desktop.Tco;

/// <summary>TCO results panel: time breakdown, heater plan, purge destinations, tower, materials receipt and the lane comparison
/// tab. Read-only, numbers as native gives them. Visible texts are plain language through TcoText; plan numbers and query
/// names stay out of them.</summary>
public sealed class TcoResultsPanel : UserControl, IDisposable
{
    private static readonly IReadOnlyDictionary<string, IBrush> SegmentBrushes = new Dictionary<string, IBrush>
    {
        ["motion_s"] = ThemePalette.Brush("#4E79A7"), ["toolchange_s"] = ThemePalette.Brush("#F28E2B"), ["heat_wait_s"] = ThemePalette.Brush("#E15759"),
        ["purge_s"] = ThemePalette.Brush("#76B7B2"), ["tower_wall_s"] = ThemePalette.Brush("#59A14F"), ["tower_z_s"] = ThemePalette.Brush("#EDC948"),
        ["preextrude_s"] = ThemePalette.Brush("#B07AA1"), ["start_sequence_s"] = ThemePalette.Brush("#9C755F"),
    };
    private static readonly IReadOnlyDictionary<string, IBrush> HeaterBrushes = new Dictionary<string, IBrush>
    {
        ["print"] = ThemePalette.Brush("#59A14F"), ["hold"] = ThemePalette.Brush("#F28E2B"), ["idle"] = Brush.Parse("#BAB0AC"),
        ["standby"] = ThemePalette.Brush("#4E79A7"), ["heating"] = ThemePalette.Brush("#E15759"),
    };
    private const double BarWidth = 220;
    private static readonly IReadOnlyDictionary<string, string> HeaterLabels = new Dictionary<string, string>
    {
        ["print"] = "Printing", ["hold"] = "Keeping warm", ["idle"] = "Idle", ["standby"] = "Cooled while waiting", ["heating"] = "Heating up",
    };
    private static readonly IReadOnlyDictionary<string, string> FieldLabels = new Dictionary<string, string>
    {
        ["family_id"] = "Material family", ["parked_temperature_c"] = "Waiting temperature (°C)", ["hold_threshold_s"] = "Keep-warm limit (s)",
        ["drip_observations"] = "Drip observations",
    };
    private const double ProfileWidth = 300, ProfileHeight = 170;
    private const double PlotLeft = 36, PlotRight = 12, PlotTop = 18, PlotBottom = 34;
    private static readonly IBrush ClassicBrush = Brush.Parse("#BAB0AC");
    private static readonly IBrush LaneBrush = ThemePalette.Brush("#4E79A7");
    private static readonly IBrush LaneFill = Brush.Parse("#594E79A7");
    private static readonly IBrush AxisBrush = ThemePalette.Brush("#666666");
    private readonly TcoResultsViewModel model;
    private readonly Expander expander;
    private readonly StackPanel body;
    private readonly StackPanel laneBody;
    private readonly TabItem laneTab, resultsTab;
    private readonly TabControl tabs;
    // The lane tower is put away, so its comparison tab shows only in debug mode (null: always shown).
    private readonly Func<bool>? showLaneComparison;
    private readonly TextBlock status;
    private bool disposed;
    private bool presentationActive = true, presentationDirty;
    public bool PresentationActive
    {
        get => presentationActive;
        set { presentationActive = value; if (value && presentationDirty) Render(); }
    }

    public TcoResultsViewModel Model => model;
    public bool IsExpanded { get => expander.IsExpanded; set => expander.IsExpanded = value; }

    /// <param name="showLaneComparison">Whether the prime tower comparison tab is shown (read at every render); null: always.</param>
    public TcoResultsPanel(TcoResultsViewModel model, Func<bool>? showLaneComparison = null)
    {
        Dispatcher.UIThread.VerifyAccess();
        this.model = model;
        this.showLaneComparison = showLaneComparison;
        Name = "TcoResultsPanel"; FontFamily = ShellStyles.SourceFont; FontSize = 12;
        status = new TextBlock { Name = "TcoResultsStatus", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(12, 2), Foreground = ThemePalette.Brush("#666666") };
        body = new StackPanel { Spacing = 4, Margin = new Thickness(12, 2) };
        laneBody = new StackPanel { Name = "TcoLaneComparison", Spacing = 4, Margin = new Thickness(12, 2) };
        laneTab = Tab(T("Prime tower comparison"), laneBody, "TcoLaneTab");
        resultsTab = Tab(T("Results"), body, "TcoResultsTab");
        tabs = new TabControl { Name = "TcoResultsTabs", FontSize = 12, Items = { resultsTab, laneTab } };
        expander = new Expander { Header = T("Multi-color optimization results"), HorizontalAlignment = HorizontalAlignment.Stretch, Content = new StackPanel { Children = { status, tabs } } };
        expander.PropertyChanged += (_, e) =>
        {
            if (e.Property != Expander.IsExpandedProperty || disposed) return;
            _ = model.SetExpandedAsync(expander.IsExpanded);
        };
        Content = expander;
        model.Changed += OnChanged;
        Render();
    }

    private static string T(string source) => TcoText.Get(source);
    private static string F(string source, params string[] values) => TcoText.Format(source, values);
    private static string N(double value, string format) => value.ToString(format, CultureInfo.InvariantCulture);

    public void RefreshLanguage()
    {
        if (disposed) return;
        expander.Header = T("Multi-color optimization results"); laneTab.Header = T("Prime tower comparison"); resultsTab.Header = T("Results");
        Render();
    }

    public void RefreshLaneComparisonVisibility() { if (!disposed) Render(); }

    private void OnChanged()
    {
        if (disposed) return;
        if (Dispatcher.UIThread.CheckAccess()) Render(); else Dispatcher.UIThread.Post(Render);
    }

    private void Render()
    {
        if (disposed) return;
        if (!presentationActive) { presentationDirty = true; return; }
        presentationDirty = false;
        body.Children.Clear();
        laneBody.Children.Clear();
        laneTab.IsVisible = showLaneComparison?.Invoke() ?? true;
        if (!laneTab.IsVisible && ReferenceEquals(tabs.SelectedItem, laneTab)) tabs.SelectedItem = resultsTab;
        status.Text = model.State switch
        {
            TcoResultsState.NoJob => T("No multi-color results yet: slice first."),
            TcoResultsState.Loading => T("Reading the results…"),
            TcoResultsState.Stale => T(TcoResultsViewModel.StaleMessage),
            TcoResultsState.Error => F("Some results could not be read (%1%)", model.Message ?? ""),
            _ => model.Warnings.Count == 0 || !DebugSettings.Enabled ? null : string.Join("\n", model.Warnings),   // debug-only (D-UI-029)
        };
        status.IsVisible = !string.IsNullOrEmpty(status.Text);
        // Stale results stay visible but greyed out.
        body.Opacity = laneBody.Opacity = model.State == TcoResultsState.Stale ? 0.4 : 1.0;
        if (model.PrintSummary is { } summary) RenderSummary(summary);
        if (model.TimeBreakdown is { } time) RenderTime(time);
        if (model.HeaterPlan is { } heater) RenderHeater(heater);
        if (model.PurgePlan is { } purge) RenderPurge(purge);
        if (model.LaneComparison is { } lane) RenderLane(lane);
        else laneBody.Children.Add(Line(model.Expanded ? T("No prime tower comparison for this slice.") : T("Open this card to read the comparison.")));
    }

    private void RenderTime(TimeBreakdownView t)
    {
        // Unlike the preview legend's slicer estimate, this total contains the start sequence.
        body.Children.Add(Heading(F("Time breakdown %1%", Seconds(t.TotalSeconds)) + " " + LocalText.Get("(including the start sequence)")));
        var bar = new StackPanel { Orientation = Orientation.Horizontal, Height = 12 };
        foreach (var s in t.Segments.Where(s => s.Fraction > 0))
            bar.Children.Add(new Border { Width = Math.Max(1, s.Fraction * BarWidth), Background = SegmentBrushes[s.Key] });
        body.Children.Add(bar);
        foreach (var s in t.Segments) body.Children.Add(Swatch(SegmentBrushes[s.Key], T(s.Label), Seconds(s.Seconds)));
        body.Children.Add(Line(F("Start-up routine from: %1%   Firmware: %2%", t.StartSequenceSource, t.FirmwareFamily)));
        body.Children.Add(Line(EstimateSourceText(model.EstimateSource)));
    }

    /// <summary>Which machine values the U1 time model of this slice used.</summary>
    internal static string EstimateSourceText(Vela.Application.Tco.Switches.TcoEstimateSource source) => source is { PrinterName: { } name, ReadOn: { } date }
        ? F("Machine values from printer %1% (read %2%)", name, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
        : T("Machine values: U1 factory settings");

    private void RenderHeater(HeaterPlanView h)
    {
        body.Children.Add(Heading(F("Nozzle heating plan (up to %1% heating at once)", h.MaxConcurrentHeating.ToString(CultureInfo.InvariantCulture))));
        foreach (var head in h.Heads)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            row.Children.Add(new TextBlock { Text = "T" + head.Head, Width = 24 });
            var track = new Canvas { Width = BarWidth, Height = 10, Background = ThemePalette.Brush("#EEEEEE") };
            foreach (var s in head.Segments)
            {
                var block = new Border { Width = Math.Max(1, s.WidthFraction * BarWidth), Height = 10, Background = HeaterBrushes.GetValueOrDefault(s.State, Brushes.Gray) };
                ToolTip.SetTip(block, $"{HeaterLabel(s.State)} {Seconds(s.StartSeconds)}–{Seconds(s.EndSeconds)} {s.TargetCelsius:0} °C");
                Canvas.SetLeft(block, s.StartFraction * BarWidth);
                track.Children.Add(block);
            }
            row.Children.Add(track);
            body.Children.Add(row);
        }
        var legend = new WrapPanel();
        foreach (var state in HeaterPlanView.States) legend.Children.Add(Swatch(HeaterBrushes[state], HeaterLabel(state), null));
        body.Children.Add(legend);
    }

    private void RenderPurge(PurgePlanView p)
    {
        body.Children.Add(Heading(F("Where the purged filament goes: %1% mm³ / %2% g", N(p.TotalVolumeMm3, "0.###"), N(p.TotalGrams, "0.###"))));
        foreach (var d in p.ByDestination)
            body.Children.Add(Line(F("%1%: %2% times   %3% mm³   %4% g", T(d.Label), d.Count.ToString(CultureInfo.InvariantCulture), N(d.VolumeMm3, "0.###"), N(d.Grams, "0.###"))));
        body.Children.Add(Line(F("Purge into infill (estimate): %1% of %2% tower purges could go into infill (%3%, %4% mm³)",
            p.ShadowHideable.ToString(CultureInfo.InvariantCulture), p.ShadowTowerPrimes.ToString(CultureInfo.InvariantCulture),
            p.ShadowRatio.ToString("P0", CultureInfo.InvariantCulture), N(p.ShadowHideableVolumeMm3, "0.###"))));
    }

    private void RenderSummary(PrintSummaryView s)
    {
        body.Children.Add(Heading(F("Prime tower (%1%)", PrintSummaryView.TowerModeText(s.Tower.Mode, TcoText.Get))));
        if (s.Tower.X is { } x && s.Tower.Y is { } y)
            body.Children.Add(Line(F("Base at (%1%, %2%), %3%×%4% mm, brim %5% mm", N(x, "0.##"), N(y, "0.##"), N(s.Tower.Width ?? 0, "0.##"), N(s.Tower.Depth ?? 0, "0.##"),
                N(s.Tower.BrimWidth ?? 0, "0.##"))));
        // A known code reads in the UI language; only an unknown code shows the native s4_off_message (Chinese).
        string s4 = PrintSummaryView.S4ReasonText(s.Tower.S4OffReason) is var known && known != s.Tower.S4OffReason
            ? PrintSummaryView.S4ReasonText(s.Tower.S4OffReason, TcoText.Get) : s.Tower.S4Text;
        body.Children.Add(Line(s.Tower.S4Active ? PrintSummaryView.S4ReasonText("", TcoText.Get) : F("Tower only on filament-change layers: not used (%1%)", s4)));
        body.Children.Add(Heading(T("Bed leveling only where you print")));
        body.Children.Add(Line(F("Requested: %1%   Limited to the print area: %2%   Probe points: %3%", YesNo(s.BedMesh.Requested), YesNo(s.BedMesh.Limited),
            s.BedMesh.ProbePoints?.ToString(CultureInfo.InvariantCulture) ?? "—")));
        if (s.BedMesh.S9OffReason.Length != 0) body.Children.Add(Line(PrintSummaryView.S9ReasonText(s.BedMesh.S9OffReason, TcoText.Get)));
        if (s.Materials is not { } m) return;
        body.Children.Add(Heading(F("Material settings used (%1%)", m.RegistryVersion)));
        foreach (var b in m.Bindings)
        {
            body.Children.Add(Line(F("Filament %1% → head %2%: %3%", b.Filament.ToString(CultureInfo.InvariantCulture), b.Extruder?.ToString(CultureInfo.InvariantCulture) ?? "—", b.MaterialKey)
                + (b.Status is null ? "" : F(" (%1%)", b.Status))));
            foreach (var f in b.Fields)
                body.Children.Add(Line("　" + F("%1%: %2% → %3%   %4%", FieldLabels.TryGetValue(f.Field, out var field) ? T(field) : f.Field, f.Requested, f.Effective, f.Status)
                    + (f.Reason is null ? "" : F(" (%1%)", f.Reason))));
        }
        if (m.UnboundEntries.Length != 0) body.Children.Add(Line(F("Material entries not used: %1%", string.Join(", ", m.UnboundEntries))));
        if (m.UnboundFilaments.Length != 0) body.Children.Add(Line(F("Filaments without material data: %1%", string.Join(", ", m.UnboundFilaments))));
    }

    private void RenderLane(LaneComparisonView l)
    {
        var lane = laneBody.Children;
        lane.Add(new TextBlock { Name = "TcoLaneGcodeTower", Text = l.TowerText(TcoText.Get), FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        lane.Add(Heading(T("Total")));
        if (l.ClassicBaselineHint is not null)
        {
            // Lane tower in the file: no classic baseline to compare against.
            lane.Add(Line(F("Lane tower %1% mm³ / %2%   of which purge %3% mm³", N(l.TotalMm3, "0.#"), Seconds(l.TotalSeconds), N(l.PurgeMm3, "0.#"))));
            lane.Add(new TextBlock { Name = "TcoLaneClassicHint", Text = T(LaneComparisonView.ClassicBaselineHintText), TextWrapping = TextWrapping.Wrap });
        }
        else
        {
            string classic = l.ClassicMm3 is { } mm3 && l.ClassicSeconds is { } s ? $"{N(mm3, "0.#")} mm³ / {Seconds(s)}" : "—";
            lane.Add(Line(F("Lane tower %1% mm³ / %2%   normal tower %3%", N(l.TotalMm3, "0.#"), Seconds(l.TotalSeconds), classic)));
            lane.Add(Line(F("Volume ratio %1%   of which purge %2% mm³", l.Mm3Ratio is { } ratio ? N(ratio, "0.###") : "—", N(l.PurgeMm3, "0.#"))
                + (l.OffReason.Length == 0 ? "" : "   " + F(l.FromEmitted ? "Reason: %1%" : "Fell back because: %1%", LaneComparisonView.OffReasonLabel(l.OffReason, TcoText.Get)))));
        }
        lane.Add(Heading(F("Towers (%1%)", l.Towers.Length.ToString(CultureInfo.InvariantCulture))));
        foreach (var t in l.Towers)
            lane.Add(Line(F("%1% (T%2%): base %3%×%3% mm at (%4%, %5%), height %6% mm, %7%", t.Group, string.Join("/T", t.Tools), N(t.SideMm, "0.#"), N(t.X, "0.#"), N(t.Y, "0.#"),
                N(t.HeightMm, "0.#"), LaneComparisonView.ZoneLabel(t.Zone, TcoText.Get)) + $"   {N(t.Mm3, "0.#")} mm³ / {Seconds(t.TimeSeconds)}" + (t.Feasible ? "" : "   " + T("does not fit"))));
        RenderProfile(l);
        lane.Add(Heading(T("Shaping push before a head change (old head's filament)")));
        if (l.Ramming.IsEmpty) { lane.Add(Line(T("No head change data for this slice."))); return; }
        lane.Add(Line(F("Total %1% / on the tower %2% mm³", N(l.RammingMm3, "0.###"), N(l.TowerMm3, "0.###"))
            + (l.TowerMm3 > 0 ? F(" (%1%)", (l.RammingMm3 / l.TowerMm3).ToString("P0", CultureInfo.InvariantCulture)) : "")));
        foreach (var r in l.Ramming.Where(r => r.TowerMm3 > 0 || r.RammingMm3 > 0))
            lane.Add(Line(F("Change %1% (T%2%→T%3%): push %4% / on the tower %5% mm³", r.Toolchange.ToString(CultureInfo.InvariantCulture), r.From.ToString(CultureInfo.InvariantCulture),
                r.To.ToString(CultureInfo.InvariantCulture), N(r.RammingMm3, "0.###"), N(r.TowerMm3, "0.###"))
                + (r.RammingShare is { } share ? F(" (%1%)", share.ToString("P0", CultureInfo.InvariantCulture)) : "")));
    }

    // Side profile: depth (x) over z (y) of the classic tower against each lane tower's square column. The scale leaves headroom
    // so no shape touches or leaves the plot, and the canvas clips.
    private void RenderProfile(LaneComparisonView l)
    {
        if (l.Towers.IsEmpty || (l.ClassicProfile.IsEmpty && l.GcodeTower != LaneGcodeTower.Lane)) return;
        var points = l.ClassicProfile.OrderBy(p => p.Z).ToArray();
        double maxZ = Math.Max(points.Length == 0 ? 0 : points[^1].Z, l.Towers.Max(t => t.HeightMm));
        double maxD = Math.Max(points.Length == 0 ? 0 : points.Max(p => p.DepthMm), l.Towers.Max(t => t.SideMm));
        if (maxZ <= 0 || maxD <= 0) return;
        double stepD = NiceStep(maxD * 1.1 / 4), stepZ = NiceStep(maxZ * 1.1 / 4);
        double axisD = Math.Ceiling(maxD * 1.1 / stepD) * stepD, axisZ = Math.Ceiling(maxZ * 1.1 / stepZ) * stepZ;
        double plotW = ProfileWidth - PlotLeft - PlotRight, plotH = ProfileHeight - PlotTop - PlotBottom;
        double X(double d) => PlotLeft + Math.Clamp(d / axisD, 0, 1) * plotW;
        double Y(double z) => PlotTop + plotH - Math.Clamp(z / axisZ, 0, 1) * plotH;
        var canvas = new Canvas { Name = "TcoLaneProfile", Width = ProfileWidth, Height = ProfileHeight, ClipToBounds = true,
            Background = ThemePalette.Brush("#F8F8F8"), HorizontalAlignment = HorizontalAlignment.Left };
        var legend = new WrapPanel();
        if (points.Length != 0)
        {
            var outline = new List<Point> { new(X(0), Y(0)) };
            for (int i = 0; i < points.Length; i++)
            {
                outline.Add(new(X(points[i].DepthMm), Y(points[i].Z)));
                outline.Add(new(X(points[i].DepthMm), Y(i + 1 < points.Length ? points[i + 1].Z : points[i].Z)));
            }
            outline.Add(new(X(0), Y(points[^1].Z)));
            canvas.Children.Add(new Polygon { Name = "TcoLaneProfileClassic", Points = outline, Fill = ClassicBrush });
            legend.Children.Add(Swatch(ClassicBrush, T("Normal tower depth"), null));
        }
        legend.Children.Add(Swatch(LaneFill, T("Lane tower width"), null, LaneBrush));
        foreach (var t in l.Towers)
        {
            var column = new Rectangle { Name = "TcoLaneProfileLane", Width = X(t.SideMm) - X(0), Height = Y(0) - Y(t.HeightMm),
                Fill = LaneFill, Stroke = LaneBrush, StrokeThickness = 1.5 };
            ToolTip.SetTip(column, $"{t.Group} {t.SideMm:0.#} mm × {t.HeightMm:0.#} mm");
            Canvas.SetLeft(column, X(0)); Canvas.SetTop(column, Y(t.HeightMm));
            canvas.Children.Add(column);
        }
        Axes(canvas, axisD, stepD, axisZ, stepZ, X, Y);
        laneBody.Children.Add(Heading(F("Side view (width %1% mm × height %2% mm)", N(maxD, "0.#"), N(maxZ, "0.#"))));
        laneBody.Children.Add(canvas);
        laneBody.Children.Add(legend);
    }

    private static void Axes(Canvas canvas, double axisD, double stepD, double axisZ, double stepZ, Func<double, double> x, Func<double, double> y)
    {
        void Add(Control c, double left, double top) { Canvas.SetLeft(c, left); Canvas.SetTop(c, top); canvas.Children.Add(c); }
        void Tick(Point from, Point to) => canvas.Children.Add(new Line { StartPoint = from, EndPoint = to, Stroke = AxisBrush, StrokeThickness = 1 });
        static TextBlock Label(string text) => new() { Text = text, FontSize = 10, Foreground = AxisBrush };
        Tick(new(x(0), y(0)), new(x(axisD), y(0)));
        Tick(new(x(0), y(0)), new(x(0), y(axisZ)));
        for (int i = 0; i * stepD <= axisD + stepD / 2; i++)
        {
            double d = i * stepD;
            Tick(new(x(d), y(0)), new(x(d), y(0) + 3));
            Add(Label(d.ToString("0.#", CultureInfo.InvariantCulture)), Math.Clamp(x(d) - 6, 0, ProfileWidth - 22), y(0) + 4);
        }
        for (int i = 0; i * stepZ <= axisZ + stepZ / 2; i++)
        {
            double z = i * stepZ;
            Tick(new(x(0) - 3, y(z)), new(x(0), y(z)));
            var label = Label(z.ToString("0.#", CultureInfo.InvariantCulture));
            label.Width = PlotLeft - 6; label.TextAlignment = TextAlignment.Right;
            Add(label, 0, Math.Clamp(y(z) - 7, 0, ProfileHeight - 14));
        }
        Add(Label("z mm"), 4, 0);
        Add(Label(T("depth mm")), (x(0) + x(axisD)) / 2 - 18, y(0) + 18);
    }

    internal static double NiceStep(double raw)
    {
        if (raw <= 0 || double.IsNaN(raw) || double.IsInfinity(raw)) return 1;
        double power = Math.Pow(10, Math.Floor(Math.Log10(raw))), f = raw / power;
        return (f <= 1 ? 1 : f <= 2 ? 2 : f <= 5 ? 5 : 10) * power;
    }

    private static string HeaterLabel(string state) => HeaterLabels.TryGetValue(state, out var label) ? T(label) : state;

    // The theme gives TabItem headers a large font and height; pin them to the 12 px used around them.
    private static TabItem Tab(string header, Control content, string name) => new()
    { Name = name, Header = header, Content = content, FontSize = 12, MinHeight = 26, Padding = new Thickness(8, 3) };

    private static Border Heading(string text) => new()
    { Child = new TextBlock { Text = text, FontWeight = FontWeight.SemiBold }, Background = ThemePalette.Brush("#F8F8F8"), Padding = new Thickness(4, 2), Margin = new Thickness(0, 4, 0, 0) };
    private static TextBlock Line(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
    private static StackPanel Swatch(IBrush brush, string label, string? value, IBrush? outline = null) => new()
    {
        Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(0, 0, 8, 0),
        Children =
        {
            new Border { Width = 10, Height = 10, Background = brush, BorderBrush = outline, BorderThickness = new Thickness(outline is null ? 0 : 1),
                VerticalAlignment = VerticalAlignment.Center },
            new TextBlock { Text = value is null ? label : $"{label} {value}" },
        },
    };
    private static string YesNo(bool value) => value ? T("Yes") : T("No");
    internal static string Seconds(double s)
    {
        var t = TimeSpan.FromSeconds(Math.Round(s));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}h{t.Minutes:00}m{t.Seconds:00}s" : t.TotalMinutes >= 1 ? $"{t.Minutes}m{t.Seconds:00}s" : $"{s:0.#}s";
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true; model.Changed -= OnChanged;
    }
}
