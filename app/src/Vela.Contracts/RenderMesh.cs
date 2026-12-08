namespace Vela.Contracts;
public sealed record RenderMesh
{
    public MeshData Mesh { get; }
    public FrozenBuffer<float> Transform { get; }
    public uint Color { get; init; }
    public int MaterialSlot { get; init; }
    public int ObjectIndex { get; init; } = -1;
    public int VolumeIndex { get; init; } = -1;
    public int InstanceIndex { get; init; }
    /// <summary>The volume's type (scene summary "type"): 0 model part, 1 negative part, 2 modifier, 3 support blocker, 4 support
    /// enforcer. Only model parts count for bounds, placement, the bed check, thumbnails and painting.</summary>
    public int VolumeType { get; init; }
    public bool IsModelPart => VolumeType == 0;
    public RenderMesh(MeshData mesh, float[] transform, uint color, int materialSlot = 0)
    { Mesh=mesh; Transform=new(transform); Color=color; MaterialSlot=materialSlot; }
}
