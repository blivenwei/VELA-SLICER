using System.Text.Json;
using System.Security.Cryptography;
using Vela.Contracts;
namespace Vela.Application.Recovery;

/// <summary>Opaque parent receipt. Cannot be created from an orphan marker, public bool or PID lookup.</summary>
public sealed class OwnedNativeRecoveryRegistration : IDisposable
{
    public void Dispose()=>Process.Dispose();
    internal NativeOwnedDirectoryRegistration Receipt{get;}
    internal OwnedWorkerProcessRecoveryWitness Process{get;}
    internal IReadOnlySet<string> ExpectedEntries{get;}
    private readonly byte[] marker;
    public byte[] GetPreparedMarkerBytes()=>marker.ToArray();
    public string ExactOwnedRoot=>Receipt.Creation.OwnedChildRoot;
    private OwnedNativeRecoveryRegistration(OwnedWorkerProcessRecoveryWitness process,NativeOwnedDirectoryRegistration receipt,byte[] bytes,IReadOnlySet<string> entries){Process=process;Receipt=receipt;marker=bytes;ExpectedEntries=entries;}
    // Only trusted parent integration may prepare this; tests call it internally with synthetic package hashes.
    internal static KernelResult<OwnedNativeRecoveryRegistration> Prepare(OwnedWorkerProcessRecoveryWitness process,string allowedRoot,string bridgeSha,string resourceSha,string sourceSha,IReadOnlyCollection<string> expectedRelativeEntries)
    {
        var alive=process.Observe();if(!alive.IsSuccess||alive.Value!.State!=NativeOwnerProcessState.Alive)return new(ErrorCode.Unsupported,null,"Fresh registration requires the exact live original owner.");
        if(!Directory.Exists(allowedRoot)||expectedRelativeEntries.Count<1||expectedRelativeEntries.Count>NativeOwnedDirectoryRecovery.MaximumEntries-1)return new(ErrorCode.Unsupported,null,"Explicit existing scope and finite trusted expected asset set required.");
        var expected=new HashSet<string>(StringComparer.OrdinalIgnoreCase);int declared=expectedRelativeEntries.Count,seen=0;
        foreach(var entry in expectedRelativeEntries){if(seen++>=declared||string.IsNullOrEmpty(entry)||entry.Length>1024||Path.IsPathRooted(entry)||entry.Contains(':')||entry.Any(char.IsControl)||entry.Split(['/','\\']).Any(p=>p is "" or "." or ".."))return new(ErrorCode.Unsupported,null,"Expected asset set is not finite relative names.");if(!expected.Add(entry.Replace('\\','/')))return new(ErrorCode.Unsupported,null,"Duplicate expected asset path.");}
        if(seen!=declared)return new(ErrorCode.Unsupported,null,"Expected asset set changed.");
        if(expected.Count!=expectedRelativeEntries.Count||!expected.Contains("source.3mf")||expected.Contains(NativeOwnedDirectoryRecovery.MarkerName))return new(ErrorCode.Unsupported,null,"Expected owned set must include source and exclude automatically prepared marker.");
        expected.Add(NativeOwnedDirectoryRecovery.MarkerName);
        var root=Path.GetFullPath(allowedRoot);var child=Path.Combine(root,Guid.NewGuid().ToString("D"));
        var manifest=new NativeOwnedDirectoryManifest(1,process.WorkerGeneration,process.ProcessId,process.ProcessCreationFileTimeUtc,process.OwnerNonce,bridgeSha,resourceSha,root,child,sourceSha,"source.3mf");
        byte[] bytes=JsonSerializer.SerializeToUtf8Bytes(manifest,WorkerProtocol.JsonOptions);
        var digest=Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var syntax=NativeOwnedDirectoryRecovery.Plan(manifest,new(manifest,digest),new(NativeOwnerProcessState.Exited,NativeOwnerProcessProof.RetainedCreationHandle,process.ProcessId,process.ProcessCreationFileTimeUtc,process.OwnerNonce),
            new(child,digest,[new("source.3mf",false,0,sourceSha),new(NativeOwnedDirectoryRecovery.MarkerName,false,bytes.Length,digest)],true,false,false));
        if(!syntax.IsSuccess)return new(ErrorCode.Unsupported,null,syntax.Message);
        return new(ErrorCode.Success,new(process,new(manifest,digest),bytes,expected));
    }
    internal static KernelResult<NativeOwnedDirectoryManifest> ParseStrict(byte[] bytes)
    {
        try{
            if(bytes.Length==0||bytes.Length>65536)return new(ErrorCode.Unsupported,null,"Owner marker byte budget.");
            using var doc=JsonDocument.Parse(bytes,new JsonDocumentOptions{MaxDepth=4});var root=doc.RootElement;
            string[] required=["schemaVersion","workerGeneration","processId","processCreationFileTimeUtc","ownerNonce","bridgeSha256","resourcesSha256","allowedNativeProfileRoot","ownedChildRoot","ownedSourceSha256","ownedSourceRelativePath"];
            if(root.ValueKind!=JsonValueKind.Object)return new(ErrorCode.Unsupported,null);
            var names=new HashSet<string>(StringComparer.Ordinal);foreach(var p in root.EnumerateObject())if(!names.Add(p.Name)||!required.Contains(p.Name,StringComparer.Ordinal))return new(ErrorCode.Unsupported,null,"Duplicate/unknown owner field.");
            if(names.Count!=required.Length)return new(ErrorCode.Unsupported,null,"Incomplete owner marker.");
            var m=new NativeOwnedDirectoryManifest(root.GetProperty("schemaVersion").GetInt32(),root.GetProperty("workerGeneration").GetGuid(),root.GetProperty("processId").GetInt32(),root.GetProperty("processCreationFileTimeUtc").GetInt64(),root.GetProperty("ownerNonce").GetGuid(),root.GetProperty("bridgeSha256").GetString()!,root.GetProperty("resourcesSha256").GetString()!,root.GetProperty("allowedNativeProfileRoot").GetString()!,root.GetProperty("ownedChildRoot").GetString()!,root.GetProperty("ownedSourceSha256").GetString()!,root.GetProperty("ownedSourceRelativePath").GetString()!);
            return new(ErrorCode.Success,m);
        }catch(Exception ex)when(ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException){return new(ErrorCode.Unsupported,null,"Owner marker schema rejected: "+ex.Message);}
    }
}
