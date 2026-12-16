using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
namespace Vela.Update;

/// <summary>Writes bytes <paramref name="offset"/>..<paramref name="offset"/>+<paramref name="count"/> of the remote file into
/// <paramref name="destination"/> (an HTTP range request, or a read from a local copy).</summary>
public delegate Task RangeFetcher(long offset, long count, Stream destination, CancellationToken ct);

/// <summary>An entry of a zip's central directory.</summary>
public sealed record ZipEntryInfo(string Name, int Method, long CompressedSize, long UncompressedSize, long LocalHeaderOffset, ushort Flags);

/// <summary>
/// The central directory of a remote zip (the portable package), read with two or three range requests from its end (D-PKG-003 1.2 step 3):
/// end-of-central-directory record (ZIP64 when needed), then the directory itself. Each entry's bytes run from its local header to the
/// next entry's local header (or the directory), which is what <see cref="UpdateDownload"/> fetches.
/// </summary>
public sealed class ZipIndex
{
    private const uint EndSignature = 0x06054b50, Zip64EndSignature = 0x06064b50, Zip64LocatorSignature = 0x07064b50, CentralSignature = 0x02014b50;
    public const long MaxCentralDirectory = 64L * 1024 * 1024;

    public required long Length { get; init; }
    public required long CentralDirectoryOffset { get; init; }
    public required IReadOnlyList<ZipEntryInfo> Entries { get; init; }
    private Dictionary<string, ZipEntryInfo>? byName;
    private long[]? starts;

    public ZipEntryInfo? Find(string name)
    {
        byName ??= Entries.GroupBy(e => e.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        return byName.TryGetValue(name, out var e) ? e : null;
    }

    /// <summary>Where <paramref name="entry"/>'s bytes end: the next local header, or the central directory.</summary>
    public long End(ZipEntryInfo entry)
    {
        starts ??= Entries.Select(e => e.LocalHeaderOffset).Append(CentralDirectoryOffset).Distinct().Order().ToArray();
        var i = Array.BinarySearch(starts, entry.LocalHeaderOffset);
        return i >= 0 && i + 1 < starts.Length ? starts[i + 1] : CentralDirectoryOffset;
    }

    private static async Task<byte[]> FetchAsync(RangeFetcher fetch, long offset, long count, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await fetch(offset, count, buffer, ct).ConfigureAwait(false);
        if (buffer.Length != count) throw new InvalidDataException("expected " + count + " bytes at " + offset + ", got " + buffer.Length);
        return buffer.ToArray();
    }

    public static async Task<ZipIndex> ReadAsync(long length, RangeFetcher fetch, CancellationToken ct)
    {
        if (length < 22) throw new InvalidDataException("not a zip (too short)");
        var tailLength = Math.Min(length, 65_536 + 22);
        var tailStart = length - tailLength;
        var tail = await FetchAsync(fetch, tailStart, tailLength, ct).ConfigureAwait(false);
        var at = -1;
        for (var i = tail.Length - 22; i >= 0; i--)
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i)) == EndSignature
                && i + 22 + BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 20)) <= tail.Length) { at = i; break; }
        if (at < 0) throw new InvalidDataException("no end of central directory");
        long entries = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(at + 10));
        long cdSize = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(at + 12));
        long cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(at + 16));
        if (entries == 0xFFFF || cdSize == 0xFFFFFFFF || cdOffset == 0xFFFFFFFF)
        {
            if (at < 20 || BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(at - 20)) != Zip64LocatorSignature) throw new InvalidDataException("ZIP64 locator missing");
            var recordOffset = BinaryPrimitives.ReadInt64LittleEndian(tail.AsSpan(at - 20 + 8));
            if (recordOffset < 0 || recordOffset > length - 56) throw new InvalidDataException("bad ZIP64 record offset");
            var record = await FetchAsync(fetch, recordOffset, 56, ct).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32LittleEndian(record) != Zip64EndSignature) throw new InvalidDataException("bad ZIP64 record");
            entries = BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(32));
            cdSize = BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(40));
            cdOffset = BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(48));
        }
        if (cdOffset < 0 || cdSize < 0 || cdSize > MaxCentralDirectory || cdOffset > length - cdSize || entries < 0 || entries > ReleaseManifest.MaxFiles * 2L)
            throw new InvalidDataException("bad central directory bounds");
        var cd = cdOffset >= tailStart
            ? tail.AsSpan((int)(cdOffset - tailStart), (int)cdSize).ToArray()
            : await FetchAsync(fetch, cdOffset, cdSize, ct).ConfigureAwait(false);
        var list = new List<ZipEntryInfo>((int)entries);
        var p = 0;
        for (long n = 0; n < entries; n++)
        {
            if (p + 46 > cd.Length || BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p)) != CentralSignature) throw new InvalidDataException("bad central directory entry " + n);
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 8));
            var method = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 10));
            long comp = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p + 20));
            long uncomp = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p + 24));
            int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 28));
            int extraLength = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 30));
            int commentLength = BinaryPrimitives.ReadUInt16LittleEndian(cd.AsSpan(p + 32));
            long offset = BinaryPrimitives.ReadUInt32LittleEndian(cd.AsSpan(p + 42));
            if (p + 46 + nameLength + extraLength + commentLength > cd.Length) throw new InvalidDataException("central directory entry " + n + " overruns");
            var name = Encoding.UTF8.GetString(cd, p + 46, nameLength);
            var extra = cd.AsSpan(p + 46 + nameLength, extraLength);
            if (uncomp == 0xFFFFFFFF || comp == 0xFFFFFFFF || offset == 0xFFFFFFFF)
            {
                var e = 0;
                while (e + 4 <= extra.Length)
                {
                    var id = BinaryPrimitives.ReadUInt16LittleEndian(extra[e..]);
                    var size = BinaryPrimitives.ReadUInt16LittleEndian(extra[(e + 2)..]);
                    if (e + 4 + size > extra.Length) break;
                    if (id == 0x0001)
                    {
                        var z = extra.Slice(e + 4, size);
                        var q = 0;
                        if (uncomp == 0xFFFFFFFF && q + 8 <= z.Length) { uncomp = BinaryPrimitives.ReadInt64LittleEndian(z[q..]); q += 8; }
                        if (comp == 0xFFFFFFFF && q + 8 <= z.Length) { comp = BinaryPrimitives.ReadInt64LittleEndian(z[q..]); q += 8; }
                        if (offset == 0xFFFFFFFF && q + 8 <= z.Length) { offset = BinaryPrimitives.ReadInt64LittleEndian(z[q..]); }
                        break;
                    }
                    e += 4 + size;
                }
            }
            if (offset < 0 || comp < 0 || uncomp < 0 || offset >= cdOffset) throw new InvalidDataException("bad entry " + name);
            list.Add(new ZipEntryInfo(name, method, comp, uncomp, offset, flags));
            p += 46 + nameLength + extraLength + commentLength;
        }
        return new ZipIndex { Length = length, CentralDirectoryOffset = cdOffset, Entries = list };
    }
}

/// <summary>
/// Downloading the files an update needs from the portable zip into the staging folder (D-PKG-003 1.2 steps 3-5): each distinct content
/// once, as <c>files\&lt;sha256&gt;</c>; neighbouring entries in one range request; each file checked against the manifest's size and
/// SHA-256 before it is kept. Files already staged and still correct are not fetched again (an interrupted download goes on).
/// </summary>
public static class UpdateDownload
{
    public sealed record Item(ZipEntryInfo Entry, ManifestFile File);

    /// <summary>One range request: <see cref="Offset"/>..+<see cref="Length"/> of the zip, holding <see cref="Items"/>.</summary>
    public sealed record Group(long Offset, long Length, IReadOnlyList<Item> Items);

    public const long DefaultMaxGap = 256 * 1024, DefaultMaxGroup = 32L * 1024 * 1024;

    /// <summary>The blobs not yet in <paramref name="staging"/> (a staged blob with the wrong content is deleted).</summary>
    public static IReadOnlyList<ManifestFile> Missing(string staging, IEnumerable<ManifestFile> blobs, CancellationToken ct = default)
    {
        var missing = new List<ManifestFile>();
        foreach (var b in blobs)
        {
            ct.ThrowIfCancellationRequested();
            var path = UpdateLayout.StagedBlob(staging, b.Sha256);
            if (File.Exists(path))
            {
                if (new FileInfo(path).Length == b.Size && ProgramFolder.Sha256(path) == b.Sha256) continue;
                File.Delete(path);
            }
            missing.Add(b);
        }
        return missing;
    }

    /// <summary>The range requests for <paramref name="blobs"/>; throws <see cref="InvalidDataException"/> when the zip lacks a file or
    /// its size differs from the manifest.</summary>
    public static IReadOnlyList<Group> Plan(ZipIndex index, IEnumerable<ManifestFile> blobs, long maxGap = DefaultMaxGap, long maxGroup = DefaultMaxGroup)
    {
        var items = new List<Item>();
        foreach (var b in blobs)
        {
            var entry = index.Find(b.Path) ?? throw new InvalidDataException("the package has no " + b.Path);
            if (entry.UncompressedSize != b.Size) throw new InvalidDataException(b.Path + " is " + entry.UncompressedSize + " bytes in the package, the manifest says " + b.Size);
            if (entry.Method is not (0 or 8)) throw new InvalidDataException(b.Path + " uses compression method " + entry.Method);
            if ((entry.Flags & 1) != 0) throw new InvalidDataException(b.Path + " is encrypted");
            items.Add(new Item(entry, b));
        }
        var groups = new List<Group>();
        var current = new List<Item>();
        long start = 0, end = 0;
        foreach (var item in items.OrderBy(i => i.Entry.LocalHeaderOffset))
        {
            var s = item.Entry.LocalHeaderOffset;
            var e = index.End(item.Entry);
            if (current.Count > 0 && (s - end > maxGap || e - start > maxGroup))
            {
                groups.Add(new Group(start, end - start, current));
                current = [];
            }
            if (current.Count == 0) start = s;
            current.Add(item);
            end = Math.Max(end, e);
        }
        if (current.Count > 0) groups.Add(new Group(start, end - start, current));
        return groups;
    }

    /// <summary>Fetches every group into a temporary file of <paramref name="staging"/>, extracts and checks its files, and keeps them as
    /// blobs. <paramref name="progress"/> gets (bytes fetched, bytes to fetch).</summary>
    public static async Task FetchAsync(string staging, IReadOnlyList<Group> groups, RangeFetcher fetch, IProgress<(long Done, long Total)>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(UpdateLayout.StagedBlobs(staging));
        var total = groups.Sum(g => g.Length);
        long done = 0;
        progress?.Report((0, total));
        foreach (var g in groups)
        {
            ct.ThrowIfCancellationRequested();
            var part = Path.Combine(staging, "part-" + Guid.NewGuid().ToString("N")[..8] + ".tmp");
            try
            {
                var before = done;
                await using (var file = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
                await using (var counting = new CountingStream(file, n => { done = before + n; progress?.Report((done, total)); }))
                    await fetch(g.Offset, g.Length, counting, ct).ConfigureAwait(false);
                if (new FileInfo(part).Length != g.Length) throw new InvalidDataException("range " + g.Offset + "+" + g.Length + " came back short");
                await using var data = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
                foreach (var item in g.Items)
                {
                    ct.ThrowIfCancellationRequested();
                    Extract(data, g.Offset, item.Entry, item.File, UpdateLayout.StagedBlob(staging, item.File.Sha256));
                }
                done = before + g.Length;
                progress?.Report((done, total));
            }
            finally { TryDelete(part); }
        }
    }

    /// <summary>Extracts <paramref name="entry"/> from <paramref name="data"/> (which starts at zip offset <paramref name="dataOffset"/>)
    /// into <paramref name="target"/>, checking the local header, the size and the SHA-256; on a mismatch nothing is kept.</summary>
    public static void Extract(Stream data, long dataOffset, ZipEntryInfo entry, ManifestFile file, string target)
    {
        var at = entry.LocalHeaderOffset - dataOffset;
        if (at < 0 || at + 30 > data.Length) throw new InvalidDataException(file.Path + ": local header outside the fetched range");
        data.Position = at;
        Span<byte> header = stackalloc byte[30];
        data.ReadExactly(header);
        if (BinaryPrimitives.ReadUInt32LittleEndian(header) != 0x04034b50) throw new InvalidDataException(file.Path + ": no local header");
        var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(header[26..]);
        var extraLength = BinaryPrimitives.ReadUInt16LittleEndian(header[28..]);
        var name = new byte[nameLength];
        data.ReadExactly(name);
        if (Encoding.UTF8.GetString(name) != entry.Name) throw new InvalidDataException(file.Path + ": local header names " + Encoding.UTF8.GetString(name));
        var start = at + 30 + nameLength + extraLength;
        if (entry.CompressedSize > data.Length - start) throw new InvalidDataException(file.Path + ": data outside the fetched range");
        var temp = target + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                using var raw = new SubStream(data, start, entry.CompressedSize);
                using Stream input = entry.Method == 8 ? new DeflateStream(raw, CompressionMode.Decompress) : raw;
                var buffer = new byte[1 << 16];
                long written = 0;
                int read;
                while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    written += read;
                    if (written > file.Size) throw new InvalidDataException(file.Path + ": larger than the manifest says");
                    sha.AppendData(buffer, 0, read);
                    output.Write(buffer, 0, read);
                }
                if (written != file.Size) throw new InvalidDataException(file.Path + ": " + written + " bytes, the manifest says " + file.Size);
                var hash = Convert.ToHexStringLower(sha.GetHashAndReset());
                if (hash != file.Sha256) throw new InvalidDataException(file.Path + ": SHA-256 " + hash + " differs from the manifest");
            }
            File.Move(temp, target, overwrite: true);
        }
        finally { TryDelete(temp); }
    }

    /// <summary>A <see cref="RangeFetcher"/> over a local copy of the whole zip (when the server ignores range requests).</summary>
    public static RangeFetcher FromFile(string path) => async (offset, count, destination, ct) =>
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        file.Position = offset;
        using var slice = new SubStream(file, offset, count);
        await slice.CopyToAsync(destination, ct).ConfigureAwait(false);
    };

    public static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>A read-only window of another stream.</summary>
internal sealed class SubStream(Stream inner, long start, long length) : Stream
{
    private long position;
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get => position; set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count)
    {
        var left = length - position;
        if (left <= 0) return 0;
        inner.Position = start + position;
        var read = inner.Read(buffer, offset, (int)Math.Min(count, left));
        position += read;
        return read;
    }
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var left = length - position;
        if (left <= 0) return 0;
        inner.Position = start + position;
        var read = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, left)], cancellationToken).ConfigureAwait(false);
        position += read;
        return read;
    }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>Passes writes on and reports the running total.</summary>
internal sealed class CountingStream(Stream inner, Action<long> report) : Stream
{
    private long written;
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => written;
    public override long Position { get => written; set => throw new NotSupportedException(); }
    public override void Write(byte[] buffer, int offset, int count) { inner.Write(buffer, offset, count); written += count; report(written); }
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        written += buffer.Length;
        report(written);
    }
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
