using System.Security.Cryptography;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>One instance in the arrange report. Status: "placed", "kept" (plate scope, off the plate, untouched), "overflow" /
/// "unfit" (no room), "zeroSize" / "tooTall" / "unprintable" (not arranged). What is neither placed nor kept is moved beside the
/// plates and is on none (Plate -1). Offsets in mm.</summary>
public sealed record ArrangedInstance(int ObjectIndex, int InstanceIndex, string Name, string Status, int Plate,
    double BeforeX, double BeforeY, double AfterX, double AfterY, double Rotation)
{
    public bool Placed => Status == "placed";
    public bool Arranged => Status != "kept";
    /// <summary>It was to be printed and got no place. A part switched off for printing is not missed.</summary>
    public bool Missing => Arranged && !Placed && Status != "unprintable";
}
/// <summary>Result of <see cref="EditorSession.ArrangeAsync"/>: Selected = instances handled, Placed = on a plate, NotPlaced = the
/// rest; SceneValid = scene check after arranging (false when unknown); CreatedPlates = plates added for what did not fit;
/// TargetPlate = the plate a Plate scope arranged (-1: all).</summary>
public sealed record ArrangeOutcome(int Selected, int Placed, int NotPlaced, IReadOnlyList<ArrangedInstance> Items, bool SceneValid,
    int CreatedPlates = 0, int TargetPlate = -1);

// Worker "arrange-model" arranges the live model and writes it as a geometry-only 3MF into the session's owned assets. Like an append,
// that 3MF becomes the Document's single source; the meshes keep their data and colours and take the new instance transforms.
public sealed partial class EditorSession
{
    internal const string ProjectArrangeUnsupported = "Arranging is not available for complete 3MF projects.";
    internal const string ArrangedSourceName = "arranged.3mf";
    /// <summary>Current arrangement progress, 0..100. Raised on the operation/Worker thread; the UI dispatches it.</summary>
    public event Action<double>? ArrangeProgress;


    public async Task<KernelResult<ArrangeOutcome>> ArrangeAsync(ArrangeOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var before = Document.MarkHistory();
        var arranged = await ArrangeCoreAsync(options, ct);
        if (arranged is { IsSuccess: true, Value: { } outcome }) await PlaceArrangedTowersAsync(outcome.TargetPlate, options.Spacing, Document.HasStepsSince(before));
        return arranged;
    }

    private async Task<KernelResult<ArrangeOutcome>> ArrangeCoreAsync(ArrangeOptions options, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return new(ErrorCode.Cancelled, null);
        if (!Enum.IsDefined(options.Scope) || !ArrangeProtocol.ValidSpacing(options.Spacing))
            return new(ErrorCode.InvalidArgument, null, "Spacing must be 0 to " + ArrangeProtocol.MaximumSpacing + " mm.");
        if (Document.Snapshot().ProjectAuthority is not null) return await ArrangeProjectAsync(options, ct);
        TaskCompletionSource operation;
        lock (disposeGate)
        {
            if (disposal is not null || lifetime.IsCancellationRequested) return new(ErrorCode.WorkerExited, null);
            operation = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ownedOperations.Add(operation);
        }
        var entered = false;
        var sent = false;
        string? owned = null;
        var published = false;
        var activeChanged = false;
        Action<WorkerResponse>? progressHandler = null;
        var progressGate = new object();
        double lastProgress = -1;
        void ReportProgress(double percent)
        {
            lock (progressGate)
            {
                percent = Math.Clamp(percent, 0, 100);
                if (percent <= lastProgress) return;
                lastProgress = percent;
                ArrangeProgress?.Invoke(percent);
            }
        }
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            await sceneGate.WaitAsync(linked.Token); entered = true;
            if (IsSlicing) return new(ErrorCode.Busy, null);
            var previous = Document.Snapshot();
            if (previous.ProjectAuthority is not null) return new(ErrorCode.Unsupported, null, ProjectArrangeUnsupported);
            if (previous.KernelInputPath is null || previous.Geometry is null
                || !previous.Geometry.Json.TryGetProperty("objects", out var existing) || existing.GetArrayLength() == 0)
                return new(ErrorCode.InvalidArgument, null, "No model loaded.");
            ReportProgress(0);
            var resynced = await ResyncNativeModelAsync(linked.Token);
            if (!resynced.IsSuccess) return new(resynced.ErrorCode, null, resynced.Message);
            owned = assets.ReserveInput(ArrangedSourceName);
            sent = true;
            var plates = ReadPlates(previous);
            var active = ActiveIndex(previous);
            var target = options.Scope == ArrangeScope.Plate ? (options.Plate >= 0 ? options.Plate : active) : -1;
            if (target >= plates.Count) { sent = false; return new(ErrorCode.InvalidArgument, null, "Unknown plate."); }
            var request = new Dictionary<string, object?> { ["scope"] = ArrangeProtocol.ScopeName(options.Scope), ["spacing"] = options.Spacing,
                ["rotation"] = options.Rotation, ["multiMaterials"] = options.MultiMaterials, ["alignToYAxis"] = options.AlignToYAxis,
                ["createPlates"] = options.CreatePlates, ["ownedPath"] = owned };
            if (target >= 0) request["plate"] = target;
            if (target >= 0 && options.Include is { Count: > 0 } include) request["include"] = include;
            var requestId = Guid.NewGuid();
            var arrangeTimer = System.Diagnostics.Stopwatch.StartNew();
            double lastLoggedProgress = -1;
            Diagnostics.AppLog.Info("arrange", $"start: scope={options.Scope}, plate={target}, spacing={options.Spacing}, rotation={options.Rotation}, alignY={options.AlignToYAxis}");
            progressHandler = frame =>
            {
                if (frame.RequestId != requestId || frame.Message != "arrange"
                    || frame.Data is not { ValueKind: JsonValueKind.Object } data
                    || !data.TryGetProperty("percent", out var value) || !value.TryGetDouble(out var percent)
                    || !double.IsFinite(percent)) return;
                // Native reports item names while packing and named stages afterwards. Keep a bounded timing trail so a slow nester can be told from
                // the placement check, file write or scene publication.
                if (percent >= lastLoggedProgress + 5 || percent >= 80 && percent > lastLoggedProgress)
                {
                    lastLoggedProgress = percent;
                    var stage = data.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String ? text.GetString() : "";
                    Diagnostics.AppLog.Info("arrange", $"{arrangeTimer.ElapsedMilliseconds} ms: native {percent:0}% {stage}");
                }
                ReportProgress(Math.Clamp(percent, 0, 99) * 90 / 99);
            };
            worker.Progress += progressHandler;
            ReportProgress(2);
            var response = await worker.RequestAsync(ArrangeProtocol.Command, request, linked.Token, requestId);
            Diagnostics.AppLog.Info("arrange", $"native reply in {arrangeTimer.ElapsedMilliseconds} ms: {response.ErrorCode}");
            // Native is atomic: on an error reply the live model is unchanged and no file was written.
            if (response.ErrorCode != ErrorCode.Success) { sent = false; return new(response.ErrorCode, null, response.Message); }
            ReportProgress(90);
            var outcome = ReadArrangeOutcome(response.Data);
            // Nothing moved (an empty plate, or everything already where it goes): native wrote no file and kept its model, so the
            // Document keeps its source; a large painted model is not saved and re-read again.
            if (ArrangeUnchanged(response.Data))
            {
                sent = false;
                // Same check as the publish below: an undo while native arranged leaves a different scene; report it, keep the plate.
                if (Document.Snapshot().Revision != previous.Revision) return new(ErrorCode.Cancelled, null, "Scene changed while arranging.");
                if (target >= 0 && target != active) { Volatile.Write(ref modelActivePlate, target); activeChanged = true; }
                ReportProgress(100);
                return new(ErrorCode.Success, outcome);
            }
            var summary = await worker.RequestAsync("scene", new { }, lifetime.Token);
            if (summary.ErrorCode != ErrorCode.Success || summary.Data is not { ValueKind: JsonValueKind.Object } sceneData)
                return new(summary.ErrorCode == ErrorCode.Success ? ErrorCode.ProtocolMismatch : summary.ErrorCode, null, summary.Message ?? "Missing native scene summary.");
            var geometry = MoveGeometry(previous.Geometry, sceneData);
            string sha256;
            sha256 = await OwnedSha256Async(response, owned, lifetime.Token);
            assets.CompleteOutput(owned);
            ReportProgress(95);
            var identity = new ProjectPipelineIdentity(SessionId, Guid.NewGuid(), previous.Revision, sha256);
            if (!Document.TryPublish(previous.Revision, () =>
            {
                Document.ArrangeModel(owned, geometry, identity);
                KeepSelection(previous.Geometry, geometry);
                published = true;
                nativeKernelInputPath = owned;
                Volatile.Write(ref nativeModelDiverged, false);
                if (target >= 0 && target != active) { Volatile.Write(ref modelActivePlate, target); activeChanged = true; }
            })) return new(ErrorCode.Cancelled, null, "Scene changed while arranging.");
            ReportProgress(100);
            return new(ErrorCode.Success, outcome);
        }
        catch (OperationCanceledException) { return new(ct.IsCancellationRequested ? ErrorCode.Cancelled : ErrorCode.WorkerExited, null); }
        catch (ObjectDisposedException ex) { return new(ErrorCode.WorkerExited, null, ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(ErrorCode.IoError, null, ex.Message); }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or InvalidOperationException or KeyNotFoundException or FormatException)
        { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
        finally
        {
            if (progressHandler is not null) worker.Progress -= progressHandler;
            try
            {
                if (!published)
                {
                    // Native may hold the arranged model after a reply it sent: resync from the Document before the next operation.
                    if (sent) Volatile.Write(ref nativeModelDiverged, true);
                    if (owned is not null) try { assets.Release(owned); } catch (IOException) { }
                }
            }
            finally
            {
                if (entered) sceneGate.Release();
                lock (disposeGate) ownedOperations.Remove(operation);
                operation.TrySetResult();
                if (activeChanged) ActivePlateChanged?.Invoke();
            }
        }
    }

    /// <summary>The reply says native left its model as it was (no owned file written).</summary>
    internal static bool ArrangeUnchanged(JsonElement? data) =>
        data is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("unchanged", out var unchanged) && unchanged.ValueKind == JsonValueKind.True;

    internal static ArrangeOutcome ReadArrangeOutcome(JsonElement? data)
    {
        if (data is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("arrangeReport", out var report) || report.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Missing native arrange report.");
        var items = report.GetProperty("items").EnumerateArray().Select(x => new ArrangedInstance(x.GetProperty("object").GetInt32(), x.GetProperty("instance").GetInt32(),
            x.GetProperty("name").GetString() ?? "", x.GetProperty("status").GetString() ?? "", x.GetProperty("plate").GetInt32(), x.GetProperty("beforeX").GetDouble(),
            x.GetProperty("beforeY").GetDouble(), x.GetProperty("afterX").GetDouble(), x.GetProperty("afterY").GetDouble(), x.GetProperty("rotation").GetDouble())).ToArray();
        var valid = root.TryGetProperty("sceneValidation", out var validation) && validation.ValueKind == JsonValueKind.Object
            && validation.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True;
        var created = report.TryGetProperty("createdPlates", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 0;
        var targetPlate = report.TryGetProperty("targetPlate", out var t) && t.ValueKind == JsonValueKind.Number ? t.GetInt32() : -1;
        return new(report.GetProperty("selected").GetInt32(), report.GetProperty("placed").GetInt32(), report.GetProperty("notPlaced").GetInt32(), Array.AsReadOnly(items), valid, created, targetPlate);
    }

    private static SceneGeometry MoveGeometry(SceneGeometry geometry, JsonElement summary)
    {
        var objects = summary.GetProperty("objects");
        var meshes = geometry.Meshes.Select(mesh =>
        {
            if (mesh.ObjectIndex < 0 || mesh.ObjectIndex >= objects.GetArrayLength()) throw new InvalidDataException("Arranged scene lost an object.");
            var obj = objects[mesh.ObjectIndex];
            var instances = obj.GetProperty("instances"); var volumes = obj.GetProperty("volumes");
            if (mesh.InstanceIndex < 0 || mesh.InstanceIndex >= instances.GetArrayLength() || mesh.VolumeIndex < 0 || mesh.VolumeIndex >= volumes.GetArrayLength())
                throw new InvalidDataException("Arranged scene does not match the meshes.");
            var transform = Multiply(Matrix(instances[mesh.InstanceIndex].GetProperty("transform")), Matrix(volumes[mesh.VolumeIndex].GetProperty("transform")));
            // A plate-only edit usually leaves every mesh unchanged. Keep its identity so the viewport can retain the GPU geometry and picker
            // instead of uploading millions of triangles again.
            if (mesh.Transform.AsSpan().SequenceEqual(transform)) return mesh;
            return new RenderMesh(mesh.Mesh, transform, mesh.Color, mesh.MaterialSlot) { ObjectIndex = mesh.ObjectIndex, VolumeIndex = mesh.VolumeIndex, VolumeType = mesh.VolumeType, InstanceIndex = mesh.InstanceIndex };
        }).ToArray();
        return new(summary.Clone(), Array.AsReadOnly(meshes));
    }
}
