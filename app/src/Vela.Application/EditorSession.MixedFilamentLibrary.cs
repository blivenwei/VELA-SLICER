using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

public sealed partial class EditorSession
{
    /// <summary>Inspects a device recipe library without configuring the live model or changing the document.</summary>
    public async Task<KernelResult<MixedFilamentState>> QueryMixedFilamentLibraryAsync(string[] colors, string[] types,
        string definitions, MixedFilamentEdit? edit = null, CancellationToken ct = default)
    {
        if (colors is not { Length: 4 } || types is not { Length: 4 } || colors.Any(c => !FilamentSlots.IsColour(c))
            || types.Any(t => string.IsNullOrWhiteSpace(t) || t == "NONE" || t.Contains(';')) || definitions is null)
            return new(ErrorCode.InvalidArgument, null, "Four loaded nozzle filaments are required to create device recipes.");
        var configuration = new Dictionary<string, string> { ["filament_colour"] = string.Join(';', colors),
            ["filament_type"] = string.Join(';', types), ["mixed_filament_definitions"] = definitions };
        var admission = RegisterSnapshotOperation(ct, out var operation);
        if (!admission.IsSuccess) return new(admission.ErrorCode, null, admission.Message);
        var entered = false;
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
            await sceneGate.WaitAsync(linked.Token); entered = true;
            if (IsSlicing) return new(ErrorCode.Busy, null);
            object request = edit is null ? new { configuration } : new { configuration, edit = OwnMixedEdit(edit) };
            var response = await worker.RequestAsync(edit is null ? "mixed-filament-describe" : "mixed-filament-preview", request, linked.Token);
            return response.ErrorCode == ErrorCode.Success ? new(ErrorCode.Success, ReadMixedState(response.Data))
                : new(response.ErrorCode, null, response.Message);
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null); }
        catch (Exception ex) when (ex is JsonException or ArgumentException) { return new(ErrorCode.InvalidArgument, null, ex.Message); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { return new(ErrorCode.WorkerExited, null, ex.Message); }
        finally { if (entered) sceneGate.Release(); CompleteSnapshotOperation(operation!); }
    }

    public Task<KernelResult> SynchronizeMixedFilamentLibraryAsync(MixedFilamentSynchronization synchronization,
        long expectedRevision, CancellationToken ct = default)
    {
        if (synchronization is null || synchronization.Presets is not { Length: 4 }
            || synchronization.Presets.Any(string.IsNullOrWhiteSpace) || synchronization.Colors is not { Length: 4 }
            || synchronization.Colors.Any(c => !FilamentSlots.IsColour(c)) || synchronization.Definitions is null
            || synchronization.Assignments is not { Count: > 0 and <= 255 }
            || synchronization.Assignments.Any(p => p.Key is < 1 or > 255 || p.Value is < 1 or > 64))
            return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument, "Invalid device library synchronization."));
        return EditMixedFilamentAsync(new("synchronize", Synchronization: synchronization), expectedRevision, ct);
    }
}
