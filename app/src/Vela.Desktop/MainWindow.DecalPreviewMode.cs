using System.Numerics;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Vela.Application;
using Vela.Application.Decals;
using Vela.Contracts;
using Vela.Rendering;
namespace Vela.Desktop;

// The decal editing preview. The grey stand-in moves the decal's last derived parts with the placement change; the projected
// mask shows the current text on the host. The mask is the engine's outline (decal-outline, or the stored outline when the
// font is missing) as a signed distance field, shown on the first surface only (one occlusion depth map per instance) with
// the relief shaded; an engine without decal-outline keeps the prototype's Skia mask.
public sealed partial class MainWindow
{
    private const string DecalTextPreviewNote = "Text changes are previewed with the projection";
    private const string DecalNoFontPreviewNote = "The font is not on this computer: previewed with the grey stand-in";
    private const string DecalNoProjectionNote = "The projection preview is not available on this computer";
    private DecalPreviewMode decalPreviewMode = DecalPreviewMode.Proxy;
    private Border? decalModeBar;
    private readonly Dictionary<DecalPreviewMode, Button> decalModeButtons = [];
    private readonly DecalMaskRaster decalMaskRaster = new();
    private DecalMask? decalMask;
    private (double X, double Y) decalMaskRatio = (1, 1);
    private readonly DecalOutlineFeed<KernelResult<DecalOutline?>> decalOutlineFeed = new(ex => new(ErrorCode.InternalError, null, ex.Message));
    /// <summary>The engine outline's distance field shown, the text size it was laid out at (NaN: stored, fixed size)
    /// and where it came from ("engine" or "stored").</summary>
    private DecalField? decalField;
    private double decalFieldSize = double.NaN;
    private string? decalFieldSource;
    private CancellationTokenSource? decalFieldBuild;
    /// <summary>The outline request the engine refused (InvalidArgument, ImportFailed, Unsupported): that input is shown
    /// with the Skia mask from then on.</summary>
    private readonly HashSet<string> decalOutlineRefused = [];
    /// <summary>The refused keys in the order they were refused; the oldest goes beyond <see cref="DecalRefusedLimit"/>
    /// (switching between two invalid inputs does not ask the engine again).</summary>
    private readonly Queue<string> decalOutlineRefusedOrder = new();
    internal const int DecalRefusedLimit = 32;
    private void RefuseDecalOutline(string key)
    {
        if (!decalOutlineRefused.Add(key)) return;
        decalOutlineRefusedOrder.Enqueue(key);
        while (decalOutlineRefusedOrder.Count > DecalRefusedLimit) decalOutlineRefused.Remove(decalOutlineRefusedOrder.Dequeue());
    }
    /// <summary>An outline request that failed for another reason (a transient error): that input falls back to the Skia
    /// mask until <see cref="decalOutlineRetryAt"/>, then the engine is asked again.</summary>
    private string? decalOutlineFailed;
    private DateTime decalOutlineRetryAt;
    internal static TimeSpan DecalOutlineRetryDelay { get; set; } = TimeSpan.FromSeconds(2);
    /// <summary>The mask the current input wants: the engine / stored outline request key, or the Skia raster input
    /// (<see cref="SkiaNoInput"/> for none). Every asynchronous result is taken only when it belongs to this; older ones are dropped.</summary>
    private object? decalMaskWanted;
    /// <summary>The input (same tokens as <see cref="decalMaskWanted"/>) whose result the view shows now, an empty result
    /// included; null when nothing was shown yet. Whether a Skia input is rasterised again is decided on this, never on the
    /// mask object (an empty raster has none).</summary>
    private object? decalMaskShown;
    private static readonly object SkiaNoInput = new();
    internal Func<int, string, Task<KernelResult<DecalOutline?>>>? DecalStoredOutlineReader { get; set; }
    internal Func<JsonObject, Task<KernelResult<DecalOutline>>>? DecalOutlineReader { get; set; }
    internal string? DecalMaskSource => decalField is not null && decalFieldSource is not null ? decalFieldSource : decalMask is not null ? "skia" : null;
    internal Task DecalOutlineIdle => decalOutlineFeed.Idle;
    /// <summary>The last distance field build (ms, background thread; budget 50 ms).</summary>
    internal double DecalFieldBuildMs { get; private set; }
    /// <summary>The text size was last changed in the panel (no stand-in); the scale handle clears it.</summary>
    private bool decalSizeByPanel;
    private string? decalPreviewNote;

    internal DecalPreviewMode DecalPreviewModeShown => decalPreviewMode;

    private Control CreateDecalPreviewModeBar()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        // "solid / projection / both" while the solid preview is on (app.decal_solid), as before when off
        var solid = DebugSettings.DecalSolid;
        foreach (var (mode, label, tip) in new[]
        {
            (DecalPreviewMode.Proxy, solid ? "Solid" : "Proxy", solid ? "Show the text as a solid of its real height while editing (V)" : "Follow with the last result in grey while dragging (V)"),
            (DecalPreviewMode.Projection, "Projection", "Project the text onto the surface (V)"),
            (DecalPreviewMode.Both, "Both", "Show both (V)"),
        })
        {
            var button = new Button { Name = "DecalPreview_" + DecalPreviewPreference.Values[(int)mode], MinWidth = 64, Height = 28, MinHeight = 28, Padding = new Thickness(6, 2),
                CornerRadius = new CornerRadius(4), FontSize = 12, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
            button.Classes.Add("tool");
            localized.Bind(button, label, LocalizedTarget.Content);
            localized.Bind(button, tip, LocalizedTarget.Tooltip);
            button.Click += (_, _) => SetDecalPreviewMode(mode, save: true);
            decalModeButtons[mode] = button;
            row.Children.Add(button);
        }
        decalModeBar = new Border { Name = "DecalPreviewModeBar", Child = row, Background = ShellStyles.Surface, CornerRadius = new CornerRadius(4), Padding = new Thickness(4),
            BorderBrush = ThemePalette.Brush("#DCDCDC"), BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            IsVisible = false };
        // On its own row at the decal panel's left edge under the tool's icon, the panel below it (both placed by PositionDecalPanel).
        StyleDecalModeButtons();
        _ = Task.Run(DecalPreviewPreference.Load).ContinueWith(t =>
        {
            if (t.IsCompletedSuccessfully) Dispatcher.UIThread.Post(() => ApplyStoredDecalPreviewMode(t.Result));
        }, TaskScheduler.Default);
        return decalModeBar;
    }

    private void StyleDecalModeButtons()
    {
        foreach (var (mode, button) in decalModeButtons)
        {
            var selected = mode == decalPreviewMode;
            button.Background = selected ? ShellStyles.Accent : Brushes.Transparent;
            button.Foreground = selected ? Brush.Parse("#FEFEFE") : ThemePalette.Brush("#4A4A4A");
            Avalonia.Automation.AutomationProperties.SetItemStatus(button, selected ? "selected" : "");
        }
    }

    /// <summary>The user chose a mode in this session: the stored value read at start-up no longer applies.</summary>
    private bool decalModeChosen;
    /// <summary>One save at a time for the whole process, the last choice wins: every workspace window writes the same
    /// preferences file through this one writer.</summary>
    private static readonly LatestValueWriter<DecalPreviewMode> DecalModeWriter = new(SaveDecalPreviewModeAsync);
    internal static Task DecalPreviewModeSaved => DecalModeWriter.Idle;

    private void ApplyStoredDecalPreviewMode(DecalPreviewMode stored)
    {
        if (decalModeChosen) return;
        SetDecalPreviewMode(stored, save: false);
    }

    private void SetDecalPreviewMode(DecalPreviewMode mode, bool save)
    {
        if (save) decalModeChosen = true;
        decalPreviewMode = mode;
        StyleDecalModeButtons();
        RefreshDecalPreview();
        if (save) DecalModeWriter.Write(mode);
    }

    private static async Task<bool> SaveDecalPreviewModeAsync(DecalPreviewMode mode)
    {
        var saved = await DecalPreviewPreference.SaveAsync(mode);
        if (!saved.IsSuccess) Vela.Application.Diagnostics.AppLog.Warning("decal", "saving the decal preview mode failed: " + saved.ErrorCode + " " + saved.Message);
        return saved.IsSuccess;
    }

    private void ShowDecalPreviewModeBar(bool shown) { if (decalModeBar is not null) decalModeBar.IsVisible = shown; }

    /// <summary>V cycles proxy, projection, both while the tool is open (the M / R / S conditions: Prepare view, not
    /// painting, no text box has the keyboard).</summary>
    private bool TryHandleDecalPreviewKey(KeyEventArgs e)
    {
        if (e.Key != Key.V || e.KeyModifiers != KeyModifiers.None || !decalOpen || IsPreviewMode || PaintModeActive
            || e.Source is TextBox || DialogOwner.FocusManager?.GetFocusedElement() is TextBox) return false;
        e.Handled = true;
        SetDecalPreviewMode((DecalPreviewMode)(((int)decalPreviewMode + 1) % 3), save: true);
        return true;
    }

    // ---- the preview ----

    private void ClearDecalPreview()
    {
        viewport.SetMeshPreview(null, null);
        viewport.SetDecalProjection(null);
        HideDecalSolid(settled: false, null);
        ShowDecalPreviewNote(null);
    }

    private (DecalProjectionPlacement Shown, double K) DecalShownPlacement(DecalProjectionPlacement placement, DecalInstanceFrame frame)
    {
        if (!DecalHandleActive || !viewport.TransformGizmoDragging) return (placement, 1);
        var m = viewport.TransformGizmoPreview;
        double[] w = [m.M11, m.M21, m.M31, m.M41, m.M12, m.M22, m.M32, m.M42, m.M13, m.M23, m.M33, m.M43, m.M14, m.M24, m.M34, m.M44];
        // the SurfaceText ring turns as the rotate handle; its cube moves state.Placement itself
        if (decalHandle is TransformGizmoMode.Rotate or TransformGizmoMode.SurfaceText) return (DecalPlacementMath.Rotate(placement, [w[0], w[1], w[2], w[4], w[5], w[6], w[8], w[9], w[10]], frame, CameraUp()), 1);
        return (placement, DecalPlacementMath.UniformScale(w));
    }

    private DecalTextSource DecalPreviewSource(DecalEditState state)
    {
        var t = state.Text with { FontPath = state.FontPath ?? "" };
        if (decalText?.Text is { } typed && !decalSvg) t = t with { Text = typed };
        if (decalPendingNumber is { } key && decalNumbers.TryGetValue(key, out var box) && NumberValid(box) && box.Value is { } value)
        {
            // The same conversion as the commit (mm / % into font units), so the preview matches what is sent.
            t = DecalTextUnits.WithPanelValue(t, key, DecalStoredNumber(key, (double)value), decalGapMetrics);
        }
        return t;
    }

    private DecalInfo? DecalPreviewBase(DecalEditState state) =>
        state.Key is { } key && editor.DecalScene.Revision == editor.Document.Revision && editor.DecalScene.Find(key) is { } found ? found.Decal : null;

    private static double StoredSize(DecalInfo decal) =>
        decal.Source.Layout.TryGetValue("size", out var s) && double.TryParse(s, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 10;

    /// <summary>Text, font, collection or layout differ from the derived decal (size aside): its parts cannot stand in.
    /// <paramref name="baseline"/>: the text-area values the derived parts have when the default font stood in for a missing
    /// one on this load: compared with those instead of the stored ones.</summary>
    private static bool TextShapeChanged(DecalInfo decal, DecalTextSource source, DecalTextSource? baseline = null)
    {
        if (decal.IsSvg || decal.Source.Kind != "text" || decal.Source.Text is null) return false;
        if (baseline is not null) return baseline with { Size = source.Size } != source;
        if (!string.Equals(Path.GetFileName(source.FontPath), decal.Source.FontFile, StringComparison.OrdinalIgnoreCase)) return true;
        try { return DecalTextSource.FromStored(decal.Source, source.FontPath) with { Size = source.Size } != source; }
        catch (Exception ex) when (ex is FormatException or OverflowException or InvalidOperationException) { return true; }
    }

    /// <summary>The preview cannot use the panel's font for the text: none is here, or the default font stands in for a missing
    /// one and no text change was made yet, so the model still has the original letter shapes. The stored outline or the grey
    /// stand-in shows instead.</summary>
    private bool DecalNoPanelFontOutline(DecalEditState state) => !decalSvg && (state.FontPath is null
        || decalReplacementFont is not null && !state.TextDirty && !(decalPendingNumber is not null && decalPendingIsText)
            && !(decalHandle == TransformGizmoMode.Scale && viewport.TransformGizmoDragging));

    private void RefreshDecalPreview()
    {
        if (!decalOpen || decalState is not { Projected: true } state || decalObject is not { } o || ShownSceneJson is not { } scene || DecalFrame() is not { } frame)
        { ClearDecalPreview(); return; }
        var source = DecalPreviewSource(state);
        var based = DecalPreviewBase(state);
        var shapeChanged = based is null || TextShapeChanged(based, source, decalReplacementFont is null ? null : decalTextBaseline) || decalSizeByPanel && Math.Abs(source.Size - StoredSize(based)) > 1e-9;
        if (viewport.DecalProjectionAvailable) RequestDecalMask(state, source, based, shapeChanged);
        if (state.Placement is not { } placement) { viewport.SetMeshPreview(null, null); viewport.SetDecalProjection(null); HideDecalSolid(settled: false, null); ShowDecalPreviewNote(null); return; }
        var (shown, kDrag) = DecalShownPlacement(placement, frame);
        // A driver that refused the preview shaders: projection and both act as the grey stand-in.
        var projectionAvailable = viewport.DecalProjectionAvailable;
        var mode = projectionAvailable ? decalPreviewMode : DecalPreviewMode.Proxy;
        // colour-only text has no height; its solid slot shows the projection as before
        if (DebugSettings.DecalSolid && mode == DecalPreviewMode.Proxy && projectionAvailable && state.MainRow.Effect is not (DecalProtocol.Raise or DecalProtocol.Engrave or DecalProtocol.Inlay)) mode = DecalPreviewMode.Projection;
        var mask = decalSvg || !projectionAvailable ? null : DecalMaskBox(source);
        // A decal whose font is missing here has no mask (unless the engine gave its stored outline), so the projection mode falls
        // back to the stand-in.
        var noFont = DecalNoPanelFontOutline(state) && based is not null && mask is null;
        var proxyMode = mode != DecalPreviewMode.Projection || noFont;
        // The mask shows only while the panel and the last derived result disagree: a drag or handle held, a change waiting for the
        // pause, or a request queued or in flight. Once the result is back and matches, only the real parts show.
        var unsettled = decalDragging || decalPressed || DecalHandleActive && viewport.TransformGizmoDragging || decalQuiet.Pending || decalQuiet.Held
            || DecalCommitting || decalQueue?.Pending is not null
            // in the close-time mode the session's changes are generated only when the tool closes
            || decalCloseMode && DecalSessionChanged;
        // The solid in the solid and both modes while unsettled; when it cannot be built the first slot is the grey stand-in again
        // (with a note when it failed, none while the first build is on its way).
        var solidWanted = DebugSettings.DecalSolid && unsettled && mode != DecalPreviewMode.Projection;
        var instancesOfObject = new Dictionary<int, double[]?>();
        if (solidWanted)
            foreach (var mesh in viewport.SceneMeshes.Where(m => m.ObjectIndex == o && m.VolumeIndex >= 0).Select(m => m.InstanceIndex).Distinct())
            {
                try { instancesOfObject[mesh] = ModelTransforms.InstanceMatrix(scene, o, mesh); }
                catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or IndexOutOfRangeException or KeyNotFoundException) { instancesOfObject[mesh] = null; }
            }
        var solidWhy = solidWanted ? ShowDecalSolid(state, source, shown, kDrag, o, instancesOfObject) : "off";
        var solidShown = solidWhy is null;
        if (!solidShown) HideDecalSolid(settled: !unsettled, based);
        var showProjection = mask is not null && unsettled && (solidShown ? mode == DecalPreviewMode.Both : mode != DecalPreviewMode.Proxy || shapeChanged);
        // The derived parts: hidden while the text changed and the mask shows it, moved in grey while only the placement or the
        // handle size differs from the derived one; hidden under the solid.
        var parts = based?.Parts.Select(p => p.Part).ToHashSet() ?? [];
        double[]? standIn = null;
        var hideParts = solidShown || shapeChanged && showProjection;
        if (!solidShown && !shapeChanged && proxyMode && based?.Projection is { } p0 && parts.Count > 0)
        {
            var k = source.Size * kDrag / StoredSize(based);
            if (!DecalProxyMath.SamePlacement(p0, shown) || Math.Abs(k - 1) > 1e-9) standIn = DecalProxyMath.ObjectProxy(p0, shown, k);
        }
        var preview = new Dictionary<int, Matrix4x4?>();
        var cards = new Dictionary<int, (Matrix4x4, Matrix4x4)>();
        var instances = new Dictionary<int, double[]?>();
        var meshes = viewport.SceneMeshes;
        for (var i = 0; i < meshes.Count; i++)
        {
            var mesh = meshes[i];
            if (mesh.ObjectIndex != o || mesh.VolumeIndex < 0) continue;
            if (!instances.TryGetValue(mesh.InstanceIndex, out var m))
            {
                try { m = ModelTransforms.InstanceMatrix(scene, o, mesh.InstanceIndex); }
                catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or IndexOutOfRangeException or KeyNotFoundException) { m = null; }
                instances[mesh.InstanceIndex] = m;
            }
            if (m is null) continue;
            var derived = VolumeId(scene, o, mesh.VolumeIndex) is { } id && parts.Contains(id);
            try
            {
                if (derived)
                {
                    if (hideParts) preview[i] = null;
                    else if (standIn is not null) preview[i] = DecalProxyMath.ToRender(DecalProxyMath.InstanceProxy(m, standIn));
                }
                else if (showProjection && IsDecalHost(o, mesh.VolumeIndex))
                {
                    var w = DecalProxyMath.WorldToCard(shown, m);
                    cards[i] = (DecalProxyMath.ToRender(w), DecalProxyMath.ToRender(DecalProxyMath.NormalMatrix(w)));
                }
            }
            catch (InvalidOperationException) { }
        }
        viewport.SetMeshPreview(preview, DecalProxyMath.ProxyGrey);
        if (cards.Count > 0 && mask is { } box)
        {
            viewport.DecalTiming = DebugSettings.Enabled;
            var (a, b, c, d) = DecalProxyMath.InverseLinear(shown);
            var k = kDrag;
            var scaled = (box.X0 * k, box.Y0 * k, box.X1 * k, box.Y1 * k);
            var colour = FilamentColour(state.MainRow.Filament) ?? 0x808080u;
            var perspective = shown.Perspective && shown.EyeDistance > 0;
            viewport.SetDecalProjection(new(cards, perspective, (float)shown.EyeDistance, new((float)a, (float)b, (float)c, (float)d),
                new((float)shown.OffX, (float)shown.OffY), new((float)scaled.Item1, (float)scaled.Item2, (float)scaled.Item3, (float)scaled.Item4), colour)
            {
                Relief = DecalReliefOf(state),
                Occlusion = DecalOcclusionOf(shown, scaled, cards.Keys, instances, meshes),
            });
        }
        else viewport.SetDecalProjection(null);
        ShowDecalPreviewNote(!projectionAvailable && decalPreviewMode != DecalPreviewMode.Proxy ? DecalNoProjectionNote
            : solidWhy == "failed" && solidWanted ? DecalNoSolidNote
            : mode == DecalPreviewMode.Proxy && shapeChanged && based is not null && showProjection ? DecalTextPreviewNote
            : mode == DecalPreviewMode.Projection && noFont ? DecalNoFontPreviewNote : null);
    }

    private void ShowDecalPreviewNote(string? note)
    {
        if (note == decalPreviewNote) return;
        if (decalPreviewNote is { } old && status.Text == LocalText.Get(old)) status.Text = "";
        if (note is not null) status.Text = LocalText.Get(note);
        decalPreviewNote = note;
    }

    private uint? FilamentColour(int filament) =>
        FilamentChoices().FirstOrDefault(x => x.Index == filament)?.Color is { } fc ? (uint)(fc.R << 16 | fc.G << 8 | fc.B) : null;

    /// <summary>The graphic box (mm) the mask covers at the panel's text size: the engine field's box, scaled by the size
    /// change since its outline was laid out while the new outline is on its way; else the Skia mask's.</summary>
    private (double X0, double Y0, double X1, double Y1)? DecalMaskBox(DecalTextSource source)
    {
        if (decalField is { } f && decalFieldSource is not null)
        {
            var s = decalFieldSource == "engine" && double.IsFinite(decalFieldSize) && decalFieldSize > 0 && double.IsFinite(source.Size) && source.Size > 0 ? source.Size / decalFieldSize : 1;
            return (f.X0 * s, f.Y0 * s, f.X1 * s, f.Y1 * s);
        }
        return decalMask is { } m ? (m.X0, m.Y0, m.X1, m.Y1) : null;
    }

    /// <summary>Raised and engraved text shaded with the profile, paint and inlay flat; the plate tinted.</summary>
    private DecalRelief DecalReliefOf(DecalEditState state)
    {
        var p = state.Params;
        var effect = state.MainRow.Effect;
        var kind = effect == DecalProtocol.Raise ? 1 : effect == DecalProtocol.Engrave ? 2 : 0;
        var profile = p.Profile switch { "chamfer" => 1, "round" => 2, _ => 0 };
        var height = effect == DecalProtocol.Engrave ? p.Depth ?? 1 : p.Height ?? 1;
        return new(kind, profile, (float)(p.Width ?? 0), (float)height, state.PlateRow is { } plate ? FilamentColour(plate.Filament) ?? 0xC8C8C8u : null);
    }

    /// <summary>Per instance the occlusion depth map of its host parts, seen from the card (parallel down −Dir or from the eye)
    /// over the mask box plus 1 mm; the depth range from the host meshes' world boxes.</summary>
    private Dictionary<int, DecalOcclusionPass>? DecalOcclusionOf(DecalProjectionPlacement shown, (double X0, double Y0, double X1, double Y1) box,
        IEnumerable<int> hostMeshes, Dictionary<int, double[]?> instances, IReadOnlyList<RenderMesh> meshes)
    {
        var window = DecalOcclusionMath.Window(shown, box);
        var perspective = shown.Perspective && shown.EyeDistance > 0;
        var passes = new Dictionary<int, DecalOcclusionPass>();
        foreach (var group in hostMeshes.GroupBy(i => meshes[i].InstanceIndex))
        {
            if (!instances.TryGetValue(group.Key, out var m) || m is null) continue;
            try
            {
                var w = DecalProxyMath.WorldToCard(shown, m);
                var list = group.OrderBy(i => i).ToArray();
                // The depth range from the boxes the viewport prepared with the scene (no vertex pass here); a mesh it has none for falls
                // back to its cached local box through its transform.
                var (lo, hi) = DecalOcclusionMath.WExtent(w, list.Select(i => viewport.SceneMeshBounds(i) is { } b
                    ? new double[] { b.Minimum.X, b.Minimum.Y, b.Minimum.Z, b.Maximum.X, b.Maximum.Y, b.Maximum.Z }
                    : DecalOcclusionMath.WorldBounds(meshes[i])));
                if (DecalOcclusionMath.View(perspective, shown.EyeDistance, window, lo, hi, SceneViewport.DecalOcclusionSideShown) is not { } view) continue;
                passes[group.Key] = new(list, DecalProxyMath.ToRender(ModelTransforms.Multiply(view.CardToClip, w)), DecalProxyMath.ToRender(view.CardToClip),
                    perspective ? 2 : 1, new((float)view.X, (float)view.Y, (float)view.Tolerance, (float)shown.EyeDistance));
            }
            catch (InvalidOperationException) { }
        }
        return passes.Count > 0 ? passes : null;
    }

    /// <summary>The mask for the panel's text: with an engine that serves decal-outline, the engine's outline (the font is here)
    /// or the decal's stored outline (it is not), at most one request in flight and the newest input next; the answer becomes a
    /// distance field off the UI thread. Otherwise, or for an input the engine refused, the Skia mask.</summary>
    private void RequestDecalMask(DecalEditState state, DecalTextSource source, DecalInfo? based, bool shapeChanged)
    {
        // The source switched (panel font to stored outline / stand-in or back, e.g. Esc after a text change): what shows now is of
        // the other source and goes at once; the new source is asked afresh.
        var fromPanel = !DecalNoPanelFontOutline(state);
        if (decalMaskFromPanel is { } before && before != fromPanel) DropDecalMask();
        decalMaskFromPanel = fromPanel;
        if (!decalSvg && (editor.DecalOutlineServed || DecalOutlineReader is not null))
        {
            if (state.FontPath is { Length: > 0 } && !DecalNoPanelFontOutline(state))
            {
                // An input the engine refuses anyway (empty text, a value out of range, a symbol font) is not asked for: the Skia path
                // below shows nothing for it.
                var payload = DecalOutlineAskable(state, source) ? DecalOutlineRequest.Payload(state, source, state.Placement) : null;
                if (payload is not null && DecalOutlineRequest.Key(payload) is var key && AskEngine(key))
                {
                    var size = DecalOutlineRequest.Size(payload);
                    var groups = DecalOutlineRequest.Groups(state.Rows);
                    decalOutlineFeed.Request(key, ct => FetchDecalOutline(payload, ct), (k, result) => OnDecalOutline(k, result, "engine", size, groups, state.Params));
                    return;
                }
            }
            else if (based is not null && state.ObjectIndex is { } o)
            {
                var key = "stored " + based.Key + " " + editor.Document.Revision;
                if (AskEngine(key))
                {
                    var groups = DecalOutlineRequest.Groups(based.Groups);
                    var stored = DecalShapeParams.FromStored(based.Params);
                    var decalKey = based.Key;
                    decalOutlineFeed.Request(key, ct => DecalStoredOutlineReader is { } reader ? reader(o, decalKey) : editor.StoredDecalOutlineAsync(o, decalKey, ct),
                        (k, result) => OnDecalOutline(k, result, "stored", double.NaN, groups, stored));
                    return;
                }
            }
        }
        if (decalOutlineFeed.Requested is not null) decalOutlineFeed.Reset();
        decalFieldBuild?.Cancel(); decalFieldBuild = null;
        RequestSkiaMask(state, source, based, shapeChanged);
    }

    private static bool DecalOutlineAskable(DecalEditState state, DecalTextSource source) =>
        source.InvalidFields().Count == 0 && !DecalSymbolFont(state.FontPath, source.Collection);

    private bool AskEngine(string key)
    {
        if (decalOutlineRefused.Contains(key) || key == decalOutlineFailed && DateTime.UtcNow < decalOutlineRetryAt) return false;
        if (key != decalOutlineFailed) decalOutlineFailed = null;
        decalMaskWanted = key;
        decalMaskRaster.Reset();
        return true;
    }

    private async Task<KernelResult<DecalOutline?>> FetchDecalOutline(JsonObject payload, CancellationToken ct)
    {
        var result = DecalOutlineReader is { } reader ? await reader(payload) : await editor.DecalOutlineAsync(payload, ct);
        return new(result.ErrorCode, result.Value, result.Message);
    }

    private void OnDecalOutline(string key, KernelResult<DecalOutline?> result, string source, double size, (int Main, int Plate) groups, DecalShapeParams shape)
    {
        if (!decalOpen || !Equals(decalMaskWanted, key)) return;
        if (!result.IsSuccess || result.Value is not { } outline)
        {
            Vela.Application.Diagnostics.AppLog.Warning("decal", "decal outline not available (" + result.ErrorCode + " " + result.Message + "): the preview uses the font on this computer");
            decalFieldBuild?.Cancel(); decalFieldBuild = null;
            if (result.IsSuccess || result.ErrorCode is ErrorCode.InvalidArgument or ErrorCode.ImportFailed or ErrorCode.Unsupported) RefuseDecalOutline(key);
            else
            {
                decalOutlineFailed = key; decalOutlineRetryAt = DateTime.UtcNow + DecalOutlineRetryDelay;
                decalOutlineFeed.Forget(key);
                DispatcherTimer.RunOnce(() => { if (decalOpen) RefreshDecalPreview(); }, DecalOutlineRetryDelay);
            }
            RefreshDecalPreview();
            return;
        }
        decalFieldBuild?.Cancel();
        var cts = decalFieldBuild = new CancellationTokenSource();
        var edge = shape.Edge ?? 0.05;
        var cap = DecalOutlineRequest.Cap(shape);
        _ = Task.Run(() =>
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            DecalField? field = null;
            try { field = DecalDistanceField.Build(outline, groups.Main, groups.Plate, edge, cap, cts.Token); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Vela.Application.Diagnostics.AppLog.Warning("decal", "decal distance field failed: " + ex.Message); }
            var ms = clock.Elapsed.TotalMilliseconds;
            Dispatcher.UIThread.Post(() =>
            {
                if (cts.IsCancellationRequested || !ReferenceEquals(decalFieldBuild, cts) || !decalOpen || !Equals(decalMaskWanted, key)) return;
                DecalFieldBuildMs = ms;
                if (field is null) { RefuseDecalOutline(key); RefreshDecalPreview(); return; }
                decalField = field; decalFieldSource = source; decalFieldSize = size; decalMaskShown = key;
                decalSolidOutline = (outline, field, groups.Main, groups.Plate, System.Diagnostics.Stopwatch.GetTimestamp());
                viewport.SetDecalField(field.Texels, field.Channels, field.Width, field.Height, (float)field.Texel);
                RefreshAfterDecalMask();
            });
        }, cts.Token);
    }

    private void RequestSkiaMask(DecalEditState state, DecalTextSource source, DecalInfo? based, bool shapeChanged)
    {
        DecalMaskInput? input = null;
        if (!decalSvg && state.FontPath is { Length: > 0 } font && !DecalNoPanelFontOutline(state) && DecalOutlineAskable(state, source))
        {
            var exact = based is { Bounds: { Length: 4 } bounds } && !shapeChanged && Math.Abs(source.Size - StoredSize(based)) <= 1e-9
                ? (bounds[0], bounds[1], bounds[2], bounds[3]) : ((double, double, double, double)?)null;
            input = new(font, source.Collection, source.Text, source.Size, source.CharGap, source.LineGap, source.Boldness, source.Skew, source.AlignH,
                state.Params.Edge ?? 0.05, exact, exact is null ? decalMaskRatio.X : 1, exact is null ? decalMaskRatio.Y : 1);
        }
        object wanted = (object?)input ?? SkiaNoInput;
        decalMaskWanted = wanted;
        if (input is null)
        {
            // Nothing to rasterise (no font here, an SVG): no mask now, whatever was shown for an earlier input goes at once; the
            // projection is off and the stand-in shows. Not left to the raster's callback, which does not run again for a second null input.
            decalMaskRaster.Reset();
            decalFieldBuild?.Cancel(); decalFieldBuild = null;
            if (decalMask is not null || decalField is not null)
            {
                decalMask = null; decalField = null; decalFieldSource = null;
                viewport.SetDecalMask(null, 0, 0);
                if (decalBounds is null) Dispatcher.UIThread.Post(() => { if (decalOpen) RefreshDecalOverlay(); });
            }
            decalMaskShown = SkiaNoInput;
            return;
        }
        // The raster of this input was handed out before but what shows now is something else (an engine field came in between):
        // rasterise it again instead of taking "same input" as done. An empty raster of this input counts as shown.
        if (decalMaskRaster.Delivered(input) && !Equals(decalMaskShown, input)) decalMaskRaster.Reset();
        decalMaskRaster.Request(input, mask =>
        {
            if (!decalOpen || !Equals(decalMaskWanted, wanted)) return;
            decalMask = mask;
            decalMaskShown = wanted;
            if (mask?.Input.Target is { } t && mask.SkiaWidth > 0 && mask.SkiaHeight > 0)
                decalMaskRatio = ((t.X1 - t.X0) / mask.SkiaWidth, (t.Y1 - t.Y0) / mask.SkiaHeight);
            decalField = null; decalFieldSource = null;
            viewport.SetDecalMask(mask?.Pixels, mask?.Width ?? 0, mask?.Height ?? 0, mask is null ? 0 : (float)((mask.X1 - mask.X0) / mask.Width));
            RefreshAfterDecalMask();
        });
    }

    private void RefreshAfterDecalMask()
    {
        if (decalBounds is null) RefreshDecalOverlay(); else RefreshDecalPreview();
    }

    private bool? decalMaskFromPanel;

    private void DropDecalMask()
    {
        decalMaskRaster.Reset();
        decalOutlineFeed.Reset();
        decalFieldBuild?.Cancel(); decalFieldBuild = null;
        decalField = null; decalFieldSource = null; decalFieldSize = double.NaN; decalMaskWanted = null; decalMaskShown = null; decalMask = null;
        viewport.SetDecalMask(null, 0, 0);
    }

    private void EndDecalPreview()
    {
        decalMaskFromPanel = null;
        decalMaskRaster.Reset();
        decalOutlineFeed.Reset();
        decalFieldBuild?.Cancel(); decalFieldBuild = null;
        decalField = null; decalFieldSource = null; decalFieldSize = double.NaN; decalOutlineRefused.Clear(); decalOutlineRefusedOrder.Clear(); decalOutlineFailed = null; decalMaskWanted = null; decalMaskShown = null;
        decalMask = null; decalSizeByPanel = false;
        viewport.SetDecalMask(null, 0, 0);
        EndDecalSolid();
        ClearDecalPreview();
        ShowDecalPreviewModeBar(false);
    }
}
