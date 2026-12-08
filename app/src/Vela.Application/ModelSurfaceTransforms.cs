using System.Numerics;
using System.Text.Json;
using Vela.Contracts;

namespace Vela.Application;

/// <summary>Place the picked face downward, then let the native Rotate drop rule land the whole instance (as Bambu
/// GLGizmoFlatten: a single full instance, convex-hull or triangle normal).</summary>
public static class ModelSurfaceTransforms
{
    public static IReadOnlyList<TransformEdit> PlaceOnFace(JsonElement scene, SceneSelection selection, PaintHit hit) =>
        PlaceOnFace(scene, selection, hit.ObjectIndex, hit.InstanceIndex, hit.WorldNormal);

    /// <summary>Turns the selected instance so the world <paramref name="worldNormal"/> points down.</summary>
    public static IReadOnlyList<TransformEdit> PlaceOnFace(JsonElement scene, SceneSelection selection, int objectIndex, int instanceIndex, Vector3 worldNormal)
    {
        var target = ModelTransforms.SingleInstance(scene, selection);
        if (target is not { } one || one.Object != objectIndex || one.Instance != instanceIndex)
            throw new InvalidOperationException("Select one complete instance and click one of its faces.");
        var n = worldNormal;
        if (!float.IsFinite(n.X) || !float.IsFinite(n.Y) || !float.IsFinite(n.Z) || n.LengthSquared() < 1e-12f)
            throw new InvalidOperationException("The selected face has no valid normal.");
        n = Vector3.Normalize(n);
        var down = -Vector3.UnitZ;
        var dot = Math.Clamp(Vector3.Dot(n, down), -1f, 1f);
        Quaternion q;
        if (dot > .999999f) q = Quaternion.Identity;
        else if (dot < -.999999f) q = Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI);
        else q = Quaternion.CreateFromAxisAngle(Vector3.Normalize(Vector3.Cross(n, down)), MathF.Acos(dot));
        var r = Matrix4x4.CreateFromQuaternion(q);
        double[] rotation = [r.M11,r.M21,r.M31,0,r.M12,r.M22,r.M32,0,r.M13,r.M23,r.M33,0,0,0,0,1];
        var m = ModelTransforms.InstanceMatrix(scene, one.Object, one.Instance);
        return ModelTransforms.Apply(scene, selection, _ => ModelTransforms.About(rotation, m[3], m[7], m[11]));
    }
}
