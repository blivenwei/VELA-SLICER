using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Vela.Contracts;
namespace Vela.Application.Recovery;

public sealed record NativeProcessCreationIdentity(int ProcessId,long CreationFileTimeUtc,bool ActualOsReadPerformed);
/// <summary>Reads identity from an already retained process handle; never opens by PID or infers death from a missing PID.</summary>
public static class NativeProcessCreationIdentityReader
{
    [DllImport("kernel32.dll",SetLastError=true)]
    [return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process,out long creation,out long exit,out long kernel,out long user);
    [DllImport("kernel32.dll",SetLastError=true)]
    private static extern uint GetProcessId(SafeProcessHandle process);
    public static KernelResult<NativeProcessCreationIdentity> ReadRetainedHandle(SafeProcessHandle handle)
    {
        if(!OperatingSystem.IsWindows())return new(ErrorCode.Unsupported,null,"Process identity reader is currently Windows-only.");
        if(handle is null||handle.IsClosed||handle.IsInvalid)return new(ErrorCode.Unsupported,null,"Retained creation handle required.");
        if(!GetProcessTimes(handle,out long creation,out _,out _,out _)||creation<=0)return new(ErrorCode.Unsupported,null,"Cannot read retained process creation identity.");
        uint pid=GetProcessId(handle);if(pid==0||pid>int.MaxValue)return new(ErrorCode.Unsupported,null,"Cannot read retained process identifier.");
        return new(ErrorCode.Success,new((int)pid,creation,true));
    }
}
