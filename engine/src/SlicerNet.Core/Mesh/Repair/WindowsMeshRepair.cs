using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;

namespace SlicerNet.Core.Mesh.Repair;

/// <summary>一次修复的结局：修好、本件失败（<see cref="MeshRepairResult.Message"/> 为原版原因文字）、修复服务不可用（整次 <c>Unsupported</c>）。</summary>
public enum MeshRepairStatus
{
    Repaired,
    Failed,
    Unavailable,
}

/// <summary>一次修复的结果；失败时 <see cref="Message"/> 为原版 <c>FixModelByWin10.cpp</c> 的英文原文。</summary>
public readonly record struct MeshRepairResult(MeshRepairStatus Status, string? Message)
{
    public static MeshRepairResult Ok { get; } = new(MeshRepairStatus.Repaired, null);
}

/// <summary>
/// 网格修复服务：把 <c>source</c> 3MF 交给修复，结果写到 <c>destination</c> 3MF。取消时抛 <see cref="OperationCanceledException"/>。
/// 生产用 <see cref="WindowsMeshRepair.Service"/>；测试换替身（<c>MeshRepairEdit.ServiceOverride</c>）。
/// </summary>
public interface IMeshRepairService
{
    /// <summary>本机能用这个服务（Windows 10 及以上）。</summary>
    public bool Supported { get; }

    public MeshRepairResult Repair(string source, string destination, CancellationToken cancel);
}

/// <summary>
/// 调 Windows 的 3D 打印修复服务（<c>Windows.Graphics.Printing3D</c>），与原版 <c>fix_model_by_win10_sdk</c> 同一个服务、同一串步骤〔FixModelByWin10.cpp〕：
/// <c>RoInitialize</c> → 打开源文件流 → <c>LoadModelFromPackageAsync</c> → <c>RepairAsync</c> → <c>SaveModelToPackageAsync</c> →
/// <c>SaveAsync</c> → 把输出流写到目标文件；
/// 每个异步调用每 100 ms 查一次状态、顺便查取消。
/// <para>
/// 调用方式：不用 CsWinRT、不改引擎目标框架；<c>combase.dll</c> / <c>shcore.dll</c> 走 <see cref="LibraryImportAttribute"/>，
/// WinRT 接口方法按虚表槽位用 <c>delegate* unmanaged[Stdcall]</c> 调用，没有反射与运行时封送，NativeAOT 可用。IID 与虚表次序抄自 Windows SDK 10.0.19041.0 头文件
/// （<c>windows.graphics.printing3d.h</c>、<c>windows.storage.streams.h</c>、<c>asyncinfo.h</c>、<c>shcore.h</c>）。
/// 异步结果按 <c>GetResults</c> 的槽位（第 8 个）取，不需要泛型接口的 IID。
/// </para>
/// <para>与原版的不同：源文件用 <c>CreateRandomAccessStreamOnFile</c> 直接打开；输出流经 <c>CreateStreamOverRandomAccessStream</c> 转成 <c>IStream</c>
/// 同步读出。交给服务的是同一种流。</para>
/// <para>线程：每次修复开一条专用后台线程（多线程套间），线程里 <c>RoInitialize</c>、结束时成对 <c>RoUninitialize</c>；调用方等它结束。不在线程池线程上初始化 WinRT。</para>
/// </summary>
public static partial class WindowsMeshRepair
{
    public const string OnlyWindows10Message = "Only Windows 10 is supported.";

    public const string InitializeFailedMessage = "Failed to initialize the WinRT library.";

    public const string LoadFailedMessage = "Failed loading objects.";

    public const string RepairFailedMessage = "Repair failed.";

    public const string SavingFailedMessage = "Saving objects into the 3mf failed.";

    /// <summary>生产用的服务（Windows 10 及以上可用）。</summary>
    public static IMeshRepairService Service { get; } = new WindowsService();

    /// <summary>Windows 10（10.0.10240）及以上（原版读注册表 <c>ProductName</c> 是否以 "Windows 10" 开头）。</summary>
    public static bool Supported => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 10240);

    private sealed class WindowsService : IMeshRepairService
    {
        public bool Supported => WindowsMeshRepair.Supported;

        public MeshRepairResult Repair(string source, string destination, CancellationToken cancel) => WindowsMeshRepair.Repair(source, destination, cancel);
    }

    /// <summary>
    /// 在一条专用的多线程套间线程上修复 <paramref name="source"/>，结果写到 <paramref name="destination"/>（覆盖）。不是 Windows 10 及以上时回
    /// <see cref="MeshRepairStatus.Unavailable"/>。取消时调 <c>IAsyncInfo.Cancel</c> 后抛 <see cref="OperationCanceledException"/>。
    /// </summary>
    public static MeshRepairResult Repair(string source, string destination, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 10240))
        {
            return new MeshRepairResult(MeshRepairStatus.Unavailable, OnlyWindows10Message);
        }

        MeshRepairResult result = default;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 10240) ? RunOnThisThread(source, destination, cancel) : new MeshRepairResult(MeshRepairStatus.Unavailable, OnlyWindows10Message);
            }
#pragma warning disable CA1031 // 线程里的任何异常都带回调用线程再抛（取消、IO）
            catch (Exception e)
#pragma warning restore CA1031
            {
                failure = e;
            }
        })
        {
            IsBackground = true,
            Name = "SliceCore mesh repair",
        };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }

        return result;
    }

    // ---- 一次修复（在专用线程上） ----

    private const int RoInitMultithreaded = 1;

    private const int RpcEChangedMode = unchecked((int)0x80010106);

    private const uint FileAccessModeRead = 0;

    private const int AsyncStarted = 0;

    private const int AsyncCompleted = 1;

    private const int PollMilliseconds = 100;

    // IID 出处见类说明。
    private static readonly Guid IidIPrinting3D3MFPackage = new("f64dd5c8-2ab7-45a9-a1b7-267e948d5b18");

    private static readonly Guid IidIRandomAccessStream = new("905a0fe1-bc53-11df-8c49-001e4fc686da");

    private static readonly Guid IidIAsyncInfo = new("00000036-0000-0000-c000-000000000046");

    private static readonly Guid IidIStream = new("0000000c-0000-0000-c000-000000000046");

    // 虚表槽位：IUnknown 0..2，IInspectable 3..5，其后为接口自己的方法（次序见 SDK 头文件的 C 虚表）。
    private const int SlotQueryInterface = 0;

    private const int SlotRelease = 2;

    private const int SlotPackageSaveAsync = 6;

    private const int SlotPackageLoadModelFromPackageAsync = 14;

    private const int SlotPackageSaveModelToPackageAsync = 15;

    private const int SlotModelRepairAsync = 19;

    private const int SlotAsyncGetResults = 8;

    private const int SlotAsyncInfoStatus = 7;

    private const int SlotAsyncInfoCancel = 9;

    private const int SlotAsyncInfoClose = 10;

    private const int SlotStreamSeek = 11;

    private const int SlotIStreamRead = 3;

    [SupportedOSPlatform("windows10.0.10240")]
    private static MeshRepairResult RunOnThisThread(string source, string destination, CancellationToken cancel)
    {
        int hr = Native.RoInitialize(RoInitMultithreaded);
        bool initialized = hr >= 0;
        if (hr < 0 && hr != RpcEChangedMode)
        {
            return new MeshRepairResult(MeshRepairStatus.Unavailable, InitializeFailedMessage);
        }

        try
        {
            return RepairFile(source, destination, cancel);
        }
        finally
        {
            if (initialized)
            {
                Native.RoUninitialize();
            }
        }
    }

    [SupportedOSPlatform("windows10.0.10240")]
    private static unsafe MeshRepairResult RepairFile(string source, string destination, CancellationToken cancel)
    {
        nint package = 0, fileStream = 0, model = 0, output = 0, classic = 0;
        int hr;
        try
        {
            if ((package = ActivatePackage()) == 0)
            {
                return new MeshRepairResult(MeshRepairStatus.Unavailable, InitializeFailedMessage);
            }

            Guid iidStream = IidIRandomAccessStream;
            if (Native.CreateRandomAccessStreamOnFile(source, FileAccessModeRead, &iidStream, &fileStream) < 0 || fileStream == 0)
            {
                return Failed(LoadFailedMessage);
            }

            // LoadModelFromPackageAsync(IRandomAccessStream, IAsyncOperation<Printing3DModel>**)。
            nint loadOp = 0;
            if (Vt<nint, nint, int>(package, SlotPackageLoadModelFromPackageAsync)(package, fileStream, (nint)(&loadOp)) < 0 || loadOp == 0)
            {
                return Failed(LoadFailedMessage);
            }

            try
            {
                if (Await(loadOp, cancel) != AsyncCompleted || Vt<nint, int>(loadOp, SlotAsyncGetResults)(loadOp, (nint)(&model)) < 0 || model == 0)
                {
                    return Failed(LoadFailedMessage);
                }
            }
            finally
            {
                Release(loadOp);
            }

            // RepairAsync(IAsyncAction**)。
            nint repair = 0;
            hr = Vt<nint, int>(model, SlotModelRepairAsync)(model, (nint)(&repair));
            if (!Finish(hr, repair, cancel))
            {
                return Failed(RepairFailedMessage);
            }

            // SaveModelToPackageAsync(Printing3DModel*, IAsyncAction**)。
            nint saveModel = 0;
            hr = Vt<nint, nint, int>(package, SlotPackageSaveModelToPackageAsync)(package, model, (nint)(&saveModel));
            if (!Finish(hr, saveModel, cancel))
            {
                return Failed(SavingFailedMessage);
            }

            // SaveAsync(IAsyncOperation<IRandomAccessStream>**)。
            nint saveOp = 0;
            if (Vt<nint, int>(package, SlotPackageSaveAsync)(package, (nint)(&saveOp)) < 0 || saveOp == 0)
            {
                return Failed(SavingFailedMessage);
            }

            try
            {
                if (Await(saveOp, cancel) != AsyncCompleted || Vt<nint, int>(saveOp, SlotAsyncGetResults)(saveOp, (nint)(&output)) < 0 || output == 0)
                {
                    return Failed(SavingFailedMessage);
                }
            }
            finally
            {
                Release(saveOp);
            }

            // 回到流头（Seek(UInt64)），转成 IStream 同步读出。
            Guid iidIStream = IidIStream;
            if (Vt<ulong, int>(output, SlotStreamSeek)(output, 0) < 0 || Native.CreateStreamOverRandomAccessStream(output, &iidIStream, &classic) < 0 || classic == 0)
            {
                return Failed(SavingFailedMessage);
            }

            return Copy(classic, destination, cancel) ? MeshRepairResult.Ok : Failed(SavingFailedMessage);
        }
        finally
        {
            Release(classic);
            Release(output);
            Release(model);
            Release(fileStream);
            Release(package);
        }

        static MeshRepairResult Failed(string message) => new(MeshRepairStatus.Failed, message);
    }

    /// <summary><c>RoActivateInstance("Windows.Graphics.Printing3D.Printing3D3MFPackage")</c> 再取 <c>IPrinting3D3MFPackage</c>；失败为 0。</summary>
    [SupportedOSPlatform("windows10.0.10240")]
    private static unsafe nint ActivatePackage()
    {
        const string ClassName = "Windows.Graphics.Printing3D.Printing3D3MFPackage";
        nint name = 0, inspectable = 0, package = 0;
        try
        {
            if (Native.WindowsCreateString(ClassName, (uint)ClassName.Length, &name) < 0 || Native.RoActivateInstance(name, &inspectable) < 0 || inspectable == 0)
            {
                return 0;
            }

            Guid iid = IidIPrinting3D3MFPackage;
            return Vt<nint, nint, int>(inspectable, SlotQueryInterface)(inspectable, (nint)(&iid), (nint)(&package)) < 0 ? 0 : package;
        }
        finally
        {
            Release(inspectable);
            if (name != 0)
            {
                _ = Native.WindowsDeleteString(name);
            }
        }
    }

    /// <summary>等一个 <c>IAsyncAction</c>（<paramref name="hr"/> 为发起它的调用的结果）完成并取结果；完成且 <c>GetResults</c> 成功时为真。总是释放它。</summary>
    private static unsafe bool Finish(int hr, nint action, CancellationToken cancel)
    {
        if (action == 0)
        {
            return false;
        }

        try
        {
            return hr >= 0 && Await(action, cancel) == AsyncCompleted && Vt<int>(action, SlotAsyncGetResults)(action) >= 0;
        }
        finally
        {
            Release(action);
        }
    }

    /// <summary>
    /// 原版 <c>winrt_async_await</c>：取 <c>IAsyncInfo</c>，状态为 Started 时查取消、睡 100 ms，否则返回状态。取消时 <c>Cancel</c>、<c>Close</c> 后抛出。
    /// </summary>
    private static unsafe int Await(nint asyncObject, CancellationToken cancel)
    {
        nint info = 0;
        Guid iid = IidIAsyncInfo;
        if (Vt<nint, nint, int>(asyncObject, SlotQueryInterface)(asyncObject, (nint)(&iid), (nint)(&info)) < 0 || info == 0)
        {
            return -1;
        }

        try
        {
            while (true)
            {
                int status = -1;
                if (Vt<nint, int>(info, SlotAsyncInfoStatus)(info, (nint)(&status)) < 0)
                {
                    return -1;
                }

                if (status != AsyncStarted)
                {
                    return status;
                }

                if (cancel.IsCancellationRequested)
                {
                    _ = Vt<int>(info, SlotAsyncInfoCancel)(info);
                    _ = Vt<int>(info, SlotAsyncInfoClose)(info);
                    cancel.ThrowIfCancellationRequested();
                }

                Thread.Sleep(PollMilliseconds);
            }
        }
        finally
        {
            Release(info);
        }
    }

    /// <summary>把 <c>IStream</c> 读到底写进 <paramref name="destination"/>（每次 1 MiB）；读失败为假。</summary>
    private static unsafe bool Copy(nint stream, string destination, CancellationToken cancel)
    {
        byte[] buffer = new byte[1 << 20];
        using var file = new FileStream(destination, FileMode.Create, FileAccess.Write, FileShare.None);
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            uint read = 0;
            int hr;
            fixed (byte* p = buffer)
            {
                hr = Vt<nint, uint, nint, int>(stream, SlotIStreamRead)(stream, (nint)p, (uint)buffer.Length, (nint)(&read));
            }

            if (hr < 0)
            {
                return false;
            }

            if (read == 0)
            {
                return true;
            }

            file.Write(buffer, 0, (int)read);
        }
    }

    private static unsafe void Release(nint unknown)
    {
        if (unknown != 0)
        {
            _ = ((delegate* unmanaged[Stdcall]<nint, uint>)(*(nint**)unknown)[SlotRelease])(unknown);
        }
    }

    // 取虚表第 slot 个函数（第一个参数恒为 this）。
    private static unsafe delegate* unmanaged[Stdcall]<nint, TResult> Vt<TResult>(nint self, int slot) =>
        (delegate* unmanaged[Stdcall]<nint, TResult>)(*(nint**)self)[slot];

    private static unsafe delegate* unmanaged[Stdcall]<nint, T1, TResult> Vt<T1, TResult>(nint self, int slot) =>
        (delegate* unmanaged[Stdcall]<nint, T1, TResult>)(*(nint**)self)[slot];

    private static unsafe delegate* unmanaged[Stdcall]<nint, T1, T2, TResult> Vt<T1, T2, TResult>(nint self, int slot) =>
        (delegate* unmanaged[Stdcall]<nint, T1, T2, TResult>)(*(nint**)self)[slot];

    private static unsafe delegate* unmanaged[Stdcall]<nint, T1, T2, T3, TResult> Vt<T1, T2, T3, TResult>(nint self, int slot) =>
        (delegate* unmanaged[Stdcall]<nint, T1, T2, T3, TResult>)(*(nint**)self)[slot];

    /// <summary><c>combase.dll</c>、<c>shcore.dll</c> 的平面导出（源生成封送，NativeAOT 可用）。</summary>
    private static unsafe partial class Native
    {
        [LibraryImport("combase.dll")]
        internal static partial int RoInitialize(int initType);

        [LibraryImport("combase.dll")]
        internal static partial void RoUninitialize();

        [LibraryImport("combase.dll")]
        internal static partial int RoActivateInstance(nint activatableClassId, nint* instance);

        [LibraryImport("combase.dll", StringMarshalling = StringMarshalling.Utf16)]
        internal static partial int WindowsCreateString(string sourceString, uint length, nint* hstring);

        [LibraryImport("combase.dll")]
        internal static partial int WindowsDeleteString(nint hstring);

        [LibraryImport("shcore.dll", StringMarshalling = StringMarshalling.Utf16)]
        internal static partial int CreateRandomAccessStreamOnFile(string filePath, uint accessMode, Guid* riid, nint* ppv);

        [LibraryImport("shcore.dll")]
        internal static partial int CreateStreamOverRandomAccessStream(nint randomAccessStream, Guid* riid, nint* ppv);
    }
}
