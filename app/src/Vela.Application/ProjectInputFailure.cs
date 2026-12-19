using Vela.Contracts;
namespace Vela.Application;

/// <summary>Running out of memory or disk while a file is opened, as a plain failure instead of a crash or a .NET sentence (owner 12-18:
/// with no limit on the expanded size of a 3MF, a damaged or hostile archive is stopped only by the memory and disk it uses). The
/// English sentences start with the fragments the UI rewrites in plain words ("Not enough memory", "Not enough disk space").</summary>
internal static class ProjectInputFailure
{
    internal const string NotEnoughMemory="Not enough memory to open the file.";
    internal const string NotEnoughDiskSpace="Not enough disk space to open the file.";

    internal static KernelResult? From(Exception exception)=>exception switch
    {
        OutOfMemoryException=>new(ErrorCode.Unsupported,NotEnoughMemory),
        IOException io when IsDiskFull(io)=>new(ErrorCode.IoError,NotEnoughDiskSpace),
        _=>null,
    };

    /// <summary>ERROR_DISK_FULL (112) or ERROR_HANDLE_DISK_FULL (39) on Windows; ENOSPC (28) elsewhere.</summary>
    internal static bool IsDiskFull(IOException exception)=>
        OperatingSystem.IsWindows() ? (exception.HResult&0xFFFF) is 112 or 39 : exception.HResult==28;
}
