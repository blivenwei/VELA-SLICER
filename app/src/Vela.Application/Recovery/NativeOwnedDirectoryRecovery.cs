using Vela.Contracts;
namespace Vela.Application.Recovery;

/// <summary>Untrusted native marker fields. A file bearing these fields does not establish ownership.</summary>
public sealed record NativeOwnedDirectoryManifest(int SchemaVersion,Guid WorkerGeneration,int ProcessId,long ProcessCreationFileTimeUtc,
    Guid OwnerNonce,string BridgeSha256,string ResourcesSha256,string AllowedNativeProfileRoot,string OwnedChildRoot,
    string OwnedSourceSha256,string OwnedSourceRelativePath);
/// <summary>Separately retained trusted creation receipt; never reconstruct from an orphan marker.</summary>
public sealed record NativeOwnedDirectoryRegistration(NativeOwnedDirectoryManifest Creation, string ManifestSha256);
public enum NativeOwnerProcessState { Unknown,Alive,Exited,PidAbsent,PidReused,AccessDenied }
public enum NativeOwnerProcessProof { None,PidLookup,RetainedCreationHandle }
public sealed record NativeOwnerProcessObservation(NativeOwnerProcessState State,NativeOwnerProcessProof Proof,int ProcessId,long CreationFileTimeUtc,Guid OwnerNonce);
public sealed record NativeOwnedDirectoryEntry(string RelativePath,bool Directory,long ByteLength,string? Sha256=null,bool ReparsePoint=false);
/// <summary>Bounded external read witness; stable snapshot and no aliases must be established by future IO adapter.</summary>
public sealed record NativeOwnedDirectoryInventory(string Root,string ManifestSha256,IReadOnlyList<NativeOwnedDirectoryEntry> Entries,
    bool StableBeforeAfter,bool RootOrAncestryReparsePoint,bool HasUnlistedEntries);
public sealed record NativeOwnedDirectoryPlan(Guid WorkerGeneration,Guid OwnerNonce,string ExactOwnedRoot,string ManifestSha256,
    IReadOnlyList<NativeOwnedDirectoryEntry> Files,IReadOnlyList<NativeOwnedDirectoryEntry> Directories,NativeOwnedDirectoryEntry OwnershipMarker,long TotalBytes)
{
    public bool DeletesPerformed=>false;
    public bool ActualOsProbePerformed=>false;
    public bool ProductionAccepted=>false;
    public bool RequiresExecutionTimeRevalidation=>true;
    public bool OwnershipMarkerMustRetireLast=>true;
}

/// <summary>Pure eligibility and finite plan only. No directory scans, process lookup, writes, deletion or legacy attribution.</summary>
public static class NativeOwnedDirectoryRecovery
{
    public const string MarkerName=".orca-native-owner.v1.json";
    public const int MaximumEntries=10000;
    public const long MaximumTotalBytes=8L*1024*1024*1024;
    private static KernelResult<NativeOwnedDirectoryPlan> Refuse(string reason)=>new(ErrorCode.Unsupported,null,reason);
    private static bool Sha(string? s)=>s is {Length:64}&&s.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool Absolute(string? path)
    {
        if(string.IsNullOrWhiteSpace(path)||path.Length>32767||!Path.IsPathFullyQualified(path)||path.Any(char.IsControl))return false;
        if(!OperatingSystem.IsWindows())return true;
        if(path.Length<3||!char.IsAsciiLetter(path[0])||path[1]!=':'||path[2] is not ('/' or '\\')||path.AsSpan(2).Contains(':'))return false;
        return path[3..].TrimEnd('/','\\').Split(['/','\\']).All(p=>Relative(p)&&!Reserved(p));
    }
    private static bool Reserved(string component)
    {
        var name=component.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" or "CLOCK$" or "CONIN$" or "CONOUT$"
            ||name.Length==4&&(name.StartsWith("COM",StringComparison.Ordinal)||name.StartsWith("LPT",StringComparison.Ordinal))&&(name[3] is >= '1' and <= '9' or '¹' or '²' or '³');
    }
    private static bool Relative(string path)
    {
        if(string.IsNullOrEmpty(path)||path.Length>1024||Path.IsPathRooted(path)||path.Any(char.IsControl)||path.Contains(':'))return false;
        var parts=path.Split(['/', '\\']);
        return parts.All(p=>(!OperatingSystem.IsWindows()||!Reserved(p))&&p.Length>0&&p is not "." and not ".."&&!p.EndsWith(' ')&&!p.EndsWith('.')&&!p.Any(c=>"<>\"|?*".Contains(c)));
    }
    private static string NormalizeRelative(string path)=>path.Replace('\\','/');
    public static KernelResult<NativeOwnedDirectoryPlan> Plan(NativeOwnedDirectoryManifest? marker,NativeOwnedDirectoryRegistration? registration,
        NativeOwnerProcessObservation? process,NativeOwnedDirectoryInventory? inventory)
    {
        if(marker is null||registration is null||process is null||inventory is null)return Refuse("No independently registered owner provenance; preserve legacy/unattributed directory.");
        if(marker.SchemaVersion!=1||marker.WorkerGeneration==Guid.Empty||marker.OwnerNonce==Guid.Empty||marker.ProcessId<=0||marker.ProcessCreationFileTimeUtc<=0
            ||!Sha(marker.BridgeSha256)||!Sha(marker.ResourcesSha256)||!Sha(marker.OwnedSourceSha256)||!Sha(registration.ManifestSha256)||!Sha(inventory.ManifestSha256))return Refuse("Incomplete/unknown owner marker.");
        if(registration.Creation!=marker||registration.ManifestSha256!=inventory.ManifestSha256)return Refuse("Marker and trusted creation receipt differ.");
        if(process.Proof!=NativeOwnerProcessProof.RetainedCreationHandle||process.State!=NativeOwnerProcessState.Exited
            ||process.ProcessId!=marker.ProcessId||process.CreationFileTimeUtc!=marker.ProcessCreationFileTimeUtc||process.OwnerNonce!=marker.OwnerNonce)
            return Refuse("Owner death not established by exact retained creation identity; PID absence/reuse is insufficient.");
        if(!Absolute(marker.AllowedNativeProfileRoot)||!Absolute(marker.OwnedChildRoot)||!Absolute(inventory.Root))return Refuse("Explicit absolute owned roots required.");
        string parent,child,observed;
        try{parent=Path.GetFullPath(marker.AllowedNativeProfileRoot).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);child=Path.GetFullPath(marker.OwnedChildRoot).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);observed=Path.GetFullPath(inventory.Root).TrimEnd(Path.DirectorySeparatorChar,Path.AltDirectorySeparatorChar);}
        catch(Exception ex)when(ex is ArgumentException or NotSupportedException or PathTooLongException){return Refuse("Invalid owned path syntax.");}
        var comparer=OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
        if(!comparer.Equals(Path.GetDirectoryName(child),parent)||!comparer.Equals(child,observed)||(!Guid.TryParseExact(Path.GetFileName(child),"D",out var childId)||childId==Guid.Empty))return Refuse("Owned directory is not the exact registered direct random child.");
        if(inventory.RootOrAncestryReparsePoint||inventory.HasUnlistedEntries||!inventory.StableBeforeAfter)return Refuse("Unstable/incomplete or aliased owned inventory.");
        if(marker.OwnedSourceRelativePath!="source.3mf"||inventory.Entries is null||inventory.Entries.Count==0||inventory.Entries.Count>MaximumEntries)return Refuse("Unknown source layout or entry budget.");
        var names=new HashSet<string>(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);
        var entries=new List<NativeOwnedDirectoryEntry>(inventory.Entries.Count);long total=0;
        int count=inventory.Entries.Count;
        for(int index=0;index<count;index++)
        {
            var e=inventory.Entries[index];
            if(e is null||!Relative(e.RelativePath)||e.ReparsePoint||e.ByteLength<0||e.Directory&&e.ByteLength!=0)return Refuse("Invalid/alias owned entry.");
            var relative=NormalizeRelative(e.RelativePath);
            if(!names.Add(relative))return Refuse("Duplicate/case-alias owned entry.");
            if(!e.Directory){if(e.ByteLength>MaximumTotalBytes-total)return Refuse("Owned byte budget exceeded.");total+=e.ByteLength;}
            entries.Add(e with{RelativePath=relative});
        }
        if(inventory.Entries.Count!=count)return Refuse("Owned inventory changed during planning.");
        var source=entries.SingleOrDefault(e=>e.RelativePath=="source.3mf");
        var manifest=entries.SingleOrDefault(e=>e.RelativePath==MarkerName);
        if(source is null||source.Directory||source.Sha256!=marker.OwnedSourceSha256||manifest is null||manifest.Directory||manifest.Sha256!=registration.ManifestSha256)
            return Refuse("Exact owned source and marker bytes not bound to creation receipt.");
        var directoryNames=entries.Where(e=>e.Directory).Select(e=>e.RelativePath).ToHashSet(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);
        foreach(var e in entries)
        {
            int slash=e.RelativePath.LastIndexOf('/');
            if(slash>=0&&!directoryNames.Contains(e.RelativePath[..slash]))return Refuse("Unlisted parent directory.");
        }
        static int Depth(NativeOwnedDirectoryEntry e)=>e.RelativePath.Count(c=>c=='/');
        var files=entries.Where(e=>!e.Directory&&e.RelativePath!=MarkerName).OrderByDescending(Depth).ThenBy(e=>e.RelativePath,StringComparer.Ordinal).ToArray();
        var dirs=entries.Where(e=>e.Directory).OrderByDescending(Depth).ThenBy(e=>e.RelativePath,StringComparer.Ordinal).ToArray();
        return new(ErrorCode.Success,new(marker.WorkerGeneration,marker.OwnerNonce,child,registration.ManifestSha256,
            Array.AsReadOnly(files),Array.AsReadOnly(dirs),manifest,total),"Eligible bounded plan only; reacquire identity/closed inventory before any future mutation.");
    }
}
