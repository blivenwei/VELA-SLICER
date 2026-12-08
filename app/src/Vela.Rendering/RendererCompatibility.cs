using System.Security.Cryptography;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Rendering;
public static class RendererCompatibility
{
    public static KernelResult Validate(JsonElement identity,bool gles,string expectedSourceHead)
    {
        try
        {
            if (identity.ValueKind != JsonValueKind.Object || string.IsNullOrWhiteSpace(expectedSourceHead) || expectedSourceHead.Length != 40)
                return new(ErrorCode.ProtocolMismatch,"Missing renderer engine identity.");
            foreach (var (key,size) in new (string,int)[]
            { ("schemaVersion",1),("abiVersion",1),("previewSchema",1),("infoBytes",64),("moveBytes",112),
              ("fileHeaderBytes",80),("loadOptionsBytes",64),("stepBytes",16) })
                if(identity.GetProperty(key).GetInt32()!=size) return new(ErrorCode.ProtocolMismatch,"Renderer layout mismatch: "+key);
            if(identity.GetProperty("backend").GetString()!=(gles ? "gles":"gl")) return new(ErrorCode.ProtocolMismatch,"Renderer backend mismatch.");
            if(identity.GetProperty("sourceHeadAtBuild").GetString()!=expectedSourceHead)
                return new(ErrorCode.ProtocolMismatch,"Renderer and slicing engine source identities differ.");
            foreach(var hash in new[]{"sourceTreeSha256","compiledTreeSha256","adapterSourceSha256","previewAbiHeaderSha256"})
            {
                var value=identity.GetProperty(hash).GetString();
                if(value is null || value.Length!=64 || value.Any(x=>!Uri.IsHexDigit(x)))
                    return new(ErrorCode.ProtocolMismatch,"Invalid renderer fingerprint: "+hash);
            }
            var capabilities=identity.GetProperty("capabilities").EnumerateArray().Select(x=>x.GetString()).ToHashSet(StringComparer.Ordinal);
            foreach(var required in new[]{"cpuPagedConversion","legacyViewer","explicitGlLifecycle","nativeRoleMapping","layerRange","gcodeSteps","legendSummary"})
                if(!capabilities.Contains(required)) return new(ErrorCode.ProtocolMismatch,"Missing renderer capability: "+required);
            return new(ErrorCode.Success);
        }
        catch(Exception ex) when(ex is KeyNotFoundException or InvalidOperationException or FormatException)
        { return new(ErrorCode.ProtocolMismatch,ex.Message); }
    }

    public static KernelResult ValidateSdk(JsonElement identity,bool gles,SdkDeploymentBinding selected)
    {
        try
        {
            // Retain all original ABI/layout/hash/capability checks. Vendor source
            // identity stays independent of Core commit, rather than being erased.
            var vendorHead=identity.GetProperty("sourceHeadAtBuild").GetString();
            if(vendorHead is null||vendorHead.Length!=40||vendorHead.Any(c=>!Uri.IsHexDigit(c)))
                return new(ErrorCode.ProtocolMismatch,"Missing renderer vendor source identity.");
            var legacy=Validate(identity,gles,vendorHead);
            if(!legacy.IsSuccess)return legacy;
            return identity.GetProperty("SdkCoreManifestSha256").GetString()==selected.CoreManifestSha256
                &&identity.GetProperty("CoreNativeCommit").GetString()==selected.CoreNativeCommit
                ?new(ErrorCode.Success):new(ErrorCode.ProtocolMismatch,"Renderer selected SDK differs.");
        }
        catch(Exception ex)when(ex is KeyNotFoundException or InvalidOperationException or FormatException)
        {return new(ErrorCode.ProtocolMismatch,ex.Message);}
    }
    public static JsonElement VerifyPackage(string library)
    {
        try { return ReadPackage(library); }
        catch(Exception ex) when(ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        { throw new PreviewRenderException(ErrorCode.ProtocolMismatch,"Invalid renderer package manifest: "+ex.Message); }
    }
    private static JsonElement ReadPackage(string library)
    {
        var sidecar=library+".identity.json";
        using var input=new FileStream(sidecar,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(input.Length is <=0 or >512*1024) throw new PreviewRenderException(ErrorCode.ProtocolMismatch,"Invalid renderer package manifest.");
        using var document=JsonDocument.Parse(input);
        var manifest=document.RootElement;
        if(manifest.GetProperty("schemaVersion").GetInt32()!=1
            || manifest.GetProperty("binary").GetProperty("fileName").GetString()!=Path.GetFileName(library))
            throw new PreviewRenderException(ErrorCode.ProtocolMismatch,"Renderer manifest filename/schema mismatch.");
        using var binary=new FileStream(library,FileMode.Open,FileAccess.Read,FileShare.Read);
        var hash=Convert.ToHexStringLower(SHA256.HashData(binary));
        if(hash!=manifest.GetProperty("binary").GetProperty("sha256").GetString())
            throw new PreviewRenderException(ErrorCode.ProtocolMismatch,"Renderer DLL hash does not match its manifest.");
        return manifest.GetProperty("identity").Clone();
    }
}
