using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Vela.Contracts;
namespace Vela.Application.Recovery;

public sealed record OwnedWorkerProcessLaunch(Process Process,OwnedWorkerProcessRecoveryWitness Witness);
/// <summary>Opaque witness captured from Process.Start, with an independently duplicated retained OS handle.</summary>
public sealed class OwnedWorkerProcessRecoveryWitness : IDisposable
{
    private readonly SafeProcessHandle retained;
    private readonly NativeProcessCreationIdentity creation;
    private readonly object gate=new();
    private OwnedWorkerProcessRecoveryWitness(SafeProcessHandle handle,NativeProcessCreationIdentity identity,Guid? actualGeneration=null){retained=handle;creation=identity;WorkerGeneration=actualGeneration??Guid.NewGuid();OwnerNonce=Guid.NewGuid();}
    public Guid WorkerGeneration{get;}
    public Guid OwnerNonce{get;}
    public int ProcessId=>creation.ProcessId;
    public long ProcessCreationFileTimeUtc=>creation.CreationFileTimeUtc;
    [DllImport("kernel32.dll")]private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(IntPtr sourceProcess,SafeProcessHandle source,IntPtr targetProcess,out SafeProcessHandle target,uint desired,[MarshalAs(UnmanagedType.Bool)]bool inherit,uint options);
    [DllImport("kernel32.dll",SetLastError=true)]private static extern uint WaitForSingleObject(SafeProcessHandle handle,uint milliseconds);
    [DllImport("kernel32.dll",SetLastError=true)][return:MarshalAs(UnmanagedType.Bool)]private static extern bool GetExitCodeProcess(SafeProcessHandle handle,out uint code);
    public static KernelResult<OwnedWorkerProcessLaunch> StartOwned(ProcessStartInfo options)
    {
        if(!OperatingSystem.IsWindows())return new(ErrorCode.Unsupported,null,"Retained owner proof is Windows-only.");
        if(options is null||options.UseShellExecute||!options.CreateNoWindow)return new(ErrorCode.InvalidArgument,null,"Explicit no-window, non-shell owned process required.");
        Process? started=null;
        try{
            started=Process.Start(options);if(started is null)return new(ErrorCode.Unsupported,null,"Owned process did not start.");
            var captured=CaptureStartedProcess(started);if(!captured.IsSuccess){if(!started.HasExited)started.Kill(entireProcessTree:true);started.WaitForExit();started.Dispose();return new(captured.ErrorCode,null,captured.Message);}
            return new(ErrorCode.Success,new(started,captured.Value!));
        }catch(Exception ex)when(ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException){started?.Dispose();return new(ErrorCode.Unsupported,null,ex.Message);}
    }
    // WorkerClient's existing Process.Start route may call this internal capture; no public PID-adoption method exists.
    internal static KernelResult<OwnedWorkerProcessRecoveryWitness> CaptureStartedProcess(Process started,Guid? actualWorkerGeneration=null)
    {
        if(!OperatingSystem.IsWindows())return new(ErrorCode.Unsupported,null);
        try{
            if(!DuplicateHandle(GetCurrentProcess(),started.SafeHandle,GetCurrentProcess(),out var duplicate,0,false,2))return new(ErrorCode.Unsupported,null,"Cannot duplicate original started-process handle.");
            var read=NativeProcessCreationIdentityReader.ReadRetainedHandle(duplicate);
            if(!read.IsSuccess){duplicate.Dispose();return new(read.ErrorCode,null,read.Message);}
            return new(ErrorCode.Success,new(duplicate,read.Value!,actualWorkerGeneration));
        }catch(Exception ex)when(ex is InvalidOperationException or ObjectDisposedException or System.ComponentModel.Win32Exception){return new(ErrorCode.Unsupported,null,ex.Message);}
    }
    public KernelResult<NativeOwnerProcessObservation> Observe()
    {
        lock(gate){
            if(retained.IsClosed||retained.IsInvalid)return new(ErrorCode.Unsupported,null,"Original owner handle no longer retained.");
            var identity=NativeProcessCreationIdentityReader.ReadRetainedHandle(retained);
            if(!identity.IsSuccess||identity.Value!.ProcessId!=ProcessId||identity.Value.CreationFileTimeUtc!=ProcessCreationFileTimeUtc)return new(ErrorCode.Unsupported,null,"Retained process identity changed or unreadable.");
            uint wait=WaitForSingleObject(retained,0);
            if(wait==258)return new(ErrorCode.Success,new(NativeOwnerProcessState.Alive,NativeOwnerProcessProof.RetainedCreationHandle,ProcessId,ProcessCreationFileTimeUtc,OwnerNonce));
            if(wait!=0||!GetExitCodeProcess(retained,out _))return new(ErrorCode.Unsupported,null,"Original owner death is not observable.");
            return new(ErrorCode.Success,new(NativeOwnerProcessState.Exited,NativeOwnerProcessProof.RetainedCreationHandle,ProcessId,ProcessCreationFileTimeUtc,OwnerNonce));
        }
    }
    public void Dispose(){lock(gate)retained.Dispose();}
}
