using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
namespace Vela.Contracts;

/// <summary>Owned, versioned binary snapshot. Pages are bounded; no native pointer or full-job array is retained.</summary>
public static class PreviewExchange
{
    public const uint Magic = 0x5052434F;
    public const int MaximumPageRecords = 65536;
    public const long MaximumBytes = 8L * 1024 * 1024 * 1024;
    public const int HeaderBytes = 80;
    public const int RecordBytes = 112;
    public static void ValidateInfo(in PreviewInfo info)
    {
        if (!BitConverter.IsLittleEndian || Marshal.SizeOf<PreviewInfo>() != 64 || Marshal.SizeOf<PreviewMove>() != RecordBytes)
            throw new PlatformNotSupportedException("Incompatible preview memory layout.");
        if (info.SchemaVersion != 1 || info.RecordStride != RecordBytes || info.Generation == 0
            || info.MoveCount > (ulong)((MaximumBytes - HeaderBytes) / RecordBytes) || info.FilamentCount > 256
            || !float.IsFinite(info.NormalTimeSeconds) || !float.IsFinite(info.StealthTimeSeconds)
            || !float.IsFinite(info.MinX) || !float.IsFinite(info.MinY) || !float.IsFinite(info.MinZ)
            || !float.IsFinite(info.MaxX) || !float.IsFinite(info.MaxY) || !float.IsFinite(info.MaxZ)
            || info.MinX > info.MaxX || info.MinY > info.MaxY || info.MinZ > info.MaxZ)
            throw new InvalidDataException("Invalid preview snapshot metadata.");
    }
    public static void ValidatePage(ReadOnlySpan<PreviewMove> moves, in PreviewInfo info)
    {
        for (int i = 0; i < moves.Length; i++)
        {
            ref readonly var move = ref moves[i];
            // The first 88 bytes are precisely the 22 native floats; integer bits must not be interpreted as floats.
            foreach (float value in MemoryMarshal.Cast<byte, float>(MemoryMarshal.AsBytes(moves.Slice(i, 1))[..88]))
                if (!float.IsFinite(value)) throw new InvalidDataException("Non-finite preview value.");
            if (move.MoveType > PreviewMoveType.Extrude || move.ExtrusionRole > PreviewRole.Mixed
                || move.Reserved != 0 || move.ReservedByte != 0 || move.LayerId >= info.LayerCount
                || ((byte)move.Flags & ~7) != 0)
                throw new InvalidDataException("Invalid preview record.");
        }
    }
    public static FileStream Create(string path, in PreviewInfo info)
    {
        ValidateInfo(info);
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            writer.Write(Magic); writer.Write(1); writer.Write(64); writer.Write(RecordBytes);
            writer.Flush();
            stream.Write(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(in info, 1)));
            return stream;
        }
        catch { stream.Dispose(); File.Delete(path); throw; }
    }
    public static void Write(string path, in PreviewInfo info, ReadOnlySpan<PreviewMove> moves)
    {
        ValidateInfo(info);
        if (info.MoveCount != (ulong)moves.Length) throw new InvalidDataException("Preview count mismatch.");
        ValidatePage(moves, info);
        using var stream = Create(path, info);
        stream.Write(MemoryMarshal.AsBytes(moves)); stream.Flush(flushToDisk: true);
    }
    public static PreviewReader Open(string path) => new(path);

    public sealed class PreviewReader : IDisposable
    {
        private readonly FileStream stream;
        public PreviewInfo Info { get; }
        internal PreviewReader(string path)
        {
            stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, FileOptions.RandomAccess);
            try
            {
                using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
                if (reader.ReadUInt32() != Magic || reader.ReadInt32() != 1 || reader.ReadInt32() != 64 || reader.ReadInt32() != RecordBytes)
                    throw new InvalidDataException("Unsupported preview file.");
                Span<byte> header = stackalloc byte[64]; stream.ReadExactly(header);
                Info = MemoryMarshal.Read<PreviewInfo>(header);
                ValidateInfo(Info);
                if (stream.Length != HeaderBytes + checked((long)Info.MoveCount * RecordBytes))
                    throw new InvalidDataException("Preview file length mismatch.");
            }
            catch { stream.Dispose(); throw; }
        }
        public PreviewMove[] ReadPage(ulong first, int capacity = MaximumPageRecords)
        {
            if (capacity is < 1 or > MaximumPageRecords || first > Info.MoveCount) throw new ArgumentOutOfRangeException(nameof(capacity));
            int count = (int)Math.Min((ulong)capacity, Info.MoveCount - first);
            if (count == 0) return [];
            var page = new PreviewMove[count];
            ReadExactly(stream.SafeFileHandle, MemoryMarshal.AsBytes(page.AsSpan()), HeaderBytes + checked((long)first * RecordBytes));
            ValidatePage(page, Info);
            return page;
        }
        public int ReadPage(ulong first, Span<PreviewMove> destination)
        {
            if (destination.Length < 1 || first > Info.MoveCount) throw new ArgumentOutOfRangeException(nameof(first));
            int count = (int)Math.Min((ulong)Math.Min(destination.Length, MaximumPageRecords), Info.MoveCount - first);
            if (count == 0) return 0;
            var page = destination[..count];
            ReadExactly(stream.SafeFileHandle, MemoryMarshal.AsBytes(page), HeaderBytes + checked((long)first * RecordBytes));
            ValidatePage(page, Info);
            return count;
        }
        private static void ReadExactly(SafeFileHandle handle, Span<byte> buffer, long offset)
        {
            while (buffer.Length > 0)
            {
                int count = RandomAccess.Read(handle, buffer, offset);
                if (count == 0) throw new EndOfStreamException("Preview file was truncated.");
                offset += count; buffer = buffer[count..];
            }
        }
        public void Dispose() => stream.Dispose();
    }
}
