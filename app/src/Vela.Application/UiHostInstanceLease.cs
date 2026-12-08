using System.Security.Cryptography;
using System.Text;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>Process lease. A leftover file does not own an instance; the open OS handle does (Windows: share mode;
/// Unix: the flock .NET takes for FileShare.None).</summary>
public sealed class UiHostInstanceLease : IDisposable
{
    private FileStream? handle;
    public string EndpointName {get;}
    public string LockFilePath {get;}
    private UiHostInstanceLease(FileStream handle,string endpoint,string path)
    {this.handle=handle;EndpointName=endpoint;LockFilePath=path;}

    public static KernelResult<string> GetEndpointName(string stateDirectory,string productNamespace)
    {
        if(string.IsNullOrWhiteSpace(stateDirectory)||!Path.IsPathFullyQualified(stateDirectory)||stateDirectory.Contains('\0')||
            string.IsNullOrWhiteSpace(productNamespace)||productNamespace.Length>80||
            productNamespace.Any(c=>!(char.IsAsciiLetterOrDigit(c)||c is '-' or '_' or '.'))||productNamespace is "." or "..")
            return new(ErrorCode.InvalidArgument,null,"Invalid state directory or product namespace.");
        try
        {
            var normalized=Path.TrimEndingDirectorySeparator(Path.GetFullPath(stateDirectory));
            // Case folds only where the default file system ignores case (Windows, macOS); Linux keeps it (two case-distinct
            // state directories shared one endpoint).
            var key=OperatingSystem.IsWindows()||OperatingSystem.IsMacOS()?normalized.ToUpperInvariant():normalized;
            var digest=Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key+"\n"+productNamespace)));
            return new(ErrorCode.Success,"vela-ui-"+(OperatingSystem.IsWindows()?digest:digest[..24]));
        }
        catch(Exception ex) when(ex is ArgumentException or NotSupportedException)
        {return new(ErrorCode.InvalidArgument,null,ex.Message);}
    }
    public static KernelResult<string> GetCliEndpointName(string stateDirectory,string productNamespace)
    {
        var ui=GetEndpointName(stateDirectory,productNamespace);
        return ui.IsSuccess?new(ErrorCode.Success,CliProtocol.EndpointPrefix+ui.Value!["vela-ui-".Length..]):ui;
    }
    public static KernelResult<UiHostInstanceLease> TryAcquire(string stateDirectory,string productNamespace)
    {
        var descriptor=GetEndpointName(stateDirectory,productNamespace);
        if(!descriptor.IsSuccess)return new(descriptor.ErrorCode,null,descriptor.Message);
        try
        {
            var normalized=Path.TrimEndingDirectorySeparator(Path.GetFullPath(stateDirectory));
            var endpoint=descriptor.Value!;
            Directory.CreateDirectory(normalized);
            var lockPath=Path.Combine(normalized,endpoint+".lock");
            var stream=new FileStream(lockPath,FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None,1,FileOptions.None);
            return new(ErrorCode.Success,new UiHostInstanceLease(stream,endpoint,lockPath));
        }
        // Windows: sharing / lock violation. Unix: flock EWOULDBLOCK reported as the raw errno (macOS 35, Linux 11).
        catch(IOException ex) when(OperatingSystem.IsWindows()?(ex.HResult&0xffff) is 32 or 33:ex.HResult==(OperatingSystem.IsMacOS()?35:11))
        {return new(ErrorCode.Busy,null,"Another UI host owns the process lease.");}
        catch(Exception ex) when(ex is ArgumentException or NotSupportedException)
        {return new(ErrorCode.InvalidArgument,null,ex.Message);}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
        {return new(ErrorCode.IoError,null,ex.Message);}
    }
    public void Dispose()=>Interlocked.Exchange(ref handle,null)?.Dispose();
}
