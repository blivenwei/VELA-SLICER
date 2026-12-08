using Vela.Contracts;
namespace Vela.Application;

internal static class PaintOverlayFile
{
    private const int MaximumBytes = 512 * 1024 * 1024;

    internal static PaintOverlay Read(string path, int objectIndex, int volumeIndex)
    {
        var length = new FileInfo(path).Length;
        if (length > MaximumBytes) throw new InvalidDataException("Paint overlay exceeds the size limit.");
        using var reader = new BinaryReader(File.OpenRead(path));
        if (reader.ReadUInt32() != 0x544E504F || reader.ReadUInt32() != 1) throw new InvalidDataException("Not a version 1 paint overlay.");
        _ = reader.ReadUInt32();
        var groups = reader.ReadUInt32();
        if (groups > 256) throw new InvalidDataException("Paint overlay group count.");
        var list = new List<PaintOverlayGroup>((int)groups);
        for (var g = 0; g < groups; g++)
        {
            var state = reader.ReadUInt32(); var vertices = reader.ReadUInt32(); var triangles = reader.ReadUInt32();
            if (state is 0 or > 255 || (ulong)vertices * 12 + (ulong)triangles * 12 > (ulong)(length - reader.BaseStream.Position))
                throw new InvalidDataException("Paint overlay group is truncated.");
            var xyz = new float[vertices * 3];
            for (var i = 0; i < xyz.Length; i++) xyz[i] = reader.ReadSingle();
            var indices = new uint[triangles * 3];
            for (var i = 0; i < indices.Length; i++) { indices[i] = reader.ReadUInt32(); if (indices[i] >= vertices) throw new InvalidDataException("Paint overlay index outside its vertices."); }
            list.Add(new((int)state, xyz, indices));
        }
        if (reader.BaseStream.Position != length) throw new InvalidDataException("Paint overlay has trailing bytes.");
        return new(objectIndex, volumeIndex, list);
    }
}
