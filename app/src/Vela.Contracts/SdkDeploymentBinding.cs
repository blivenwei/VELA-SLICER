using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
namespace Vela.Contracts;

/// <summary>Verified local manifest selection. Not publisher signature or loaded-module authority.</summary>
public sealed class SdkDeploymentBinding
{
    public string CoreManifestSha256 { get; }
    public string DepsManifestSha256 { get; }
    public string CoreNativeCommit { get; }
    public string DepsId { get; }
    public string Compiler { get; }
    public string Toolset { get; }
    public string Runtime { get; }
    public bool ActualModuleVerified => false;
    private readonly Dictionary<string,string> binaryRows;
    private SdkDeploymentBinding(string coreSha,string depsSha,string commit,string depsId,string compiler,string toolset,string runtime,Dictionary<string,string> rows)
    { CoreManifestSha256=coreSha;DepsManifestSha256=depsSha;CoreNativeCommit=commit;DepsId=depsId;Compiler=compiler;Toolset=toolset;Runtime=runtime;binaryRows=rows; }
    public KernelResult MatchBinaryDigest(string fileName,string observedSha256)=>binaryRows.TryGetValue(fileName,out var expected)&&expected==observedSha256
        ?new(ErrorCode.Success):new(ErrorCode.ProtocolMismatch,"Binary digest differs from deployment binding.");
    public static KernelResult<SdkDeploymentBinding> Read(string sdkDirectory)
    {
        try
        {
            var root=Path.GetFullPath(sdkDirectory);
            using var binding=Document(ReadBounded(Path.Combine(root,"build-sdk-binding.json")));
            var b=binding.RootElement;
            if(b.GetProperty("schemaVersion").GetInt32()!=1)throw new JsonException("Unknown deployment binding schema.");
            var coreSha=Digest(b,"CoreManifestSha256",64);var depsSha=Digest(b,"DepsManifestSha256",64);
            var coreBytes=ReadBounded(Path.Combine(root,"core-manifest.json"));var depsBytes=ReadBounded(Path.Combine(root,"deps-manifest.json"));
            if(Hash(coreBytes)!=coreSha||Hash(depsBytes)!=depsSha)throw new JsonException("SDK manifest bytes differ from deployment binding.");
            using var core=Document(coreBytes);using var deps=Document(depsBytes);var c=core.RootElement;var d=deps.RootElement;
            if(Text(c,"schema")!="orca.core/1"||Text(d,"schema")!="orca.deps/1"||c.GetProperty("tco_abi_version").GetInt32()!=1)
                throw new JsonException("Unsupported SDK manifest schema or ABI.");
            var commit=Digest(c,"native_commit",40);var id=Text(d,"id");
            foreach(var field in new[]{"compiler","toolset","runtime"})if(Text(c,field)!=Text(d,field))throw new JsonException("Core/Deps toolchain differs.");
            if(Text(c,"deps_id")!=id||Digest(b,"CoreNativeCommit",40)!=commit||Text(b,"DepsId")!=id
                ||Text(b,"Compiler")!=Text(c,"compiler")||Text(b,"Toolset")!=Text(c,"toolset")||Text(b,"Runtime")!=Text(c,"runtime"))
                throw new JsonException("Selected SDK tuple differs from manifests.");
            var rows=b.GetProperty("BinaryRows");if(rows.ValueKind!=JsonValueKind.Array||rows.GetArrayLength()==0||rows.GetArrayLength()>128)throw new JsonException("Missing bounded binary rows.");
            var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var hashes=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach(var row in rows.EnumerateArray())
            {
                var name=Text(row,"name");if(name!=Path.GetFileName(name)||name.Contains(':')||name.Contains('\\')||name.Contains('/')||!names.Add(name))throw new JsonException("Invalid or duplicate binary row.");
                hashes.Add(name,Digest(row,"sha256",64));
            }
            if(!names.Contains(PlatformFileNames.NativeLibrary("orca_bridge")))throw new JsonException("Bridge binary row missing.");
            return new(ErrorCode.Success,new(coreSha,depsSha,commit,id,Text(c,"compiler"),Text(c,"toolset"),Text(c,"runtime"),hashes));
        }
        catch(Exception ex)when(ex is IOException or UnauthorizedAccessException){return new(ErrorCode.IoError,null,ex.Message);}
        catch(Exception ex)when(ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException)
        {return new(ErrorCode.ProtocolMismatch,null,ex.Message);}
    }
    public KernelResult MatchDeclaredEngineIdentity(JsonElement identity)
    {
        try
        {
            var sdk=identity.GetProperty("sdk");var kernel=identity.GetProperty("kernel");
            return Text(sdk,"coreManifestSha256")==CoreManifestSha256&&Text(sdk,"depsManifestSha256")==DepsManifestSha256
                &&Text(kernel,"sourceHeadAtBuild")==CoreNativeCommit?new(ErrorCode.Success):new(ErrorCode.ProtocolMismatch,"Bridge SDK identity differs from selected manifests.");
        }
        catch(Exception ex)when(ex is KeyNotFoundException or InvalidOperationException){return new(ErrorCode.ProtocolMismatch,ex.Message);}
    }
    private static byte[] ReadBounded(string path)
    {
        for(string? p=path;p is not null;p=Path.GetDirectoryName(p))if((File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0)throw new IOException("Manifest reparse path refused.");
        using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(input.Length is <1 or >2*1024*1024)throw new JsonException("Manifest byte budget exceeded.");
        var bytes=new byte[(int)input.Length];input.ReadExactly(bytes);return bytes;
    }
    private static JsonDocument Document(byte[] bytes)
    {
        // Preserve publisher raw bytes for SHA; decode BOM separately for JSON.
        var span=bytes.AsSpan();if(span.StartsWith(new byte[]{0xef,0xbb,0xbf}))span=span[3..];
        var text=new UTF8Encoding(false,true).GetString(span);
        var doc=JsonDocument.Parse(text,new JsonDocumentOptions{MaxDepth=64});
        try{CheckDuplicates(doc.RootElement);return doc;}catch{doc.Dispose();throw;}
    }
    private static void CheckDuplicates(JsonElement value)
    {
        if(value.ValueKind==JsonValueKind.Object){var keys=new HashSet<string>(StringComparer.Ordinal);foreach(var p in value.EnumerateObject()){if(!keys.Add(p.Name))throw new JsonException("Duplicate JSON member.");CheckDuplicates(p.Value);}}
        else if(value.ValueKind==JsonValueKind.Array)foreach(var item in value.EnumerateArray())CheckDuplicates(item);
    }
    private static string Text(JsonElement value,string key)=>value.GetProperty(key).GetString() is {Length:>0} s?s:throw new JsonException("Missing manifest text: "+key);
    private static string Digest(JsonElement value,string key,int length){var s=Text(value,key);return s.Length==length&&s.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f')?s:throw new JsonException("Invalid digest: "+key);}
    private static string Hash(byte[] bytes)=>Convert.ToHexStringLower(SHA256.HashData(bytes));
}
