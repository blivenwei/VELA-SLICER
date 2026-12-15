using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application;
namespace Vela.Desktop;

// A converted project with more filaments than the U1 has tool heads (EditorSession.FilamentMergeProvider): the user picks
// the head of every source filament, starting from the default merge of the closest colours. The dialog follows Lix's
// "Sync Filament Information" and "Filament grouping" dialogs and uses their catalog strings; OK converts with the mapping,
// Cancel or closing does not open the file. Appending (request.Targets): the same dialog maps the added objects' filaments
// onto the project's own, whose colours stay; the defaults are 2.4.1's nearest colour (U1FilamentMerge.NearestTargets).
// Cancel or closing adds nothing.
public sealed partial class MainWindow
{
    // Strings not in the catalog are in supplements/ui3.json ("Tool head", not the catalog's "Toolhead"). The head boxes and the
    // summary name the heads "Head 1…4" like the head cards of the sidebar (not "Extruder 1", Orca's name of the extruder pages).
    internal const string FilamentMergeText = "This project uses %1% filaments; the Snapmaker U1 has %2% tool heads. Choose the tool head of each filament: filaments on one tool head print with that head's filament and colour.";
    // What prints with a filament, in English singular or plural (Chinese has one form): its parts and faces; a filament only painted
    // onto other parts shows its painted faces; parts that are also painted elsewhere add the painted share.
    internal const string FilamentUsePart = "%1% part";
    internal const string FilamentUseParts = "%1% parts";
    internal const string FilamentUseFace = "%1% face";
    internal const string FilamentUseFaces = "%1% faces";
    internal const string FilamentUsePaintedFace = "%1% painted face";
    internal const string FilamentUsePaintedFaces = "%1% painted faces";
    internal const string FilamentUsePaintedShare = "%1% (%2% painted)";
    internal const string FilamentUseNone = "Not used";
    internal const string FilamentMergeHeadText = "Head %1%";
    internal const string FilamentMergeResult = "Tool heads:";
    internal const string FilamentMergeHeadColumn = "Tool head";
    internal const string FilamentLabel = "Filament %1%";
    internal const string ConvertedMerged = "Filaments sharing a tool head:";
    internal const string ColourNameContext = "Colour name";
    internal const string ConversionCancelledText = "Not opened: the conversion to the Snapmaker U1 was cancelled.";
    internal const string FilamentAppendText = "The objects being added come with %1% filaments; this project has %2%. Choose the project filament that prints each of them.";
    internal const string FilamentAppendColumn = "Project filament";
    internal const string FilamentAppendResult = "Project filaments:";
    internal const string FilamentMergeOpenDefault = "Open with the default grouping";
    internal const string FilamentMergeOpenDefaultTip = "Opens the project with the grouping shown when this dialog opened: unused filaments join another one first, then filaments of the same type, then the closest colours; filament 1 stays on tool head 1. Afterwards each part can be given another filament in the object list.";

    internal Func<U1FilamentMergeRequest, Task<int[]?>>? FilamentMergeAction { get; set; }

    internal static string MergeHeadName(int head) => Lix(FilamentMergeHeadText, (head + 1).ToString(CultureInfo.InvariantCulture));

    internal static string FilamentUse(U1MergeSource source)
    {
        static string Count(long n, string one, string many) => Lix(n == 1 ? one : many, n.ToString("N0", CultureInfo.InvariantCulture));
        if (source.Parts == 0 && source.Faces == 0) return LocalText.Get(FilamentUseNone);
        if (source.Parts == 0) return Count(source.Faces, FilamentUsePaintedFace, FilamentUsePaintedFaces);
        var text = Count(source.Parts, FilamentUsePart, FilamentUseParts) + " · " + Count(source.Faces, FilamentUseFace, FilamentUseFaces);
        return source.PaintedFaces > 0 ? Lix(FilamentUsePaintedShare, text, source.PaintedFaces.ToString("N0", CultureInfo.InvariantCulture)) : text;
    }

    private void AttachFilamentMerge() =>
        editor.FilamentMergeProvider = request =>
        {
            var call = Cli.CliCall.Current;   // a command's flow keeps its marker across the dispatcher hop
            return Dispatcher.UIThread.InvokeAsync(() => Cli.CliCall.Flow(call, () =>
                closing ? Task.FromResult<int[]?>(null)
                : (FilamentMergeAction ?? (r => ShowModal(BuildFilamentMergeDialog(r))))(request)));
        };

    internal static string ColourLabel(string colour)
    {
        var name = U1FilamentMerge.ColourName(colour);
        return (name.Length == 0 ? "" : LocalText.Get(name, ColourNameContext) + " ") + colour.ToUpperInvariant();
    }

    private static Border Swatch(string colour, string? name = null)
    {
        IBrush brush;
        try { brush = Brush.Parse(colour.Length == 9 ? colour[..7] : colour); } catch (FormatException) { brush = Brushes.Transparent; }
        return new Border { Width = 18, Height = 18, CornerRadius = new CornerRadius(3), Background = brush, BorderBrush = Brushes.Gray,
            BorderThickness = new Thickness(1), VerticalAlignment = VerticalAlignment.Center, Name = name };
    }

    internal static (Window Window, Task<int[]?> Heads) BuildFilamentMergeDialog(U1FilamentMergeRequest request)
    {
        var result = new TaskCompletionSource<int[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new Window { Title = LocalText.Get("Filament grouping"), Name = "FilamentMergeDialog", Width = 720, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = ShellStyles.SourceFont, FontSize = 12 };
        var panel = new StackPanel { Margin = new Thickness(20), Spacing = 12 };
        var targets = request.Targets;
        if (request.SourcePath.Length > 0)
            panel.Children.Add(new TextBlock { Text = Path.GetFileName(request.SourcePath), FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Name = "FilamentMergeMessage", TextWrapping = TextWrapping.Wrap,
            Text = Lix(targets is null ? FilamentMergeText : FilamentAppendText, request.Sources.Count.ToString(CultureInfo.InvariantCulture), request.Heads.ToString(CultureInfo.InvariantCulture)) });
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,Auto,Auto,*,Auto,Auto"), Name = "FilamentMergeTable" };
        void Cell(Control control, int row, int column)
        {
            while (grid.RowDefinitions.Count <= row) grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            control.Margin = new Thickness(0, 3, 14, 3); control.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(control, row); Grid.SetColumn(control, column); grid.Children.Add(control);
        }
        TextBlock Header(string text) => new() { Text = LocalText.Get(text), Foreground = Brushes.Gray, FontSize = 11 };
        Cell(Header("Color"), 0, 1); Cell(Header("Type"), 0, 2); Cell(Header("Preset"), 0, 3); Cell(Header(targets is null ? FilamentMergeHeadColumn : FilamentAppendColumn), 0, 5);
        var heads = Enumerable.Range(0, request.Heads).Select(MergeHeadName).ToArray();
        string TargetName(int i) => Lix(FilamentLabel, (i + 1).ToString(CultureInfo.InvariantCulture));
        var targetItems = targets?.Select((t, i) => (Index: i, t.Colour)).ToArray();
        var targetTemplate = new FuncDataTemplate<(int Index, string Colour)>((t, _) =>
        {
            var item = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            item.Children.Add(Swatch(t.Colour));
            item.Children.Add(new TextBlock { Text = TargetName(t.Index), VerticalAlignment = VerticalAlignment.Center });
            return item;
        });
        var boxes = new List<ComboBox>();
        var summary = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Name = "FilamentMergeSummary" };
        void Summarize()
        {
            summary.Children.Clear();
            summary.Children.Add(new TextBlock { Text = LocalText.Get(targets is null ? FilamentMergeResult : FilamentAppendResult), Foreground = Brushes.Gray, VerticalAlignment = VerticalAlignment.Center });
            var map = boxes.Select(b => Math.Max(0, b.SelectedIndex)).ToArray();
            foreach (var group in U1FilamentMerge.Groups(request.Sources, map))
            {
                var item = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
                item.Children.Add(new TextBlock { Text = targets is null ? MergeHeadName(group.Head - 1) : TargetName(group.Head - 1), VerticalAlignment = VerticalAlignment.Center });
                item.Children.Add(Swatch(targets is null ? group.Sources[0].Colour : targets[group.Head - 1].Colour, "FilamentMergeHeadColour" + group.Head));
                item.Children.Add(new TextBlock { Text = "← " + string.Join(" + ", group.Sources.Select(s => s.Slot).Order()), VerticalAlignment = VerticalAlignment.Center,
                    Name = "FilamentMergeHeadSources" + group.Head });
                summary.Children.Add(item);
            }
        }
        for (var i = 0; i < request.Sources.Count; i++)
        {
            var source = request.Sources[i];
            var row = i + 1;
            Cell(new TextBlock { Text = Lix(FilamentLabel, source.Slot.ToString(CultureInfo.InvariantCulture)) }, row, 0);
            var colour = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            colour.Children.Add(Swatch(source.Colour));
            colour.Children.Add(new TextBlock { Text = ColourLabel(source.Colour), VerticalAlignment = VerticalAlignment.Center });
            Cell(colour, row, 1);
            Cell(new TextBlock { Text = source.Type }, row, 2);
            Cell(new TextBlock { Text = source.Preset, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 220 }, row, 3);
            Cell(new TextBlock { Foreground = Brushes.Gray, Text = FilamentUse(source), Name = "FilamentMergeUse" + source.Slot }, row, 4);
            var box = targetItems is null
                ? new ComboBox { ItemsSource = heads, SelectedIndex = request.DefaultHeads[i], MinWidth = 90, Name = "FilamentMergeHead" + source.Slot }
                : new ComboBox { ItemsSource = targetItems, ItemTemplate = targetTemplate, SelectedIndex = request.DefaultHeads[i], MinWidth = 110, Name = "FilamentMergeHead" + source.Slot };
            box.SelectionChanged += (_, _) => Summarize();
            boxes.Add(box);
            Cell(box, row, 5);
        }
        panel.Children.Add(new ScrollViewer { Content = grid, MaxHeight = 440, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, Name = "FilamentMergeScroll" });
        Summarize();
        panel.Children.Add(summary);
        var buttons = ShellStyles.DialogButtonRow(8);
        var reset = new Button { Content = LocalText.Get("Reset"), Padding = new Thickness(14, 4), Name = "FilamentMergeReset" };
        reset.Click += (_, _) => { for (var i = 0; i < boxes.Count; i++) boxes[i].SelectedIndex = request.DefaultHeads[i]; };
        var ok = new Button { Content = LocalText.Get("OK"), Padding = new Thickness(14, 4), Name = "FilamentMergeOk", IsDefault = true,
            Background = ShellStyles.Accent, Foreground = Brushes.White };
        ok.Click += (_, _) => { result.TrySetResult(boxes.Select(b => Math.Max(0, b.SelectedIndex)).ToArray()); window.Close(); };
        var cancel = new Button { Content = LocalText.Get("Cancel"), Padding = new Thickness(14, 4), Name = "FilamentMergeCancel", IsCancel = true };
        cancel.Click += (_, _) => { result.TrySetResult(null); window.Close(); };
        if (targets is null)
        {
            var openDefault = new Button { Content = LocalText.Get(FilamentMergeOpenDefault), Padding = new Thickness(14, 4), Name = "FilamentMergeOpenDefault" };
            ToolTip.SetTip(openDefault, LocalText.Get(FilamentMergeOpenDefaultTip));
            openDefault.Click += (_, _) => { result.TrySetResult(request.DefaultHeads.ToArray()); window.Close(); };
            buttons.Children.Add(openDefault);
        }
        buttons.Children.Add(reset); buttons.Children.Add(ok); buttons.Children.Add(cancel);
        panel.Children.Add(buttons);
        window.Closed += (_, _) => result.TrySetResult(null);
        window.Content = panel;
        return (window, result.Task);
    }
}
