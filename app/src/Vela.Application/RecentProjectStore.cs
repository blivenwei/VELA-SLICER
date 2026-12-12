using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>Local recent project paths. Recording is called only after a successful project commit.</summary>
public sealed class RecentProjectStore
{
    public const int MaximumFileBytes=1024*1024;
    /// <summary>The most entries a history file may hold.</summary>
    public const int MaximumEntries=999;
    public const int DefaultLimit=18;
    private readonly string path;
    private readonly Func<int> limit;
    // Every store of one file shares its lock (each project window has its own instance; the Preferences trim makes another).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string,object> Gates=new(OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal);
    private readonly object gate;
    private static StringComparer PathComparer=>OperatingSystem.IsWindows()?StringComparer.OrdinalIgnoreCase:StringComparer.Ordinal;
    private sealed record HistoryFile(int SchemaVersion,string[] Entries);
    /// <param name="limit">How many entries are listed and kept (the "Maximum recent projects" preference); default 18.</param>
    public RecentProjectStore(string path,Func<int>? limit=null){this.path=Path.GetFullPath(path);this.limit=limit??(()=>DefaultLimit);gate=Gates.GetOrAdd(this.path,static _=>new object());}
    private int Limit=>Math.Clamp(limit(),0,MaximumEntries);
    /// <summary>The full path of the history file.</summary>
    public string FilePath=>path;
    /// <summary>A history file was written (its full path). Raised on the writing thread after the file is replaced; every project
    /// window's menu and the Home page's recent files follow it.</summary>
    public static event Action<string>? Changed;

    public KernelResult<IReadOnlyList<string>> Load()
    {
        lock(gate)
        {
            try
            {
                using var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read);
                if(stream.Length>MaximumFileBytes)return new(ErrorCode.InvalidArgument,null,"Recent project history is too large.");
                var data=JsonSerializer.Deserialize<HistoryFile>(stream);
                if(data is not {SchemaVersion:1,Entries:not null} || data.Entries.Length>MaximumEntries ||
                    data.Entries.Any(x=>!ProjectWorkerProtocol.ValidPath(x)||!Path.IsPathFullyQualified(x)))
                    return new(ErrorCode.InvalidArgument,null,"Invalid recent project history.");
                var entries=data.Entries.Select(Path.GetFullPath).Distinct(PathComparer).Take(Limit).ToArray();
                return new(ErrorCode.Success,Array.AsReadOnly(entries));
            }
            catch(FileNotFoundException){return new(ErrorCode.Success,Array.AsReadOnly(Array.Empty<string>()));}
            catch(DirectoryNotFoundException){return new(ErrorCode.Success,Array.AsReadOnly(Array.Empty<string>()));}
            catch(Exception ex) when(ex is JsonException or ArgumentException or NotSupportedException)
            {return new(ErrorCode.InvalidArgument,null,ex.Message);}
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
            {return new(ErrorCode.IoError,null,ex.Message);}
        }
    }

    public KernelResult Remember(string input)
    {
        if(!ProjectWorkerProtocol.ValidPath(input))return new(ErrorCode.InvalidArgument,"Invalid recent project path.");
        lock(gate)
        {
            string? temporary=null;
            try
            {
                var absolute=Path.GetFullPath(input);
                if(!File.Exists(absolute))return new(ErrorCode.IoError,"The project is no longer available.");
                var loaded=Load();
                if(!loaded.IsSuccess)return new(loaded.ErrorCode,loaded.Message);
                var entries=new[]{absolute}.Concat(loaded.Value!.Where(x=>!PathComparer.Equals(x,absolute))).Take(Limit).ToArray();
                return Write(entries,ref temporary);
            }
            catch(Exception ex) when(ex is ArgumentException or NotSupportedException)
            {return new(ErrorCode.InvalidArgument,ex.Message);}
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
            {return new(ErrorCode.IoError,ex.Message);}
            finally
            {
                if(temporary is not null)
                    try{File.Delete(temporary);}catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){System.Diagnostics.Trace.WriteLine(ex.Message);}
            }
        }
    }

    /// <summary>Takes <paramref name="paths"/> out of the list (the files stay). Paths not in the list are ignored.</summary>
    public KernelResult Remove(IEnumerable<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        lock(gate)
        {
            string? temporary=null;
            try
            {
                var gone=paths.Where(ProjectWorkerProtocol.ValidPath).Select(Path.GetFullPath).ToHashSet(PathComparer);
                if(!File.Exists(path)||gone.Count==0)return new(ErrorCode.Success);
                var loaded=Load();
                if(!loaded.IsSuccess)return new(loaded.ErrorCode,loaded.Message);
                var kept=loaded.Value!.Where(x=>!gone.Contains(x)).ToArray();
                return kept.Length==loaded.Value!.Count?new(ErrorCode.Success):Write(kept,ref temporary);
            }
            catch(Exception ex) when(ex is ArgumentException or NotSupportedException)
            {return new(ErrorCode.InvalidArgument,ex.Message);}
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
            {return new(ErrorCode.IoError,ex.Message);}
            finally
            {
                if(temporary is not null)
                    try{File.Delete(temporary);}catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){System.Diagnostics.Trace.WriteLine(ex.Message);}
            }
        }
    }

    /// <summary>Empties the list (the files stay). No file: nothing to do.</summary>
    public KernelResult Clear()
    {
        lock(gate)
        {
            string? temporary=null;
            try
            {
                if(!File.Exists(path))return new(ErrorCode.Success);
                return Write([],ref temporary);
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
            {return new(ErrorCode.IoError,ex.Message);}
            finally
            {
                if(temporary is not null)
                    try{File.Delete(temporary);}catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){System.Diagnostics.Trace.WriteLine(ex.Message);}
            }
        }
    }

    /// <summary>Writes the history back cut to the current limit. No file: nothing to do.</summary>
    public KernelResult Trim()
    {
        lock(gate)
        {
            string? temporary=null;
            try
            {
                if(!File.Exists(path))return new(ErrorCode.Success);
                var loaded=Load();
                if(!loaded.IsSuccess)return new(loaded.ErrorCode,loaded.Message);
                return Write(loaded.Value!.ToArray(),ref temporary);
            }
            catch(Exception ex) when(ex is ArgumentException or NotSupportedException)
            {return new(ErrorCode.InvalidArgument,ex.Message);}
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
            {return new(ErrorCode.IoError,ex.Message);}
            finally
            {
                if(temporary is not null)
                    try{File.Delete(temporary);}catch(Exception ex) when(ex is IOException or UnauthorizedAccessException){System.Diagnostics.Trace.WriteLine(ex.Message);}
            }
        }
    }

    private KernelResult Write(string[] entries,ref string? temporary)
    {
        var bytes=JsonSerializer.SerializeToUtf8Bytes(new HistoryFile(1,entries));
        if(bytes.Length>MaximumFileBytes)return new(ErrorCode.InvalidArgument,"Recent project history is too large.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        temporary=path+"."+Guid.NewGuid().ToString("N")+".partial";
        using(var output=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
        {output.Write(bytes);output.Flush(flushToDisk:true);}
        File.Move(temporary,path,overwrite:true);temporary=null;
        Changed?.Invoke(path);
        return new(ErrorCode.Success);
    }
}
