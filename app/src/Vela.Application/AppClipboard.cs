using Vela.Contracts;
namespace Vela.Application;

/// <summary>The application's one clipboard, shared by every project tab's <see cref="EditorSession"/> (as the upstream one per
/// process): objects copied in one tab paste into another. The snapshot lives in the run's temporary folder, so closing the source tab
/// keeps it. A paste holds a lease on the entry it reads; an entry replaced by a later copy is deleted once no paste holds it.</summary>
public sealed class AppClipboard : IDisposable
{
    /// <summary>The copied parts (Volume mode): object and instance in the snapshot, selected parts, native object id and source scene.</summary>
    internal sealed record Parts(int ObjectIndex, int InstanceIndex, int[] Volumes, ulong? ObjectId, Guid SceneLineage);

    internal sealed class Entry
    {
        internal Entry(string path, PlateMember[] members, Parts? parts, AppendFilamentTable? filaments = null)
        { Path = path; Members = members; CopiedParts = parts; Filaments = filaments; }
        internal string Path { get; }
        internal PlateMember[] Members { get; }
        internal Parts? CopiedParts { get; }
        /// <summary>The copying tab's filaments when its snapshot holds geometry only: a paste maps filament numbers above the target's by
        /// these colours. Null: the snapshot is a complete project with its own settings.</summary>
        internal AppendFilamentTable? Filaments { get; }
        internal int Leases;
        internal bool Retired;
    }

    private readonly object gate = new();
    private Entry? current;
    private bool disposed;

    public bool HasContent { get { lock (gate) return current is not null; } }
    public bool HoldsParts { get { lock (gate) return current is { CopiedParts: not null }; } }
    internal string? CurrentPath { get { lock (gate) return current?.Path; } }

    /// <summary>Makes a copy of <paramref name="snapshot"/> the clipboard's content (off the UI thread) and returns it with a lease
    /// already taken (the caller releases it). The previous entry is deleted when no paste holds it.</summary>
    internal async Task<Entry> SetAsync(string snapshot, PlateMember[] members, Parts? parts, CancellationToken ct, AppendFilamentTable? filaments = null)
    {
        var path = AppTemp.NewFilePath("clipboard-", ".3mf");
        try { await Task.Run(() => File.Copy(snapshot, path, overwrite: false), ct); }
        catch { TryDelete(path); throw; }
        var entry = new Entry(path, members, parts, filaments) { Leases = 1 };
        Entry? old;
        lock (gate)
        {
            if (disposed) { TryDelete(path); throw new ObjectDisposedException(nameof(AppClipboard)); }
            old = current;
            current = entry;
            if (old is not null) old.Retired = true;
        }
        if (old is not null) Release(old, leased: false);
        return entry;
    }

    internal Entry? Acquire()
    {
        lock (gate)
        {
            if (current is not { } entry) return null;
            entry.Leases++;
            return entry;
        }
    }

    /// <summary>Gives back a lease or only checks a retired entry; a retired entry nobody holds is deleted.</summary>
    internal void Release(Entry entry, bool leased = true)
    {
        bool delete;
        lock (gate)
        {
            if (leased) entry.Leases--;
            delete = entry.Retired && entry.Leases == 0;
        }
        if (delete) TryDelete(entry.Path);
    }

    public void Dispose()
    {
        Entry? old;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            old = current;
            current = null;
            if (old is not null) old.Retired = true;
        }
        if (old is not null) Release(old, leased: false);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
