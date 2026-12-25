using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;

namespace Vela.Desktop;

public sealed partial class MainWindow
{
    private enum ModelToolOwner { None, Gizmo, Arrange, LayerHeight, Surface, Geometry, Paint, Decal, Assembly, Cut, Stretch, MeshBoolean, Text }

    /// <summary>Closes every model tool but <paramref name="keep"/>. The text and shapes tool may wait to close (saving, or a
    /// read-back in progress): with <paramref name="retry"/> (a tool or page being opened) nothing else closes, the switch is kept
    /// (the last one wins) and runs once that tool has closed, and false is returned so the caller stops here. Without it
    /// (workspace lifecycle) the others close anyway.</summary>
    private bool CloseOtherModelTools(ModelToolOwner keep = ModelToolOwner.None, Action? retry = null)
    {
        // No retry: the workspace is suspended, the document replaced or the window closes; a switch kept for later would run in a
        // workspace the user has left.
        if (retry is null) { decalAfterClose.Drop(); if (decalSettling is { } settling) settling.Next = null; }
        if (keep != ModelToolOwner.Decal)
        {
            if (retry is not null) { if (!CloseDecalToolFor(retry)) return false; }
            // Deliberately a saving close: leaving the workspace is not discarding the edits, so a change still waiting is sent rather
            // than dropped; only a document change drops the kept switch.
            else CloseDecalTool(flush: !closing);
        }
        if (keep != ModelToolOwner.Text) CloseTextTool();
        if (keep != ModelToolOwner.Gizmo) CloseGizmo();
        if (keep != ModelToolOwner.Arrange) arrangePopup?.Close();
        if (keep != ModelToolOwner.LayerHeight) CloseLayerHeightTool();
        if (keep != ModelToolOwner.Surface) CloseSurfaceTool();
        if (keep != ModelToolOwner.Geometry) CloseGeometryTool();
        if (keep != ModelToolOwner.Paint && PaintModeActive) SetPaintMode(false);
        // Move, rotate and measure open inside the assembly view.
        if (keep != ModelToolOwner.Assembly) CloseAssemblyTool();
        // Move, rotate, measure, assemble and colour painting open inside the assembly view.
        if (!(keep is ModelToolOwner.Gizmo or ModelToolOwner.Surface or ModelToolOwner.Assembly or ModelToolOwner.Paint)) CloseAssemblyView();
        if (keep != ModelToolOwner.Cut) CloseCutPanel();
        if (keep != ModelToolOwner.Stretch) CloseStretchPanel();
        if (keep != ModelToolOwner.MeshBoolean) CloseMeshBoolean();
        RefreshToolView();
        return true;
    }

    private readonly List<(Button Button, string Caption)> modelToolbarButtons = [];
    private readonly Dictionary<Button, (object? Before, string Locked)> assemblyViewLockedTips = [];
    internal const string AssemblyViewMovesText = "This changes print positions, so it is not available in the assembly view. Return to the prepare view first.";
    internal const string AssemblyViewOtherText = "Not available in the assembly view. Return to the prepare view first.";

    /// <summary>In the assembly view only its own icon (to leave) answers. Move, rotate, scale and assemble would change print
    /// positions and every other tool leaves the view, so all of them are grey with the reason. Runs after the tools' own
    /// refreshes; leaving the view puts back the tooltips the lock wrote over.</summary>
    private void ApplyAssemblyViewLock()
    {
        if (!AssemblyViewActive)
        {
            foreach (var (button, (before, locked)) in assemblyViewLockedTips)
                if (Equals(ToolTip.GetTip(button), locked)) ToolTip.SetTip(button, before);
            assemblyViewLockedTips.Clear();
            return;
        }
        foreach (var (button, caption) in modelToolbarButtons)
        {
            if (ReferenceEquals(button, assemblyOverviewButton)) continue;
            // Bambu offers move, rotate, measure, assemble and colour painting there; the moves change the assembly positions only. As in
            // Bambu the moving tools need the explosion ratio at 1; painting works exploded too.
            if (caption is "Color Painting" && !busy) continue;
            if (caption is "Move" or "Rotate" or "Measure" or "Assemble" && AssemblyToolsAtRest) continue;
            if (caption is "Move" or "Rotate" or "Measure" or "Assemble")
            {
                button.IsEnabled = false;
                LockTip(button, LocalText.Get(caption) + ":\n" + LocalText.Get(AssemblyViewRatioText));
                continue;
            }
            button.IsEnabled = false;
            var moves = caption is "Scale";
            LockTip(button, LocalText.Get(caption) + ":\n" + LocalText.Get(moves ? AssemblyViewMovesText : AssemblyViewOtherText));
        }
    }

    internal const string AssemblyViewRatioText = "Please confirm explosion ratio = 1.";

    private void LockTip(Button button, string text)
    {
        var current = ToolTip.GetTip(button);
        if (!Equals(current, text))
        {
            var before = assemblyViewLockedTips.TryGetValue(button, out var kept) && Equals(current, kept.Locked) ? kept.Before : current;
            assemblyViewLockedTips[button] = (before, text);
            ToolTip.SetTip(button, text);
        }
        ToolTip.SetShowOnDisabled(button, true);
    }

    private void RefreshAdditionalModelTools()
    {
        RefreshSurfaceToolAvailability();
        RefreshAssemblyToolAvailability();
        RefreshGeometryToolAvailability();
        RefreshLayerHeightAvailability();
        RefreshDecalToolAvailability();
        RefreshTextToolAvailability();
        RefreshOrientToolAvailability();
        RefreshMeshBooleanAvailability();
        ApplyAssemblyViewLock();   // after them: the assembly view greys what the refreshes above enabled
        RefreshToolView();         // last: a refresh above may have closed its tool
    }

    private Control CreateModelToolbar(Panel scene)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        void Add(Button button, string caption)
        {
            ModelTool(button, caption);
            row.Children.Add(button);
            modelToolbarButtons.Add((button, caption));
        }
        void Divider() => row.Children.Add(new Border { Width = 1, Height = 28, Margin = new Thickness(8, 0),
            Background = ShellStyles.MutedInk, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false });

        // Project operations followed by a separator; the tool order is fixed, with no collapsed secondary toolbar.
        var add = Tool("toolbar_open", "Import", enabled: true, size: 36);
        add.Name = "AddModelButton";
        add.Click += async (_, _) => { if (!CloseOtherModelTools(retry: () => InputOperation = AddModel())) return; await (InputOperation = AddModel()); };
        Add(add, "Add"); engineImportControls.Add((add, ToolTip.GetTip(add)));
        Add((Button)CreateAddPlateButton(), "Add plate");
        Add(CreateOrientToolButton(), "Auto orient");
        Add((Button)CreateArrangeButton(scene), "Auto arrange");
        Add(CreateLayerHeightButton(scene), "Variable layer height");
        Divider();

        Add(CreateGizmoButton(GizmoKind.Move), "Move");
        Add(CreateGizmoButton(GizmoKind.Rotate), "Rotate");
        var scale = CreateGizmoButton(GizmoKind.Scale); Add(scale, "Scale");
        Add(CreateFlattenButton(), "Place on face");
        var cut = CreateCutButton(); cut.Content = ShellStyles.Icon("toolbar_cut", 36); Add(cut, "Cut model");
        Add(CreateStretchButton(), "Local stretch");
        Add(CreateMeshBooleanButton(), "Mesh Boolean");
        Add((Button)CreatePaintButton(), "Color Painting");
        // One text button is shown: the text tool, or the old text and shapes tool when the debug switch app.text_tool asks for it.
        Add(CreateDecalToolButton(scene), "Text and shapes");
        Add(CreateTextToolButton(), "Text shape");
        Add((Button)CreateSeamPaintButton(), "Seam painting");
        Add((Button)CreateSupportPaintButton(), "Support painting");
        Add(CreateAssemblyButton(), "Assemble");
        Add((Button)CreateFuzzySkinPaintButton(), "Fuzzy skin painting");
        Add(CreateSplitObjectsButton(), "Split to objects");
        Add(CreateSplitPartsButton(), "Split to parts");
        Add(CreateMeasureButton(), "Measure");
        Divider();
        Add(CreateAssemblyOverviewButton(), "Assembly view");

        // Mirror remains a real command, reachable with the scale tool's context menu.
        ContextMenu CreateTransformMenu()
        {
            var mirror = new ContextMenu();
            for (var axis = 0; axis < 3; axis++)
            {
                var selected = axis;
                var item = localized.Bind(new MenuItem(), "Mirror " + "XYZ"[axis], LocalizedTarget.Header);
                item.Click += (_, _) => { if (CloseOtherModelTools(retry: () => ModelEditOperation = MirrorModelAsync(selected))) ModelEditOperation = MirrorModelAsync(selected); };
                mirror.Items.Add(item);
            }
            mirror.Items.Add(new Separator());
            var simplify = localized.Bind(new MenuItem { Icon = ShellStyles.Icon("reduce_triangles", 18) }, "Simplify model", LocalizedTarget.Header);
            simplify.Click += (_, _) => OpenSimplify();
            mirror.Items.Add(simplify);
            mirror.Opening += (_, _) =>
            {
                simplify.IsEnabled = SimplifyReason() is null;
                foreach (var item in mirror.Items.OfType<MenuItem>().Where(item => !ReferenceEquals(item, simplify)))
                    item.IsEnabled = SurgerySelectionReason(false) is null;
            };
            return mirror;
        }
        scale.ContextMenu = CreateTransformMenu();

        prepareToolbar = new Border { Name = "ModelToolbar", Child = new ScrollViewer { Content = row,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled },
            ContextMenu = CreateTransformMenu(), Background = ThemePalette.Brush("#F8F8F8"), Padding = new Thickness(4), CornerRadius = new CornerRadius(0),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(12) };
        scene.SizeChanged += (_, _) => prepareToolbar.MaxWidth = Math.Max(120, scene.Bounds.Width - 24);
        prepareToolbar.SizeChanged += (_, _) =>
        {
            if (GizmoPanel is not null && GizmoLegacy) GizmoPanel.Margin = new Thickness(18, prepareToolbar.Bounds.Height + 24, 8, 8);
        };
        InitializeSurfaceTools(scene);
        InitializeAssemblyTools(scene);
        return prepareToolbar;
    }
}
