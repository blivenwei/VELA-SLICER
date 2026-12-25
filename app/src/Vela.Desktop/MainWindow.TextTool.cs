using System.Numerics;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Vela.Application;
using Vela.Application.Decals;
using Vela.Application.TextTool;
using Vela.Contracts;
using Vela.Rendering;
namespace Vela.Desktop;

// The text tool after Bambu Studio 2.9.2.62 (GLGizmoText, D-TXT-002): the toolbar's text button, the right-click Text items and "Edit
// text" open it unless the debug switch app.text_tool brings back the old text and shapes tool (MainWindow.Decal*.cs, kept as it was).
// The engine generates the text part; every regeneration is one undo step. The panel is in MainWindow.TextToolPanel.cs.
public sealed partial class MainWindow
{
    private Button? textToolButton;
    private bool textOpen, textOpening, textSending, textResend, textSliderHeld;
    private int textOpenTurn;   // raised by every open and close: an opening that waited for the engine too long is dropped
    private int textObject = -1, textInstance;
    private ulong textVolumeId;
    private bool textStandalone;
    private int textHitMesh = -1;
    private TextToolValues textValues = TextToolValues.Defaults;
    private TextFontMetrics? textMetrics;
    private TextHit? textPendingHit;
    private string? textWarning;
    private bool textFontMissing;
    private DispatcherTimer? textDebounce;
    private long textSeenRevision = -1;
    private volatile bool textListReading;

    internal bool TextToolOpen => textOpen;
    internal TextToolValues TextToolState => textValues;
    /// <summary>The new tool owns the viewport's SurfaceText handle.</summary>
    private bool TextHandleActive => textOpen && textVolumeId != 0;
    /// <summary>The old text and shapes tool answers the text entry points (debug switch app.text_tool).</summary>
    internal static bool UseOldTextTool => DebugSettings.OldTextTool;
    internal const string TextContext = "TextTool";
    private static string TT(string source) => LocalText.Get(source, TextContext);

    private Button CreateTextToolButton()
    {
        var button = textToolButton = Tool("toolbar_text", "Text shape", size: 32);
        button.Name = "TextToolButton";
        button.Click += (_, _) => { if (textOpen) CloseTextTool(); else _ = OpenTextToolAsync(); };
        viewport.SurfaceTextMove += OnTextCubePointer;
        viewport.TransformGizmoFinished += OnTextRingFinished;
        editor.SelectionChanged += _ => { if (Dispatcher.UIThread.CheckAccess()) OnTextSelectionChanged(); else Dispatcher.UIThread.Post(OnTextSelectionChanged); };
        DebugSettings.OldTextToolChanged += _ => Dispatcher.UIThread.Post(() => { if (UseOldTextTool) CloseTextTool(); else CloseDecalTool(flush: true); RefreshTextToolAvailability(); });
        return button;
    }

    private string? TextToolReason()
    {
        if (busy || closing || editor.IsSlicing) return LocalText.Get("Wait for the current operation to finish.");
        if (IsPreviewMode || PaintModeActive || CutToolActive) return LocalText.Get("Return to Prepare and finish the active tool first.");
        var snapshot = editor.Document.Snapshot();
        if (!editor.TextToolServed(snapshot.ProjectAuthority is not null)) return LocalText.Get(EditorSession.TextEngineMissing);
        if (editor.Selection.IsEmpty)
        {
            if (!editor.TextModelServed) return LocalText.Get(EditorSession.TextEngineMissing);
            return editor.DecalToolUnavailableReason(null) is { } locked ? LocalText.Get(locked) : null;
        }
        if (editor.Selection.Items.Length != 1) return LocalText.Get("Please select single object.");
        return editor.DecalToolUnavailableReason(editor.Selection.Items[0].ObjectIndex) is { } why ? LocalText.Get(why) : null;
    }

    private void RefreshTextToolAvailability()
    {
        var old = UseOldTextTool;
        if (decalButton is not null) decalButton.IsVisible = old;
        if (textToolButton is null) return;
        textToolButton.IsVisible = !old;
        var why = TextToolReason();
        textToolButton.IsEnabled = why is null || textOpen;
        ToolTip.SetTip(textToolButton, LocalText.Get("Text shape") + (why is null || textOpen ? "" : "\n" + why));
        ToolTip.SetShowOnDisabled(textToolButton, true);
        MarkPaintToggle(textToolButton, textOpen);
        if (textOpen && (IsPreviewMode || PaintModeActive || CutToolActive || closing)) { CloseTextTool(); return; }
        var revision = editor.Document.Revision;
        if (textOpen && revision != textSeenRevision && !textSending) { textSeenRevision = revision; _ = ReloadTextAfterRevisionAsync(); }
        // the menus tell a text part from the list of the current revision
        else if (!old && !textOpen && !textOpening && !textListReading && !busy && !editor.IsSlicing && editor.TextScene.Revision != revision
            && editor.Document.Snapshot() is { Geometry: not null } s && editor.TextToolServed(s.ProjectAuthority is not null))
        { textListReading = true; _ = editor.ReadTextsAsync().ContinueWith(_ => textListReading = false, TaskScheduler.Default); }
    }

    // ---- open / close ----

    /// <summary>Bambu on_shortcut_key / load_init_text: a selected text part is edited; a selected object gets a new "Text" at the
    /// surface under the view's centre (no hit: in front of the object on the bed); nothing selected adds a text object.
    /// <paramref name="volumeType"/> / <paramref name="hit"/>: from the right-click Add ▸ Text rows.</summary>
    internal async Task OpenTextToolAsync(int volumeType = 0, PaintHit? hit = null)
    {
        if (UseOldTextTool) { OpenDecalTool(); return; }
        if (textOpening) return;
        if (textOpen) CloseTextTool();
        if (!OpenAfterTransformFlush(() => _ = OpenTextToolAsync(volumeType, hit))) return;
        if (!CloseOtherModelTools(ModelToolOwner.Text, retry: () => _ = OpenTextToolAsync(volumeType, hit))) return;
        if (TextToolReason() is { } reason) { status.Text = reason; return; }
        textOpening = true;
        var turn = ++textOpenTurn;
        // The engine is read, and a new text made, without locking the window. Another tool or page opened meanwhile stays: the text is
        // there and selected, its tool does not open beside the other one.
        void Open(TextPartView text) { if (turn == textOpenTurn) OpenOnText(text); }
        try
        {
            var read = await editor.ReadTextsAsync();
            if (!read.IsSuccess) { status.Text = TextFailure(read.ErrorCode, read.Message); return; }
            if (editor.SelectedTextPart() is { } part) { Open(part); return; }
            var fonts = InstalledTextFonts();
            var font = TextToolFonts.Default(fonts, DefaultTextFont(fonts));
            if (font is null) { status.Text = TT("No font is installed."); return; }
            var values = TextToolValues.Defaults with { FontPath = font.Path, FontIndex = font.Collection, FontName = TextToolFonts.FaceName(font), VolumeType = volumeType };
            if (editor.Selection.IsEmpty)
            {
                if (values.ToParams(TextToolFonts.Fallbacks(fonts)) is not { } standalone) return;
                busy = true; UpdateAvailability();
                KernelResult added;
                try { added = await editor.AddTextObjectAsync(standalone with { SurfaceType = TextToolProtocol.SurfaceNone }, TT("Text")); }
                finally { busy = false; UpdateAvailability(); }
                if (!added.IsSuccess) { status.Text = TextFailure(added.ErrorCode, added.Message); return; }
                ApplySceneChange();
                var count = editor.SceneJson?.GetProperty("objects").GetArrayLength() ?? 0;
                if (count == 0) return;
                editor.SelectObjects([count - 1]);
                textSending = true;
                KernelResult<int> attached;
                try { attached = await editor.AttachTextAsync(count - 1, standalone with { SurfaceType = TextToolProtocol.SurfaceNone }); }
                finally { textSending = false; }
                if (!attached.IsSuccess) { status.Text = TT("Warning: Text creation failed.") + "\n" + TextFailure(attached.ErrorCode, attached.Message); return; }
                ApplySceneChange();
                editor.SelectObjects([count - 1]);
                var again = await editor.ReadTextsAsync();
                if (again.IsSuccess && editor.SelectedTextPart() is { } made) Open(made);
                return;
            }
            if (editor.Selection.Items is not [{ VolumeIndex: < 0 } item]) { status.Text = LocalText.Get("Please select single object."); return; }
            var instance = Math.Max(0, item.InstanceIndex);
            var place = hit is { } h && h.ObjectIndex == item.ObjectIndex && IsTextHost(h.ObjectIndex, h.VolumeIndex) ? h : CentrePick(item.ObjectIndex, instance);
            var created = await CreateTextOn(item.ObjectIndex, instance, values, place);
            if (created is not { } index) return;
            var list = await editor.ReadTextsAsync();
            if (list.IsSuccess && list.Value!.Find(item.ObjectIndex, index) is { } fresh) Open(fresh);
        }
        finally { textOpening = false; RefreshTextToolAvailability(); }
    }

    private async Task<int?> CreateTextOn(int objectIndex, int instance, TextToolValues values, PaintHit? place)
    {
        if (values.ToParams(TextToolFonts.Fallbacks(InstalledTextFonts())) is not { } p) return null;
        textSending = true;
        try
        {
            var result = await editor.CreateTextAsync(objectIndex, instance, p, place is { } at ? Hit(at) : null);
            if (!result.IsSuccess || result.Value < 0) { status.Text = TT("Warning: Text creation failed.") + (result.Message is { } m ? "\n" + m : ""); return null; }
            ApplySceneChange();
            return result.Value;
        }
        finally { textSending = false; }
    }

    private static TextHit Hit(PaintHit h) =>
        new(h.VolumeIndex, [h.WorldHit.X, h.WorldHit.Y, h.WorldHit.Z], [h.WorldNormal.X, h.WorldNormal.Y, h.WorldNormal.Z]);

    /// <summary>Bambu filter_model_volume: the text lands on model parts that are not text.</summary>
    private bool IsTextHost(int objectIndex, int volumeIndex) =>
        VolumeType(objectIndex, volumeIndex) == 0 && editor.TextScene.Find(objectIndex, volumeIndex) is null;

    /// <summary>Bambu find_glvoloume_render_screen_cs + update_raycast_cache: the object's surface under the view's centre.</summary>
    private PaintHit? CentrePick(int objectIndex, int instance)
    {
        var size = viewport.Bounds.Size;
        if (size.Width <= 0 || size.Height <= 0) return null;
        try { return viewport.Pick(new(size.Width / 2, size.Height / 2), (o, i, v) => o == objectIndex && i == instance && IsTextHost(o, v)); }
        catch (Exception ex) when (ex is InvalidOperationException or AggregateException) { return null; }
    }

    private void OpenOnText(TextPartView part)
    {
        textObject = part.Object; textVolumeId = part.VolumeId; textStandalone = part.Standalone; textHitMesh = part.Info.HitMesh;
        textInstance = editor.Selection.Items is [var item] && item.ObjectIndex == part.Object ? Math.Max(0, item.InstanceIndex) : 0;
        LoadTextValues(part);
        textOpen = true; textSeenRevision = editor.Document.Revision; textWarning = null; textPendingHit = null;
        viewport.SurfacePickFilter = (o, i, v) => o == textObject && IsTextHost(o, v);
        EnsureTextPanel();
        textPanel!.IsVisible = true;
        FillTextPanel();
        RefreshTextHandle();
        RefreshTextToolAvailability();
        RefreshToolView();
        _ = RefreshTextMetricsAsync();
    }

    private void LoadTextValues(TextPartView part)
    {
        var fonts = InstalledTextFonts();
        var font = TextToolFonts.ByFaceName(fonts, part.Info.FontName);
        // a family name in any language (Bambu writes the face name Windows shows, e.g. 微软雅黑)
        if (font is null && textFamiliesTask is { IsCompletedSuccessfully: true } read && TextFontFamilies.Find(read.Result.Families, part.Info.FontName) is { } family)
            font = new DecalFontChoice(family.EnglishName, family.Path, family.Index);
        textFontMissing = font is null;
        font ??= TextToolFonts.Default(fonts, DefaultTextFont(fonts));
        textValues = TextToolValues.From(part, part.Type, font, textMetrics);
        if (textFontMissing && font is not null) textValues = textValues with { FontPath = font.Path, FontIndex = font.Collection };
    }

    internal void CloseTextTool()
    {
        if (!textOpen && !textOpening) return;
        textOpenTurn++;
        var pending = textDebounce?.IsEnabled == true;
        textDebounce?.Stop();
        if (pending && textOpen) _ = SendTextAsync();   // a change waiting for the pause is generated, as Bambu's job on close
        textOpen = false; textSliderHeld = false; textPendingHit = null;
        if (textPanel is not null) textPanel.IsVisible = false;
        if (viewport.SurfaceOwner == SurfaceGestureOwner.None) viewport.SurfacePickFilter = null;
        viewport.SetTransformGizmo(TransformGizmoMode.None, default, editor.Document.Revision);
        RefreshTextToolAvailability();
        RefreshTransformHandles();
        RefreshToolView();
    }

    private bool TryHandleTextToolKey(KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !textOpen || e.Source is TextBox) return false;
        e.Handled = true;
        if (viewport.SurfaceTextMoving || viewport.TransformGizmoDragging) { viewport.CancelTransformGizmo(); RefreshTextHandle(); return true; }
        CloseTextTool();
        return true;
    }

    private void OnTextSelectionChanged()
    {
        if (!textOpen || textSending || textOpening) return;
        // Bambu closes the gizmo when the text loses the selection.
        var part = editor.SelectedTextPart();
        if (part is null || part.VolumeId != textVolumeId) CloseTextTool();
    }

    /// <summary>Undo / redo or another edit: the text is read back (Bambu data_changed); a text that is gone closes the tool.</summary>
    private async Task ReloadTextAfterRevisionAsync()
    {
        var read = await editor.ReadTextsAsync();
        if (!textOpen || textSending) return;
        var part = read.IsSuccess ? read.Value!.Texts.FirstOrDefault(t => t.VolumeId == textVolumeId) : null;
        if (part is null) { CloseTextTool(); return; }
        textObject = part.Object; textStandalone = part.Standalone; textHitMesh = part.Info.HitMesh;
        if (textDebounce?.IsEnabled != true && !textSliderHeld) { LoadTextValues(part); FillTextPanel(); }
        RefreshTextHandle();
        RefreshToolView();   // its object may have another number, or the text is an object of its own now
    }

    private async Task RefreshTextMetricsAsync()
    {
        if (textValues.FontPath is not { } path) { textMetrics = null; return; }
        var metrics = await editor.TextFontMetricsAsync(path, textValues.FontIndex, textValues.Size);
        if (!textOpen || textValues.FontPath != path) return;
        textMetrics = metrics;
        FillTextPanel();
    }

    // ---- sending ----

    /// <summary>A change from the panel: generated after a pause (Bambu queues a job per change and cancels the previous one); a slider
    /// held down waits for its release.</summary>
    private void ScheduleTextSend()
    {
        if (!textOpen) return;
        if (textDebounce is null)
        {
            textDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
            textDebounce.Tick += (_, _) => { if (textSliderHeld) return; textDebounce!.Stop(); _ = SendTextAsync(); };
        }
        textDebounce.Stop(); textDebounce.Start();
    }

    private async Task SendTextAsync(TextHit? hit = null)
    {
        if (hit is not null) textPendingHit = hit;
        if (textSending) { textResend = true; return; }
        textSending = true;
        try
        {
            do
            {
                textResend = false;
                var placed = textPendingHit; textPendingHit = null;
                var target = editor.TextScene.Texts.FirstOrDefault(t => t.VolumeId == textVolumeId);
                if (target is null || textValues.ToParams(TextToolFonts.Fallbacks(InstalledTextFonts())) is not { } p) break;
                var result = await editor.UpdateTextAsync(target.Object, textInstance, target.Volume, textStandalone ? p with { SurfaceType = TextToolProtocol.SurfaceNone } : p, placed);
                textWarning = result.IsSuccess ? null : TT("Warning: Text creation failed.") + (result.Message is { } m ? "\n" + m : "");
                if (!result.IsSuccess && placed is not null) ShowPendingTransforms();   // a failed drop puts the dragged text back
                if (result.IsSuccess)
                {
                    ApplySceneChange();
                    textFontMissing = false;
                    var read = await editor.ReadTextsAsync();
                    if (read.IsSuccess && read.Value!.Texts.FirstOrDefault(t => t.VolumeId == textVolumeId) is { } now)
                    { textObject = now.Object; textStandalone = now.Standalone; textHitMesh = now.Info.HitMesh; }
                }
                textSeenRevision = editor.Document.Revision;
            } while (textResend && textOpen);
        }
        finally
        {
            textSending = false;
            // something else may have been selected while the text was generated
            if (editor.TextScene.Revision == editor.Document.Revision) OnTextSelectionChanged();
            if (textOpen) { FillTextPanel(); RefreshTextHandle(); RefreshToolView(); }
        }
    }

    // ---- the handle: the yellow cube moves the text over the surface, the ring turns it ----

    /// <summary>The text part as drawn: its world transform (row-major 4 × 4) and its mesh's world box.</summary>
    private (float[] T, Vector3 Min, Vector3 Max)? TextShown()
    {
        var part = editor.TextScene.Texts.FirstOrDefault(t => t.VolumeId == textVolumeId);
        if (part is null) return null;
        var mesh = ShownMeshes.FirstOrDefault(m => m.ObjectIndex == part.Object && m.InstanceIndex == textInstance && m.VolumeIndex == part.Volume);
        if (mesh is null) return null;
        var t = mesh.Transform.Select(x => (float)x).ToArray(); var v = mesh.Mesh.Vertices;
        var lo = new Vector3(float.MaxValue); var hi = new Vector3(float.MinValue);
        for (var i = 0; i + 2 < v.Length; i += 3)
        {
            var w = new Vector3(t[0] * v[i] + t[1] * v[i + 1] + t[2] * v[i + 2] + t[3], t[4] * v[i] + t[5] * v[i + 1] + t[6] * v[i + 2] + t[7],
                t[8] * v[i] + t[9] * v[i + 1] + t[10] * v[i + 2] + t[11]);
            lo = Vector3.Min(lo, w); hi = Vector3.Max(hi, w);
        }
        return (t, lo, hi);
    }

    private void RefreshTextHandle()
    {
        if (!TextHandleActive || viewport.TransformGizmoDragging || viewport.SurfaceTextMoving) return;
        if (TextShown() is not { } shown) { viewport.SetTransformGizmo(TransformGizmoMode.None, default, editor.Document.Revision); return; }
        var t = shown.T;
        var x = Vector3.Normalize(new(t[0], t[4], t[8])); var y0 = new Vector3(t[1], t[5], t[9]);
        var z = Vector3.Normalize(Vector3.Cross(x, y0)); var y = Vector3.Cross(z, x);
        var basis = new Matrix4x4(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, 0, 0, 0, 1);
        var size = Math.Max(1, (shown.Max - shown.Min).Length());
        try { viewport.SetTransformGizmo(TransformGizmoMode.SurfaceText, new(t[3], t[7], t[11]), editor.Document.Revision, basis, new(size, size, size), previewSelection: false, ringRadius: 5 + size / 2); }
        catch (ArgumentException) { viewport.SetTransformGizmo(TransformGizmoMode.None, default, editor.Document.Revision); }
    }

    /// <summary>Bambu on_update / on_stop_dragging for the cube: the drop point becomes the text's position and normal and the text is
    /// generated there; a standalone text object (no host surface) is moved over the bed instead (as a drag of the object).</summary>
    private void OnTextCubePointer(PaintPointerEvent e)
    {
        if (!TextHandleActive) return;
        switch (e.Kind)
        {
            case PaintPointerKind.Down:
                textDragGrab = null;
                textDrag = TextShown() is { } shown ? new TextDragState(shown.T.Select(x => (double)x).ToArray(), null, null) : null;
                return;
            case PaintPointerKind.Move:
                if (textDrag is { } drag) FollowTextDrag(drag, e);
                return;
            case PaintPointerKind.Up:
                var done = textDrag; textDrag = null;
                if (textStandalone)
                {
                    // Bambu on_stop_dragging with only text: the move is written as the object's move (do_move), nothing regenerated
                    if (done?.ObjectMove is { } d && Math.Abs(d[0]) + Math.Abs(d[1]) > 1e-9 && editor.SceneJson is { } scene)
                        _ = QueueTransforms([new TransformEdit(textObject, textInstance, -1,
                            ModelTransforms.Multiply(ModelTransforms.Translation(d[0], d[1], 0), ModelTransforms.InstanceMatrix(scene, textObject, textInstance)))], TransformDrop.Move);
                    else { ShowPendingTransforms(); RefreshTextHandle(); }
                    return;
                }
                if (done?.Placed is { } placed)
                {
                    // the text stays where it was dropped until the regenerated part replaces it (no jump back, no flicker)
                    textDebounce?.Stop(); _ = SendTextAsync(Hit(placed));
                }
                else { ShowPendingTransforms(); RefreshTextHandle(); }
                return;
            case PaintPointerKind.Cancel:
                textDrag = null;
                ShowPendingTransforms(); RefreshTextHandle();
                return;
        }
    }

    /// <summary>The cube held: <see cref="Start"/> is the text's world matrix when the drag began; <see cref="Placed"/> the last surface
    /// hit it follows; <see cref="ObjectMove"/> the bed-plane offset of a standalone text object.</summary>
    private sealed record TextDragState(double[] Start, PaintHit? Placed, double[]? ObjectMove);
    private TextDragState? textDrag;

    /// <summary>
    /// The text follows the cursor during the drag as Bambu's (GLGizmoText::on_update 2315–2386): on the host's surface its shown
    /// transform is turned to the normal under the cursor and moved to the hit point (<see cref="TextToolDrag.Follow"/>); a standalone
    /// text object slides with its whole instance in the horizontal plane through the cube (drag_only_text_in_bed_plane 2300–2313). Only
    /// the drawn transforms change (no engine work, no undo step) until the drop.
    /// </summary>
    private void FollowTextDrag(TextDragState drag, PaintPointerEvent e)
    {
        var meshes = viewport.SceneMeshes;
        if (textStandalone)
        {
            if (viewport.RayAt(e.Position) is not { } ray) return;
            double z = drag.Start[11];
            if (drag.ObjectMove is null && textDragGrab is null)
                textDragGrab = TextToolDrag.OnPlane([ray.Origin.X, ray.Origin.Y, ray.Origin.Z], [ray.Direction.X, ray.Direction.Y, ray.Direction.Z], z);
            if (textDragGrab is not { } grab || TextToolDrag.OnPlane([ray.Origin.X, ray.Origin.Y, ray.Origin.Z], [ray.Direction.X, ray.Direction.Y, ray.Direction.Z], z) is not { } at) return;
            double[] move = [at[0] - grab[0], at[1] - grab[1]];
            textDrag = drag with { ObjectMove = move };
            var shift = ModelTransforms.Translation(move[0], move[1], 0);
            var perMesh = new Dictionary<int, Matrix4x4>();
            for (var m = 0; m < meshes.Count; m++)
                if (meshes[m].ObjectIndex == textObject && meshes[m].InstanceIndex == textInstance) perMesh[m] = ToMatrix(shift);
            viewport.SetPendingTransforms(perMesh);
            MoveTextHandle(ModelTransforms.Multiply(shift, drag.Start));
            return;
        }
        if (e.Hit is not { } hit || hit.ObjectIndex != textObject || !IsTextHost(hit.ObjectIndex, hit.VolumeIndex)) return;
        var part = editor.TextScene.Texts.FirstOrDefault(t => t.VolumeId == textVolumeId);
        var index = part is null ? -1 : FindMesh(meshes, part.Object, textInstance, part.Volume);
        if (index < 0) return;
        var world = TextToolDrag.Follow(drag.Start, [hit.WorldNormal.X, hit.WorldNormal.Y, hit.WorldNormal.Z], [hit.WorldHit.X, hit.WorldHit.Y, hit.WorldHit.Z]);
        textDrag = drag with { Placed = hit };
        viewport.SetPendingTransforms(new Dictionary<int, Matrix4x4> { [index] = ToMatrix(ModelTransforms.Multiply(world, ModelTransforms.Invert(drag.Start))) });
        MoveTextHandle(world);
    }
    private double[]? textDragGrab;

    private static int FindMesh(IReadOnlyList<RenderMesh> meshes, int o, int i, int v)
    {
        for (var m = 0; m < meshes.Count; m++)
            if (meshes[m].ObjectIndex == o && meshes[m].InstanceIndex == i && meshes[m].VolumeIndex == v) return m;
        return -1;
    }

    /// <summary>A row-major, column-vector 4 × 4 as the viewport's row-vector matrix (as ShowPendingTransforms).</summary>
    private static Matrix4x4 ToMatrix(double[] d) => new((float)d[0], (float)d[4], (float)d[8], (float)d[12], (float)d[1], (float)d[5], (float)d[9], (float)d[13],
        (float)d[2], (float)d[6], (float)d[10], (float)d[14], (float)d[3], (float)d[7], (float)d[11], (float)d[15]);

    /// <summary>The cube and ring follow the dragged text (the held cube drag goes on: same mode and revision).</summary>
    private void MoveTextHandle(double[] world)
    {
        var x = Vector3.Normalize(new((float)world[0], (float)world[4], (float)world[8])); var y0 = new Vector3((float)world[1], (float)world[5], (float)world[9]);
        var z = Vector3.Normalize(Vector3.Cross(x, y0)); var y = Vector3.Cross(z, x);
        var basis = new Matrix4x4(x.X, x.Y, x.Z, 0, y.X, y.Y, y.Z, 0, z.X, z.Y, z.Z, 0, 0, 0, 0, 1);
        try { viewport.SetTransformGizmo(TransformGizmoMode.SurfaceText, new((float)world[3], (float)world[7], (float)world[11]), editor.Document.Revision, basis, previewSelection: false); }
        catch (ArgumentException) { }
    }

    /// <summary>The ring: the turn about the text normal is added to the angle and the text generated again (Bambu draw_rotation /
    /// on_stop_dragging of the rotate gizmo).</summary>
    private void OnTextRingFinished(TransformGizmoDelta delta)
    {
        if (!TextHandleActive || closing || delta.Mode is not (TransformGizmoMode.Rotate or TransformGizmoMode.SurfaceText) || TextShown() is not { } shown) return;
        var w = delta.WorldMatrix; var t = shown.T;
        var x = Vector3.Normalize(new(t[0], t[4], t[8])); var z = Vector3.Normalize(Vector3.Cross(x, new(t[1], t[5], t[9])));
        var turn = TextToolValues.RingTurn([w[0], w[1], w[2], w[4], w[5], w[6], w[8], w[9], w[10]], [x.X, x.Y, x.Z], [z.X, z.Y, z.Z]);
        viewport.CancelTransformGizmo();
        if (Math.Abs(turn) < 1e-6) { RefreshTextHandle(); return; }
        textValues = textValues with { Angle = TextToolValues.WrapAngle(textValues.Angle + turn) };
        FillTextPanel();
        textDebounce?.Stop();
        _ = SendTextAsync();
    }
}
