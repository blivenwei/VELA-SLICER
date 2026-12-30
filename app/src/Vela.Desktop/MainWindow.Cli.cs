using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop;

/// <summary>What the command line reads from a workspace, and the UI entries it presses; changes go through the controls' own handlers.</summary>
public sealed partial class MainWindow
{
    /// <summary>Busy, closing, or the tab window between two tabs (it disables every workspace while a tab opens or closes).</summary>
    internal bool CliBusy => busy || closing || presentationOwner is ProjectTabWindow { IsTransitionBusy: true };
    internal string? CliBusyText => busy ? status.Text : closing ? "closing" : CliBusy ? "switching project tabs" : null;
    internal EditorSession CliEditor => editor;
    /// <summary>How many steps Undo can take back now. A command reads it before and after its edit and reports the difference as
    /// "undo_steps": the steps the edit really made (0 when it changed nothing).</summary>
    internal int CliUndoDepth => editor.Document.MarkHistory().Depth;

    internal string? CliTab => notebookTabs.FirstOrDefault(t => t.Button.Classes.Contains("selected")).Button?.Name is { } name && name.EndsWith("Tab", StringComparison.Ordinal)
        ? (name == "ProjectInfoTab" ? "project" : name[..^3].ToLowerInvariant()) : null;

    internal string? CliTool => DecalToolOpen ? "decal" : ActiveGizmo != GizmoKind.None ? ActiveGizmo.ToString().ToLowerInvariant() : null;

    /// <summary>Presses a notebook tab like a click; refused where the user could not press it.</summary>
    internal KernelResult CliPressTab(string tab)
    {
        var name = tab.ToLowerInvariant() == "project" ? "ProjectInfoTab" : char.ToUpperInvariant(tab[0]) + tab[1..].ToLowerInvariant() + "Tab";
        if (notebookTabs.FirstOrDefault(t => t.Button.Name == name).Button is not { } button)
            return new(ErrorCode.InvalidArgument, "Unknown tab " + tab + ".");
        if (!button.IsEffectivelyEnabled) return new(ErrorCode.Unsupported, "The " + tab + " tab cannot be selected now.");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        return new(ErrorCode.Success);
    }

    // The current placeholder (x / y world, with a drag not yet applied) and, as "towers", every plate's (D-TWC-010).
    internal JsonObject CliTower() => viewport.WipeTower is { } tower
        ? new JsonObject { ["visible"] = true, ["plate"] = tower.Plate + 1, ["x"] = Math.Round(tower.X + viewport.WipeTowerOffset.X, 3), ["y"] = Math.Round(tower.Y + viewport.WipeTowerOffset.Y, 3),
            ["config_x"] = Config("wipe_tower_x"), ["config_y"] = Config("wipe_tower_y"), ["busy"] = CliBusy, ["moving"] = TowerMoveOperation is { IsCompleted: false },
            ["towers"] = new JsonArray(viewport.WipeTowers.Select(t => (JsonNode?)new JsonObject
            {
                ["plate"] = t.Plate + 1, ["x"] = Math.Round(t.X, 3), ["y"] = Math.Round(t.Y, 3), ["plate_x"] = Math.Round(t.ConfigX, 3), ["plate_y"] = Math.Round(t.ConfigY, 3),
                ["width"] = Math.Round(t.Width, 3), ["depth"] = Math.Round(t.Depth, 3), ["height"] = Math.Round(t.Height, 3),
                ["filaments"] = new JsonArray(t.Filaments.Select(f => (JsonNode?)f).ToArray()),
            }).ToArray()) }
        : new JsonObject { ["visible"] = false, ["busy"] = CliBusy, ["towers"] = new JsonArray() };

    /// <summary>Drops the placeholder at (x, y) like the end of a left-button drag (refused where the drag is). The task ends when the
    /// moves dropped so far are with the engine.</summary>
    internal (Task? Done, KernelResult Result) CliDropTower(double x, double y, int? plate = null)
    {
        if (closing || IsPreviewMode) return (null, new(ErrorCode.Unsupported, MovePreviewText));
        if (viewport.WipeTower is null) return (null, new(ErrorCode.InvalidArgument, "No prime tower is shown."));
        if (plate is { } p && !viewport.SelectWipeTowerOfPlate(p - 1)) return (null, new(ErrorCode.InvalidArgument, "No prime tower is shown on that plate."));
        if (!viewport.MoveEnabled)
        {
            var (code, message) = MoveBlockedReason();
            ReportEditFailure("move", code, message);
            return (null, new(code, message));
        }
        viewport.DropWipeTower(x, y);
        return (TowerMoveOperation, new(ErrorCode.Success));
    }

    internal Guid? CliLoadedPreviewJob => loadedPreviewJob;
    /// <summary>The owner has typed sidebar values not submitted, or text-tool changes not generated: leaving would ask about them.</summary>
    internal bool CliHasOwnerEdits => parameterTextDrafts.Count > 0 || DecalToolOpen || DecalRetainedCount > 0;
    internal (bool Active, string? Tab, int Plate, Guid? Job) CliViewState => (IsPresentationActive, CliTab, editor.ActivePlateIndex, IsPreviewMode ? loadedPreviewJob : null);
    internal bool CliSliceRunning => sliceRunning;

    internal Guid?[] CliPlateJobs() => editor.PlateResults.Select(r => r.Slice?.Preview.JobId).ToArray();

    /// <summary>Starts the slice like the slice button. Null task: refused with the reason the button is grey. The task ends with the
    /// slice's own result.</summary>
    internal (Task<KernelResult>? Run, KernelResult Refused) CliStartSlice(bool all)
    {
        if (busy || closing) return (null, new(ErrorCode.Busy));
        if (editor.Meshes.Count == 0) return (null, new(ErrorCode.InvalidArgument, "Nothing to slice: the plate is empty."));
        if (!HasComposedConfiguration) return (null, new(ErrorCode.ConfigurationInvalid, "No printer, filament and process preset is selected."));
        if (CutToolActive || SurfaceToolActive || AssemblyToolActive) return (null, new(ErrorCode.Unsupported, "A model tool is open; close it first."));
        if (SliceSelection != (all ? SliceAction.SliceAll : SliceAction.SlicePlate)) SelectSliceAction(all ? SliceAction.SliceAll : SliceAction.SlicePlate);
        async Task<KernelResult> Run()
        {
            await Slice();
            return LastSliceResult ?? new(ErrorCode.Cancelled, "The slice did not start.");
        }
        return (Run(), new(ErrorCode.Success));
    }

    internal async Task<bool> CliSettleAsync(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline && !Cli.CliHost.Stopping.IsCompleted)
        {
            Task?[] pending = [FilamentListOperation, UserPresetOperation, HeadOperation, ParameterOperation, NozzleRuleOperation,
                NozzleRuleFollowOperation, FlushVolumesOperation, FilamentSyncOperation, ObjectFilamentOperation, TowerMoveOperation];
            var running = pending.Where(t => t is { IsCompleted: false }).Select(t => t!).ToArray();
            if (running.Length == 0 && !CliBusy) return true;
            if (running.Length > 0)
                try { await Task.WhenAny(Task.WhenAll(running), Task.Delay(deadline - DateTime.UtcNow), Cli.CliHost.Stopping); }
                catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException) { }
            else await Task.Delay(50);
        }
        return false;
    }

    internal IReadOnlyDictionary<string, OptionDefinition>? CliParameterSchema => parameterSchema;
    internal Task<KernelResult<IReadOnlyList<OptionDefinition>>> CliOptionSchemaAsync(IReadOnlyList<string> keys) =>
        (OptionSchemaSource ?? (k => editor.GetOptionSchemaAsync(k)))(keys);

    internal DesktopDeviceRuntime.Connection? CliDevice => sharedDevice;
    internal Func<Vela.Application.Device.Camera.CameraEndpoint, Vela.Application.Device.Agents.ICameraFeed> CliCameraFactory => DeviceCameraFactory;
    internal Task<KernelResult<Vela.Application.Tco.Safety.TcoDiagnosticManifest>> CliWriteDiagnosticsAsync(string path, bool includeGcode) =>
        new Tco.Safety.TcoDiagnosticWindow(ct => editor.CollectDiagnosticsAsync(ct)).WriteAsync(path, includeGcode && editor.CurrentSlice is not null);

    /// <summary>The preview's toolpaths are on screen: the WebGPU layer shows a frame of the current load (when that layer is in use).</summary>
    internal bool CliToolpathsDrawn => webGpuLayer is not { Available: true } || webGpuLayer.Presenting;

    /// <summary>The preview page shows what it has: the toolpaths, or the models of a plate that has none.</summary>
    internal bool CliPreviewDrawn => CliToolpathsDrawn || !busy && editor.CurrentPreview is null && viewport.ShellMeshCount > 0;

    internal Avalonia.Controls.Window CliShownWindow => presentationOwner ?? this;   // the tab window, also while a dialog it owns is open
    internal int SlotCountForCli => FilamentSlots.Count(editor.Document.Snapshot().ConfigurationJson);

    internal sealed record ViewportShot(string Tab, int Plate, Guid? Job, int Width, int Height, System.Numerics.Vector3 Target, double Distance, double Zoom);

    /// <summary>The 3D view as it is (camera untouched): the GL frame, and in the preview the WebGPU toolpath frame over it. Refused
    /// when the tab is in the background or another page covers the view.</summary>
    internal async Task<KernelResult<ViewportShot>> CliCaptureViewportAsync(string path, TimeSpan timeout)
    {
        if (!IsPresentationActive) return new(ErrorCode.Cancelled, null, "session_inactive");
        var tab = CliTab;
        if (tab is not ("prepare" or "preview")) return new(ErrorCode.InvalidArgument, null, "not_in_3d_view");
        var deadline = DateTime.UtcNow + timeout;
        var state = CliViewState;
        if (IsPreviewMode)
            while (!CliPreviewDrawn)
            {
                if (DateTime.UtcNow > deadline || Cli.CliHost.Stopping.IsCompleted) return new(ErrorCode.Busy, null, "preview_not_drawn");
                await Task.Delay(50);
                if (CliViewState != state) return new(ErrorCode.Busy, null, "view_changed");
            }
        var job = IsPreviewMode ? loadedPreviewJob : null;
        var gl = Vela.Contracts.AppTemp.NewFilePath("vela-cli-shot-", ".png");
        try
        {
            var capture = viewport.CaptureNextFrameAsync(gl);
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero || await Task.WhenAny(capture, Task.Delay(left), Cli.CliHost.Stopping) != capture)
            {
                // The capture stays pending until a frame is drawn: its file is removed when it is written.
                _ = capture.ContinueWith(_ => { try { File.Delete(gl); } catch (IOException) { } catch (UnauthorizedAccessException) { } }, TaskScheduler.Default);
                return new(ErrorCode.Busy, null, "no_frame");
            }
            if (!await capture) return new(ErrorCode.IoError, null, "no_frame");
            if (CliViewState != state) return new(ErrorCode.Busy, null, "view_changed");
            using var frame = new Avalonia.Media.Imaging.Bitmap(gl);
            int width = frame.PixelSize.Width, height = frame.PixelSize.Height;
            using var output = new Avalonia.Media.Imaging.RenderTargetBitmap(new Avalonia.PixelSize(width, height), new Avalonia.Vector(96, 96));
            using (var context = output.CreateDrawingContext())
            {
                context.DrawImage(frame, new Avalonia.Rect(0, 0, width, height));
                if (IsPreviewMode && webGpuLayer?.CopyPresentedFrame() is { } toolpaths)
                {
                    using var layer = new Avalonia.Media.Imaging.WriteableBitmap(new Avalonia.PixelSize(toolpaths.Width, toolpaths.Height), new Avalonia.Vector(96, 96),
                        Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul);
                    using (var locked = layer.Lock())
                        for (var y = 0; y < toolpaths.Height; y++)
                            System.Runtime.InteropServices.Marshal.Copy(toolpaths.Pixels, y * toolpaths.Width * 4, locked.Address + y * locked.RowBytes, toolpaths.Width * 4);
                    context.DrawImage(layer, new Avalonia.Rect(0, 0, toolpaths.Width, toolpaths.Height), new Avalonia.Rect(0, 0, width, height));
                }
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            output.Save(path);
            var camera = viewport.Camera;
            return new(ErrorCode.Success, new(tab, editor.ActivePlateIndex, job, width, height, camera.Target, camera.Distance, camera.Zoom));
        }
        finally { try { File.Delete(gl); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    internal Task<KernelResult> CliExportGcodeAsync(string path) => ExportGcodeFromUserAsync(() => Task.FromResult<string?>(path));

    internal Task CliCancelSlice() => CancelSlice();

    internal JsonObject CliProjectInfo()
    {
        var snapshot = editor.Document.Snapshot();
        var save = editor.Document.SaveState;
        var plates = editor.Plates;
        return new JsonObject
        {
            ["session"] = WorkspaceSessionId.ToString(),
            ["title"] = WorkspaceTabTitle,
            ["path"] = save.CurrentLocation,
            ["workspace_copy"] = snapshot.KernelInputPath,
            ["source"] = snapshot.ProjectPath,
            ["complete_project"] = snapshot.ProjectAuthority is not null,
            ["dirty"] = save.IsDirty,
            ["revision"] = snapshot.Revision,
            ["plates"] = plates.Count,
            ["active_plate"] = editor.ActivePlateIndex,
            ["objects"] = snapshot.Geometry?.Json.TryGetProperty("objects", out var objects) == true ? objects.GetArrayLength() : 0,
        };
    }

    internal JsonArray CliPlates()
    {
        var plates = new JsonArray();
        var active = editor.ActivePlateIndex;
        foreach (var plate in editor.Plates)
        {
            var result = editor.GetPlateResultAvailability(plate.Index);
            plates.Add(new JsonObject
            {
                ["index"] = plate.Index,
                ["name"] = plate.Name,
                ["active"] = plate.Index == active,
                ["locked"] = plate.Locked,
                // where the plate's bed sits in world coordinates (object.list's plate_origin): an empty plate has no object to read it from
                ["origin"] = new JsonArray(Math.Round(plate.OriginX, 3) + 0.0, Math.Round(plate.OriginY, 3) + 0.0),   // + 0.0: no "-0"
                ["objects"] = new JsonArray(plate.Members.Select(m => (JsonNode?)m.ObjectIndex).Distinct().ToArray()),
                ["slice"] = result.State switch
                {
                    PlateResultAvailabilityState.Current => "current",
                    PlateResultAvailabilityState.Stale => "stale",
                    _ => "none",
                },
            });
        }
        return plates;
    }

    internal JsonObject CliStatus() => new()
    {
        ["session"] = WorkspaceSessionId.ToString(),
        ["busy"] = CliBusy,
        ["busy_text"] = CliBusyText,
        ["status_text"] = status.Text,
        ["tab"] = CliTab,
        ["preview_mode"] = IsPreviewMode,
        ["tool"] = CliTool,
        ["project"] = CliProjectInfo(),
        ["plates"] = CliPlates(),
    };
}
