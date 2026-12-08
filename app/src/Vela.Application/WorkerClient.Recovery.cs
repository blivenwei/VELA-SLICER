using System.Security.Cryptography;
using System.Text.Json;
using Vela.Application.Recovery;
using Vela.Contracts;
namespace Vela.Application;

public sealed partial class WorkerClient
{
    /// <summary>Future ownership capability only. Existing packages without that closed descriptor are Unsupported; no directory writes/deletes.</summary>
    public async Task<KernelResult<OwnedNativeRecoveryRegistration>> PrepareOwnedRecoveryRegistrationAsync(string nativeLibraryPath,string resourcesPath,
        string allowedNativeProfileRoot,string acceptedSourcePath,IReadOnlyCollection<string> expectedClosedRelativeEntries,CancellationToken ct=default)
    {
        OwnedWorkerProcessRecoveryWitness? retained=null;
        try{
            var hello=await RequestAsync("hello",new{},ct);
            if(hello.ErrorCode!=ErrorCode.Success)return new(hello.ErrorCode,null,hello.Message);
            if(hello.Data is not{} data||!data.GetProperty("nativeReady").GetBoolean())return new(ErrorCode.Unsupported,null,"Actual verified Worker hello required.");
            if(data.GetProperty("workerPid").GetInt32()!=ProcessId)return new(ErrorCode.Unsupported,null,"Worker identity not bound to the process started by this client.");
            Guid generation=data.GetProperty("workerGeneration").GetGuid();if(generation==Guid.Empty)return new(ErrorCode.Unsupported,null,"Worker generation missing.");
            var embedded=data.GetProperty("engineIdentity");
            // The owned root is the runtime profile data directory the Worker gave the engine (orca_set_data_dir),
            // never a path compiled into the identity: it must match before anything is registered below it.
            if(!data.TryGetProperty("profileDataDirectory",out var runtimeProfile)||runtimeProfile.ValueKind!=JsonValueKind.String
                ||!Path.GetFullPath(allowedNativeProfileRoot).Equals(Path.GetFullPath(runtimeProfile.GetString()!),StringComparison.OrdinalIgnoreCase))
                return new(ErrorCode.Unsupported,null,"Allowed native profile root differs from the Worker's runtime profile data directory.");
            if(!embedded.TryGetProperty("nativeOwnership",out var ownership))return new(ErrorCode.Unsupported,null,"Legacy native package has no owner manifest capability; no provenance is manufactured.");
            string[] keys=["schemaVersion","mode","allowedNativeProfileRoot","markerName"];
            if(ownership.ValueKind!=JsonValueKind.Object||ownership.EnumerateObject().Count()!=4||ownership.EnumerateObject().Any(p=>!keys.Contains(p.Name,StringComparer.Ordinal))
                ||ownership.GetProperty("schemaVersion").GetInt32()!=1||ownership.GetProperty("mode").GetString()!="parentBoundBeforeExtractionV1"
                ||ownership.GetProperty("markerName").GetString()!=NativeOwnedDirectoryRecovery.MarkerName
                ||!Path.GetFullPath(allowedNativeProfileRoot).Equals(Path.GetFullPath(ownership.GetProperty("allowedNativeProfileRoot").GetString()!),StringComparison.OrdinalIgnoreCase))
                return new(ErrorCode.Unsupported,null,"Ownership contract/root not supported.");
            var binary=EnginePackageVerifier.ReadAndVerifyBinary(nativeLibraryPath);if(!binary.IsSuccess)return new(binary.ErrorCode,null,binary.Message);
            var verified=EnginePackageVerifier.VerifyResourcesAndIdentity(binary.Value!,resourcesPath,embedded);if(!verified.IsSuccess)return new(verified.ErrorCode,null,verified.Message);
            if(data.GetProperty("bridgeSha256").GetString()!=verified.Value!.BridgeSha256||data.GetProperty("resourcesSha256").GetString()!=verified.Value.ResourcesSha256)
                return new(ErrorCode.Unsupported,null,"Actual Worker/package/resource identity mismatch.");
            var captured=OwnedWorkerProcessRecoveryWitness.CaptureStartedProcess(process,generation);if(!captured.IsSuccess)return new(captured.ErrorCode,null,captured.Message);retained=captured.Value!;
            using var source=new FileStream(acceptedSourcePath,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.Asynchronous);
            if(source.Length>NativeOwnedDirectoryRecovery.MaximumTotalBytes)return new(ErrorCode.Unsupported,null,"Accepted source byte budget.");
            string sha=Convert.ToHexString(await SHA256.HashDataAsync(source,ct)).ToLowerInvariant();
            var result=OwnedNativeRecoveryRegistration.Prepare(retained,allowedNativeProfileRoot,verified.Value.BridgeSha256,verified.Value.ResourcesSha256,sha,expectedClosedRelativeEntries);
            if(result.IsSuccess)retained=null;return result;
        }catch(OperationCanceledException){return new(ErrorCode.Cancelled,null);}
        catch(Exception ex)when(ex is InvalidDataException or IOException or UnauthorizedAccessException or JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException or FormatException){return new(ErrorCode.Unsupported,null,ex.Message);}
        finally{retained?.Dispose();}
    }
}
