using System.Security.Cryptography;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application.GuideInstallCandidate;

public sealed record GuideCandidateIdentity(string SourceHead,string BridgeSha256,string ResourcesSha256);
public sealed record GuideCandidateFile(string RelativePath,string Sha256);
public sealed record GuideInstallStageReceipt(GuideCandidateIdentity Identity,string StageRoot,IReadOnlyList<string> Vendors,
    IReadOnlyList<GuideCandidateFile> Files,bool InventoryOnly,bool CoreConfigurationResolved);
public sealed record GuideInstallCandidateRequest(GuideCandidateIdentity Identity,IReadOnlyList<string> Vendors,string? ExpectedPreferencesSha256);
public sealed record GuideInstallCandidateResult(string State,string JournalPath,bool FinishWritten=false);
public interface IGuideInstallCandidateGateway
{
    Task<KernelResult<GuideInstallStageReceipt>> StageAsync(string ownedStageRoot,GuideInstallCandidateRequest request,CancellationToken ct);
}
public sealed class UnsupportedGuideInstallGateway:IGuideInstallCandidateGateway
{
    public Task<KernelResult<GuideInstallStageReceipt>> StageAsync(string ownedStageRoot,GuideInstallCandidateRequest request,CancellationToken ct)
        =>Task.FromResult(new KernelResult<GuideInstallStageReceipt>(ct.IsCancellationRequested?ErrorCode.Cancelled:ErrorCode.Unsupported,null,
            "A verified isolated native installation gateway has not been supplied."));
}
public interface IGuideCandidateFileSystem
{
    bool DirectoryExists(string path);
    string? FileSha256(string path);
    IReadOnlyList<string> RelativeFiles(string root);
    void MoveDirectory(string source,string destination);
    void WriteJournal(string path,string json);
}
public sealed class GuideCandidateLocalFileSystem:IGuideCandidateFileSystem
{
    public bool DirectoryExists(string path)=>Directory.Exists(path);
    public string? FileSha256(string path)=>File.Exists(path)?Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant():null;
    public IReadOnlyList<string> RelativeFiles(string root)
    {
        var result=new List<string>();var pending=new Stack<string>();pending.Push(root);
        while(pending.Count>0)
            foreach(var entry in Directory.EnumerateFileSystemEntries(pending.Pop()))
            {
                var attributes=File.GetAttributes(entry);
                if((attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("Reparse entry in candidate stage.");
                if((attributes&FileAttributes.Directory)!=0)pending.Push(entry);
                else {result.Add(Path.GetRelativePath(root,entry).Replace('\\','/'));if(result.Count>65536)throw new InvalidDataException("Candidate stage file limit exceeded.");}
            }
        return result;
    }
    public void MoveDirectory(string source,string destination)=>Directory.Move(source,destination);
    public void WriteJournal(string path,string json)
    {
        var pending=path+".new";File.WriteAllText(pending,json);File.Move(pending,path,true);
    }
}
/// <summary>Candidate-only workspace publication. Never mutates user preferences or completes first run.</summary>
public sealed class GuideInstallCandidateWorkspace
{
    private readonly SemaphoreSlim gate=new(1,1);
    private readonly IGuideCandidateFileSystem files;
    public string Root {get;}
    public string StageRoot=>Path.Combine(Root,"stage");
    public string PublishedRoot=>Path.Combine(Root,"published");
    public string PreferencesPath=>Path.Combine(Root,"preferences.json");
    public string JournalPath=>Path.Combine(Root,"candidate-journal.json");
    private GuideInstallCandidateWorkspace(string root,IGuideCandidateFileSystem files){Root=root;this.files=files;}
    public static KernelResult<GuideInstallCandidateWorkspace> Create(string ownedParent,IGuideCandidateFileSystem? files=null)
    {
        try
        {
            if(string.IsNullOrWhiteSpace(ownedParent)||!Path.IsPathFullyQualified(ownedParent))return new(ErrorCode.InvalidArgument,null);
            var parent=Path.GetFullPath(ownedParent);RejectReparse(parent,Path.GetPathRoot(parent)!);
            Directory.CreateDirectory(parent);var root=Path.Combine(parent,"guide-candidate-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);File.WriteAllText(Path.Combine(root,".owned-candidate"),"candidate-only; no native installation or finish authority");
            return new(ErrorCode.Success,new(root,files??new GuideCandidateLocalFileSystem()));
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){return new(ErrorCode.IoError,null,ex.Message);}
        catch(Exception ex) when(ex is ArgumentException or NotSupportedException){return new(ErrorCode.InvalidArgument,null,ex.Message);}
    }
    public KernelResult Finish()=>new(ErrorCode.Unsupported,"Candidate publication is not a verified native installation/first-run completion receipt.");
    public async Task<KernelResult<GuideInstallCandidateResult>> PrepareAndPublishAsync(GuideInstallCandidateRequest request,
        IGuideInstallCandidateGateway? gateway=null,CancellationToken ct=default)
    {
        bool entered=false,published=false,backedUp=false;var backup=Path.Combine(Root,"previous");
        try
        {
            if(ct.IsCancellationRequested)return new(ErrorCode.Cancelled,null);
            if(request is null||request.Identity is null||!ValidIdentity(request.Identity)||request.Vendors is null||request.Vendors.Count is <1 or >256
                ||request.Vendors.Any(v=>!ValidVendor(v))||request.Vendors.Distinct(StringComparer.Ordinal).Count()!=request.Vendors.Count
                ||request.ExpectedPreferencesSha256 is not null&&!ValidSha(request.ExpectedPreferencesSha256))return new(ErrorCode.InvalidArgument,null);
            // Freeze mutable caller lists before the asynchronous native boundary.
            request=request with{Vendors=Array.AsReadOnly(request.Vendors.ToArray())};
            await gate.WaitAsync(ct);entered=true;ct.ThrowIfCancellationRequested();
            CheckOwnedRoot();
            if(files.DirectoryExists(backup))return new(ErrorCode.Busy,null,"Unrecovered candidate publication requires explicit recovery.");
            if(files.FileSha256(PreferencesPath)!=request.ExpectedPreferencesSha256)return new(ErrorCode.Busy,null,"Candidate preferences changed before preparation.");
            Journal("Preparing",null);
            var staged=await (gateway??new UnsupportedGuideInstallGateway()).StageAsync(StageRoot,request,ct);
            if(!staged.IsSuccess){try{Journal("StageFailed",staged.ErrorCode.ToString());}catch{/* Preserve gateway first error. */}return new(staged.ErrorCode,null,staged.Message);}
            ct.ThrowIfCancellationRequested();
            CheckOwnedRoot();
            var frozenReceipt=staged.Value is {} receipt&&receipt.Vendors is not null&&receipt.Files is not null
                ? receipt with{Vendors=Array.AsReadOnly(receipt.Vendors.ToArray()),Files=Array.AsReadOnly(receipt.Files.ToArray())}:staged.Value;
            var valid=ValidateReceipt(frozenReceipt,request);if(!valid.IsSuccess){try{Journal("ReceiptRejected",valid.ErrorCode.ToString());}catch{/* Preserve validation first error. */}return new(valid.ErrorCode,null,valid.Message);}
            if(files.FileSha256(PreferencesPath)!=request.ExpectedPreferencesSha256)return new(ErrorCode.Busy,null,"Candidate preferences changed before publication.");
            ct.ThrowIfCancellationRequested();Journal("Publishing",null);
            if(files.DirectoryExists(PublishedRoot)){files.MoveDirectory(PublishedRoot,backup);backedUp=true;}
            files.MoveDirectory(StageRoot,PublishedRoot);published=true;
            ct.ThrowIfCancellationRequested();
            if(files.FileSha256(PreferencesPath)!=request.ExpectedPreferencesSha256)
                return FailAndRollback(ErrorCode.Busy,"Candidate preferences changed during publication.",published,backedUp,backup);
            // A published candidate remains pending: no preferences write or completion callback exists here.
            Journal("PublishedPendingFinish",null);
            return new(ErrorCode.Success,new("PublishedPendingFinish",JournalPath));
        }
        catch(OperationCanceledException){return entered?FailAndRollback(ErrorCode.Cancelled,null,published,backedUp,backup):new(ErrorCode.Cancelled,null);}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
        {return FailAndRollback(ErrorCode.IoError,ex.Message,published,backedUp,backup);}
        catch(Exception ex) when(ex is ArgumentException or InvalidDataException or NotSupportedException)
        {return FailAndRollback(ErrorCode.ConfigurationInvalid,ex.Message,published,backedUp,backup);}
        catch(Exception ex){return FailAndRollback(ErrorCode.InternalError,ex.Message,published,backedUp,backup);}
        finally{if(entered)gate.Release();}
    }
    private KernelResult ValidateReceipt(GuideInstallStageReceipt? receipt,GuideInstallCandidateRequest request)
    {
        if(receipt is null||receipt.Identity!=request.Identity||receipt.InventoryOnly||!receipt.CoreConfigurationResolved
            ||receipt.StageRoot is null||!Path.IsPathFullyQualified(receipt.StageRoot)||!SamePath(Path.GetFullPath(receipt.StageRoot),StageRoot)
            ||receipt.Vendors is null||!receipt.Vendors.Order(StringComparer.Ordinal).SequenceEqual(request.Vendors.Order(StringComparer.Ordinal),StringComparer.Ordinal)
            ||receipt.Files is null||receipt.Files.Count is <1 or >65536)return new(ErrorCode.ConfigurationInvalid,"Invalid candidate stage receipt identity/scope/selection.");
        if(!files.DirectoryExists(StageRoot))return new(ErrorCode.ConfigurationInvalid,"Candidate stage is missing.");
        var seen=new HashSet<string>(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);
        foreach(var file in receipt.Files)
        {
            if(file is null||string.IsNullOrWhiteSpace(file.RelativePath)||file.RelativePath.Contains('\\')||Path.IsPathRooted(file.RelativePath)
                ||file.RelativePath.Split('/').Any(s=>s is "" or "." or ".."||s.Contains(':'))||!ValidSha(file.Sha256)||!seen.Add(file.RelativePath))
                return new(ErrorCode.ConfigurationInvalid,"Invalid/duplicate candidate file declaration.");
            var path=Path.GetFullPath(Path.Combine(StageRoot,file.RelativePath));if(!Within(path,StageRoot))return new(ErrorCode.ConfigurationInvalid,"Candidate file escapes stage.");
            RejectReparse(path,Root);if(files.FileSha256(path)!=file.Sha256)return new(ErrorCode.ConfigurationInvalid,"Candidate file is missing or SHA mismatched: "+file.RelativePath);
        }
        if(!seen.SetEquals(files.RelativeFiles(StageRoot)))return new(ErrorCode.ConfigurationInvalid,"Undeclared candidate stage files.");
        return new(ErrorCode.Success);
    }
    private KernelResult<GuideInstallCandidateResult> FailAndRollback(ErrorCode firstCode,string? firstMessage,bool published,bool backedUp,string backup)
    {
        string? recoveryFailure=null;
        try
        {
            CheckOwnedRoot();
            if(published)files.MoveDirectory(PublishedRoot,StageRoot);
            if(backedUp)files.MoveDirectory(backup,PublishedRoot);
            Journal("RolledBack",firstCode.ToString());
        }
        catch(Exception ex){recoveryFailure=ex.Message;try{Journal("RecoveryRequired",firstCode.ToString());}catch{/* Preserve the first error. */}}
        return new(firstCode,null,firstMessage+(recoveryFailure is null?"":"; recovery required: "+recoveryFailure));
    }
    private void CheckOwnedRoot(){if(!File.Exists(Path.Combine(Root,".owned-candidate")))throw new InvalidDataException("Owned candidate marker missing.");RejectReparse(Root,Path.GetPathRoot(Root)!);RejectReparse(StageRoot,Root);RejectReparse(PublishedRoot,Root);}
    private void Journal(string state,string? firstError)=>files.WriteJournal(JournalPath,JsonSerializer.Serialize(new{schema="orca.guide.candidate.journal.v1",state,firstError,finishWritten=false,nativeInstallationVerified=false}));
    private static bool ValidVendor(string v)=>!string.IsNullOrWhiteSpace(v)&&v.Length<=1024&&!v.Contains('\0')&&!v.Contains('/')&&!v.Contains('\\')&&v is not "." and not "..";
    private static bool ValidIdentity(GuideCandidateIdentity i)=>i.SourceHead is {Length:40}&&i.SourceHead.All(Uri.IsHexDigit)&&ValidSha(i.BridgeSha256)&&ValidSha(i.ResourcesSha256);
    private static bool ValidSha(string? s)=>s is {Length:64}&&s.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool SamePath(string a,string b)=>string.Equals(a,b,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal);
    private static bool Within(string path,string root)=>path.StartsWith(root+Path.DirectorySeparatorChar,OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal);
    private static void RejectReparse(string path,string boundary)
    {
        for(var current=path;current is not null;current=Path.GetDirectoryName(current))
        {
            if((File.Exists(current)||Directory.Exists(current))&&(File.GetAttributes(current)&FileAttributes.ReparsePoint)!=0)
                throw new InvalidDataException("Reparse paths are not supported in the candidate workspace.");
            if(SamePath(current,boundary))break;
        }
    }
}

