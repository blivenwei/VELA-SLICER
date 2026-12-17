using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

internal sealed record ArchiveInspection(ProjectInputMetadata Metadata,IReadOnlyList<ArchiveEntryManifest> Entries);

internal static class SafeProjectArchive
{
    private static readonly UTF8Encoding StrictUtf8=new(false,true);
    private static readonly uint[] CrcTable=BuildCrcTable();
    internal static bool HasZipSignature(string path)
    {
        using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
        Span<byte> bytes=stackalloc byte[4];
        return file.Read(bytes)==4 && BinaryPrimitives.ReadUInt32LittleEndian(bytes) is 0x04034b50 or 0x06054b50 or 0x06064b50;
    }

    internal static async Task<ArchiveInspection> InspectAsync(string path,ProjectInputLimits limits,CancellationToken ct)
    {
        await using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.Asynchronous|FileOptions.RandomAccess);
        var expected=PreflightDirectory(file,limits,ct);
        file.Position=0;
        using var zip=new ZipArchive(file,ZipArchiveMode.Read,leaveOpen:true,entryNameEncoding:StrictUtf8);
        if(zip.Entries.Count!=expected) throw new InvalidDataException("ZIP entry count differs from its central directory.");
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parts=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long declaredTotal=0;
        foreach(var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            var normalized=ValidateName(entry.FullName);
            if(!names.Add(normalized)) throw new ProjectInputException(ErrorCode.InvalidArgument,"ZIP contains duplicate or ambiguous portable entry paths.");
            if(entry.IsEncrypted) throw new ProjectInputException(ErrorCode.Unsupported,"Encrypted ZIP entries are not supported.");
            var mode=((uint)entry.ExternalAttributes>>16)&0xf000;
            if(mode==0xa000 || ((uint)entry.ExternalAttributes&0x400)!=0)
                throw new ProjectInputException(ErrorCode.InvalidArgument,"ZIP links and reparse entries are not accepted.");
            if(entry.Length<0 || entry.CompressedLength<0) throw new InvalidDataException("Negative ZIP size.");
            if(entry.Length>limits.MaximumEntryBytes) throw new ProjectInputException(ErrorCode.Unsupported,"ZIP entry exceeds expanded byte budget.");
            if(entry.FullName=="Metadata/project_settings.config" && entry.Length>limits.MaximumSettingsBytes)
                throw new ProjectInputException(ErrorCode.Unsupported,"Project settings exceed the control metadata budget.");
            declaredTotal=checked(declaredTotal+entry.Length);
            if(declaredTotal>limits.MaximumExpandedBytes) throw new ProjectInputException(ErrorCode.Unsupported,"ZIP total expanded bytes exceed budget.");
            if(entry.Length>=limits.RatioCheckMinimumBytes &&
                (entry.CompressedLength==0 || (double)entry.Length/entry.CompressedLength>limits.MaximumCompressionRatio))
                throw new ProjectInputException(ErrorCode.Unsupported,"ZIP entry compression ratio exceeds budget.");
            var directory=entry.FullName.EndsWith('/');
            if(directory && entry.Length!=0) throw new InvalidDataException("ZIP directory entry contains data.");
            var trimmed=normalized.TrimEnd('/');
            if((directory && parts.Contains(trimmed)) || (!directory && directories.Contains(trimmed)))
                throw new ProjectInputException(ErrorCode.InvalidArgument,"ZIP file/directory paths conflict.");
            for(var index=trimmed.IndexOf('/');index>=0;index=trimmed.IndexOf('/',index+1))
            {
                var ancestor=trimmed[..index];
                if(parts.Contains(ancestor))
                    throw new ProjectInputException(ErrorCode.InvalidArgument,"ZIP file path conflicts with another file path.");
                directories.Add(ancestor);
            }
            if(directory) directories.Add(trimmed); else parts.Add(trimmed);
        }
        var manifest=new List<ArchiveEntryManifest>(zip.Entries.Count);
        var buffer=ArrayPool<byte>.Shared.Rent(65536);
        long expanded=0;
        try
        {
            foreach(var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using var source=entry.Open();
                long bytes=0; uint crc=uint.MaxValue;
                int read;
                while((read=await source.ReadAsync(buffer.AsMemory(0,65536),ct))!=0)
                {
                    bytes=checked(bytes+read); expanded=checked(expanded+read);
                    if(bytes>entry.Length) throw new InvalidDataException("Actual ZIP entry exceeds declared size.");
                    if(bytes>limits.MaximumEntryBytes || expanded>limits.MaximumExpandedBytes)
                        throw new ProjectInputException(ErrorCode.Unsupported,"Actual expanded ZIP byte budget exceeded.");
                    hash.AppendData(buffer,0,read);
                    crc=UpdateCrc(crc,buffer.AsSpan(0,read));
                }
                if(bytes!=entry.Length || ~crc!=entry.Crc32) throw new InvalidDataException("ZIP entry size or CRC does not match content.");
                manifest.Add(new(entry.FullName,bytes,entry.CompressedLength,entry.Crc32,
                    Convert.ToHexStringLower(hash.GetHashAndReset()),entry.FullName.EndsWith('/')));
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
        var metadata=new ProjectInputMetadata(ProjectInputKind.Geometry3Mf);
        var settings=zip.GetEntry("Metadata/project_settings.config");
        if(settings is not null)
        {
            if(settings.Length>limits.MaximumSettingsBytes)
                throw new ProjectInputException(ErrorCode.Unsupported,"Project settings exceed the control metadata budget.");
            var data=new byte[checked((int)settings.Length)];
            await using(var stream=settings.Open()) await stream.ReadExactlyAsync(data,ct);
            metadata=DetectSettings(data);
        }
        ct.ThrowIfCancellationRequested();
        return new(metadata,manifest.AsReadOnly());
    }

    private static ProjectInputMetadata DetectSettings(byte[] data)
    {
        ReadOnlySpan<byte> bytes=data;
        if(bytes.StartsWith(new byte[]{0xef,0xbb,0xbf})) bytes=bytes[3..];
        var reader=new Utf8JsonReader(bytes,new JsonReaderOptions{AllowTrailingCommas=true,MaxDepth=64});
        using var json=JsonDocument.ParseValue(ref reader);
        if(json.RootElement.ValueKind!=JsonValueKind.Object) throw new InvalidDataException("Project settings must contain an object.");
        var trailing=StrictUtf8.GetString(bytes[checked((int)reader.BytesConsumed)..]).Trim().Length!=0;
        string? printer=null;
        if(json.RootElement.TryGetProperty("printer_model",out var model) && model.ValueKind==JsonValueKind.String) printer=model.GetString();
        if(printer is {Length:>1024}) throw new InvalidDataException("Printer model declaration is too large.");
        const string prefix="Snapmaker U1";
        var u1=printer is not null && printer.StartsWith(prefix,StringComparison.OrdinalIgnoreCase) &&
            (printer.Length==prefix.Length || char.IsWhiteSpace(printer[prefix.Length]) || printer[prefix.Length]=='(');
        return new(u1 ? ProjectInputKind.DeclaredU1Project : string.IsNullOrWhiteSpace(printer) ? ProjectInputKind.OtherProject : ProjectInputKind.ForeignPrinterProject,printer,trailing);
    }

    private static string ValidateName(string name)
    {
        //'#' is a legal file name character and the original opens such entries (MakerWorld 1087279 ships
        //"Auxiliaries/Model Pictures/1_PC_final__#2.webp"): its 3MF reader (OrcaSlicer 2.5.2 bbs_3mf.cpp:2008, Snapmaker Orca 2.4.1
        //bbs_3mf.cpp:1840) only skips entries with a ".." segment and extracts auxiliary files under their own name. What is still refused
        //here is what could leave the archive or alias another entry: "..", absolute and drive paths, '\\', ':', '?', control characters,
        //reserved device names, and two names that decode to the same path ("a%23b" next to "a#b" is refused as ambiguous below).
        var decoded=Uri.UnescapeDataString(name);
        foreach(var value in new[]{name,decoded})
        {
            if(value.Count(x=>x=='/')>64) throw new ProjectInputException(ErrorCode.Unsupported,"ZIP path depth exceeds the portable metadata budget.");
            if(value.Length==0 || value.StartsWith('/') || value.Contains('\\') || value.Contains(':') ||
                value.Any(char.IsControl) || value.Contains('?'))
                throw new ProjectInputException(ErrorCode.InvalidArgument,"Unsafe ZIP entry path.");
            var segments=value.TrimEnd('/').Split('/');
            foreach(var segment in segments)
            {
                if(segment.Length==0 || segment is "." or ".." || segment.EndsWith(' ') || segment.EndsWith('.'))
                    throw new ProjectInputException(ErrorCode.InvalidArgument,"Unsafe ZIP path segment.");
                var basename=segment.Split('.')[0];
                if(basename.Equals("CON",StringComparison.OrdinalIgnoreCase) || basename.Equals("PRN",StringComparison.OrdinalIgnoreCase) ||
                    basename.Equals("AUX",StringComparison.OrdinalIgnoreCase) || basename.Equals("NUL",StringComparison.OrdinalIgnoreCase) ||
                    (basename.Length==4 && (basename.StartsWith("COM",StringComparison.OrdinalIgnoreCase) || basename.StartsWith("LPT",StringComparison.OrdinalIgnoreCase)) &&
                    basename[3] is >= '1' and <= '9'))
                    throw new ProjectInputException(ErrorCode.InvalidArgument,"ZIP contains a reserved portable filename.");
            }
        }
        return decoded.Normalize(NormalizationForm.FormC);
    }

    internal static int PreflightDirectory(FileStream file,ProjectInputLimits limits,CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if(file.Length<22) throw new InvalidDataException("ZIP end record is missing.");
        var length=(int)Math.Min(file.Length,65557);
        var tail=new byte[length];
        file.Position=file.Length-length; file.ReadExactly(tail);
        var eocd=-1;
        for(var i=length-22;i>=0;i--)
            if(U32(tail,i)==0x06054b50) { eocd=i; break; }
        if(eocd<0) throw new InvalidDataException("ZIP end record is incomplete.");
        //Bind to the same nearest signature selected by ZipArchive. Never skip a later signature inside a comment to validate an
        //earlier, different directory.
        //Bytes after the end record are accepted like the original, whose miniz reader finds the record by searching back from the end
        //(a 3MF padded with 1024 zero bytes or 1500 bytes of text slices byte-identically; 70000 bytes, beyond the search window, fail).
        //Still refused: a comment running past the end of the file, and padding while another end-record signature sits in the searched
        //tail (two candidate directories).
        var commentEnd=eocd+22+U16(tail,eocd+20);
        if(commentEnd>length)
            throw new InvalidDataException("ZIP end record comment runs past the end of the file.");
        if(commentEnd<length)
            for(var i=eocd-1;i>=0;i--)
                if(U32(tail,i)==0x06054b50) throw new InvalidDataException("ZIP end record has ambiguous or trailing content.");
        var end=file.Length-length+eocd;
        if(U16(tail,eocd+4)!=0 || U16(tail,eocd+6)!=0) throw new ProjectInputException(ErrorCode.Unsupported,"Split ZIP archives are unsupported.");
        ulong count=U16(tail,eocd+10),size=U32(tail,eocd+12),offset=U32(tail,eocd+16);
        ulong diskCount=U16(tail,eocd+8);
        long metadataStart=end;
        var classicCount=count; var classicDiskCount=diskCount; var classicSize=size; var classicOffset=offset;
        if(count!=ushort.MaxValue && offset!=uint.MaxValue && (size==uint.MaxValue || diskCount==ushort.MaxValue))
            throw new InvalidDataException("ZIP64 trigger differs from the actual archive reader.");
        if(count==ushort.MaxValue || diskCount==ushort.MaxValue || size==uint.MaxValue || offset==uint.MaxValue)
        {
            if(end<20) throw new InvalidDataException("ZIP64 locator missing.");
            Span<byte> locator=stackalloc byte[20];
            file.Position=end-20; file.ReadExactly(locator);
            if(U32(locator,0)!=0x07064b50 || U32(locator,4)!=0 || U32(locator,16)!=1) throw new InvalidDataException("Invalid ZIP64 locator.");
            var zip64=U64(locator,8);
            if(zip64>(ulong)(end-20) || (ulong)(end-20)-zip64<56) throw new InvalidDataException("Invalid ZIP64 end range.");
            Span<byte> record=stackalloc byte[56];
            file.Position=(long)zip64; file.ReadExactly(record);
            if(U32(record,0)!=0x06064b50 || U64(record,4)<44 || U64(record,4)>(ulong)(end-20)-zip64-12 ||
                U32(record,16)!=0 || U32(record,20)!=0) throw new InvalidDataException("Invalid ZIP64 end record.");
            diskCount=U64(record,24); count=U64(record,32); size=U64(record,40); offset=U64(record,48);
            if((classicCount!=ushort.MaxValue && classicCount!=count) ||
                (classicDiskCount!=ushort.MaxValue && classicDiskCount!=diskCount) ||
                (classicSize!=uint.MaxValue && classicSize!=size) ||
                (classicOffset!=uint.MaxValue && classicOffset!=offset))
                throw new InvalidDataException("ZIP64 and classic end records select different directories.");
            metadataStart=(long)zip64;
        }
        if(diskCount!=count) throw new InvalidDataException("ZIP directory count mismatch.");
        if(count>(ulong)limits.MaximumEntries || size>(ulong)limits.MaximumCentralDirectoryBytes)
            throw new ProjectInputException(ErrorCode.Unsupported,"ZIP directory exceeds metadata/count budget.");
        if(offset>(ulong)metadataStart || size>(ulong)metadataStart-offset) throw new InvalidDataException("ZIP central directory range is invalid.");
        file.Position=(long)offset;
        var directoryEnd=checked((long)(offset+size));
        Span<byte> header=stackalloc byte[46];
        for(ulong i=0;i<count;i++)
        {
            ct.ThrowIfCancellationRequested();
            if(directoryEnd-file.Position<46) throw new InvalidDataException("Truncated ZIP central header.");
            file.ReadExactly(header);
            if(U32(header,0)!=0x02014b50) throw new InvalidDataException("Invalid ZIP central header.");
            var flags=U16(header,8);
            if((flags&1)!=0 || (flags&0x40)!=0) throw new ProjectInputException(ErrorCode.Unsupported,"Encrypted ZIP archives are unsupported.");
            if(U16(header,10) is not 0 and not 8) throw new ProjectInputException(ErrorCode.Unsupported,"ZIP compression method is unsupported by the native project loader.");
            if(U16(header,34)!=0) throw new ProjectInputException(ErrorCode.Unsupported,"Split ZIP entries are unsupported.");
            var variable=checked((long)U16(header,28)+U16(header,30)+U16(header,32));
            if(variable>directoryEnd-file.Position) throw new InvalidDataException("Truncated ZIP central metadata.");
            var name=new byte[U16(header,28)];
            file.ReadExactly(name);
            _=ValidateName(StrictUtf8.GetString(name));
            file.Position+=U16(header,30)+U16(header,32);
        }
        if(file.Position!=directoryEnd) throw new InvalidDataException("ZIP central size/count mismatch.");
        return checked((int)count);
    }
    private static ushort U16(ReadOnlySpan<byte> data,int offset)=>BinaryPrimitives.ReadUInt16LittleEndian(data[offset..]);
    private static uint U32(ReadOnlySpan<byte> data,int offset)=>BinaryPrimitives.ReadUInt32LittleEndian(data[offset..]);
    private static ulong U64(ReadOnlySpan<byte> data,int offset)=>BinaryPrimitives.ReadUInt64LittleEndian(data[offset..]);
    private static uint UpdateCrc(uint crc,ReadOnlySpan<byte> data)
    { foreach(var value in data) crc=(crc>>8)^CrcTable[(crc^value)&255]; return crc; }
    private static uint[] BuildCrcTable()
    {
        var table=new uint[256];
        for(uint i=0;i<256;i++) { var value=i; for(var bit=0;bit<8;bit++) value=(value&1)!=0 ? (value>>1)^0xedb88320u:value>>1; table[i]=value; }
        return table;
    }
}
