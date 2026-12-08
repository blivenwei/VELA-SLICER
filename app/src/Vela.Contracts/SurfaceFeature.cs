using System.Numerics;

namespace Vela.Contracts;

public enum SurfaceFeatureKind { Point, Edge, Plane, Circle }

/// <summary>Immutable feature in rendered world coordinates; never local-space normal approximations.</summary>
public sealed record SurfaceFeature(SurfaceFeatureKind Kind, PaintHit Hit, Vector3 Center, Vector3 Direction,
    Vector3 End, float Radius, IReadOnlyList<Vector3> Outline)
{
    public bool Closed { get; init; }=true;
}
