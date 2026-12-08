using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Vela.Contracts;
namespace Vela.Application.Recovery;

public sealed record NativeOwnedDirectoryIoResult(NativeOwnedDirectoryPlan Plan,bool ActualProcessHandleObserved,bool ActualDirectoryRead,
    string ObservationRule="Two bounded hash/entry sweeps with reparse/ADS checks; not atomic filesystem lock")
{
    public bool DeletesPerformed=>false;
    public bool ProductionAccepted=>false;
    public bool NativeMarkerContractActuallyRun=>false;
}
/// <summary>Read-only IO eligibility adapter. Requires opaque parent registration, never trusts a marker/PID alone.</summary>
public static class NativeOwnedDirectoryInventoryIo
{
    [StructLayout(LayoutKind.Sequential,CharSet=CharSet.Unicode)]private struct StreamData{public long StreamSize;[MarshalAs(UnmanagedType.ByValTStr,SizeConst=296)]public string Name;}
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]private static extern IntPtr FindFirstStreamW(string path,int level,out StreamData data,uint flags);
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]private static extern bool FindNextStreamW(IntPtr find,out StreamData data);
    [DllImport("kernel32.dll")][return:MarshalAs(UnmanagedType.Bool)]private static extern bool FindClose(IntPtr find);
    private static void CheckAncestry(string path)
    {
        for(string? p=Path.GetFullPath(path);p is not null;p=Path.GetDirectoryName(p))
            if((File.Exists(p)||Directory.Exists(p))&&(File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Recovery IO refuses reparse root/entry ancestry.");
    }
    private static void NoNamedStreams(string path,bool directory,long length)
    {
        var handle=FindFirstStreamW(path,0,out var data,0);
        if(handle==new IntPtr(-1)){if(directory&&Marshal.GetLastWin32Error()==38)return;throw new InvalidDataException("Cannot establish stream-free ordinary entry.");}
        try{
            do{if(data.Name!="::$DATA"||data.StreamSize!=length)throw new InvalidDataException("Named/unknown stream or changed stream length rejected.");}while(FindNextStreamW(handle,out data));
            if(Marshal.GetLastWin32Error()!=38)throw new InvalidDataException("Incomplete stream inventory.");
        }finally{FindClose(handle);}
    }
    private static byte[] MarkerBytes(string path)
    {
        CheckAncestry(path);using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        if(stream.Length==0||stream.Length>65536)throw new InvalidDataException("Owner marker byte budget.");
        NoNamedStreams(path,false,stream.Length);byte[] bytes=new byte[checked((int)stream.Length)];stream.ReadExactly(bytes);
        if(stream.Position!=stream.Length)throw new InvalidDataException("Owner marker changed while read.");CheckAncestry(path);return bytes;
    }
    private static (NativeOwnedDirectoryEntry[] Entries,string Signature) Sweep(OwnedNativeRecoveryRegistration registration,CancellationToken ct)
    {
        string root=registration.ExactOwnedRoot;CheckAncestry(root);if(!Directory.Exists(root))throw new InvalidDataException("Registered owned directory absent.");NoNamedStreams(root,true,0);
        var stack=new Stack<string>();stack.Push(root);var entries=new List<NativeOwnedDirectoryEntry>();var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);long total=0;
        while(stack.TryPop(out var parent))foreach(var path in Directory.EnumerateFileSystemEntries(parent))
        {
            ct.ThrowIfCancellationRequested();if(entries.Count>=NativeOwnedDirectoryRecovery.MaximumEntries)throw new InvalidDataException("Owned entry budget.");
            CheckAncestry(path);string relative=Path.GetRelativePath(root,path).Replace('\\','/');
            if(!names.Add(relative)||!registration.ExpectedEntries.Contains(relative))throw new InvalidDataException("Unexpected/case-shadow owned entry: "+relative);
            var attr=File.GetAttributes(path);if((attr&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Owned reparse entry.");bool directory=(attr&FileAttributes.Directory)!=0;
            if(directory){NoNamedStreams(path,true,0);entries.Add(new(relative,true,0));stack.Push(path);continue;}
            using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.SequentialScan);
            long length=file.Length;if(length<0||length>NativeOwnedDirectoryRecovery.MaximumTotalBytes-total)throw new InvalidDataException("Owned byte budget.");NoNamedStreams(path,false,length);
            using var hasher=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);byte[] buffer=new byte[65536];int read;while((read=file.Read(buffer,0,buffer.Length))>0){ct.ThrowIfCancellationRequested();hasher.AppendData(buffer,0,read);}string sha=Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();if(file.Length!=length)throw new InvalidDataException("Owned file changed during read.");CheckAncestry(path);total+=length;entries.Add(new(relative,false,length,sha));
        }
        if(names.Count!=registration.ExpectedEntries.Count)throw new InvalidDataException("Registered closed entries missing.");
        entries.Sort((a,b)=>StringComparer.Ordinal.Compare(a.RelativePath,b.RelativePath));
        string rows=string.Join("\n",entries.Select(e=>$"{e.RelativePath}\t{e.Directory}\t{e.ByteLength}\t{e.Sha256}"));
        return(entries.ToArray(),Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rows))).ToLowerInvariant());
    }
    public static KernelResult<NativeOwnedDirectoryIoResult> ReadEligibility(OwnedNativeRecoveryRegistration? registration,CancellationToken ct=default)
    {
        if(!OperatingSystem.IsWindows()||registration is null)return new(ErrorCode.Unsupported,null,"No retained parent provenance; legacy directories remain untouched.");
        try{
            var beforeOwner=registration.Process.Observe();if(!beforeOwner.IsSuccess||beforeOwner.Value!.State!=NativeOwnerProcessState.Exited)return new(ErrorCode.Unsupported,null,"Exact original owner is not observed dead.");
            string markerPath=Path.Combine(registration.ExactOwnedRoot,NativeOwnedDirectoryRecovery.MarkerName);
            var bytes=MarkerBytes(markerPath);var sha=Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            if(sha!=registration.Receipt.ManifestSha256)return new(ErrorCode.Unsupported,null,"Marker does not match independent parent receipt bytes.");
            var parsed=OwnedNativeRecoveryRegistration.ParseStrict(bytes);if(!parsed.IsSuccess)return new(ErrorCode.Unsupported,null,parsed.Message);
            var first=Sweep(registration,ct);var second=Sweep(registration,ct);if(first.Signature!=second.Signature)return new(ErrorCode.Unsupported,null,"Owned tree changed between bounded sweeps.");
            var afterBytes=MarkerBytes(markerPath);if(!bytes.AsSpan().SequenceEqual(afterBytes))return new(ErrorCode.Unsupported,null,"Marker changed while checking directory.");
            var afterOwner=registration.Process.Observe();if(!afterOwner.IsSuccess||afterOwner.Value!=beforeOwner.Value)return new(ErrorCode.Unsupported,null,"Original retained owner proof changed.");
            var planned=NativeOwnedDirectoryRecovery.Plan(parsed.Value,registration.Receipt,afterOwner.Value,new(registration.ExactOwnedRoot,sha,second.Entries,true,false,false));
            return planned.IsSuccess?new(ErrorCode.Success,new(planned.Value!,true,true)):new(planned.ErrorCode,null,planned.Message);
        }catch(OperationCanceledException){return new(ErrorCode.Cancelled,null);}
        catch(Exception ex)when(ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException){return new(ErrorCode.Unsupported,null,ex.Message);}
    }
}
