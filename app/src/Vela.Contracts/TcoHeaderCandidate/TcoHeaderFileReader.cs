using System.Security.Cryptography;

namespace Vela.Contracts.TcoHeaderCandidate;

public static class TcoHeaderFileReader
{
    public const long MaximumFileBytes = 1024L * 1024 * 1024;
    // The leading comment block carries the base64 thumbnails (a busy 300x300 PNG is ~60 KB+);
    // 64 KiB blocked a real nine-part plate (owner 12-19). 4 MiB covers large thumbnail sizes.
    public const int MaximumHeaderBlockBytes = 4 * 1024 * 1024, FixedHeaderLineBytes = 1536;
    private static ReadOnlySpan<byte> Prefix => "; TCO_HEADER "u8;
    private static ReadOnlySpan<byte> SwitchPrefix => "; u1tco_switches = "u8;

    // Hashes the entire observed file, rather than trusting a path/mtime cache or
    // a header's self-report. The observation does not retain/authorize the file.
    public static async Task<KernelResult<TcoHeaderFileObservation>> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        if(string.IsNullOrWhiteSpace(path))return new(ErrorCode.InvalidArgument,null,"File path required.");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var full=Path.GetFullPath(path);
            await using var file=new FileStream(full,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.Asynchronous|FileOptions.SequentialScan);
            long expected=file.Length;
            if(expected>MaximumFileBytes)return new(ErrorCode.Unsupported,null,"File SHA/read byte budget.");
            var beforeWrite=File.GetLastWriteTimeUtc(full);
            byte[] prefix=new byte[MaximumHeaderBlockBytes],buffer=new byte[65536];int kept=0;long total=0;
            using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for(;;)
            {
                int n=await file.ReadAsync(buffer,cancellationToken).ConfigureAwait(false);if(n==0)break;
                total=checked(total+n);if(total>MaximumFileBytes)return new(ErrorCode.Unsupported,null,"File SHA/read byte budget.");
                hash.AppendData(buffer,0,n);int copy=Math.Min(n,prefix.Length-kept);buffer.AsSpan(0,copy).CopyTo(prefix.AsSpan(kept));kept+=copy;
            }
            cancellationToken.ThrowIfCancellationRequested();
            if(total!=expected || file.Length!=expected || File.GetLastWriteTimeUtc(full)!=beforeWrite)return new(ErrorCode.Busy,null,"File changed during header observation.");
            var sha=Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            return Inspect(prefix.AsSpan(0,kept),total,full,sha);
        }
        catch(OperationCanceledException){return new(ErrorCode.Cancelled,null,"Header observation cancelled.");}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {return new(ErrorCode.IoError,null,ex.Message);}
        catch(Exception ex) when(ex is ArgumentException or NotSupportedException or OverflowException)
        {return new(ErrorCode.InvalidArgument,null,ex.Message);}
    }

    private static KernelResult<TcoHeaderFileObservation> Inspect(ReadOnlySpan<byte> data,long fileLength,string path,string sha)
    {
        byte[]? json=null;long? offset=null;int? headerLine=null;int cursor=0,lineNumber=0,count=0;bool previousSwitch=false,closed=false;
        ErrorCode code=ErrorCode.Success;string? error=null;
        while(cursor<data.Length)
        {
            int relative=data[cursor..].IndexOf((byte)'\n');bool complete=relative>=0;
            if(!complete && data.Length<fileLength)break;
            int size=complete?relative:data.Length-cursor;var line=data.Slice(cursor,size);int lineOffset=cursor;
            if(line.Length>0 && line[^1]=='\r')line=line[..^1];
            if(lineNumber==0 && line.StartsWith(new byte[]{0xef,0xbb,0xbf})){line=line[3..];lineOffset+=3;}
            ++lineNumber;
            bool blank=true;foreach(byte b in line)if(b is not ((byte)' ' or (byte)'\t')){blank=false;break;}
            if(!blank && !line.StartsWith(";"u8)){closed=true;break;}
            if(line.StartsWith(Prefix))
            {
                ++count;offset=lineOffset;headerLine=lineNumber;
                if(!previousSwitch){code=ErrorCode.ProtocolMismatch;error="TCO_HEADER must immediately follow switches line.";}
                if(line.Length!=FixedHeaderLineBytes){code=ErrorCode.Unsupported;error="Unsupported fixed header line width.";}
                bool ascii=true;foreach(byte b in line)if(b>127){ascii=false;break;}
                if(!ascii){code=ErrorCode.Unsupported;error="Non-ASCII fixed-line character/byte width is not proven by this candidate.";}
                var body=line[Prefix.Length..];while(body.Length>0 && body[^1]==' ')body=body[..^1];json=body.ToArray();
            }
            previousSwitch=line.StartsWith(SwitchPrefix);
            cursor+=size+(complete?1:0);
        }
        if(cursor>=data.Length && data.Length==fileLength)closed=true;
        if(!closed)return Result(ErrorCode.Unsupported,TcoHeaderAssessment.Invalid,null,"Header block exceeds bounded scan; absence/uniqueness is unproven.");
        if(count==0)return Result(ErrorCode.Unsupported,TcoHeaderAssessment.Missing,null,"No TCO_HEADER in the leading comment block.");
        if(count!=1)return Result(ErrorCode.ProtocolMismatch,TcoHeaderAssessment.Invalid,null,"Duplicate TCO_HEADER lines.");
        if(code!=ErrorCode.Success)return Result(code,TcoHeaderAssessment.Invalid,null,error);
        var decoded=TcoHeaderDecoder.Decode(json!);
        if(!decoded.IsSuccess)return Result(decoded.ErrorCode,decoded.ErrorCode==ErrorCode.Unsupported?TcoHeaderAssessment.UnsupportedVersion:TcoHeaderAssessment.Invalid,null,decoded.Message);
        var owned=decoded.Value!;
        return Result(owned.Assessment==TcoHeaderAssessment.UnsupportedVersion?ErrorCode.Unsupported:ErrorCode.Success,owned.Assessment,owned,null);

        KernelResult<TcoHeaderFileObservation> Result(ErrorCode resultCode,TcoHeaderAssessment assessment,TcoOwnedHeader? header,string? diagnostic)
            =>new(resultCode,new(path,sha,fileLength,assessment,header,offset,headerLine,diagnostic),diagnostic);
    }
}
