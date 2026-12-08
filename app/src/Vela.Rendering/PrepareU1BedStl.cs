using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Vela.Contracts;
namespace Vela.Rendering;

public sealed record PrepareU1BedStlBinding(string? TargetPresetModelName,PrepareBedModelAssetIdentity? ModelSelection,string? ExpectedContentSha256);
[StructLayout(LayoutKind.Sequential,Pack=4)]
public readonly record struct PrepareBedStlVertex(Vector3 Position,Vector3 Normal);
public sealed class PreparedU1BedStl
{
    private readonly PrepareBedStlVertex[] vertices;
    private readonly uint[] indices;
    internal PreparedU1BedStl(PrepareBedStlVertex[] vertices,uint[] indices,Vector3 minimum,Vector3 maximum,string selectionId,string sha)
    {this.vertices=vertices;this.indices=indices;Minimum=minimum;Maximum=maximum;NativeSelectionId=selectionId;ContentSha256=sha;}
    public ReadOnlySpan<PrepareBedStlVertex> Vertices=>vertices;
    public ReadOnlySpan<uint> Indices=>indices;
    public int TriangleCount=>indices.Length/3;
    public Vector3 Minimum{get;}
    public Vector3 Maximum{get;}
    public string NativeSelectionId{get;}
    public string ContentSha256{get;}
}
public static class PrepareU1BedStl
{
    public const int MaximumTriangles=4096;
    public const int MaximumBinaryBytes=84+50*MaximumTriangles;
    /// <summary>
    /// Prepares a private, bounded snapshot of native-selected U1 binary STL bytes in LOCAL coordinates. The caller retains its input;
    /// later modifications cannot affect the result.
    /// </summary>
    public static KernelResult<PreparedU1BedStl> Prepare(PrepareU1BedStlBinding? binding,ReadOnlySpan<byte> ownedBinaryStl,bool smoothNormals=false)
    {
        var selection=binding?.ModelSelection;
        if(binding is null||selection is null||!selection.ValidatedByNativeSelector)
            return Failure(ErrorCode.Unsupported,"A trusted native-selected U1 bed binding is required.");
        if(binding.TargetPresetModelName!="Snapmaker U1"||smoothNormals)
            return Failure(ErrorCode.Unsupported,"Only U1 preset-model flat-normal bed preparation is supported.");
        var id=selection.NativeSelectionId;var filename=selection.EffectiveFilename;var expectedSha=binding.ExpectedContentSha256;
        if(string.IsNullOrWhiteSpace(id)||string.IsNullOrWhiteSpace(filename)||string.IsNullOrWhiteSpace(expectedSha))
            return Failure(ErrorCode.Unsupported,"Selection identity, effective STL filename and expected content digest are required.");
        if(id.Length>PrepareBedModelPlacement.MaximumSelectionIdCharacters||filename.Length>PrepareBedModelPlacement.MaximumFilenameCharacters)
            return Failure(ErrorCode.Unsupported,"Selection metadata exceeds its finite limit.");
        if(id.Contains('\0')||filename.Contains('\0')||!filename.EndsWith(".stl",StringComparison.OrdinalIgnoreCase)||!DigestFormat(expectedSha))
            return Failure(ErrorCode.InvalidArgument,"Selection metadata or expected SHA256 is malformed.");
        if(ownedBinaryStl.Length>MaximumBinaryBytes)
            return Failure(ErrorCode.Unsupported,"Binary bed bytes exceed the finite U1 preparation limit.");
        if(ownedBinaryStl.Length<84)
            return Failure(ErrorCode.InvalidArgument,"The binary STL header is incomplete.");

        var bytes=ownedBinaryStl.ToArray();
        var sha=Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if(!sha.Equals(expectedSha,StringComparison.OrdinalIgnoreCase))
            return Failure(ErrorCode.InvalidArgument,"Binary STL bytes do not match their expected binding digest.");
        var count=BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(80,4));
        if(count>MaximumTriangles)
            return Failure(ErrorCode.Unsupported,"Declared bed triangle count exceeds the finite preparation limit.");
        if(count==0||bytes.Length!=84+50*(long)count)
            return Failure(ErrorCode.InvalidArgument,"The binary STL count and exact byte length must agree.");

        var vertices=new PrepareBedStlVertex[3*(int)count];var indices=new uint[vertices.Length];
        var minimum=new Vector3(float.PositiveInfinity);var maximum=new Vector3(float.NegativeInfinity);
        for(var triangle=0;triangle<(int)count;triangle++)
        {
            // The three embedded normal floats and two attribute bytes are intentionally unused.
            var offset=84+triangle*50+12;
            var a=ReadPoint(bytes,offset);var b=ReadPoint(bytes,offset+12);var c=ReadPoint(bytes,offset+24);
            if(!Finite(a)||!Finite(b)||!Finite(c))
                return Failure(ErrorCode.InvalidArgument,"Binary STL vertex coordinates must be finite.");
            var ux=b.X-a.X;var uy=b.Y-a.Y;var uz=b.Z-a.Z;
            var vx=c.X-b.X;var vy=c.Y-b.Y;var vz=c.Z-b.Z;
            var normal=new Vector3(uy*vz-uz*vy,uz*vx-ux*vz,ux*vy-uy*vx);
            var code=Normalize(ref normal);
            if(code==ErrorCode.Success)code=Normalize(ref normal); // TriangleMesh.hpp face_normal_normalized calls normalized twice.
            if(code!=ErrorCode.Success)
                return Failure(code,code==ErrorCode.Unsupported?"Degenerate or float-underflowed bed faces require the native import policy.":"Bed normal computation is not finite.");
            var first=3*triangle;
            vertices[first]=new(a,normal);vertices[first+1]=new(b,normal);vertices[first+2]=new(c,normal);
            for(var corner=0;corner<3;corner++)
            {
                var index=first+corner;indices[index]=(uint)index;var point=vertices[index].Position;
                minimum=Vector3.Min(minimum,point);maximum=Vector3.Max(maximum,point);
            }
        }
        return new(ErrorCode.Success,new(vertices,indices,minimum,maximum,id,sha));
    }
    private static KernelResult<PreparedU1BedStl> Failure(ErrorCode code,string message)=>new(code,null,message);
    private static bool DigestFormat(string digest)
    {
        if(digest.Length!=64)return false;
        foreach(var character in digest)
            if(!((character>='0'&&character<='9')||(character>='A'&&character<='F')||(character>='a'&&character<='f')))return false;
        return true;
    }
    private static Vector3 ReadPoint(byte[] bytes,int offset)=>new(
        BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(offset,4)),
        BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(offset+4,4)),
        BinaryPrimitives.ReadSingleLittleEndian(bytes.AsSpan(offset+8,4)));
    private static bool Finite(Vector3 value)=>float.IsFinite(value.X)&&float.IsFinite(value.Y)&&float.IsFinite(value.Z);
    private static ErrorCode Normalize(ref Vector3 value)
    {
        if(!Finite(value))return ErrorCode.InvalidArgument;
        // Scalar float expression; native SIMD reduction / compiler rounding equivalence requires a later native comparison.
        var squared=value.X*value.X+(value.Y*value.Y+value.Z*value.Z);
        if(!float.IsFinite(squared))return ErrorCode.InvalidArgument;
        if(squared<=0)return ErrorCode.Unsupported;
        var length=MathF.Sqrt(squared);
        value=new(value.X/length,value.Y/length,value.Z/length);
        return Finite(value)?ErrorCode.Success:ErrorCode.InvalidArgument;
    }
}
