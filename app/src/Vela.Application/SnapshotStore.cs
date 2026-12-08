using System.Buffers;
using System.Security.Cryptography;
using Vela.Contracts;
namespace Vela.Application;

internal sealed record OwnedInputSnapshot(string Path, string Sha256, long Length);

internal sealed class SnapshotStore : IDisposable
{
    // AppTemp gives the run directory as a link-free real path (macOS: /var/folders/... is /private/var/folders/...), so every
    // session file sits under a link-free path and the output gate's reparse check needs no exemption.
    private readonly string directory = Path.Combine(AppTemp.Run, "sessions", Guid.NewGuid().ToString("N"));
    private readonly Dictionary<string, FileStream> guards = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly HashSet<string> pending = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly object gate = new();
    private bool disposed;
    internal bool IsDisposed { get { lock(gate) return disposed; } }
    private string Allocate(string name)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var assetDirectory = Path.Combine(directory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(assetDirectory);
        var path = Path.Combine(assetDirectory, name);
        pending.Add(path);
        return path;
    }
    public string ReserveOutput(string extension)
    {
        if (extension is not ".gcode" and not ".orcapreview") throw new ArgumentException("Unsupported owned output extension.", nameof(extension));
        lock (gate) return Allocate("result" + extension);
    }
    /// <summary>A new owned input written by the Worker (e.g. the geometry-only 3MF after an append); CompleteOutput then guards it
    /// like a copied input, Release discards it.</summary>
    public string ReserveInput(string fileName)
    {
        if (fileName != Path.GetFileName(fileName) || !Path.GetExtension(fileName).Equals(".3mf", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Unsupported owned input name.", nameof(fileName));
        lock (gate) return Allocate(fileName);
    }
    public void CompleteOutput(string path)
    {
        path = Path.GetFullPath(path);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!pending.Contains(path)) throw new IOException("Invalid snapshot ownership.");
            var guard = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            guards.Add(path, guard); pending.Remove(path);
        }
    }
    public async Task<string> CopyAsync(string source, CancellationToken ct)
        => (await CopyInputAsync(source,long.MaxValue,ct)).Path;

    internal async Task<OwnedInputSnapshot> CopyInputAsync(string source,long maximumBytes,CancellationToken ct)
    {
        string path;
        lock (gate) path = Allocate(Path.GetFileName(Path.GetFullPath(source)));
        try
        {
            long length; string digest;
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous|FileOptions.SequentialScan))
            {
                var declared=input.Length;
                if(declared>maximumBytes) throw new ProjectInputException(ErrorCode.Unsupported,"Source file exceeds the input byte budget.");
                await using var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,FileOptions.Asynchronous);
                using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer=ArrayPool<byte>.Shared.Rent(65536);
                try
                {
                    length=0;
                    int read;
                    while((read=await input.ReadAsync(buffer.AsMemory(0,65536),ct))!=0)
                    {
                        length=checked(length+read);
                        if(length>maximumBytes) throw new ProjectInputException(ErrorCode.Unsupported,"Actual source bytes exceed the input budget.");
                        hash.AppendData(buffer,0,read);
                        await output.WriteAsync(buffer.AsMemory(0,read),ct);
                    }
                    if(length!=declared) throw new ProjectInputException(ErrorCode.ImportFailed,"Source length changed while creating the owned snapshot.");
                    ct.ThrowIfCancellationRequested();
                    await output.FlushAsync(ct);
                    digest=Convert.ToHexStringLower(hash.GetHashAndReset());
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
            }
            CompleteOutput(path);
            return new(path,digest,length);
        }
        catch { Release(path); throw; }
    }
    public void Release(string path)
    { if(!ReleaseOwned(path)) throw new IOException("Invalid snapshot ownership."); }
    internal void ReleaseLease(string path) => ReleaseOwned(path);
    private bool ReleaseOwned(string path)
    {
        path = Path.GetFullPath(path);
        var prefix = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        FileStream? guard;
        lock (gate)
        {
            if (!path.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new IOException("Invalid snapshot ownership.");
            bool guarded = guards.Remove(path, out guard), reserved = pending.Remove(path);
            if (!guarded && !reserved) return false;
        }
        try { guard?.Dispose(); } finally { DeleteOwned(path); }
        return true;
    }
    private static void DeleteOwned(string path)
    {
        try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        try { Directory.Delete(Path.GetDirectoryName(path)!, recursive: false); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
    public void Dispose()
    {
        string[] paths;
        lock (gate)
        {
            if (disposed) return;
            disposed = true; paths = guards.Keys.Concat(pending).ToArray();
        }
        foreach (var path in paths)
            try { Release(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        try { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
