using Vela.Contracts;
namespace Vela.Application.FullSave;

internal static class FullSaveValidation
{
    internal static KernelResult ValidateRequest(FullSaveRequest? request)
    {
        var b=request?.Binding;
        if(request is null||b is null||b.SessionId==Guid.Empty||b.WorkerGeneration==Guid.Empty||b.RequestId==Guid.Empty||b.AuthorityId==Guid.Empty
            ||b.NativeRevision==0||b.SceneRevision<0||b.ContentKey==Guid.Empty||b.LocationGeneration<0
            ||!ProjectWorkerProtocol.ValidDigest(b.SourceSha256)||!ProjectWorkerProtocol.ValidDigest(b.BridgeSha256)||!ProjectWorkerProtocol.ValidDigest(b.ResourcesSha256)
            ||!Absolute(request.TargetPath)||!Absolute(request.SourceOwnedInputPath)||request.CurrentLocation is { } location&&!Absolute(location)
            ||!Path.GetExtension(request.TargetPath).Equals(".3mf",StringComparison.OrdinalIgnoreCase)||!Enum.IsDefined(request.OverwritePolicy)
            ||request.InputEntries is null||request.InputEntries.Count>10000||request.ProtectedOwnedPaths?.Count>10000)
            return new(ErrorCode.InvalidArgument,"Invalid full-save request binding/path/inventory.");
        if(b.SaveSchemaVersion!=1||b.ComparisonSchemaVersion!=1||b.UnknownEntryPolicyVersion!=1)return new(ErrorCode.ProtocolMismatch,"Unknown full-save schema/policy version.");
        var paths=new[]{request.SourceOwnedInputPath}.Concat(request.ProtectedOwnedPaths??[]).ToArray();
        if(paths.Any(path=>!Absolute(path)||Path.GetFullPath(path).Equals(Path.GetFullPath(request.TargetPath),StringComparison.OrdinalIgnoreCase)))
            return new(ErrorCode.InvalidArgument,"Save target overlaps a protected owned input/asset.");
        if(request.AcceptedTargetStamp is { } stamp&&(stamp.Length<0||stamp.Exists&&!ProjectWorkerProtocol.ValidDigest(stamp.Sha256)
            ||!stamp.Exists&&(stamp.Length!=0||stamp.Sha256 is not null)))return new(ErrorCode.InvalidArgument,"Invalid accepted target stamp.");
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach(var entry in request.InputEntries)
            if(entry is null||string.IsNullOrWhiteSpace(entry.Path)||!names.Add(entry.Path)||entry.Length<0||!ProjectWorkerProtocol.ValidDigest(entry.Sha256))
                return new(ErrorCode.InvalidArgument,"Invalid/duplicate owned input inventory.");
        return new(ErrorCode.Success);
    }
    internal static KernelResult ValidateSourceInventory(IReadOnlyList<ArchiveEntryManifest> declared,IReadOnlyList<ArchiveEntryManifest> actual)
    {
        if(declared.Count!=actual.Count)return new(ErrorCode.ProtocolMismatch,"Declared source inventory omits or adds an actual ZIP entry.");
        var expected=declared.ToDictionary(x=>x.Path,StringComparer.Ordinal);
        foreach(var entry in actual)
            if(!expected.TryGetValue(entry.Path,out var claimed)||claimed.Length!=entry.Length||claimed.CompressedLength!=entry.CompressedLength
                ||claimed.Crc32!=entry.Crc32||claimed.IsDirectory!=entry.IsDirectory
                ||!string.Equals(claimed.Sha256,entry.Sha256,StringComparison.OrdinalIgnoreCase))
                return new(ErrorCode.ProtocolMismatch,"Declared source inventory does not match actual guarded ZIP bytes.");
        return new(ErrorCode.Success);
    }
    internal static KernelResult ValidateReceipt(FullSaveRequest request,FullSaveNativePrepared prepared,string digest,
        IReadOnlyList<ArchiveEntryManifest> output,FullSaveComparisonReceipt? receipt)
    {
        if(receipt is null||receipt.Binding!=request.Binding||receipt.DraftId!=prepared.DraftId||!ProjectWorkerProtocol.ValidDigest(receipt.StageSha256)
            ||!string.Equals(receipt.StageSha256,digest,StringComparison.OrdinalIgnoreCase)||receipt.ReopenedProofId==Guid.Empty
            ||receipt.ReopenedProofId==request.Binding.AuthorityId||receipt.ReopenedNativeRevision==0||receipt.VerifiedDomains is null||receipt.Entries is null)
            return new(ErrorCode.ProtocolMismatch,"Reopen/comparison receipt is not bound to this exact staging/native transaction.");
        if(!receipt.FullProject||!receipt.Reopened||!receipt.SemanticsEquivalent)return new(ErrorCode.Unsupported,"Native full-project reopen/comparison did not establish complete semantic equivalence.");
        var domains=receipt.VerifiedDomains.ToHashSet();
        if(domains.Count!=receipt.VerifiedDomains.Count||domains.Any(x=>!Enum.IsDefined(x)))return new(ErrorCode.ProtocolMismatch,"Duplicate or unknown comparison domain.");
        if(!Enum.GetValues<FullSaveComparisonDomain>().All(domains.Contains))return new(ErrorCode.Unsupported,"Native comparison coverage is incomplete.");
        var originals=request.InputEntries.Where(x=>!x.IsDirectory).ToDictionary(x=>x.Path,StringComparer.Ordinal);
        var outputs=output.Where(x=>!x.IsDirectory).ToDictionary(x=>x.Path,StringComparer.Ordinal);
        var accounted=new HashSet<string>(StringComparer.Ordinal);
        foreach(var entry in receipt.Entries)
        {
            if(entry is null||string.IsNullOrWhiteSpace(entry.InputPath)||string.IsNullOrWhiteSpace(entry.OutputPath)
                ||!ProjectWorkerProtocol.ValidDigest(entry.InputSha256)||!ProjectWorkerProtocol.ValidDigest(entry.OutputSha256)
                ||!originals.TryGetValue(entry.InputPath,out var original)||!accounted.Add(entry.InputPath)
                ||!outputs.TryGetValue(entry.OutputPath,out var generated)||!Enum.IsDefined(entry.Disposition)||!Enum.IsDefined(entry.Proof)
                ||!string.Equals(entry.InputSha256,original.Sha256,StringComparison.OrdinalIgnoreCase)
                ||!string.Equals(entry.OutputSha256,generated.Sha256,StringComparison.OrdinalIgnoreCase))
                return new(ErrorCode.ProtocolMismatch,"Native input/output entry decision has a mismatched identity or digest.");
            if(entry.Disposition==FullSaveEntryDisposition.Preserved)
            {
                if(entry.Proof!=FullSaveEntryProof.OpaqueNoReferences||!string.Equals(original.Sha256,generated.Sha256,StringComparison.OrdinalIgnoreCase)
                    ||original.Length!=generated.Length||original.Path!=generated.Path||IsStructuralXml(original.Path))return new(ErrorCode.Unsupported,"Structural/relationship entries cannot be blindly pasted as opaque bytes.");
            }
            else if(entry.Disposition==FullSaveEntryDisposition.Rewritten&&entry.Proof!=FullSaveEntryProof.VerifiedReferenceRewrite)
                return new(ErrorCode.Unsupported,"Unknown entry rewrite has no verified reference mapping.");
            else if(entry.Disposition==FullSaveEntryDisposition.Generated&&entry.Proof!=FullSaveEntryProof.KnownGeneratedStructure)
                return new(ErrorCode.Unsupported,"Generated entry was not established as a known writer structure.");
        }
        return accounted.Count==originals.Count?new(ErrorCode.Success):new(ErrorCode.Unsupported,"Original input inventory was not completely accounted for.");
    }
    private static bool IsStructuralXml(string path)=>path.EndsWith(".xml",StringComparison.OrdinalIgnoreCase)||path.EndsWith(".rels",StringComparison.OrdinalIgnoreCase)
        ||path.EndsWith(".model",StringComparison.OrdinalIgnoreCase)||path.Equals("[Content_Types].xml",StringComparison.OrdinalIgnoreCase);
    internal static bool Absolute(string? path)
    {
        if(!ProjectWorkerProtocol.ValidPath(path)||!Path.IsPathFullyQualified(path!))return false;
        if(!OperatingSystem.IsWindows())return true;
        // Inspect caller spelling before GetFullPath can normalize dot/traversal
        // components. This is lexical admission only; it opens no namespace.
        if(!OrdinaryWindowsFilePath(path!))return false;
        string normalized;
        try{normalized=Path.GetFullPath(path!);}catch(ArgumentException){return false;}
        int driveColon=-1;
        if(normalized.StartsWith(@"\\?\",StringComparison.Ordinal))
        {
            if(normalized.StartsWith(@"\\?\UNC\",StringComparison.OrdinalIgnoreCase)){ }
            else if(normalized.Length>=7&&char.IsAsciiLetter(normalized[4])&&normalized[5]==':'&&normalized[6]=='\\')driveColon=5;
            else return false;
        }
        else if(normalized.StartsWith(@"\\.\",StringComparison.Ordinal))return false;
        else if(normalized.Length>=3&&char.IsAsciiLetter(normalized[0])&&normalized[1]==':'&&normalized[2]=='\\')driveColon=1;
        else if(!normalized.StartsWith(@"\\",StringComparison.Ordinal))return false;
        for(int i=0;i<normalized.Length;i++)if(normalized[i]==':'&&i!=driveColon)return false;
        return true;
    }
    private static bool OrdinaryWindowsFilePath(string path)
    {
        if(path.Any(c=>c<' '||c is >= '\u007f' and <= '\u009f'))return false;
        bool extended=path.StartsWith(@"\\?\",StringComparison.Ordinal);
        if(extended&&path.Contains('/'))return false;
        string text=extended?path:path.Replace('/','\\');
        int start;
        bool unc;
        if(extended)
        {
            if(text.StartsWith(@"\\?\UNC\",StringComparison.OrdinalIgnoreCase)){start=8;unc=true;}
            else if(text.Length>=7&&char.IsAsciiLetter(text[4])&&text[5]==':'&&text[6]=='\\'){start=7;unc=false;}
            else return false;
        }
        else if(text.Length>=3&&char.IsAsciiLetter(text[0])&&text[1]==':'&&text[2]=='\\'){start=3;unc=false;}
        else if(text.StartsWith(@"\\",StringComparison.Ordinal)){start=2;unc=true;}
        else return false;
        var components=text[start..].Split('\\');
        if(components.Length<(unc?3:1))return false;
        for(int i=0;i<components.Length;i++)
        {
            bool rootComponent=unc&&i<2;
            if(!OrdinaryWindowsComponent(components[i],rejectDevice:!rootComponent))return false;
            if(unc&&i==1&&(components[i].Equals("PIPE",StringComparison.OrdinalIgnoreCase)
                ||components[i].Equals("MAILSLOT",StringComparison.OrdinalIgnoreCase)
                ||components[i].Equals("IPC$",StringComparison.OrdinalIgnoreCase)))return false;
        }
        return true;
    }
    private static bool OrdinaryWindowsComponent(string component,bool rejectDevice)
    {
        if(component.Length==0||component is "." or ".."||component[^1] is '.' or ' '
            ||component.IndexOfAny([':', '<', '>', '"', '|', '?', '*'])>=0)return false;
        if(!rejectDevice)return true;
        int dot=component.IndexOf('.');
        string name=(dot<0?component:component[..dot]).TrimEnd(' ').ToUpperInvariant();
        if(name is "CON" or "PRN" or "AUX" or "NUL" or "CLOCK$" or "CONIN$" or "CONOUT$")return false;
        if(name.Length==4&&(name.StartsWith("COM",StringComparison.Ordinal)||name.StartsWith("LPT",StringComparison.Ordinal))
            &&(name[3] is >= '1' and <= '9'||name[3] is '¹' or '²' or '³'))return false;
        return true;
    }
    /// <summary>The path with every symbolic link / junction component replaced by what it points to, for alias-aware
    /// "is this one of our protected files" comparisons. Other reparse points (cloud placeholders of OneDrive and the like)
    /// are not aliases and stay as they are. Falls back to the plain full path when a link cannot be read.</summary>
    internal static string ResolveLinkAliases(string path)
    {
        string full=Path.GetFullPath(path);
        try
        {
            for(int hop=0;hop<40;hop++)
            {
                var chain=new List<string>();
                for(string? part=full;part is not null;part=Path.GetDirectoryName(part))chain.Add(part);
                chain.Reverse();
                string? next=null;
                foreach(var part in chain)
                {
                    FileSystemInfo? info=Directory.Exists(part)?new DirectoryInfo(part):File.Exists(part)?new FileInfo(part):null;
                    if(info is null)break;
                    if(info.LinkTarget is not { } link)continue;
                    string resolved=Path.GetFullPath(link,Path.GetDirectoryName(part)??part);
                    string rest=Path.GetRelativePath(part,full);
                    next=rest=="."?resolved:Path.GetFullPath(Path.Combine(resolved,rest));
                    break;
                }
                if(next is null)return full;
                full=next;
            }
        }
        catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException){}
        return full;
    }

    /// <summary>Refuses a file that is itself a reparse point (used for files the app creates next to a user target).
    /// The folders above it are the user's choice and are not checked, like the original slicer.</summary>
    internal static void RejectReparseLeaf(string path)
    {
        string full=Path.GetFullPath(path);
        if((File.Exists(full)||Directory.Exists(full))&&(File.GetAttributes(full)&FileAttributes.ReparsePoint)!=0)
            throw new ProjectInputException(ErrorCode.Unsupported,"Reparse/alias path publication requires a verified identity contract.");
    }

    /// <summary>For app-owned paths only (session and temporary folders). User-chosen save/export targets are not
    /// checked: the original slicer has no such check, and links in a user's folders are legitimate.</summary>
    internal static void RejectReparsePath(string path)
    {
        for(string? part=Path.GetFullPath(path);part is not null;part=Path.GetDirectoryName(part))
            if(!Vela.Contracts.PosixSystemLinks.IsSystemLink(part)&&(File.Exists(part)||Directory.Exists(part))&&(File.GetAttributes(part)&FileAttributes.ReparsePoint)!=0)
                throw new ProjectInputException(ErrorCode.Unsupported,"Reparse/alias path publication requires a verified identity contract.");
    }
}
