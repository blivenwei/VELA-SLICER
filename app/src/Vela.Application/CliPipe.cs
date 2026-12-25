using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>The command pipe is for the same Windows user only. <see cref="PipeOptions.CurrentUserOnly"/> is not used on Windows: it
/// compares the pipe's owner with the caller's token owner (the Administrators group in an elevated process), so an elevated
/// slicer-cli could not reach a normal app. The server grants the user SID instead (and denies network logons); the client checks the
/// server process's user SID.</summary>
public static class CliPipe
{
    public static NamedPipeServerStream CreateServer(string name, int maxInstances, int bufferSize)
    {
        if (!OperatingSystem.IsWindows())
            return new(name, PipeDirection.InOut, maxInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, bufferSize, bufferSize);
        using var identity = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, maxInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous,
            bufferSize, bufferSize, security);
    }

    public static NamedPipeClientStream CreateClient(string name) => new(".", name, PipeDirection.InOut,
        OperatingSystem.IsWindows() ? PipeOptions.Asynchronous : PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    /// <summary>The process serving <paramref name="pipe"/> (null when the system does not say). Windows asks the pipe; macOS and Linux
    /// ask the pipe's Unix domain socket for its peer (LOCAL_PEERPID, SO_PEERCRED): the kernel's answer, not the server's.</summary>
    public static int? ServerProcessId(NamedPipeClientStream pipe)
    {
        if (OperatingSystem.IsWindows()) return GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid) ? (int)pid : null;
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) return null;
        var handle = pipe.SafePipeHandle;   // on Unix its handle is the connected socket's descriptor
        var added = false;
        try
        {
            handle.DangerousAddRef(ref added);
            return UnixPeerProcessId((int)handle.DangerousGetHandle());
        }
        catch (Exception ex) when (ex is ObjectDisposedException or DllNotFoundException or EntryPointNotFoundException) { return null; }
        finally { if (added) handle.DangerousRelease(); }
    }

    /// <summary>The peer process of the connected Unix domain socket <paramref name="socket"/>, or null.</summary>
    internal static int? UnixPeerProcessId(int socket)
    {
        if (OperatingSystem.IsMacOS())
        {
            var length = (uint)sizeof(int);
            return getsockopt(socket, 0 /* SOL_LOCAL */, 0x002 /* LOCAL_PEERPID */, out int pid, ref length) == 0 && pid > 0 ? pid : null;
        }
        if (OperatingSystem.IsLinux())
        {
            var length = (uint)Marshal.SizeOf<PeerCredentials>();
            return getsockopt(socket, 1 /* SOL_SOCKET */, 17 /* SO_PEERCRED */, out PeerCredentials credentials, ref length) == 0 && credentials.Pid > 0
                ? credentials.Pid : null;
        }
        return null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PeerCredentials { public int Pid; public uint Uid; public uint Gid; }   // struct ucred

    /// <summary>The process serving <paramref name="pipe"/> runs as this Windows user (always true off Windows).</summary>
    public static KernelResult VerifyServer(NamedPipeClientStream pipe)
    {
        if (!OperatingSystem.IsWindows()) return new(ErrorCode.Success);
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid)) return new(ErrorCode.IoError, "The pipe's server process is unknown.");
        var process = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (process == IntPtr.Zero) return new(ErrorCode.IoError, "The pipe's server process cannot be inspected.");
        try
        {
            if (!OpenProcessToken(process, 0x0008 /* TOKEN_QUERY */, out var token)) return new(ErrorCode.IoError, "The pipe's server token cannot be read.");
            try
            {
                using var server = new WindowsIdentity(token);
                using var me = WindowsIdentity.GetCurrent();
                return server.User is { } user && user == me.User ? new(ErrorCode.Success)
                    : new(ErrorCode.InvalidArgument, "The pipe is served by another Windows user.");
            }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int getsockopt(int socket, int level, int option, out int value, ref uint length);
    [DllImport("libc", SetLastError = true)]
    private static extern int getsockopt(int socket, int level, int option, out PeerCredentials value, ref uint length);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
