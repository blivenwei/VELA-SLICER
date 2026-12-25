using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Vela.Application;
using Vela.Contracts;

namespace Vela.Desktop;

// The mesh boolean panel (Bambu GLGizmoMeshBoolean layout): union / intersection / difference tabs; the part / object list
// (difference: lists A and B side by side) with its select-all icon; "Keep original models" with the list icons on the right;
// "Keep all painting"; "Entity Only" only when a non-part component is listed; the hint line; Execute and Reset. The app's
// orange replaces Bambu's green; the list title colours are Bambu's set colours, which the 3D view uses for the operands too.
public sealed partial class MainWindow
{
    // ImGui units at Bambu's 15 px panel font: FramePadding (4, 3), so a tab is 20 + 4 x 3 tall, a list title 15 + 4 x 3.
    internal const double BooleanListWidth = 480;
    internal const double BooleanListGap = 12;
    internal const double BooleanTabHeight = 20 + 4 * 3;
    internal const double BooleanTitleHeight = GizmoImGuiFont + 4 * 3;
    internal const double BooleanItemHeight = 20 + 2 * 3;
    internal const double BooleanIcon = 20, BooleanButtonIcon = 28;
    internal const uint BooleanColorA = 0x75CCFF, BooleanColorB = 0xBDEC00;
    internal const string MeshBooleanTextContext = "mesh-boolean";

    private static readonly IBrush BooleanTabBorder = ThemePalette.Brush("#B3B3B3", "#808080");
    private static readonly IBrush BooleanTabHover = ThemePalette.Brush("#E6E6E6", "#4D4D4D");
    private static readonly IBrush BooleanTabInk = ThemePalette.Brush("#323232", "#C8C8C8");
    private static readonly IBrush BooleanListBack = ThemePalette.Brush("#FFFFFF", "#2D2D31");
    private static readonly IBrush BooleanListBorder = ThemePalette.Brush("#DBDBDB", "#4A4A51");
    private static readonly IBrush BooleanSeparator = ThemePalette.Brush("#CCCCCC", "#4A4A4A");
    private static readonly IBrush BooleanGreyInk = ThemePalette.Brush("#A3A3A3", "#6C6C6C");
    private static readonly IBrush BooleanWarningInk = ThemePalette.Brush("#FF6F00");
    private static readonly IBrush BooleanErrorInk = ThemePalette.Brush("#D01B1B", "#FF6B6B");
    private static readonly IBrush BooleanDisabledBack = ThemePalette.Brush("#E6E6E6", "#272727");

    private Button? meshBooleanButton;
    private Border? booleanPanel;
    private Control? booleanSceneHost;
    private StackPanel? booleanListsHost;
    private TextBlock? booleanDifferenceHeader, booleanHintText;
    private ShellIcon? booleanHintIcon;
    private StackPanel? booleanHintRow, booleanEntityRow, booleanListButtons;
    private CheckBox? booleanKeepOriginalBox, booleanKeepPaintBox, booleanEntityOnlyBox;
    private Button? booleanExecute, booleanReset, booleanToA, booleanToB, booleanSwap, booleanDelete;
    private readonly Button[] booleanTabs = new Button[3];

    private bool booleanOpen, booleanRunning, booleanRefreshing;
    private MeshBooleanTarget booleanTarget;
    private int booleanObject = -1, booleanInstance = -1, booleanKeptFrom;
    private MeshBooleanLists booleanLists = new([]);
    private IReadOnlyList<MeshBooleanItem> booleanItems = [];
    private MeshBooleanOperation booleanOperation = MeshBooleanOperation.Union;
    private bool booleanKeepOriginal, booleanEntityOnly = true, booleanKeepPaint = true;
    private (string Text, bool Error)? booleanWarning;
    private SceneSelection? booleanSelection;
    private long booleanRevision;
    private readonly List<long> booleanSteps = [];

    /// <summary>Test seam: the engine call (default EditorSession.MeshBooleanAsync).</summary>
    internal Func<MeshBooleanCommand, CancellationToken, Task<KernelResult>>? MeshBooleanRunner { get; set; }
    internal Task? MeshBooleanOperationTask { get; private set; }
    internal bool MeshBooleanOpen => booleanOpen;
    internal MeshBooleanTarget MeshBooleanTargetMode => booleanTarget;
    internal MeshBooleanLists MeshBooleanListState => booleanLists;
    internal IReadOnlyList<MeshBooleanItem> MeshBooleanItemsShown => booleanItems;
    internal MeshBooleanOperation MeshBooleanOperationShown => booleanOperation;
    internal string? MeshBooleanHintShown => booleanHintRow is { IsVisible: true } ? booleanHintText?.Text : null;
    internal bool MeshBooleanExecuteEnabled => booleanExecute?.IsEnabled == true;
    internal bool MeshBooleanEntityRowShown => booleanEntityRow?.IsVisible == true;

    internal static string BooleanText(string source)
    {
        var bambu = LocalText.Get(source, MeshBooleanTextContext);
        return !ReferenceEquals(bambu, source) && bambu != source ? bambu : LocalText.Get(source);
    }

    /// <summary>An engine message in the panel's language; the mesh defect message carries the part name.</summary>
    internal static string BooleanMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return BooleanText(MeshBooleanText.Failed);
        const string defect = "Unable to perform boolean operation on model meshes. You may fix the meshes and try again.";
        const string reason = "Reason: part \"";
        if (message.StartsWith(defect, StringComparison.Ordinal) && message.IndexOf(reason, StringComparison.Ordinal) is var at and >= 0)
        {
            var name = message[(at + reason.Length)..];
            var end = name.LastIndexOf("\" does not bound a volume.", StringComparison.Ordinal);
            if (end >= 0) name = name[..end];
            return BooleanText(defect) + " " + BooleanText("Reason: part \"%1%\" does not bound a volume.").Replace("%1%", name, StringComparison.Ordinal);
        }
        return BooleanText(message);
    }

    // ---- toolbar, availability ----

    private Button CreateMeshBooleanButton()
    {
        meshBooleanButton = Tool("toolbar_meshboolean", MeshBooleanText.Title, size: 32);
        meshBooleanButton.Name = "MeshBooleanButton";
        meshBooleanButton.Click += (_, _) => ToggleMeshBoolean();
        return meshBooleanButton;
    }

    /// <summary>Why the panel cannot open now (including the app's busy / view rules); null when it can.</summary>
    private string? MeshBooleanReason()
    {
        if (busy || closing || editor.IsSlicing) return LocalText.Get("Wait for the current operation to finish.");
        if (IsPreviewMode || PaintModeActive || CutToolActive) return LocalText.Get("Return to Prepare and finish the active tool first.");
        if (!editor.MeshBooleanServed) return LocalText.Get("This engine does not support this tool yet.");
        var scene = editor.Document.Snapshot().Geometry?.Json;
        if (EditorSession.MeshBooleanMode(scene, editor.Selection).Target == MeshBooleanTarget.None)
            return BooleanText(MeshBooleanText.ObjectModeHint) + "\n" + BooleanText(MeshBooleanText.PartModeHint);
        return null;
    }

    internal void ToggleMeshBoolean()
    {
        if (booleanOpen) { CloseMeshBoolean(); UpdateAvailability(); return; }
        OpenMeshBoolean();
    }

    private void OpenMeshBoolean()
    {
        if (!OpenAfterTransformFlush(OpenMeshBoolean)) return;   // the panel reads the synchronised scene
        if (!CloseOtherModelTools(ModelToolOwner.MeshBoolean, OpenMeshBoolean)) return;
        if (MeshBooleanReason() is { } reason) { status.Text = reason; return; }
        booleanOpen = true; booleanSteps.Clear(); booleanWarning = null;
        booleanKeptFrom = editor.Document.Snapshot().Geometry?.Json is { } json && json.TryGetProperty("objects", out var objects) ? objects.GetArrayLength() : 0;
        if (!InitBooleanLists(open: false)) { CloseMeshBoolean(); return; }
        if (booleanPanel is not null) booleanPanel.IsVisible = true;
        UpdateAvailability();
    }

    /// <summary>Every exit path ends here: the 3D colours and the hidden objects come back.</summary>
    private void CloseMeshBoolean()
    {
        if (!booleanOpen && booleanPanel is not { IsVisible: true }) return;
        booleanOpen = false; booleanTarget = MeshBooleanTarget.None; booleanSelection = null; booleanWarning = null; booleanSteps.Clear();
        booleanLists = new([]); booleanItems = [];
        if (booleanPanel is not null) booleanPanel.IsVisible = false;
        viewport.MeshColorOverride = null;
        if (viewport.ShowOnly is not null && !MeasureActive) viewport.ShowOnly = null;
        if (meshBooleanButton is not null) MarkGizmoButton(meshBooleanButton, false);
        RefreshToolView();
    }

    /// <summary>The lists from the current selection; false when the selection has no mode.</summary>
    private bool InitBooleanLists(bool open)
    {
        var scene = editor.Document.Snapshot().Geometry?.Json;
        var (target, o, i, parts) = EditorSession.MeshBooleanMode(scene, editor.Selection, open);
        if (target == MeshBooleanTarget.None) return false;
        booleanTarget = target; booleanObject = o; booleanInstance = i;
        booleanItems = EditorSession.MeshBooleanItems(scene, editor.Selection, target, o, parts);
        booleanLists = new(booleanItems.Select(x => x.Key).ToArray());
        booleanSelection = editor.Selection; booleanRevision = editor.Document.Revision;
        ApplyBoolean3D(); RefreshBooleanPanel();
        return true;
    }

    /// <summary>From RefreshAdditionalModelTools: the button's state and tooltip; another selection or document while open rebuilds
    /// the lists from it or closes the panel when it no longer has a mode.</summary>
    private void RefreshMeshBooleanAvailability()
    {
        if (meshBooleanButton is not null)
        {
            var reason = booleanOpen ? null : MeshBooleanReason();
            meshBooleanButton.IsEnabled = booleanOpen || reason is null;
            ToolTip.SetTip(meshBooleanButton, BooleanText(MeshBooleanText.Title) + (reason is null ? "" : "\n" + reason));
            ToolTip.SetShowOnDisabled(meshBooleanButton, true);
            MarkGizmoButton(meshBooleanButton, booleanOpen);
        }
        if (!booleanOpen || booleanRunning) { if (booleanOpen) RefreshBooleanPanel(); return; }
        if (closing || IsPreviewMode || PaintModeActive || CutToolActive) { CloseMeshBoolean(); return; }
        if (booleanSelection != editor.Selection || booleanRevision != editor.Document.Revision)
        {
            if (!InitBooleanLists(open: true)) CloseMeshBoolean();
            return;
        }
        RefreshBooleanPanel();
    }

    private bool TryHandleMeshBooleanKey(KeyEventArgs e)
    {
        if (e.Key == Key.B && e.KeyModifiers == KeyModifiers.Control && !IsPreviewMode && FocusManager?.GetFocusedElement() is not TextBox)
        {
            if (booleanOpen || MeshBooleanReason() is null) ToggleMeshBoolean();
            e.Handled = true; return true;
        }
        if (e.Key != Key.Escape || !booleanOpen || booleanRunning) return false;
        CloseMeshBoolean(); UpdateAvailability(); e.Handled = true; return true;
    }

    // ---- 3D view ----

    /// <summary>The listed parts in the set colours (union / intersection all A; difference A and B), and only the operands shown
    /// (part mode: the object's instance and results kept beside it; object mode: the listed objects).</summary>
    private void ApplyBoolean3D()
    {
        if (!booleanOpen) return;
        var colors = new Dictionary<(int, int, int), uint>();
        void Paint(IEnumerable<int> keys, uint color)
        {
            foreach (var key in keys)
            {
                if (booleanTarget == MeshBooleanTarget.Part)
                {
                    if (booleanItems.FirstOrDefault(x => x.Key == key) is { } item && (!booleanEntityOnly || item.Entity)) colors[(booleanObject, booleanInstance, key)] = color;
                    continue;
                }
                foreach (var mesh in editor.Meshes.Where(m => m.ObjectIndex == key && (!booleanEntityOnly || m.IsModelPart)))
                    colors[(key, -1, mesh.VolumeIndex)] = color;
            }
        }
        if (booleanOperation == MeshBooleanOperation.Difference) { Paint(booleanLists.A, BooleanColorA); Paint(booleanLists.B, BooleanColorB); }
        else Paint(booleanLists.Working, BooleanColorA);
        viewport.MeshColorOverride = colors;
        var target = booleanTarget; var o = booleanObject; var i = booleanInstance; var kept = booleanKeptFrom;
        var listed = booleanLists.Working.ToHashSet();
        if (!MeasureActive)
            viewport.ShowOnly = target == MeshBooleanTarget.Part
                ? mesh => mesh.ObjectIndex == o && mesh.InstanceIndex == i || mesh.ObjectIndex >= kept
                : mesh => listed.Contains(mesh.ObjectIndex);
    }

    // ---- panel ----

    private Control CreateMeshBooleanPanel()
    {
        var body = new StackPanel { Name = "MeshBooleanBody", Spacing = GizmoRowSpacing * 0.6 + 2, Width = BooleanListWidth };

        var tabRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Name = "MeshBooleanTabs" };
        var ops = new[] { (MeshBooleanOperation.Union, "bool_union"), (MeshBooleanOperation.Intersection, "bool_intersection"), (MeshBooleanOperation.Difference, "bool_difference") };
        for (var k = 0; k < 3; k++)
        {
            var (op, icon) = ops[k];
            var tab = new Button { Name = "MeshBooleanTab" + op, Height = BooleanTabHeight, Padding = new Thickness(8, 0), BorderThickness = new Thickness(1),
                BorderBrush = BooleanTabBorder, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
                CornerRadius = k == 0 ? new CornerRadius(6, 0, 0, 6) : k == 2 ? new CornerRadius(0, 6, 6, 0) : new CornerRadius(0),
                Margin = k == 1 ? new Thickness(-1, 0) : new Thickness(0), Tag = icon };
            tab.Click += (_, _) => { if (booleanRunning) return; booleanOperation = op; booleanWarning = null; ApplyBoolean3D(); RefreshBooleanPanel(); };
            tab.PointerEntered += (_, _) => RefreshBooleanTabs();
            tab.PointerExited += (_, _) => RefreshBooleanTabs();
            booleanTabs[k] = tab; tabRow.Children.Add(tab);
        }
        body.Children.Add(tabRow);

        booleanDifferenceHeader = new TextBlock { Name = "MeshBooleanDifferenceHeader", HorizontalAlignment = HorizontalAlignment.Left };
        body.Children.Add(booleanDifferenceHeader);
        booleanListsHost = new StackPanel { Name = "MeshBooleanLists", Orientation = Orientation.Horizontal, Spacing = BooleanListGap, HorizontalAlignment = HorizontalAlignment.Center };
        body.Children.Add(booleanListsHost);

        booleanKeepOriginalBox = BooleanCheck("MeshBooleanKeepOriginal", v => booleanKeepOriginal = v);
        booleanToA = BooleanIconButton("MeshBooleanToA", "bool_to_left_active_light", "bool_to_left_inactive", () => { if (booleanLists.MoveToA()) AfterListEdit(); });
        booleanToB = BooleanIconButton("MeshBooleanToB", "bool_to_right_active_light", "bool_to_right_inactive", () => { if (booleanLists.MoveToB()) AfterListEdit(); });
        booleanSwap = BooleanIconButton("MeshBooleanSwap", "bool_swap_active_light", "bool_swap_inactive", () => { booleanLists.Swap(); AfterListEdit(); });
        booleanDelete = BooleanIconButton("MeshBooleanDelete", "bool_delete_active_light", "bool_delete_inactive", () =>
        {
            var refused = booleanLists.DeletePicked(booleanOperation, booleanTarget);
            if (refused is null) { booleanWarning = null; ApplyBoolean3D(); } else booleanWarning = (refused, false);
            RefreshBooleanPanel();
        });
        booleanListButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { booleanToA, booleanToB, booleanSwap, booleanDelete } };
        var controlRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(10, 0) };
        controlRow.Children.Add(booleanKeepOriginalBox); Grid.SetColumn(booleanListButtons, 1); controlRow.Children.Add(booleanListButtons);
        body.Children.Add(controlRow);

        booleanKeepPaintBox = BooleanCheck("MeshBooleanKeepPaint", v => booleanKeepPaint = v);
        booleanKeepPaintBox.Margin = new Thickness(10, 0);
        body.Children.Add(booleanKeepPaintBox);

        booleanEntityOnlyBox = BooleanCheck("MeshBooleanEntityOnly", v => { booleanEntityOnly = v; ApplyBoolean3D(); RefreshBooleanPanel(); });
        var info = new Border { Name = "MeshBooleanEntityInfo", Background = Brushes.Transparent, VerticalAlignment = VerticalAlignment.Center,
            Child = new ShellIcon("more_info", BooleanIcon * 0.8, null) };
        booleanEntityRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(10, 0), Children = { booleanEntityOnlyBox, info } };
        body.Children.Add(booleanEntityRow);

        booleanHintIcon = new ShellIcon("warning", 16, null) { VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 1, 0, 0) };
        booleanHintText = new TextBlock { Name = "MeshBooleanHint", TextWrapping = TextWrapping.Wrap, MaxWidth = BooleanListWidth - 60 };
        booleanHintRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(10, 0), Children = { booleanHintIcon, booleanHintText } };
        body.Children.Add(booleanHintRow);

        body.Children.Add(new Border { Height = 1, Background = BooleanSeparator, Margin = new Thickness(2, 4) });
        booleanExecute = new Button { Name = "MeshBooleanExecute", MinWidth = 50, Padding = new Thickness(8, 3), CornerRadius = new CornerRadius(6),
            Foreground = Brushes.White, Background = ShellStyles.Accent, BorderThickness = new Thickness(0) };
        booleanExecute.Click += (_, _) => { if (!booleanRunning && booleanOpen) MeshBooleanOperationTask = ExecuteMeshBooleanAsync(); };
        booleanReset = new Button { Name = "MeshBooleanReset", MinWidth = 50, Padding = new Thickness(8, 3), CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1) };
        booleanReset.Click += (_, _) => { if (!booleanRunning && booleanOpen) MeshBooleanOperationTask = ResetMeshBooleanAsync(); };
        body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 15, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 2, 4),
            Children = { booleanExecute, booleanReset } });

        var panel = new Border { Name = "MeshBooleanPanel", ClipToBounds = true, IsVisible = false,
            Child = new ScrollViewer { Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
            Background = ShellStyles.Surface, CornerRadius = new CornerRadius(3), Padding = GizmoWindowPadding,
            BorderBrush = ThemePalette.Brush("#DCDCDC"), BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        TextElement.SetFontSize(panel, GizmoFontSize);
        TextElement.SetForeground(panel, ShellStyles.Ink);
        booleanPanel = panel;
        panel.AttachedToVisualTree += (_, _) =>
        {
            booleanSceneHost = panel.GetVisualParent() as Control;
            if (booleanSceneHost is not null) booleanSceneHost.LayoutUpdated += OnBooleanSceneLayout;
            RefreshBooleanPanel();
        };
        panel.DetachedFromVisualTree += (_, _) =>
        {
            if (booleanSceneHost is not null) booleanSceneHost.LayoutUpdated -= OnBooleanSceneLayout;
            booleanSceneHost = null; CloseMeshBoolean();
        };
        panel.PropertyChanged += (_, e) => { if (e.Property == Visual.IsVisibleProperty && panel.IsVisible) PositionBooleanPanel(); };
        var layer = new Canvas { Name = "MeshBooleanLayer", ClipToBounds = true };
        layer.Children.Add(panel);
        return layer;
    }

    private void OnBooleanSceneLayout(object? sender, EventArgs e) => PositionBooleanPanel();

    private void PositionBooleanPanel()
    {
        if (booleanPanel is not { IsVisible: true } panel || booleanSceneHost is not { } scene || meshBooleanButton is null
            || scene.Bounds.Width <= 0 || scene.Bounds.Height <= 0) return;
        if (panel.MaxHeight != scene.Bounds.Height) panel.MaxHeight = scene.Bounds.Height;
        PlaceUnderToolButton(panel, scene, meshBooleanButton);
    }

    private CheckBox BooleanCheck(string name, Action<bool> changed)
    {
        var box = new CheckBox { Name = name, MinHeight = 0, Height = GizmoFrameHeight + 4, VerticalAlignment = VerticalAlignment.Center };
        box.SetValue(TemplatedControl.FontSizeProperty, GizmoFontSize);
        box.IsCheckedChanged += (_, _) => { if (!booleanRefreshing) changed(box.IsChecked == true); };
        return box;
    }

    private Button BooleanIconButton(string name, string icon, string inactive, Action click)
    {
        var button = new Button { Name = name, Width = BooleanButtonIcon, Height = BooleanButtonIcon, Padding = new Thickness(0), Background = Brushes.Transparent,
            BorderThickness = new Thickness(0), Tag = (icon, inactive), Content = new ShellIcon(icon, BooleanButtonIcon, null) };
        button.Click += (_, _) => { if (!booleanRunning) click(); };
        button.PropertyChanged += (_, e) =>
        {
            if (e.Property != IsEnabledProperty) return;
            button.Content = new ShellIcon(button.IsEnabled ? icon : inactive, BooleanButtonIcon, null);
        };
        return button;
    }

    private void AfterListEdit() { booleanWarning = null; ApplyBoolean3D(); RefreshBooleanPanel(); }

    private void RefreshBooleanTabs()
    {
        for (var k = 0; k < 3; k++)
        {
            var tab = booleanTabs[k];
            if (tab is null) continue;
            var selected = (int)booleanOperation == k;
            var icon = (string)tab.Tag!;
            var text = BooleanText(k == 0 ? MeshBooleanText.Union : k == 1 ? MeshBooleanText.Intersection : MeshBooleanText.Difference);
            tab.Background = selected ? ShellStyles.Accent : tab.IsPointerOver && tab.IsEnabled ? BooleanTabHover : BooleanListBack;
            tab.Content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Children =
            {
                new ShellIcon(icon + (selected ? "_dark" : "_light"), BooleanIcon, null),
                new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, Foreground = selected ? Brushes.White : BooleanTabInk },
            } };
            tab.IsEnabled = !booleanRunning;
        }
        // Equal widths: 4 x FramePadding.x + icon + 4 + widest caption + 8.
        var widest = new[] { MeshBooleanText.Union, MeshBooleanText.Intersection, MeshBooleanText.Difference }.Max(t => GizmoTextWidth(BooleanText(t)));
        foreach (var tab in booleanTabs) if (tab is not null) tab.Width = 4 * 4 + BooleanIcon + 4 + widest + 8 + 16;
    }

    private void RefreshBooleanPanel()
    {
        if (booleanPanel is null || booleanListsHost is null) return;
        booleanRefreshing = true;
        try
        {
            RefreshBooleanTabs();
            var difference = booleanOperation == MeshBooleanOperation.Difference;
            var title = BooleanText(booleanTarget == MeshBooleanTarget.Object ? MeshBooleanText.SelectedObjects : MeshBooleanText.SelectedParts);
            booleanDifferenceHeader!.IsVisible = difference;
            booleanDifferenceHeader.Inlines = [new Run(title), new Run(" [A - B]") { FontWeight = FontWeight.Bold }, new Run(" :")];
            booleanListsHost.Children.Clear();
            if (difference)
            {
                var half = (BooleanListWidth - BooleanListGap) / 2;
                booleanListsHost.Children.Add(BooleanList("MeshBooleanListA", "A", booleanLists.A, half, BooleanColorA));
                booleanListsHost.Children.Add(BooleanList("MeshBooleanListB", "B", booleanLists.B, half, BooleanColorB));
            }
            else booleanListsHost.Children.Add(BooleanList("MeshBooleanList", title, booleanLists.Working, BooleanListWidth, BooleanColorA));

            booleanKeepOriginalBox!.Content = BooleanText(MeshBooleanText.KeepOriginal); booleanKeepOriginalBox.IsChecked = booleanKeepOriginal;
            booleanKeepPaintBox!.Content = BooleanText(MeshBooleanText.KeepPaint); booleanKeepPaintBox.IsChecked = booleanKeepPaint;
            ToolTip.SetTip(booleanKeepPaintBox, BooleanText(MeshBooleanText.KeepPaintTip));
            booleanEntityOnlyBox!.Content = BooleanText(MeshBooleanText.EntityOnly); booleanEntityOnlyBox.IsChecked = booleanEntityOnly;
            if (booleanEntityRow!.Children[^1] is Control info) ToolTip.SetTip(info, BooleanText(MeshBooleanText.EntityOnlyTip));
            var listed = (difference ? booleanLists.A.Concat(booleanLists.B) : booleanLists.Working).ToHashSet();
            booleanEntityRow.IsVisible = booleanItems.Any(x => listed.Contains(x.Key) && (booleanTarget == MeshBooleanTarget.Object ? x.HasNonEntity : !x.Entity));
            foreach (var box in new[] { booleanKeepOriginalBox, booleanKeepPaintBox, booleanEntityOnlyBox }) box.IsEnabled = !booleanRunning;

            // List icons: move to A needs a picked row in B, move to B one in A, delete any picked row.
            var pickedA = booleanLists.A.Any(booleanLists.Picked.Contains); var pickedB = booleanLists.B.Any(booleanLists.Picked.Contains);
            booleanToA!.IsVisible = booleanToB!.IsVisible = booleanSwap!.IsVisible = difference;
            booleanToA.IsEnabled = pickedB && !booleanRunning; booleanToB.IsEnabled = pickedA && !booleanRunning; booleanSwap.IsEnabled = !booleanRunning;
            booleanDelete!.IsEnabled = (difference ? pickedA || pickedB : booleanLists.Working.Any(booleanLists.Picked.Contains)) && !booleanRunning;

            // The hint: a result / refusal first, else the state's own hint.
            var hint = booleanWarning is { } w ? w : EditorSession.MeshBooleanHint(booleanOperation, booleanTarget, booleanLists, booleanItems, booleanEntityOnly) is { } h ? (h, false) : ((string, bool)?)null;
            booleanHintRow!.IsVisible = hint is not null;
            if (hint is { } shown)
            {
                booleanHintText!.Text = BooleanMessage(shown.Item1);
                booleanHintText.Foreground = shown.Item2 ? BooleanErrorInk : BooleanWarningInk;
                booleanHintIcon!.Source = new ShellIcon(shown.Item2 ? "error" : "warning", 16, null).Source;
            }
            var canRun = !booleanRunning && EditorSession.MeshBooleanHint(booleanOperation, booleanTarget, booleanLists, booleanItems, booleanEntityOnly) is null
                && booleanWarning is not { Error: true };
            booleanExecute!.Content = BooleanText(MeshBooleanText.Execute); booleanExecute.IsEnabled = canRun;
            booleanExecute.Background = canRun ? ShellStyles.Accent : BooleanDisabledBack;
            booleanExecute.Foreground = canRun ? Brushes.White : BooleanGreyInk;
            booleanReset!.Content = BooleanText(MeshBooleanText.Reset); booleanReset.IsEnabled = !booleanRunning;
        }
        finally { booleanRefreshing = false; }
        PositionBooleanPanel();
    }

    /// <summary>One list: a rounded frame, the coloured title row with the select-all icon and "title (count)", then the rows (icon,
    /// name; non-part rows grey with Entity Only; an object with non-part components carries the warning icon).</summary>
    private Control BooleanList(string name, string title, IReadOnlyList<int> keys, double width, uint color)
    {
        var titleBrush = new SolidColorBrush(Color.FromRgb((byte)(color >> 16), (byte)(color >> 8), (byte)color));
        var selectAll = new Button { Name = name + "SelectAll", Width = BooleanIcon, Height = BooleanIcon, Padding = new Thickness(0), Background = Brushes.Transparent,
            BorderThickness = new Thickness(0), Content = new ShellIcon("bool_check_list", BooleanIcon * 0.8, null), HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0), IsVisible = keys.Count > 0, IsEnabled = !booleanRunning };
        selectAll.Click += (_, _) => { booleanLists.ToggleAll(keys); RefreshBooleanPanel(); };
        var caption = new TextBlock { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = Brushes.Black,
            Inlines = [new Run(title), new Run(" (" + keys.Count + ")") { FontSize = GizmoFontSize * 0.85 }] };
        var header = new Grid { Height = BooleanTitleHeight, Background = titleBrush, Children = { caption, selectAll } };
        var rows = new StackPanel { Spacing = 6, Margin = new Thickness(0, 4, 0, 4) };
        foreach (var key in keys)
        {
            if (booleanItems.FirstOrDefault(x => x.Key == key) is not { } item) continue;
            rows.Children.Add(BooleanRow(name, item, width));
        }
        var frame = new Border { Name = name, Width = width, Height = BooleanTitleHeight * 5, CornerRadius = new CornerRadius(10), ClipToBounds = true,
            BorderBrush = BooleanListBorder, BorderThickness = new Thickness(1), Background = BooleanListBack,
            Child = new DockPanel { Children = { header, new ScrollViewer { Content = rows, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled } } } };
        DockPanel.SetDock(header, Dock.Top);
        return frame;
    }

    private Control BooleanRow(string list, MeshBooleanItem item, double width)
    {
        var picked = booleanLists.Picked.Contains(item.Key);
        var grey = booleanEntityOnly && booleanTarget == MeshBooleanTarget.Part && !item.Entity;
        var icon = booleanTarget == MeshBooleanTarget.Object ? "bool_object_light" : item.VolumeType switch
        {
            1 => "menu_add_negative", 2 => "menu_add_modifier", 3 => "menu_support_blocker", 4 => "menu_support_enforcer", _ => "bool_part_light",
        };
        var content = new DockPanel { LastChildFill = true };
        if (booleanTarget == MeshBooleanTarget.Object && item.HasNonEntity)
        {
            var warn = new Border { Background = Brushes.Transparent, Margin = new Thickness(4, 0, 8, 0), Child = new ShellIcon("warning", BooleanIcon * 0.8, null) };
            ToolTip.SetTip(warn, BooleanText(MeshBooleanText.NonPartTip));
            DockPanel.SetDock(warn, Dock.Right); content.Children.Add(warn);
        }
        var glyph = new ShellIcon(icon, BooleanIcon, null) { Margin = new Thickness(0, 0, 4, 0) };
        DockPanel.SetDock(glyph, Dock.Left); content.Children.Add(glyph);
        content.Children.Add(new TextBlock { Text = item.Name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
            Foreground = grey ? BooleanGreyInk : ShellStyles.Ink });
        var row = new Button { Name = list + "Row_" + item.Key, Height = BooleanItemHeight, Width = width - 16, Margin = new Thickness(4, 0, 0, 0),
            Padding = new Thickness(6, 0), CornerRadius = new CornerRadius(0), HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center, Content = content, BorderThickness = new Thickness(1.5),
            Background = picked ? ShellStyles.AccentSoft : Brushes.Transparent, BorderBrush = Brushes.Transparent, IsEnabled = !booleanRunning };
        row.PointerEntered += (_, _) => row.BorderBrush = ShellStyles.Accent;
        row.PointerExited += (_, _) => row.BorderBrush = Brushes.Transparent;
        row.Click += (_, _) => { booleanLists.Toggle(item.Key); RefreshBooleanPanel(); };
        return row;
    }

    // ---- execute, reset ----

    /// <summary>Execute: the panel's lists and options to the engine on the centred busy card (cancellable until the engine
    /// commits), one undo step. Afterwards part mode rebuilds the lists from the selection; object mode clears the selection, which
    /// closes the panel. A refusal or failure shows in the hint line.</summary>
    private async Task ExecuteMeshBooleanAsync()
    {
        if (busy || closing || booleanRunning || !booleanOpen) return;
        var difference = booleanOperation == MeshBooleanOperation.Difference;
        var command = new MeshBooleanCommand(booleanOperation, booleanTarget, booleanObject, booleanInstance,
            difference ? [.. booleanLists.A] : [.. booleanLists.Working], difference ? [.. booleanLists.B] : [],
            booleanKeepOriginal, booleanEntityOnly, booleanKeepPaint);
        var objectMode = booleanTarget == MeshBooleanTarget.Object;
        booleanRunning = true; booleanWarning = null; RefreshBooleanPanel();
        KernelResult result;
        try { result = await RunBooleanEditAsync(ct => (MeshBooleanRunner ?? editor.MeshBooleanAsync)(command, ct)); }
        finally { booleanRunning = false; }
        if (closing) return;
        if (result.IsSuccess)
        {
            booleanSteps.Add(editor.Document.Revision);
            if (objectMode) { editor.ClearSelection(); CloseMeshBoolean(); }
            else if (!InitBooleanLists(open: true)) CloseMeshBoolean();
            UpdateAvailability();
            return;
        }
        if (result.ErrorCode != ErrorCode.Cancelled)
            booleanWarning = (result.Message ?? MeshBooleanText.Failed, result.ErrorCode is ErrorCode.ImportFailed && result.Message == MeshBooleanText.Failed);
        RefreshBooleanPanel();
        UpdateAvailability();
    }

    /// <summary>RunVolumeEditAsync without the failure dialog: the panel shows the engine's message in its hint line.</summary>
    private async Task<KernelResult> RunBooleanEditAsync(Func<CancellationToken, Task<KernelResult>> edit)
    {
        if (busy || closing || !(await PrepareWorkspaceNavigationAsync()).IsSuccess || busy || closing) return new(ErrorCode.Cancelled);
        using var cancel = new CancellationTokenSource();
        busy = true; UpdateAvailability();
        KernelResult result;
        try { result = await SceneWorkAsync(ApplyingEditText, () => edit(cancel.Token), r => r.IsSuccess, cancel.Cancel); }
        catch (Exception ex) { result = new(ErrorCode.InternalError, ex.Message); }
        finally { busy = false; }
        if (closing) return result;
        if (result.IsSuccess) { ApplySceneChange(); status.Text = ""; return result; }
        if (result.ErrorCode != ErrorCode.Cancelled)
            Vela.Application.Diagnostics.AppLog.Warning("model-edit", SceneOperation.Boolean + " failed: " + result.ErrorCode + (string.IsNullOrWhiteSpace(result.Message) ? "" : ": " + result.Message));
        return result;
    }

    /// <summary>Reset: back to the state the panel opened on (this opening's booleans are undone while nothing else changed the
    /// document since the last of them), then the lists are rebuilt and the hints cleared.</summary>
    private async Task ResetMeshBooleanAsync()
    {
        if (busy || closing || booleanRunning || !booleanOpen) return;
        if (booleanSteps.Count > 0 && booleanSteps[^1] == editor.Document.Revision)
        {
            var steps = booleanSteps.Count;
            booleanSteps.Clear();
            for (var k = 0; k < steps && booleanOpen; k++)
            {
                var before = editor.Document.Revision;
                await RunHistoryAsync(SceneHistoryCommand.Undo);
                if (editor.Document.Revision == before) break;
            }
        }
        booleanSteps.Clear(); booleanWarning = null;
        if (!booleanOpen) return;
        if (!InitBooleanLists(open: true)) CloseMeshBoolean();
        UpdateAvailability();
    }
}
