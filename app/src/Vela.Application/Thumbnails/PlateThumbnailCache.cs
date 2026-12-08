using System.Runtime.CompilerServices;
using Vela.Contracts;
namespace Vela.Application.Thumbnails;

public sealed record PlateThumbnailSource(int Plate, long Key, IReadOnlyList<RenderMesh> Meshes)
{
    /// <summary>One source per plate of <paramref name="scene"/>: a multi-plate scene draws each plate's members, a single plate the
    /// whole model; model parts only, as the project's plate pictures.</summary>
    public static IReadOnlyList<PlateThumbnailSource> From(SceneSnapshot scene)
    {
        var meshes = (scene.Geometry?.Meshes ?? []).Where(m => m.IsModelPart).ToArray();
        var plates = EditorSession.ReadPlates(scene);
        if (plates.Count <= 1) return [new(0, KeyOf(meshes), meshes)];
        return plates.Select(p =>
        {
            var members = p.Members.ToHashSet();
            var own = meshes.Where(m => members.Contains(new PlateMember(m.ObjectIndex, m.InstanceIndex))).ToArray();
            return new PlateThumbnailSource(p.Index, KeyOf(own), own);
        }).ToArray();
    }

    internal static long KeyOf(IReadOnlyList<RenderMesh> meshes)
    {
        var low = new HashCode(); var high = new HashCode();
        low.Add(meshes.Count); high.Add(~meshes.Count);
        foreach (var mesh in meshes)
        {
            low.Add(RuntimeHelpers.GetHashCode(mesh.Mesh)); high.Add(mesh.Mesh.Vertices.Length); high.Add(mesh.Mesh.Indices.Length);
            low.Add(mesh.Color); high.Add(mesh.VolumeType);
            for (var i = 0; i < 12; i++) { var value = mesh.Transform[i]; low.Add(value); high.Add(value * 31 + i); }
        }
        return ((long)low.ToHashCode() << 32) | (uint)high.ToHashCode();
    }
}

/// <summary>The preview plate toolbar's pictures: one per plate, drawn off the UI thread, one at a time, only when the plate's
/// <see cref="PlateThumbnailSource.Key"/> changed. A stale render is cancelled; a plate keeps its previous picture until the new
/// one is ready. Pictures are never disposed here (a control may still show one); the GC frees them. Thread-safe;
/// <paramref name="changed"/> is raised on the render's thread after a picture is stored (the caller marshals to its UI thread).</summary>
public sealed class PlateThumbnailCache<TImage> : IDisposable where TImage : class
{
    private sealed class Entry
    {
        public long? Key;
        public TImage? Image;
        public long? PendingKey;
        public CancellationTokenSource? Pending;
    }

    private readonly Func<PlateThumbnailSource, CancellationToken, TImage> render;
    private readonly Action<int> changed;
    private readonly Dictionary<int, Entry> entries = [];
    private readonly SemaphoreSlim oneAtATime = new(1, 1);
    private readonly object gate = new();
    private bool disposed;
    private int renders;

    public PlateThumbnailCache(Func<PlateThumbnailSource, CancellationToken, TImage> render, Action<int> changed)
    { this.render = render; this.changed = changed; }

    public int RenderCount => Volatile.Read(ref renders);

    public TImage? Get(int plate) { lock (gate) return entries.TryGetValue(plate, out var e) ? e.Image : null; }

    public TImage? GetCurrent(int plate, long key) { lock (gate) return entries.TryGetValue(plate, out var e) && e.Key == key ? e.Image : null; }

    /// <summary>Brings every plate's picture to <paramref name="sources"/>: unchanged keys do nothing, changed keys cancel the
    /// plate's running render and start one; plates no longer listed are dropped. The returned task completes when the renders
    /// this call started have ended (tests).</summary>
    public Task Refresh(IReadOnlyList<PlateThumbnailSource> sources)
    {
        var started = new List<Task>();
        lock (gate)
        {
            if (disposed) return Task.CompletedTask;
            var wanted = sources.Select(s => s.Plate).ToHashSet();
            foreach (var plate in entries.Keys.Where(p => !wanted.Contains(p)).ToArray())
            {
                Cancel(entries[plate]);
                entries.Remove(plate);
            }
            foreach (var source in sources)
            {
                if (!entries.TryGetValue(source.Plate, out var entry)) entries[source.Plate] = entry = new();
                if (entry.PendingKey == source.Key) continue;
                Cancel(entry);
                if (entry.Key == source.Key) continue;
                var cancel = new CancellationTokenSource();
                entry.Pending = cancel; entry.PendingKey = source.Key;
                started.Add(RunAsync(source, entry, cancel));
            }
        }
        return Task.WhenAll(started);
    }

    private static void Cancel(Entry entry)
    {
        entry.Pending?.Cancel();
        entry.Pending = null; entry.PendingKey = null;
    }

    private async Task RunAsync(PlateThumbnailSource source, Entry entry, CancellationTokenSource cancel)
    {
        var token = cancel.Token;
        var entered = false;
        try
        {
            await oneAtATime.WaitAsync(token).ConfigureAwait(false);
            entered = true;
            token.ThrowIfCancellationRequested();
            Interlocked.Increment(ref renders);
            var image = await Task.Run(() => render(source, token), token).ConfigureAwait(false);
            lock (gate)
            {
                if (disposed || !ReferenceEquals(entry.Pending, cancel) || token.IsCancellationRequested) return;
                entry.Image = image; entry.Key = source.Key;
                entry.Pending = null; entry.PendingKey = null;
            }
            changed(source.Plate);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or IOException or InvalidOperationException or OverflowException)
        {
            lock (gate)
            {
                if (disposed || !ReferenceEquals(entry.Pending, cancel)) return;
                entry.Pending = null; entry.PendingKey = null; entry.Key = source.Key; entry.Image = null;
            }
            Diagnostics.AppLog.Warning("plates", "plate " + (source.Plate + 1) + " picture: " + ex.Message);
            changed(source.Plate);
        }
        finally
        {
            if (entered) oneAtATime.Release();
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            foreach (var entry in entries.Values) Cancel(entry);
            entries.Clear();
        }
    }

    public void Dispose()
    {
        lock (gate) { if (disposed) return; disposed = true; }
        Clear();
    }
}
