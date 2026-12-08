using System.Numerics;
using Vela.Contracts;

namespace Vela.Application;

public sealed partial class EditorSession
{
    public Task<KernelResult> MateFacesAsync(PaintHit moving, PaintHit fixedFace, double gap, long expectedRevision, CancellationToken ct = default)
        => MateFeaturesAsync(new(SurfaceFeatureKind.Plane,moving,moving.WorldHit,moving.WorldNormal,moving.WorldHit,0,[]),
            new(SurfaceFeatureKind.Plane,fixedFace,fixedFace.WorldHit,fixedFace.WorldNormal,fixedFace.WorldHit,0,[]),gap,false,expectedRevision,ct);

    public Task<KernelResult> MateFeaturesAsync(SurfaceFeature movingFeature,SurfaceFeature fixedFeature,double gap,bool flip,long expectedRevision,CancellationToken ct=default)
    {
        var moving=movingFeature.Hit;var fixedFace=fixedFeature.Hit;
        var snapshot = Document.Snapshot();
        if (snapshot.Revision != expectedRevision) return Task.FromResult(new KernelResult(ErrorCode.Cancelled, "The scene changed. Select the face again."));
        IReadOnlyList<TransformEdit> Edits(SceneSnapshot scene)
        {
            if (scene.Geometry is null || !double.IsFinite(gap) || Math.Abs(gap) > 10000)
                throw new InvalidOperationException("Invalid assembly distance.");
            var sameInstance=(moving.ObjectIndex,moving.InstanceIndex)==(fixedFace.ObjectIndex,fixedFace.InstanceIndex);
            if (sameInstance&&moving.VolumeIndex==fixedFace.VolumeIndex)
                throw new InvalidOperationException("Select features on two different parts or instances.");
            if(movingFeature.Kind!=fixedFeature.Kind||movingFeature.Kind is not (SurfaceFeatureKind.Plane or SurfaceFeatureKind.Circle))
                throw new InvalidOperationException("Assembly requires two planar faces or two circular features.");
            if (new[]{moving.WorldHit.X,moving.WorldHit.Y,moving.WorldHit.Z,fixedFace.WorldHit.X,fixedFace.WorldHit.Y,fixedFace.WorldHit.Z}.Any(x=>!float.IsFinite(x)))
                throw new InvalidOperationException("Invalid assembly distance.");
            if (IsPlateObjectLocked(scene,moving.ObjectIndex,moving.InstanceIndex) || IsPlateObjectLocked(scene,fixedFace.ObjectIndex,fixedFace.InstanceIndex))
                throw new InvalidOperationException(PlateObjectsLocked);
            var m = ModelTransforms.InstanceMatrix(scene.Geometry.Json,moving.ObjectIndex,moving.InstanceIndex);
            _ = ModelTransforms.InstanceMatrix(scene.Geometry.Json,fixedFace.ObjectIndex,fixedFace.InstanceIndex);
            static Vector3 Normal(Vector3 n)
            {
                if (!float.IsFinite(n.X) || !float.IsFinite(n.Y) || !float.IsFinite(n.Z) || n.LengthSquared()<1e-12f)
                    throw new InvalidOperationException("The selected face has no valid normal.");
                return Vector3.Normalize(n);
            }
            var a=Normal(movingFeature.Direction); var normal=Normal(fixedFeature.Direction);
            var coaxial=movingFeature.Kind==SurfaceFeatureKind.Circle&&fixedFeature.Kind==SurfaceFeatureKind.Circle;
            var b=normal*(coaxial?(flip?-1:1):(flip?1:-1));
            var dot=Math.Clamp(Vector3.Dot(a,b),-1f,1f);
            var axis=Vector3.Cross(a,b);
            if (axis.LengthSquared()<1e-12f) axis=Vector3.Cross(a,Math.Abs(a.X)<.8f?Vector3.UnitX:Vector3.UnitY);
            var q=dot>.999999f?Quaternion.Identity:Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis),MathF.Acos(dot));
            var r=Matrix4x4.CreateFromQuaternion(q);
            double[] rotation=[r.M11,r.M21,r.M31,0,r.M12,r.M22,r.M32,0,r.M13,r.M23,r.M33,0,0,0,0,1];
            var target=fixedFeature.Center+normal*(float)gap;
            var p=movingFeature.Center;
            var world=ModelTransforms.Multiply(ModelTransforms.Translation(target.X-p.X,target.Y-p.Y,target.Z-p.Z),ModelTransforms.About(rotation,p.X,p.Y,p.Z));
            if(sameInstance)
            {
                var instanceCount=scene.Geometry.Json.GetProperty("objects")[moving.ObjectIndex].GetProperty("instances").GetArrayLength();
                for(var i=0;i<instanceCount;i++)if(IsPlateObjectLocked(scene,moving.ObjectIndex,i))throw new InvalidOperationException(PlateObjectsLocked);
                return [new TransformEdit(moving.ObjectIndex,moving.InstanceIndex,moving.VolumeIndex,
                    ModelTransforms.Multiply(ModelTransforms.Multiply(ModelTransforms.Multiply(ModelTransforms.Invert(m),world),m),ModelTransforms.VolumeMatrix(scene.Geometry.Json,moving.ObjectIndex,moving.VolumeIndex)))];
            }
            return [new TransformEdit(moving.ObjectIndex,moving.InstanceIndex,-1,ModelTransforms.Multiply(world,m))];
        }
        if (snapshot.ProjectAuthority is not null) return ApplyProjectInstanceTransformsAsync(Edits,expectedRevision,TransformDrop.None,ct);
        try { return SetTransformsAsync(Edits(snapshot),TransformDrop.None,ct,expectedRevision); }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or System.Text.Json.JsonException or KeyNotFoundException or IndexOutOfRangeException)
        { return Task.FromResult(new KernelResult(ErrorCode.InvalidArgument,ex.Message)); }
    }
}
