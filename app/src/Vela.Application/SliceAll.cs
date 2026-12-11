using Vela.Contracts;
namespace Vela.Application;

public sealed record SliceAllProgress(int PlateIndex, int Ordinal, int Count);

public sealed record SliceAllOutcome(KernelResult Result, IReadOnlyList<int> Sliced, IReadOnlyList<int> AlreadySliced, int? StoppedAt);

/// <summary>"Slice all": the plates are taken in order, skipping those that cannot be sliced (empty plates); each is selected and
/// resliced; a plate whose result is still valid is skipped; an error or a cancellation ends the run. Framework-free so the
/// sequence is testable without a Worker.</summary>
public static class SliceAll
{
    public static async Task<SliceAllOutcome> RunAsync(int plateCount, Func<int, bool> sliceable, Func<int, bool> sliced,
        Func<int, CancellationToken, Task<KernelResult>> select, Func<CancellationToken, Task<KernelResult>> slice,
        Action<SliceAllProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sliceable); ArgumentNullException.ThrowIfNull(sliced);
        ArgumentNullException.ThrowIfNull(select); ArgumentNullException.ThrowIfNull(slice);
        var plates = Enumerable.Range(0, Math.Max(0, plateCount)).Where(sliceable).ToArray();
        var done = new List<int>(); var skipped = new List<int>();
        if (plates.Length == 0) return new(new(ErrorCode.InvalidArgument, "No plate can be sliced."), done, skipped, null);
        for (var ordinal = 0; ordinal < plates.Length; ordinal++)
        {
            var plate = plates[ordinal];
            if (ct.IsCancellationRequested) return new(new(ErrorCode.Cancelled), done, skipped, plate);
            var selected = await select(plate, ct).ConfigureAwait(false);
            if (!selected.IsSuccess) return new(selected, done, skipped, plate);
            if (sliced(plate)) { skipped.Add(plate); continue; }
            progress?.Invoke(new(plate, ordinal + 1, plates.Length));
            var result = await slice(ct).ConfigureAwait(false);
            if (!result.IsSuccess) return new(result, done, skipped, plate);
            if (ct.IsCancellationRequested) { done.Add(plate); return new(new(ErrorCode.Cancelled), done, skipped, plates.Skip(ordinal + 1).Cast<int?>().FirstOrDefault()); }
            done.Add(plate);
        }
        return new(new(ErrorCode.Success), done, skipped, null);
    }
}

public sealed partial class EditorSession
{
    private CancellationTokenSource? sliceAllCancel;

    public event Action<SliceAllProgress>? SliceAllProgressed;

    /// <param name="refused">Plates the Cool Steel Plate refuses (live plate type check): skipped like empty plates (official
    /// find_next_sliceable_plate_for_slice_all).</param>
    public async Task<SliceAllOutcome> SliceAllAsync(CancellationToken ct = default, IReadOnlySet<int>? refused = null)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.Token);
        if (Interlocked.CompareExchange(ref sliceAllCancel, cancel, null) is not null)
            return new(new(ErrorCode.Busy), [], [], null);
        try
        {
            var plates = Plates;
            return await SliceAll.RunAsync(plates.Count,
                i => (plates[i].Members.Count > 0 || (plates.Count == 1 && Meshes.Count > 0)) && refused?.Contains(i) != true,
                i => PlateResults is var views && i < views.Count && views[i].State == PlateSliceState.Sliced,
                (i, token) => SelectPlateAsync(i, token),
                async token => { var sliced = await SliceForPreviewAsync(token); return new KernelResult(sliced.ErrorCode, sliced.Message); },
                progress => SliceAllProgressed?.Invoke(progress), cancel.Token).ConfigureAwait(false);
        }
        finally { Interlocked.CompareExchange(ref sliceAllCancel, null, cancel); }
    }

    private void CancelSliceAll()
    {
        try { Volatile.Read(ref sliceAllCancel)?.Cancel(); }
        catch (ObjectDisposedException) { }
    }
}
