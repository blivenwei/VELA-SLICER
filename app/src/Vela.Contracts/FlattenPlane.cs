using System.Numerics;

namespace Vela.Contracts;

/// <summary>One face the place-on-face tool offers: a convex, slightly shrunk and rounded outline in world coordinates, lifted
/// 0.1 mm off the convex hull and wound counter-clockwise seen from <see cref="Normal"/> (the outward world normal of the hull face),
/// and the area of the unshrunk face in mm².</summary>
public sealed record FlattenPlane(Vector3[] Outline, Vector3 Normal, float Area);
