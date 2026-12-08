using System.Security.Cryptography;
using Vela.Contracts;
namespace Vela.Application.TcoTimeIndexCandidate;

/// <summary>Caller pipeline witness only: never grants native authority or accepted publication.</summary>
public sealed record TimeIndexCandidateBinding(Guid SessionId,Guid RequestId,long SceneRevision,ulong ResultGeneration,string FinalFileSha256);
public sealed record TimeIndexCandidateRange(int FirstRowIndex,int EndExclusiveRowIndex,int? PrecedingRowIndex,long StartOffset,long EndOffset)
{public bool AcceptedPublication=>false;}
/// <summary>Read-only final-file index candidate. Gate must be supplied by the existing controller.</summary>
public sealed class FinalGcodeTimeIndexCandidate:IDisposable
{
 readonly object sync=new();readonly FileStream file;readonly TcoSdk24TimeRow[] rows;readonly long expectedLength;readonly string expectedSha;
 readonly TimeIndexCandidateBinding binding;readonly Func<TimeIndexCandidateBinding,KernelResult> controllerGate;bool disposed;
 FinalGcodeTimeIndexCandidate(FileStream file,TcoSdk24TimeRow[] rows,long length,string sha,TimeIndexCandidateBinding binding,Func<TimeIndexCandidateBinding,KernelResult> gate)
 {this.file=file;this.rows=rows;expectedLength=length;expectedSha=sha;this.binding=binding;controllerGate=gate;}
 public bool AcceptedPublication=>false;
 public static KernelResult<FinalGcodeTimeIndexCandidate> Create(string finalPath,string sha,long length,IEnumerable<TcoSdk24TimeRow> ownedRows,TimeIndexCandidateBinding binding,Func<TimeIndexCandidateBinding,KernelResult> controllerGate)
 {
  if(string.IsNullOrWhiteSpace(finalPath)||!Path.IsPathFullyQualified(finalPath)||length<0||sha is null||sha.Length!=64||sha.Any(c=>!(c is >= '0' and <= '9' or >= 'a' and <= 'f'))||binding is null||controllerGate is null||ownedRows is null||binding.FinalFileSha256!=sha)return new(ErrorCode.InvalidArgument,null,"Explicit final-file SHA/length, owned rows and caller controller gate required.");
  FileStream? file=null;
  try
  {
   var gate=controllerGate(binding);if(!gate.IsSuccess)return new(gate.ErrorCode,null,gate.Message);
   var rows=ownedRows.Take(32769).ToArray();if(rows.Length==0||rows.Length>32768)return new(ErrorCode.Unsupported,null,"Owned time row budget.");
   double previousTime=0;long previousOffset=0;int previousLayer=0,previousToolchange=0;
   foreach(var row in rows){if(!double.IsFinite(row.ModelTimeSeconds)||row.ModelTimeSeconds<previousTime||row.ByteOffset<previousOffset||row.ByteOffset<0||row.ByteOffset>length||row.Layer<previousLayer||row.ToolchangeIndex<previousToolchange)return new(ErrorCode.InvalidArgument,null,"Invalid nonnegative/monotone bounded time row.");previousTime=row.ModelTimeSeconds;previousOffset=row.ByteOffset;previousLayer=row.Layer;previousToolchange=row.ToolchangeIndex;}
   for(string? path=Path.GetFullPath(finalPath);path is not null;path=Path.GetDirectoryName(path))if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0)return new(ErrorCode.Unsupported,null,"Candidate requires ordinary final path ancestry.");
   file=new FileStream(finalPath,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.SequentialScan);var index=new FinalGcodeTimeIndexCandidate(file,rows,length,sha,binding,controllerGate);var verified=index.Verify();if(!verified.IsSuccess)return new(verified.ErrorCode,null,verified.Message);file=null;return new(ErrorCode.Success,index);
  }
  catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException){return new(ErrorCode.IoError,null,ex.Message);}
  finally{file?.Dispose();}
 }
 KernelResult Verify()
 {
  if(disposed)return new(ErrorCode.InvalidArgument,"Candidate disposed.");var gate=controllerGate(binding);if(!gate.IsSuccess)return gate;
  if(file.Length!=expectedLength)return new(ErrorCode.ProtocolMismatch,"Final-file length changed.");file.Position=0;string actual=Convert.ToHexStringLower(SHA256.HashData(file));if(file.Length!=expectedLength||actual!=expectedSha)return new(ErrorCode.ProtocolMismatch,"Final-file SHA changed or mismatched.");return controllerGate(binding);
 }
 int LowerBound(long offset){int lo=0,hi=rows.Length;while(lo<hi){int mid=lo+(hi-lo)/2;if(rows[mid].ByteOffset<offset)lo=mid+1;else hi=mid;}return lo;}
 public KernelResult<TimeIndexCandidateRange> Query(long startOffset,long byteCount)
 {lock(sync)return QueryCore(startOffset,byteCount);}
 KernelResult<TimeIndexCandidateRange> QueryCore(long startOffset,long byteCount)
 {
  long end;try{end=checked(startOffset+byteCount);}catch(OverflowException){return new(ErrorCode.InvalidArgument,null,"Range int64 overflow.");}
  if(startOffset<0||byteCount<0||end>expectedLength)return new(ErrorCode.InvalidArgument,null,"Range outside final-file byte length.");
  try{var valid=Verify();if(!valid.IsSuccess)return new(valid.ErrorCode,null,valid.Message);int first=LowerBound(startOffset),last=LowerBound(end);return new(ErrorCode.Success,new(first,last,first>0?first-1:null,startOffset,end));}
  catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or ObjectDisposedException){return new(ErrorCode.IoError,null,ex.Message);}
 }
 public void Dispose(){lock(sync){if(disposed)return;disposed=true;file.Dispose();}}
}