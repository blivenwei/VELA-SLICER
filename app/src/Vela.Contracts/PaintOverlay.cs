using System.Numerics;

namespace Vela.Contracts;

public sealed record PaintOverlayGroup(int State, float[] Vertices, uint[] Indices);

public sealed record PaintOverlay(int ObjectIndex, int VolumeIndex, IReadOnlyList<PaintOverlayGroup> Groups)
{
    /// <summary>The other parts one paint request changed as well (a height band goes through every part of the object).</summary>
    public IReadOnlyList<PaintOverlay> Others { get; init; } = [];
}

public readonly record struct PaintHit(int ObjectIndex, int VolumeIndex, int InstanceIndex, int Facet,
    Vector3 LocalHit, Vector3 LocalCamera, Vector3 WorldHit, Vector3 WorldNormal);
