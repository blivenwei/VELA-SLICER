using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Cli.Worker.Commands;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker;

/// <summary>
/// 前置 Worker 的分流。原版 Worker 是会话状态的唯一权威：除 <c>slice</c> 外的命令一律原样转发、应答原样回传；
/// <c>slice</c> 先交新引擎判定，R0 由我方出件，R1 整单转原版，R2 / R3 以错误应答结束，R4 以取消结束。原版子进程退出时本进程随之结束，不重新拉起。
/// 没有原版 Worker 时（独立运行）：<c>hello</c> / <c>engine</c> 由我方回答，<c>slice</c> 的 R1 以
/// <c>E-WRK-NO-UPSTREAM</c> 拒绝，登记表处理器不接的命令回 <c>Unsupported</c>；不暂扣，没有转发。
/// </summary>
internal sealed class FrontWorker
{
    /// <summary>
    /// 我方作业在途时照常转发的命令：原版长操作期间也照常应答它们。
    /// 其余命令在我方作业在途时一律回 Busy；<c>set-language</c>、<c>tco-switches</c> 另行处理。
    /// </summary>
    private static readonly HashSet<string> ServedWhileBusy = new(StringComparer.Ordinal)
    {
        "hello", "engine", "reserve-slice-output", "scene-move-commit-candidate",
    };

    /// <summary>
    /// 原版两条场景移动诊断命令在未开启诊断时先回 Unsupported、再判忙。
    /// 开关是原版读的环境变量，原版子进程继承本进程的环境，故此处读同一个变量。
    /// </summary>
    private static readonly bool SceneMoveDiagnostic =
        string.Equals(Environment.GetEnvironmentVariable("ORCA_WORKER_SCENE_MOVE_CAPTURE_DIAGNOSTIC"), "1", StringComparison.Ordinal);

    private const int LanguageCodeMaxLength = 32;

    /// <summary>受理切片前等待此前已转发命令应答的上限；超时则整单转发，由原版按它自己的忙碌规则处理。</summary>
    private static readonly TimeSpan PendingWait = TimeSpan.FromSeconds(2);

    private readonly TextReader _app;
    private readonly FrameWriter _toApp;
    private readonly TextReader? _upstream;
    private readonly FrameWriter? _toUpstream;
    private readonly WorkerLog _log;
    private readonly string _stagingRoot;
    private readonly object _gate = new();

    /// <summary>已转发、尚未收到 result 帧的请求（键为 requestId 规范键）。</summary>
    private readonly HashSet<string> _outstanding = new(StringComparer.Ordinal);

    /// <summary>转原版的回退作业：我方已发过 accepted，原版的第一帧 accepted 不再转给应用。</summary>
    private readonly HashSet<string> _swallowAccepted = new(StringComparer.Ordinal);

    private readonly HashSet<string> _tombstones = new(StringComparer.Ordinal);

    /// <summary>已转发的 <c>hello</c> / <c>engine</c>：其 result 帧回传前加上我方身份与能力表（<see cref="WorkerIdentity"/>）。</summary>
    private readonly HashSet<string> _identityReplies = new(StringComparer.Ordinal);

    /// <summary>已转发的 <c>reserve-slice-output</c>：其 Success 应答中的预留记入 <see cref="_reservations"/>。</summary>
    private readonly HashSet<string> _reservationReplies = new(StringComparer.Ordinal);

    private readonly Dictionary<string, OutputReservation> _reservations = new(StringComparer.Ordinal);

    /// <summary>独立运行时我方签发过、已被 slice 用掉的预留作业（原版 consumedOutputJobs）：同一作业不再签发。</summary>
    private readonly HashSet<string> _consumedReservations = new(StringComparer.Ordinal);

    private const int MaximumOutputReservations = 1024;

    /// <summary>整单转原版的切片：原版回 accepted（已用掉预留）时删去我方抄录的预留（<see cref="ForwardWhole"/>）。</summary>
    private readonly HashSet<string> _consumeOnAccepted = new(StringComparer.Ordinal);

    /// <summary>作业在途时我方已代答、留到作业结束再转发的请求（只有 set-language）：原版对它们的应答不转给应用。</summary>
    private readonly HashSet<string> _swallowReply = new(StringComparer.Ordinal);

    private readonly WorkerCommandContext _commands;

    private readonly Queue<string> _held = new();
    private ActiveJob? _active;
    private bool _upstreamGone;

    /// <summary>文档会话开时已转原版、仍在途的切片：其 result 帧到达（或原版退出）前会话长操作槽不释放。</summary>
    private string? _sessionSliceKey;

    /// <summary>文档会话开时，原版留存的切片作业号（转原版切片成功时 data.tcoJob.jobId）；已释放为 null。</summary>
    private string? _upstreamJobId;

    /// <summary>我方代发给原版、应答不转应用的命令：requestId 规范键 → 应答的 errorCode（未到为 null）。</summary>
    private readonly Dictionary<string, string?> _internalReplies = new(StringComparer.Ordinal);

    private readonly Dictionary<string, string> _abandonedReleases = new(StringComparer.Ordinal);

    private readonly Action _upstreamExited;

    private readonly Guid _generation = Guid.NewGuid();

    /// <summary>独立运行时已回 <c>shutdown</c>：读循环就此结束。</summary>
    private bool _shutdown;

    /// <param name="upstreamExited">原版输出关闭后调用一次：由命令结束本进程，使应用看到断开。</param>
    /// <param name="resourcesRoot">应用随附资源的根目录（<c>--resources</c>，预设在其 <c>profiles</c> 下）；未给时为 null。</param>
    public FrontWorker(TextReader app, Stream appOut, TextReader upstream, Stream upstreamIn, WorkerLog log, string stagingRoot, Action upstreamExited,
        string? resourcesRoot = null)
    {
        _upstreamExited = upstreamExited;
        _app = app;
        _toApp = new FrameWriter(appOut, "worker app writer");
        _upstream = upstream;
        _toUpstream = new FrameWriter(upstreamIn, "worker upstream writer");
        _log = log;
        _stagingRoot = stagingRoot;
        _commands = new WorkerCommandContext(_toApp.Write, Forward, resourcesRoot);
        DocumentSessionHost.UpstreamRelease = ReleaseUpstreamJob;
    }

    /// <summary>独立运行：没有原版 Worker。</summary>
    public FrontWorker(TextReader app, Stream appOut, WorkerLog log, string stagingRoot, string? resourcesRoot)
    {
        _upstreamExited = static () => { };
        _app = app;
        _toApp = new FrameWriter(appOut, "worker app writer");
        _log = log;
        _stagingRoot = stagingRoot;
        _commands = new WorkerCommandContext(_toApp.Write, Forward, resourcesRoot, standalone: true, generation: _generation)
        {
            SliceJobActive = () =>
            {
                lock (_gate)
                {
                    return _active is not null;
                }
            },
            AcceptSliceJob = AcceptSliceJob,
        };
    }

    private bool Standalone => _toUpstream is null;

    private static readonly HashSet<string> OriginalCommands = new(StringComparer.Ordinal)
    {
        "hello", "engine", "guide-profile", "import", "append-model", "configure", "configuration", "scene", "scene-validation", "option-schema",
        "flush-defaults", "mesh", "object-config", "presets", "select-presets", "selection", "reserve-slice-output", "sdk-tco-file-validate",
        "slice", "cancel", "shutdown", "set-language", "user-presets", "user-preset-command", "model-project-save", "project-save", "clear-model",
        "arrange-model", "model-plate-op", "set-instance-transforms", "wipe-tower-estimate", "paint-export", "paint-import", "paint-stroke",
        "paint-render", "paint-remap", "geometry-tools", "project-geometry-tools", "layer-height-model", "layer-height-project",
        "mixed-filament-describe", "mixed-filament-preview", "mixed-filament-edit", "project-mixed-filament-describe",
        "project-mixed-filament-preview", "project-mixed-filament-edit", "tco-job-query", "tco-job-time-table", "tco-job-release", "tco-switches",
        "project-open", "project-summary", "project-configuration", "project-set-configuration", "project-plate-settings", "project-object-config",
        "project-filament-preset", "project-filament-count", "project-snapshot-restore-live", "project-printer-preview", "project-printer-set",
        "project-select-plate", "project-close", "project-slice", "project-scene", "project-mesh", "project-paint-export",
        "project-scene-validation", "project-snapshot-capture", "project-snapshot-release", "project-snapshot-stage", "project-snapshot-discard",
        "project-full-save-prepare", "project-full-save-compare", "project-full-save-release", "scene-move-capture-source-candidate",
        "scene-move-attached-job-probe-candidate", "scene-move-commit-candidate", "heartbeat", "cut-model", "project-cut", "project-transforms",
        "text-tools", "project-text-tools", "project-paint-preview", "project-paint-commit", "project-orient", "project-append", "project-arrange",
    };

    /// <summary>停用的原版命令：旧文字工具，由 <c>decal-edit</c> / <c>project-decal-edit</c> 替代。<see cref="OriginalCommands"/> 是原版名单的记录，不改。</summary>
    internal static readonly HashSet<string> RetiredCommands = new(StringComparer.Ordinal) { "text-tools", "project-text-tools" };

    /// <summary>停用命令的应答文字。</summary>
    internal const string RetiredMessage = "Text tools were replaced by the decal tool (decal-edit).";

    internal const string DimensionCalibrationFeature = "dimension-calibration";

    internal const string ProjectUserFilamentFeature = "project-user-filament";

    internal const string UserPresetPatchFeature = "user-preset-patch";

    internal const string CutOptionsFeature = "cut-options";

    internal const string CutGrooveFeature = "cut-groove";

    internal const string WipeTowerOptimalFeature = "wipe-tower-optimal";

    internal static readonly HashSet<string> FeatureDeclarations = new(StringComparer.Ordinal)
    {
        DimensionCalibrationFeature, ProjectUserFilamentFeature, UserPresetPatchFeature, CutOptionsFeature, CutGrooveFeature,
        WipeTowerOptimalFeature,
    };

    internal const string FeatureDeclarationMessage = "This is a capability declaration, not a command.";

    private enum JobState
    {
        Judging,
        Forwarded,
        Finished,
        Cancelled,
    }

    public bool Run()
    {
        if (!Standalone)
        {
            var pump = new Thread(PumpUpstream) { IsBackground = true, Name = "worker upstream reader" };
            pump.Start();
        }

        System.Collections.Concurrent.BlockingCollection<string>? inbox = Standalone ? StartControlReader() : null;
        while (true)
        {
            string? line;
            if (inbox is not null)
            {
                line = inbox.TryTake(out string? next, Timeout.Infinite) ? next : null;
            }
            else
            {
                try
                {
                    line = _app.ReadLine();
                }
                catch (IOException)
                {
                    line = null;
                }
            }

            if (line is null || UpstreamGone() || ShutdownDone())
            {
                break;
            }

            try
            {
                BeginDispatch(line);
                Route(line);
            }
            catch (IOException) when (UpstreamGone())
            {
                break;
            }
            catch (OutOfMemoryException)
            {
                // 内联命令里内存不够：回应答而不是让读循环随异常结束、进程退出（负责人 2026-12-18：不得崩溃或卡死）。
                if (WorkerFrames.ParseRequest(line) is { } failed)
                {
                    _toApp.Write(WorkerFrames.Response(failed.RequestId, "result", "Unsupported", SlicerNet.Core.MemoryCheck.Message + " to finish the operation."));
                }
            }

            finally
            {
                EndDispatch();
            }

            if (ShutdownDone())
            {
                break;
            }
        }

        CancelActive(wait: true);
        if (Standalone)
        {
            _toApp.Drain(TimeSpan.FromSeconds(5));
        }

        return UpstreamGone();
    }

    // 独立运行的心跳〔照原版 WorkerHost.Heartbeat〕：控制行由单独的读线程先读，heartbeat 由它当场回答，
    // 其余按序交读循环；内联命令再长也不推迟心跳。应答报读循环正在执行的命令与时长，以及我方作业是否在途。
    private readonly object _dispatchGate = new();
    private string? _dispatchCommand;
    private long _dispatchStarted;

    private void BeginDispatch(string line)
    {
        if (!Standalone)
        {
            return;
        }

        string? command = WorkerFrames.ParseRequest(line)?.Command;
        lock (_dispatchGate)
        {
            _dispatchCommand = command;
#pragma warning disable RS0030 // 时长只进心跳应答（应用判内联命令卡住），不进入计算
            _dispatchStarted = System.Diagnostics.Stopwatch.GetTimestamp();
#pragma warning restore RS0030
        }
    }

    private void EndDispatch()
    {
        lock (_dispatchGate)
        {
            _dispatchCommand = null;
        }
    }

    // 不设上限：有界队列会让忙着的读循环卡住读线程，把一条长内联命令变成漏答的心跳（同原版）。
    private System.Collections.Concurrent.BlockingCollection<string> StartControlReader()
    {
        var inbox = new System.Collections.Concurrent.BlockingCollection<string>();
        var reader = new Thread(() =>
        {
            try
            {
                while (true)
                {
                    string? line;
                    // 读循环结束后传输随即关闭：读或写到已关闭的流就此停读，不让后台线程的异常结束进程（同原版）。
                    try
                    {
                        line = _app.ReadLine();
                    }
                    catch (Exception e) when (e is IOException or ObjectDisposedException)
                    {
                        line = null;
                    }

                    if (line is null)
                    {
                        break;
                    }

                    if (WorkerFrames.ParseRequest(line) is { Command: "heartbeat" } heartbeat)
                    {
                        try
                        {
                            _toApp.Write(WorkerFrames.Response(heartbeat.RequestId, "result", "Success", null, WriteHeartbeat));
                        }
                        catch (Exception e) when (e is IOException or ObjectDisposedException)
                        {
                            break;
                        }

                        continue;
                    }

                    inbox.Add(line);
                }
            }
            finally
            {
                inbox.CompleteAdding();
            }
        })
        { IsBackground = true, Name = "worker control reader" };
        reader.Start();
        return inbox;
    }

    private void WriteHeartbeat(Utf8JsonWriter w)
    {
        string? command;
        long started;
        lock (_dispatchGate)
        {
            command = _dispatchCommand;
            started = _dispatchStarted;
        }

        // 不取 _gate：Finish 持锁提交输出（可能是慢盘上的移动），心跳不能等它。
        bool busy = Volatile.Read(ref _active) is not null;

        w.WriteStartObject();
        if (command is null)
        {
            w.WriteNull("busyCommand");
        }
        else
        {
            w.WriteString("busyCommand", command);
        }

#pragma warning disable RS0030 // 同 BeginDispatch
        w.WriteNumber("busyMilliseconds", command is null ? 0L : (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
#pragma warning restore RS0030
        w.WriteBoolean("nativeBusy", busy);
        w.WriteEndObject();
    }

    private bool UpstreamGone()
    {
        lock (_gate)
        {
            return _upstreamGone;
        }
    }

    private bool ShutdownDone()
    {
        lock (_gate)
        {
            return _shutdown;
        }
    }

    private void Route(string line)
    {
        WorkerRequest? request = WorkerFrames.ParseRequest(line);
        if (request is null)
        {
            Forward(line, null);
            return;
        }

        if (FeatureDeclarations.Contains(request.Command))
        {
            _toApp.Write(WorkerFrames.Response(request.RequestId, "result", "Unsupported", FeatureDeclarationMessage));
            return;
        }

        if (RetiredCommands.Contains(request.Command))
        {
            // 旧文字工具由贴花工具替代。两种运行方式都回 Unsupported、不转发（带原版运行时转发会落到旧原生文字工具）。
            _toApp.Write(WorkerFrames.Response(request.RequestId, "result", "Unsupported", RetiredMessage));
            return;
        }

        if (Standalone && (request.Payload.ValueKind != JsonValueKind.Object
            || (!OriginalCommands.Contains(request.Command) && WorkerCommandRegistry.Handler(request.Command) is null)))
        {
            // 照原版：payload 不是对象、命令名不在原版白名单 → InvalidArgument，回带原 requestId。本库新增命令（登记表有处理器）照常分流。
            _toApp.Write(WorkerFrames.Response(request.RequestId, "result", "InvalidArgument", "Invalid or incompatible request."));
            return;
        }

        switch (request.Command)
        {
            case "slice":
                AcceptSlice(request);
                return;
            case "cancel":
                Cancel(request);
                return;
            case "shutdown" when Standalone:
                CancelActive(wait: true);
                lock (_gate)
                {
                    _shutdown = true;
                }

                _toApp.Write(WorkerFrames.Response(request.RequestId, "result", "Success"));
                return;
            case "shutdown":
                CancelActive(wait: true);
                Forward(line, request);
                return;
            case "tco-job-query" or "tco-job-time-table" or "tco-job-release" when Standalone:
                // 没有原版，我方留存作业并照原版应答；有原版时一律转发。我方切片在途时照原版 NativeBusy 先回 Busy。
                bool sliceBusy;
                lock (_gate)
                {
                    sliceBusy = _active is not null;
                }

                _toApp.Write(TcoJobStore.Handle(request, sliceBusy));
                return;
            case "hello" when Standalone:
                _toApp.Write(WorkerFrames.Response(request.RequestId, "result", "Success", null, WriteStandaloneHello));
                return;
            case "set-language" when Standalone:
                // 载荷照原版判。原版把语言交给原生库的翻译目录；本库不做翻译（只给错误码与原版措辞的文本表，由应用侧翻译），
                // 没有目录可套用，照原版"记下、未生效"回 Success {applied: false}。
                if (!IsLanguagePayload(request.Payload))
                {
                    _toApp.Write(WorkerFrames.Response(request.RequestId, "result", "InvalidArgument", "set-language requires only a language code."));
                    return;
                }

                _toApp.Write(WorkerFrames.Response(request.RequestId, "result", "Success", null, w =>
                {
                    w.WriteStartObject();
                    w.WriteBoolean("applied", false);
                    w.WriteEndObject();
                }));
                return;
            case "engine" when Standalone:
                _toApp.Write(WorkerFrames.Response(request.RequestId, "result", "NativeUnavailable", NoNativeEngine, w =>
                {
                    w.WriteStartObject();
                    w.WritePropertyName("sliceCore");
                    WorkerIdentity.Write(w, standalone: true);
                    w.WriteEndObject();
                }));
                return;
            case "hello" or "engine":
                // 照常转发；应答回传前加 sliceCore（我方身份与能力表），原版字段不改。
                lock (_gate)
                {
                    _identityReplies.Add(request.Key);
                }

                break;
            case "reserve-slice-output" when Standalone:
                ReserveStandalone(request);
                return;
            case "reserve-slice-output":
                lock (_gate)
                {
                    _reservationReplies.Add(request.Key);
                }

                break;
        }

        if (ReplyWhileBusy(request, line))
        {
            return;
        }

        // 登记表中的自处理命令（每命令一个文件，见 WorkerCommandRegistry）；不处理的照下面的规则分流。
        if (WorkerCommandRegistry.Handler(request.Command) is { } handler && handler.TryHandle(request, _commands))
        {
            return;
        }

        Forward(line, request);
    }

    /// <summary>我方作业在途时的应答。返回 true 表示已由我方回答。作业已整单转原版后不再拦截：原版自己在忙，由它应答。</summary>
    private bool ReplyWhileBusy(WorkerRequest request, string line)
    {
        lock (_gate)
        {
            if (Standalone || _active is null || ServedWhileBusy.Contains(request.Command))
            {
                return false;
            }

            if (string.Equals(request.Command, "tco-switches", StringComparison.Ordinal)
                && (request.Payload.ValueKind != JsonValueKind.Object || request.Payload.EnumerateObject().MoveNext()))
            {
                // 原版先核载荷为空（不空回 InvalidArgument），然后才判忙：交原版给出它自己的应答。
                return false;
            }

            if (!SceneMoveDiagnostic && request.Command is "scene-move-capture-source-candidate" or "scene-move-attached-job-probe-candidate")
            {
                return false;
            }

            if (string.Equals(request.Command, "set-language", StringComparison.Ordinal))
            {
                if (!IsLanguagePayload(request.Payload))
                {
                    _toApp.Write(WorkerFrames.Response(request.RequestId, "result", "InvalidArgument", "set-language requires only a language code."));
                    return true;
                }

                // 原版忙时记下语言、回 applied: false，下一个原生操作之前生效。
                // 我方留到作业结束时转发，原版对它的应答不再转给应用。
                _held.Enqueue(line);
                _swallowReply.Add(request.Key);
                _toApp.Write(WorkerFrames.Response(request.RequestId, "result", "Success", null, w =>
                {
                    w.WriteStartObject();
                    w.WriteBoolean("applied", false);
                    w.WriteEndObject();
                }));
                return true;
            }

            _toApp.Write(WorkerFrames.Response(request.RequestId, "result", "Busy"));
            return true;
        }
    }

    /// <summary>原版 set-language 载荷：只有一个非空白、不超过 32 个字符的 <c>language</c> 字符串。</summary>
    private static bool IsLanguagePayload(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        int count = 0;
        foreach (JsonProperty _ in payload.EnumerateObject())
        {
            count++;
        }

        return count == 1 && payload.TryGetProperty("language", out JsonElement value)
            && WorkerFrames.TryString(value) is { } code && !string.IsNullOrWhiteSpace(code) && code.Length <= LanguageCodeMaxLength;
    }

    /// <summary>
    /// 代发 <c>tco-job-release</c> 释放原版留存作业并等应答（见 <see cref="DocumentSessionHost.UpstreamRelease"/>）。
    /// 无留存时直接返回 null；原版回 Success 返回 null，否则（含超时、原版已退出）返回失败消息。
    /// </summary>
    private string? ReleaseUpstreamJob()
    {
        lock (_gate)
        {
            if (_upstreamJobId is not { } job || _upstreamGone || _toUpstream is null)
            {
                return null;
            }

            string requestId = Guid.NewGuid().ToString("D");
            _internalReplies[requestId] = null;
            _toUpstream.Write(WorkerFrames.Request(requestId, "tco-job-release", w =>
            {
                w.WriteStartObject();
                w.WriteString("sessionId", Guid.Empty.ToString("D"));
                w.WriteString("jobId", job);
                w.WriteEndObject();
            }));
            for (int i = 0; i < 20 && _internalReplies[requestId] is null && !_upstreamGone; i++)
            {
                Monitor.Wait(_gate, PendingWait / 20);
            }

            string? code = _internalReplies[requestId];
            _internalReplies.Remove(requestId);
            if (code is null && !_upstreamGone)
            {
                _abandonedReleases[requestId] = job;
            }

            if (string.Equals(code, "Success", StringComparison.Ordinal))
            {
                _upstreamJobId = null;
                return null;
            }

            return "The retained slice job could not be released.";
        }
    }

    private void Forward(string line, WorkerRequest? request)
    {
        if (_toUpstream is null)
        {
            ReplyUnsupported(line, request);
            return;
        }

        if (request is not null)
        {
            lock (_gate)
            {
                _outstanding.Add(request.Key);
            }
        }

        _toUpstream.Write(line);
    }

    private void AcceptSlice(WorkerRequest request)
    {
        ActiveJob job;
        lock (_gate)
        {
            if (_toUpstream is not null && (_tombstones.Contains(request.Key) || (_active is not null && string.Equals(_active.Request.Key, request.Key, StringComparison.Ordinal))))
            {
                // 撞号：以错误应答结束，不交付、不转原版。没有原版子进程时不判撞号，照原版走 Busy 与预留核对（原版以请求 GUID 为作业号，不查重号）。
                _toApp.Write(WorkerFrames.Response(request.RequestId, "result", "InvalidArgument", "Duplicate requestId."));
                return;
            }

            if (_active is not null)
            {
                _toApp.Write(WorkerFrames.Response(request.RequestId, "result", "Busy"));
                return;
            }

            // 文档会话开时，切片与 import 共用会话的长操作槽：一方在途，另一方回 Busy（同上，不带消息）；
            // 切片受理期间会话状态命令同样回 Busy。槽在作业结束、转原版切片的 result 到达或原版退出时释放。
            if (DocumentSessionHost.Enabled && !DocumentSessionHost.Session.TryBeginOperation())
            {
                _toApp.Write(WorkerFrames.Response(request.RequestId, "result", "Busy"));
                return;
            }

            // 先等此前已转发的命令都收到应答。
            // 不读时钟（RS0030）：按 PendingWait 分 20 次等待，每次被 result 帧唤醒时重查。
            for (int i = 0; i < 20 && _outstanding.Count > 0 && !_upstreamGone; i++)
            {
                Monitor.Wait(_gate, PendingWait / 20);
            }

            if (_outstanding.Count > 0)
            {
                // 原版仍有在途命令（长操作）：整单转发，结局与原版自身相同。
                ForwardWhole(request, new WorkerReason("dynamic", "WORKER_UPSTREAM_PENDING", _outstanding.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), "commands still pending at the reference worker"));
                return;
            }

            if (RefuseBeforeAccept(request, out WorkerReason? upstreamJudges) is { } refusal)
            {
                if (DocumentSessionHost.Enabled)
                {
                    DocumentSessionHost.Session.EndOperation();
                }

                _toApp.Write(refusal);
                return;
            }

            if (upstreamJudges is not null)
            {
                ForwardWhole(request, upstreamJudges);
                return;
            }

            job = new ActiveJob(request);
            _active = job;
        }

        // Q-W5：判定之前不发进度帧；受理即回 accepted（长操作先回 accepted，再回 result）。
        _toApp.Write(WorkerFrames.Response(request.RequestId, "accepted", "Success"));
        job.Task = Task.Run(() => RunJob(job));
    }

    /// <summary>
    /// 独立运行时由命令处理器交来的切片作业（<c>project-slice</c>）：与 <c>slice</c> 同一在途槽、同一会话长操作槽（工程命令据此回 Busy）、
    /// 同一输出预留核对与结局（R0 提交、R1 以 E-WRK-NO-UPSTREAM 拒绝、R2 / R3 错误应答、R4 取消）；判定改由 <paramref name="spec"/> 给出，
    /// R0 应答写上 <paramref name="spec"/> 的绑定字段。载荷须带 <c>outputPath</c> / <c>previewOutputPath</c>（预留核对用）。
    /// </summary>
    private void AcceptSliceJob(WorkerRequest request, SliceJobSpec spec)
    {
        ActiveJob job;
        lock (_gate)
        {
            if (_toUpstream is not null && (_tombstones.Contains(request.Key) || (_active is not null && string.Equals(_active.Request.Key, request.Key, StringComparison.Ordinal))))
            {
                _toApp.Write(WorkerFrames.Response(request.RequestId, "result", "InvalidArgument", "Duplicate requestId."));
                return;
            }

            if (_active is not null || !DocumentSessionHost.Session.TryBeginOperation())
            {
                _toApp.Write(WorkerFrames.Response(request.RequestId, "result", "Busy"));
                return;
            }

            if (ConsumeReservation(request, request.PayloadString("outputPath") ?? string.Empty, request.PayloadString("previewOutputPath"), consume: true) is { } refusal)
            {
                DocumentSessionHost.Session.EndOperation();
                _toApp.Write(refusal);
                return;
            }

            job = new ActiveJob(request) { Spec = spec };
            _active = job;
        }

        _toApp.Write(WorkerFrames.Response(request.RequestId, "accepted", "Success"));
        job.Task = Task.Run(() => RunJob(job));
    }

    /// <summary>
    /// 不经我方受理、整单转原版：结局与原版自身相同。原版回 accepted 即已用掉预留，
    /// 我方抄录的预留到那时才删；原版先回错误（如 Busy）时预留仍在，同一 requestId 重发照常核对。只在有原版时调用（独立运行没有在途命令，也不交原版判），须持锁调用。
    /// </summary>
    private void ForwardWhole(WorkerRequest request, WorkerReason reason)
    {
        if (DocumentSessionHost.Enabled)
        {
            _sessionSliceKey = request.Key;
        }

        _log.Job(request.RequestId, request.Command, "forwarded", null, [reason], null);
        _consumeOnAccepted.Add(request.Key);
        _outstanding.Add(request.Key);
        _toUpstream!.Write(request.Raw);
    }

    /// <summary>
    /// 原版在回 accepted 之前的两项判定：配置写出厂表与输出预留。不合时返回错误应答帧，否则 null。须持锁调用。
    /// 原版在这两项之前先判载荷形状、路径与绘色：inputPath / outputPath 不是非空白字符串或带 paintPath（非 null）时，
    /// 不在此处判，由 <paramref name="upstreamJudges"/> 给出整单转原版的原因，原版按它自己的次序应答。
    /// </summary>
    private string? RefuseBeforeAccept(WorkerRequest request, out WorkerReason? upstreamJudges)
    {
        upstreamJudges = null;
        if (Standalone)
        {
            // 独立运行：无原版可转。载荷形状与输出路径照原版在受理前回 InvalidArgument（会话开关都如此）；
            // 会话关时绘色仍照 9.0 判定（R1 以 E-WRK-NO-UPSTREAM 拒绝）。出厂表之后核对我方签发的输出预留（ReserveStandalone）。
            if (DocumentSliceShapeRefused(request) is { } shapeRefused)
            {
                return shapeRefused;
            }

            if (PaintPathRefused(request) is { } paintRefused)
            {
                return paintRefused;
            }

            if (WritesMachineCalibration(request.PayloadString("configurationJson")))
            {
                return WorkerFrames.Response(request.RequestId, "result", "ConfigurationInvalid", "use tco_set_machine_calibration");
            }

            string? gcodePath = request.PayloadString("outputPath");
            return string.IsNullOrWhiteSpace(request.PayloadString("inputPath")) || string.IsNullOrWhiteSpace(gcodePath)
                ? null
                : ConsumeReservation(request, gcodePath, request.PayloadString("previewOutputPath"), consume: true);
        }

        string? output = request.PayloadString("outputPath");
        string? input = request.PayloadString("inputPath");
        if (string.IsNullOrWhiteSpace(input) || string.IsNullOrWhiteSpace(output))
        {
            upstreamJudges = new WorkerReason("dynamic", "SESSION_STATE_UNVERIFIED", string.IsNullOrWhiteSpace(input) ? "inputPath" : "outputPath", "slice path missing or blank; the reference worker answers");
            return null;
        }

        // 原版同一处还判 plateIndex / restrictPlate 为负与输出路径同输入，在出厂表键与预留之前：
        // 同样整单转原版，由原版按它的次序应答。
        foreach (string index in new[] { "plateIndex", "restrictPlate" })
        {
            if (request.HasPayload(index, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long n) && n < 0)
            {
                upstreamJudges = new WorkerReason("dynamic", "SESSION_STATE_UNVERIFIED", index, "negative plate index; the reference worker answers");
                return null;
            }
        }

        if (SamePath(output, input) || (request.PayloadString("previewOutputPath") is { } preview && SamePath(preview, input)))
        {
            upstreamJudges = new WorkerReason("dynamic", "SESSION_STATE_UNVERIFIED", "outputPath", "output replaces the input; the reference worker answers");
            return null;
        }

        if (DocumentSessionHost.Enabled)
        {
            if (PaintPathRefused(request) is { } paintRefused)
            {
                return paintRefused;
            }
        }
        else if (request.HasPayload("paintPath", out JsonElement paint) && paint.ValueKind != JsonValueKind.Null)
        {
            upstreamJudges = new WorkerReason("dynamic", "WORKER_PAYLOAD_UNSUPPORTED", "paintPath", "paint input is judged and sliced by the reference worker");
            return null;
        }

        if (WritesMachineCalibration(request.PayloadString("configurationJson")))
        {
            return WorkerFrames.Response(request.RequestId, "result", "ConfigurationInvalid", "use tco_set_machine_calibration");
        }

        return ConsumeReservation(request, output, request.PayloadString("previewOutputPath"), consume: false);
    }

    private static bool SamePath(string a, string b)
    {
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>
    /// 没有原版子进程时（独立运行，会话开关都如此）照原版判 slice 的载荷形状与输出路径，在涂色、出厂表键与预留之前：
    /// inputPath / outputPath 不是非空白字符串、plateIndex / restrictPlate 为负回 InvalidArgument（不带消息）；
    /// 输出或预览路径不合法、是受保护输入或与输入同路径回 InvalidArgument "Output cannot replace an owned or current source input."。须持锁调用。
    /// </summary>
    private static string? DocumentSliceShapeRefused(WorkerRequest request)
    {
        string? input = request.PayloadString("inputPath"), output = request.PayloadString("outputPath");
        bool negative = false;
        foreach (string index in new[] { "plateIndex", "restrictPlate" })
        {
            negative |= request.HasPayload(index, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long n) && n < 0;
        }

        if (string.IsNullOrWhiteSpace(input) || string.IsNullOrWhiteSpace(output) || negative)
        {
            return WorkerFrames.Response(request.RequestId, "result", "InvalidArgument");
        }

        string? preview = request.PayloadString("previewOutputPath");
        return Replaces(output) || (preview is not null && Replaces(preview))
            ? WorkerFrames.Response(request.RequestId, "result", "InvalidArgument", "Output cannot replace an owned or current source input.")
            : null;

        bool Replaces(string path) => !DocumentSessionHost.IsValidPath(path) || DocumentSessionHost.IsOwnedPath(path) || SamePath(path, input!);
    }

    /// <summary>涂色文件路径：给了（非 null）就须是合法的绝对路径，否则 InvalidArgument。文档会话关时不在此判。须持锁调用。</summary>
    private static string? PaintPathRefused(WorkerRequest request)
    {
        if (!DocumentSessionHost.Enabled || !request.HasPayload("paintPath", out JsonElement paint) || paint.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        string? path = paint.ValueKind == JsonValueKind.String ? paint.GetString() : null;
        return DocumentSessionHost.IsValidPath(path) && Path.IsPathFullyQualified(path!)
            ? null
            : WorkerFrames.Response(request.RequestId, "result", "InvalidArgument", "Paint input must be an absolute path.");
    }

    /// <summary>
    /// 原版 ConsumeSliceOutput 的三项核对：同作业的预留、路径相同、输出还没有文件。
    /// 通过时从 <see cref="_reservations"/> 去掉；<paramref name="consume"/> 时（独立运行，预留是我方签发的）记为已用。须持锁调用。
    /// </summary>
    private string? ConsumeReservation(WorkerRequest request, string output, string? preview, bool consume)
    {
        if (!_reservations.TryGetValue(request.Key, out OutputReservation? reserved))
        {
            return WorkerFrames.Response(request.RequestId, "result", "InvalidArgument", "A Worker-issued same-job output reservation is required.");
        }

        if (!string.Equals(output, reserved.GcodePath, StringComparison.Ordinal) || !string.Equals(preview, reserved.PreviewPath, StringComparison.Ordinal))
        {
            return WorkerFrames.Response(request.RequestId, "result", "InvalidArgument", "Output paths differ from the Worker reservation.");
        }

        if (File.Exists(output) || File.Exists(preview))
        {
            return WorkerFrames.Response(request.RequestId, "result", "InvalidArgument", "Reservation output is no longer fresh.");
        }

        _reservations.Remove(request.Key);
        if (consume)
        {
            _consumedReservations.Add(request.Key);
        }

        return null;
    }

    /// <summary>
    /// 独立运行的 <c>reserve-slice-output</c>：没有原版签发预留，由我方照原版签发：
    /// 每次一个新目录（暂存目录下的 <c>out/&lt;32 位十六进制&gt;</c>，进程退出时随暂存目录删去），其中 <c>slice.gcode</c> 与 <c>slice.orcapreview</c>；
    /// 应答 data 为 <c>{workerGeneration, requestJobId, gcodePath, previewPath}</c>。slice 受理前照原版核对（<see cref="ConsumeReservation"/>）。
    /// </summary>
    private void ReserveStandalone(WorkerRequest request)
    {
        // 应用的 WorkerReserveSliceOutputInput 按 System.Text.Json Web 缺省读：属性名不分大小写，缺省或空 GUID 回 InvalidArgument（无消息）。
        string? key = null;
        if (request.Payload.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty p in request.Payload.EnumerateObject())
            {
                if (string.Equals(p.Name, "requestJobId", StringComparison.OrdinalIgnoreCase))
                {
                    key = WorkerFrames.TryString(p.Value) is { } text ? WorkerFrames.KeyOf(text) : null;
                }
            }
        }

        if (key is null)
        {
            _toApp.Write(WorkerFrames.Response(request.RequestId, "result", "InvalidArgument"));
            return;
        }

        string frame;
        lock (_gate)
        {
            if (_reservations.Count + _consumedReservations.Count >= MaximumOutputReservations)
            {
                frame = WorkerFrames.Response(request.RequestId, "result", "Unsupported", "Output reservation budget exhausted.");
            }
            else if (_reservations.ContainsKey(key) || _consumedReservations.Contains(key))
            {
                frame = WorkerFrames.Response(request.RequestId, "result", "InvalidArgument", "Job output was already reserved or consumed.");
            }
            else
            {
                try
                {
                    string directory = Path.Combine(_stagingRoot, "out", Guid.NewGuid().ToString("N"));
                    if (Directory.Exists(directory) || File.Exists(directory))
                    {
                        throw new IOException("Fresh output directory required.");
                    }

                    Directory.CreateDirectory(directory);
                    var reservation = new OutputReservation(key, Path.Combine(directory, "slice.gcode"), Path.Combine(directory, "slice.orcapreview"));
                    _reservations[key] = reservation;
                    frame = WorkerFrames.Response(request.RequestId, "result", "Success", null, w =>
                    {
                        w.WriteStartObject();
                        w.WriteString("workerGeneration", _generation.ToString("D"));
                        w.WriteString("requestJobId", key);
                        w.WriteString("gcodePath", reservation.GcodePath);
                        w.WriteString("previewPath", reservation.PreviewPath);
                        w.WriteEndObject();
                    });
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    frame = WorkerFrames.Response(request.RequestId, "result", "IoError", e.Message);
                }
            }
        }

        _toApp.Write(frame);
    }

    /// <summary>slice 请求 <c>tco.sessionId</c>（原版 <c>slice.Tco?.SessionId ?? Guid.Empty</c>）；没有或不是 GUID 为 <see cref="Guid.Empty"/>。</summary>
    private static bool Present(WorkerRequest request, string key) =>
        request.HasPayload(key, out JsonElement v) && v.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined);

    private static Guid TcoSessionId(WorkerRequest request) =>
        request.HasPayload("tco", out JsonElement tco) && tco.ValueKind == JsonValueKind.Object
        && ProjectCommandSupport.Find(tco, "sessionId") is { ValueKind: JsonValueKind.String } sid && sid.TryGetGuid(out Guid id) ? id : Guid.Empty;

    /// <summary>原版 <c>WritesMachineCalibration</c>：配置 JSON 对象的顶层有 <c>u1tco_machine_calibration</c> 键。</summary>
    private static bool WritesMachineCalibration(string? configurationJson)
    {
        if (configurationJson is null)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(configurationJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("u1tco_machine_calibration", out _);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private void RunJob(ActiveJob job)
    {
        WorkerRequest request = job.Request;
        string stage = Path.Combine(_stagingRoot, request.Key);
        SliceVerdict verdict;
        if (Standalone)
        {
            TcoJobStore.ReleaseForNextSlice();
        }

        Action<SliceProgressEvent>? previousSink = SliceProgress.Sink.Value;
        if (Standalone)
        {
            SliceProgress.Sink.Value = SliceProgress.Monotonic(e => _toApp.Write(ProgressFrame(job, e.Percent, e.Text)));
        }

        try
        {
            if (DocumentSessionHost.Enabled)
            {
                DocumentSessionHost.WaitPreSliceChecks(job.Cancellation.Token); // 不与在途的切片前检查同时占内存（D-PERF-009）
            }

            if (job.Spec is { } spec)
            {
                verdict = spec.Judge(stage, job.Cancellation.Token);
            }
            else
            {
                ConfigPatchResult? refused = null;
                DocumentState? adopted = null;
                byte[]? snapshot = DocumentSessionHost.Enabled ? SessionSliceInput.Adopt(request, stage, job.Cancellation.Token, out refused, out adopted) : null;

                // 原版切片先 Print::validate，逐层间隙检查报错即回 ConfigurationInvalid、没有进度帧；P7t E-TC-002 与校验器仍兜底。
                // 会话状态与切片输入不同的请求不预检：选盘（restrictPlate）、tco 覆盖与 paintPath 都不写入会话。
                bool sameAsSession = !Present(request, "restrictPlate") && !Present(request, "tco") && !Present(request, "paintPath");
                verdict = Standalone && refused is not null
                    ? new SliceVerdict(SliceClass.R3, null, [new WorkerReason("input", refused.ErrorCode, "configurationJson", refused.Message ?? string.Empty)], refused.Message)
                    {
                        ReplyCode = refused.ErrorCode,
                    }
                    : adopted is not null && sameAsSession && SceneValidation.SlicePrecheck(adopted) is { } clearance
                    ? new SliceVerdict(SliceClass.R3, ExitCode.Precondition, [new WorkerReason("input", "E-SCENE-CLEARANCE", string.Empty, clearance.Message)], clearance.Message)
                    {
                        ReplyCode = "ConfigurationInvalid",
                    }
                    : adopted is not null && DecalDerivation.SliceError(adopted) is { } decalFailed
                    ? new SliceVerdict(SliceClass.R3, ExitCode.Precondition, [new WorkerReason("input", "E-DECAL-FAILED", string.Empty, decalFailed)], decalFailed)
                    {
                        ReplyCode = "ConfigurationInvalid",
                    }
                    : WorkerSliceJob.Judge(request, stage, job.Cancellation.Token, snapshot);
            }
        }
        catch (OperationCanceledException)
        {
            verdict = new SliceVerdict(SliceClass.R4, ExitCode.Cancelled, []);
        }
        catch (OutOfMemoryException)
        {
            // 读模型或切片时内存不够：看得懂的 "Not enough memory" 句（MemoryCheck，负责人 2026-12-18），会话不变；R3 直接应答，不转原版。
            const string Text = SlicerNet.Core.MemoryCheck.Message + " to slice.";
            verdict = new SliceVerdict(SliceClass.R3, ExitCode.Internal, [new WorkerReason("internal", "OutOfMemory", string.Empty, Text)], Text) { ReplyCode = "Unsupported" };
        }
#pragma warning disable CA1031 // Worker 自身出错按内部错误回退（S-WRK-001 第 3 节 R1：70），不让会话断开。
        catch (Exception e)
#pragma warning restore CA1031
        {
            verdict = new SliceVerdict(SliceClass.R1, ExitCode.Internal, [new WorkerReason("internal", e.GetType().Name, string.Empty, e.Message)]);
        }
        finally
        {
            SliceProgress.Sink.Value = previousSink;
        }

        try
        {
            Finish(job, verdict);
        }
#pragma warning disable CA1031 // 结局写出途中的意外异常：作业必须有终结应答并让出在途槽，不得悬挂。
        catch (Exception e)
#pragma warning restore CA1031
        {
            lock (_gate)
            {
                if (ReferenceEquals(_active, job))
                {
                    EndJob(job, JobState.Finished);
                    _log.Job(request.RequestId, request.Command, "worker_error", verdict.ExitCode, [new WorkerReason("internal", e.GetType().Name, string.Empty, e.Message)], verdict.Fingerprint);
                    _toApp.Write(WorkerFrames.Response(request.RequestId, "result", "InternalError", "Worker error."));
                }
            }
        }
        finally
        {
            TryDelete(stage);
        }
    }

    /// <summary>
    /// 切片进度帧：<c>{kind: "progress", errorCode: Success, message: 阶段文字, data: {percent, sceneRevision,
    /// authorityId, plateEntityId, identity, nativeRevision}}</c>。普通 slice 后四项为 null、0、null、null；project-slice 取作业绑定的同名字段。
    /// 原版进度 data 以不带选项的 <c>JsonSerializer.SerializeToElement</c> 写出，<c>identity</c>（<c>ProjectPipelineIdentity</c> 记录）的键为声明名
    /// <c>SessionId</c>、<c>RequestId</c>、<c>SceneRevision</c>、<c>SourceSha256</c>（结果帧用 Web 选项，为小驼峰）。
    /// </summary>
    private static string ProgressFrame(ActiveJob job, int percent, string text)
    {
        WorkerRequest request = job.Request;
        long revision = request.HasPayload("sceneRevision", out JsonElement r) && r.ValueKind == JsonValueKind.Number && r.TryGetInt64(out long n) ? n : 0;
        JsonElement? binding = job.ProgressBinding ??= RenderBinding(job.Spec?.Binding);
        return WorkerFrames.Response(request.RequestId, "progress", "Success", text, w =>
        {
            w.WriteStartObject();
            w.WriteNumber("percent", percent);
            w.WriteNumber("sceneRevision", revision);
            Field(w, binding, "authorityId", null);
            Field(w, binding, "plateEntityId", 0);
            Field(w, binding, "identity", null);
            Field(w, binding, "nativeRevision", null);
            w.WriteEndObject();
        });

        static void Field(Utf8JsonWriter w, JsonElement? binding, string name, int? plain)
        {
            w.WritePropertyName(name);
            if (binding is { } b && b.TryGetProperty(name, out JsonElement value))
            {
                if (name == "identity" && value.ValueKind == JsonValueKind.Object)
                {
                    w.WriteStartObject();
                    foreach (JsonProperty p in value.EnumerateObject())
                    {
                        w.WritePropertyName(p.Name.Length == 0 ? p.Name : char.ToUpperInvariant(p.Name[0]) + p.Name[1..]);
                        p.Value.WriteTo(w);
                    }

                    w.WriteEndObject();
                }
                else
                {
                    value.WriteTo(w);
                }
            }
            else if (plain is { } v)
            {
                w.WriteNumberValue(v);
            }
            else
            {
                w.WriteNullValue();
            }
        }
    }

    private static JsonElement? RenderBinding(Action<Utf8JsonWriter>? binding)
    {
        if (binding is null)
        {
            return null;
        }

        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            binding(w);
            w.WriteEndObject();
        }

        using var doc = JsonDocument.Parse(buffer.WrittenMemory);
        return doc.RootElement.Clone();
    }

    private void Finish(ActiveJob job, SliceVerdict verdict)
    {
        WorkerRequest request = job.Request;
        string outputPath = request.PayloadString("outputPath") ?? string.Empty;
        string? previewPath = request.PayloadString("previewOutputPath");
        lock (_gate)
        {
            if (job.State == JobState.Cancelled)
            {
                verdict = verdict with { Class = SliceClass.R4 };
            }
            else if (verdict.Class == SliceClass.R0)
            {
                if (Standalone)
                {
                    _toApp.Write(ProgressFrame(job, 90, SliceProgress.CollectingSliceResults));
                    if (!string.IsNullOrWhiteSpace(previewPath))
                    {
                        _toApp.Write(ProgressFrame(job, 95, SliceProgress.ExportingPreview));
                    }

                    _toApp.Write(ProgressFrame(job, 98, SliceProgress.SavingOutputFiles));
                }

                bool committed;
                string? collisionPath = null;
                try
                {
                    committed = WorkerSliceJob.Commit(verdict, outputPath, previewPath, out collisionPath);
                }
                catch (CommitRollbackException e)
                {
                    EndJob(job, JobState.Finished);
                    _log.Job(request.RequestId, request.Command, "commit_failed", verdict.ExitCode, [new WorkerReason("internal", "WORKER_COMMIT_ROLLBACK_FAILED", string.Empty, e.Message)], verdict.Fingerprint);
                    _toApp.Write(WorkerFrames.Response(request.RequestId, "result", "InternalError", "Output commit failed."));
                    return;
                }

                if (committed)
                {
                    EndJob(job, JobState.Finished);
                    _log.Job(request.RequestId, request.Command, "R0", verdict.ExitCode, verdict.Reasons, verdict.Fingerprint, verdict.Reuse);
                    // 出 tcoJob 时提交成功即留存作业（上限 1，取代此前的）；会话号取工程权威（project-slice）或请求 tco.sessionId。
                    Action<Utf8JsonWriter>? tcoJob = null;
                    if (Standalone && TcoJobStore.Emitting && verdict.TcoJob is { } captured)
                    {
                        if (TcoJobStore.Retain(job.Spec?.SessionId is { } sid && sid != Guid.Empty ? sid : TcoSessionId(request), captured, outputPath) is { } held)
                        {
                            tcoJob = w => TcoJobStore.WriteTcoJob(w, held.Job, held.Header, verdict.Calibration);
                        }
                    }

                    _toApp.Write(WorkerFrames.Response(request.RequestId, "result", "Success", null, w => WorkerSliceJob.WriteResult(w, request, outputPath, previewPath, verdict.Data, job.Spec?.Binding, verdict.TcoCalibration, tcoJob,
                        collisionPath)));
                    return;
                }

                verdict = verdict with { Class = SliceClass.R1, Reasons = [.. verdict.Reasons, new WorkerReason("internal", "WORKER_COMMIT_FAILED", string.Empty, "output commit failed and was rolled back")] };
            }

            switch (verdict.Class)
            {
                case SliceClass.R1 when _toUpstream is null:
                    EndJob(job, JobState.Finished);
                    _log.Job(request.RequestId, request.Command, "R1_refused", verdict.ExitCode, verdict.Reasons, verdict.Fingerprint);
                    (string refusal, string refusalData) = NoUpstreamRefusal(verdict.Reasons);
                    _toApp.Write(WorkerFrames.Response(request.RequestId, "result", "SliceFailed", refusal, w => w.WriteRawValue(refusalData)));
                    return;
                case SliceClass.R1:
                    job.State = JobState.Forwarded;
                    _log.Job(request.RequestId, request.Command, "R1", verdict.ExitCode, verdict.Reasons, verdict.Fingerprint);
                    _swallowAccepted.Add(request.Key);
                    _outstanding.Add(request.Key);
                    _toUpstream!.Write(request.Raw);
                    EndJob(job, JobState.Forwarded);
                    return;
                case SliceClass.R2:
                case SliceClass.R3:
                    EndJob(job, JobState.Finished);
                    _log.Job(request.RequestId, request.Command, verdict.Class.ToString(), verdict.ExitCode, verdict.Reasons, verdict.Fingerprint);
                    _toApp.Write(WorkerFrames.Response(
                        request.RequestId, "result", verdict.ReplyCode ?? "SliceFailed", verdict.Message ?? "Slicing was refused.", verdict.Data is { } data ? w => w.WriteRawValue(data) : null));
                    return;
                default:
                    EndJob(job, JobState.Cancelled);
                    _toApp.Write(WorkerFrames.Response(request.RequestId, "result", "Cancelled"));
                    return;
            }
        }
    }

    /// <summary>作业结束：我方结局留墓碑，清空在途槽，按到达顺序转发我方已代答的请求。须持锁调用。</summary>
    private void EndJob(ActiveJob job, JobState state)
    {
        job.State = state;
        if (state != JobState.Forwarded)
        {
            _tombstones.Add(job.Request.Key);
        }

        if (ReferenceEquals(_active, job))
        {
            _active = null;
            if (DocumentSessionHost.Enabled || job.Spec is not null)
            {
                if (state == JobState.Forwarded)
                {
                    _sessionSliceKey = job.Request.Key;
                }
                else
                {
                    DocumentSessionHost.Session.EndOperation();
                }
            }
        }

        while (_held.Count > 0)
        {
            string line = _held.Dequeue();
            WorkerRequest? held = WorkerFrames.ParseRequest(line);
            if (held is not null)
            {
                _outstanding.Add(held.Key);
            }

            _toUpstream!.Write(line);
        }
    }

    /// <summary>
    /// 判定中的我方作业由我方取消且不再转原版；已转原版的转发；墓碑按已完成作业应答。
    /// 应答照原版带 <c>delivered</c>：只有在途未提交的作业被通知停止时为 true。
    /// </summary>
    private void Cancel(WorkerRequest request)
    {
        string? job = request.PayloadString("jobId");
        string? key = job is null ? null : WorkerFrames.KeyOf(job);
        lock (_gate)
        {
            if (key is not null && _active is { State: JobState.Judging or JobState.Cancelled } active && string.Equals(active.Request.Key, key, StringComparison.Ordinal))
            {
                active.State = JobState.Cancelled;
                active.Cancellation.Cancel();
                _toApp.Write(CancelReply(request, delivered: true));
                return;
            }

            if (key is not null && _tombstones.Contains(key))
            {
                _toApp.Write(CancelReply(request, delivered: false));
                return;
            }
        }

        // 文档会话的 import 由我方取消，在途的被通知停止即 delivered = true；独立运行时同样先查；
        // 在分流锁之外调用，免与导入线程的锁次序相反。
        if (key is not null && DocumentSessionHost.TryCancel(key))
        {
            _toApp.Write(CancelReply(request, delivered: true));
            return;
        }

        if (Standalone)
        {
            // 别的作业都不在这里运行；照原版回 Success，delivered = false（没有运行中的操作被通知停止）。
            // 作业号照原版核：缺 jobId、不是字符串、不是 GUID → InvalidArgument；全零 → InvalidArgument、无消息。
            if (CancelJobIdRefused(request) is { } refused)
            {
                _toApp.Write(refused);
                return;
            }

            _toApp.Write(CancelReply(request, delivered: false));
            return;
        }

        Forward(request.Raw, request);
    }

    private static string? CancelJobIdRefused(WorkerRequest request)
    {
        if (!request.HasPayload("jobId", out JsonElement id))
        {
            return WorkerFrames.Response(request.RequestId, "result", "InvalidArgument", "The given key was not present in the dictionary.");
        }

        if (id.ValueKind != JsonValueKind.String)
        {
            return WorkerFrames.Response(request.RequestId, "result", "InvalidArgument",
                "The requested operation requires an element of type 'String', but the target element has type '" + id.ValueKind + "'.");
        }

        if (!id.TryGetGuid(out Guid parsed))
        {
            return WorkerFrames.Response(request.RequestId, "result", "InvalidArgument", "One of the identified items was in an invalid format.");
        }

        return parsed == Guid.Empty ? WorkerFrames.Response(request.RequestId, "result", "InvalidArgument") : null;
    }

    private static string CancelReply(WorkerRequest request, bool delivered) =>
        WorkerFrames.Response(request.RequestId, "result", "Success", null, w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("delivered", delivered);
            w.WriteEndObject();
        });

    private void CancelActive(bool wait)
    {
        Task? task = null;
        lock (_gate)
        {
            if (_active is { } active)
            {
                if (active.State == JobState.Judging)
                {
                    active.State = JobState.Cancelled;
                    active.Cancellation.Cancel();
                }

                task = active.Task;
            }
        }

        if (wait && task is not null)
        {
            try
            {
                task.Wait(TimeSpan.FromSeconds(30));
            }
            catch (AggregateException)
            {
            }
        }

        DocumentSessionHost.CancelAll(wait);
    }

    /// <summary>原版应答 → 应用：result 帧结清待应答表；回退作业的首帧 accepted 吞掉；原版退出时标记并唤醒等待者。</summary>
    private void PumpUpstream()
    {
        try
        {
            string? line;
            while ((line = _upstream!.ReadLine()) is not null)
            {
                (string? key, string? kind) = WorkerFrames.PeekResponse(line);
                lock (_gate)
                {
                    if (key is not null && string.Equals(kind, "accepted", StringComparison.Ordinal) && _consumeOnAccepted.Remove(key))
                    {
                        _reservations.Remove(key);
                    }

                    if (key is not null && string.Equals(kind, "accepted", StringComparison.Ordinal) && _swallowAccepted.Remove(key))
                    {
                        continue;
                    }

                    // 我方代发的 tco-job-release（文档会话）：requestId 由我方生成，不与应用请求或上面的代答表相交。
                    if (key is not null && string.Equals(kind, "result", StringComparison.Ordinal) && _abandonedReleases.Remove(key, out string? lateJob))
                    {
                        if (string.Equals(WorkerFrames.ErrorCodeOf(line), "Success", StringComparison.Ordinal) && string.Equals(_upstreamJobId, lateJob, StringComparison.Ordinal))
                        {
                            _upstreamJobId = null;
                        }

                        continue;
                    }

                    if (key is not null && string.Equals(kind, "result", StringComparison.Ordinal) && _internalReplies.ContainsKey(key))
                    {
                        // 交给等待者，不转应用。
                        _internalReplies[key] = WorkerFrames.ErrorCodeOf(line) ?? "ProtocolMismatch";
                        Monitor.PulseAll(_gate);
                        continue;
                    }

                    if (key is not null && _swallowReply.Contains(key))
                    {
                        // 我方已代答的请求（set-language）：原版的应答不转给应用。
                        if (string.Equals(kind, "result", StringComparison.Ordinal))
                        {
                            _swallowReply.Remove(key);
                            if (_outstanding.Remove(key))
                            {
                                Monitor.PulseAll(_gate);
                            }
                        }

                        continue;
                    }

                    if (key is not null && string.Equals(kind, "result", StringComparison.Ordinal))
                    {
                        if (_identityReplies.Remove(key))
                        {
                            line = WorkerIdentity.Annotate(line);
                        }

                        if (_reservationReplies.Remove(key) && WorkerFrames.PeekReservation(line) is { } reservation)
                        {
                            _reservations[reservation.JobKey] = reservation;
                        }

                        _swallowAccepted.Remove(key);
                        _consumeOnAccepted.Remove(key);
                        if (string.Equals(_sessionSliceKey, key, StringComparison.Ordinal))
                        {
                            _sessionSliceKey = null;
                            _upstreamJobId = WorkerFrames.TcoJobId(line) ?? _upstreamJobId;
                            DocumentSessionHost.Session.EndOperation();
                        }

                        if (_outstanding.Remove(key))
                        {
                            Monitor.PulseAll(_gate);
                        }
                    }

                    _toApp.Write(line);
                }
            }
        }
        catch (IOException)
        {
        }
        finally
        {
            lock (_gate)
            {
                _upstreamGone = true;
                if (_sessionSliceKey is not null)
                {
                    _sessionSliceKey = null;
                    DocumentSessionHost.Session.EndOperation();
                }

                Monitor.PulseAll(_gate);
            }

            _log.Event("upstream_exit", "reference worker output closed");
            CancelActive(wait: true);
            _upstreamExited();
        }
    }

    private const string NoNativeEngine = "No native engine is loaded: this SliceCore worker runs without the reference worker.";

    private void WriteStandaloneHello(Utf8JsonWriter w)
    {
        w.WriteStartObject();
        w.WriteNumber("protocolVersion", WorkerFrames.ProtocolVersion);
        w.WriteString("kernel", "slicecore");
        w.WriteNumber("workerPid", Environment.ProcessId);
        w.WriteString("workerGeneration", _generation.ToString("D"));
        w.WriteBoolean("nativeReady", false);
        w.WriteString("nativeError", "NativeUnavailable");
        w.WriteString("nativeMessage", NoNativeEngine);
        w.WriteNull("engineIdentity");
        w.WriteNull("coreManifestSha256");
        w.WriteNull("bridgeSha256");
        w.WriteNull("resourcesSha256");
        w.WriteNull("sourceProvenanceVerified");
        if (Environment.GetEnvironmentVariable("ORCA_PROFILE_DATA_DIR") is { } profile)
        {
            w.WriteString("profileDataDirectory", profile);
        }
        else
        {
            w.WriteNull("profileDataDirectory");
        }

        w.WritePropertyName("sliceCore");
        WorkerIdentity.Write(w, standalone: true);
        w.WriteEndObject();
    }

    /// <summary>
    /// 独立运行时转不出去的请求：回 <c>Unsupported</c>。解析不出的帧照原版回 requestId 为零的错误应答
    /// （协议版本不对为 <c>ProtocolMismatch</c>，其余为 <c>InvalidArgument</c>）。
    /// </summary>
    private void ReplyUnsupported(string line, WorkerRequest? request)
    {
        if (request is not null)
        {
            _toApp.Write(WorkerFrames.Response(request.RequestId, "result", "Unsupported",
                "The command " + request.Command + " is not available: this SliceCore worker runs without the reference worker."));
            return;
        }

        string code = "InvalidArgument";
        string requestId = Guid.Empty.ToString("D");
        try
        {
            using var doc = JsonDocument.Parse(line);
            // 照原版：帧能读成请求（requestId 是 GUID）而校验不过时回带原 requestId（属性名照 Web 缺省不分大小写）。
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (JsonProperty property in doc.RootElement.EnumerateObject())
                {
                    if (string.Equals(property.Name, "requestId", StringComparison.OrdinalIgnoreCase)
                        && !(doc.RootElement.TryGetProperty("protocolVersion", out JsonElement pv) && pv.ValueKind != JsonValueKind.Number)
                        && WorkerFrames.TryString(property.Value) is { } text && Guid.TryParse(text, out Guid parsed))
                    {
                        requestId = parsed.ToString("D");
                    }
                }
            }

            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("protocolVersion", out JsonElement v)
                && !(v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int version) && version == WorkerFrames.ProtocolVersion))
            {
                code = "ProtocolMismatch";
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException) // 孤立代理项：属性名读不成字符串时抛 InvalidOperationException
        {
            requestId = Guid.Empty.ToString("D"); // 原版此时整帧读不成，回 requestId 为零
        }

        _toApp.Write(WorkerFrames.Response(requestId, "result", code, "Invalid or incompatible request."));
    }

    /// <summary>
    /// 独立运行的拒绝：消息为 <c>E-WRK-NO-UPSTREAM</c>（参数取第一条回退原因），<c>data</c> 照 R2 / R3 错误应答的形状带
    /// <c>error</c>（码、英文、<c>message_id</c>、<c>params</c>）与 <c>reasons</c>（判定原因，取自报告的带消息号与参数）。
    /// </summary>
    private static (string Message, string Data) NoUpstreamRefusal(IReadOnlyList<WorkerReason> reasons)
    {
        WorkerReason? first = reasons.Count > 0 ? reasons[0] : null;
        string? sentence = first?.Message;
        // 原因码：取自报告的原因为消息号去掉变体后缀（Key 是相关的键名，不是码）；Worker 自己合成的原因没有消息号，码在 Key。
        string? reasonCode = first?.Key;
        if (first is { MessageId: { } id } && sentence is not null)
        {
            reasonCode = id.IndexOf('.', StringComparison.Ordinal) is var dot and >= 0 ? id[..dot] : id;

            string frame = reasonCode + ": ";
            if (sentence.StartsWith(frame, StringComparison.Ordinal))
            {
                sentence = sentence[frame.Length..];
            }
        }

        string? more = reasons.Count > 1 ? (reasons.Count - 1).ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        SlicerNet.Core.Messages.MessageText text = SlicerNet.Core.Messages.MessageTable.Text(
            "E-WRK-NO-UPSTREAM", ("code", reasonCode), ("reason", sentence), ("more", more));
        var buffer = new System.Buffers.ArrayBufferWriter<byte>(512);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteStartObject("error");
            w.WriteString("code", text.Code);
            w.WriteString("message", text.Text);
            w.WriteString("message_id", text.Code);
            WriteParams(w, text.Params);
            w.WriteEndObject();
            w.WriteStartArray("reasons");
            foreach (WorkerReason r in reasons)
            {
                w.WriteStartObject();
                w.WriteString("category", r.Category);
                w.WriteString("key", r.Key);
                w.WriteString("value", r.Value);
                w.WriteString("message", r.Message);
                if (r.MessageId is not null)
                {
                    w.WriteString("message_id", r.MessageId);
                }

                if (r.Params is { Count: > 0 })
                {
                    w.WriteStartObject("params");
                    foreach (KeyValuePair<string, string> p in r.Params)
                    {
                        w.WriteString(p.Key, p.Value);
                    }

                    w.WriteEndObject();
                }

                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        return (text.Text, System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan));

        static void WriteParams(Utf8JsonWriter w, IReadOnlyList<SlicerNet.Core.Messages.MessageArg> args)
        {
            w.WriteStartObject("params");
            foreach (SlicerNet.Core.Messages.MessageArg a in args)
            {
                if (a.Value is not null)
                {
                    w.WriteString(a.Name, a.Value);
                }
            }

            w.WriteEndObject();
        }
    }

    private static void TryDelete(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed class ActiveJob(WorkerRequest request)
    {
        public WorkerRequest Request { get; } = request;

        public CancellationTokenSource Cancellation { get; } = new();

        public JobState State { get; set; } = JobState.Judging;

        public Task? Task { get; set; }

        /// <summary>命令处理器交来的作业（<see cref="AcceptSliceJob"/>）；<c>slice</c> 为 null。</summary>
        public SliceJobSpec? Spec { get; init; }

        /// <summary>进度帧用的绑定字段（<see cref="Spec"/> 的 Binding 写成的对象），首次写进度帧时求出。</summary>
        public JsonElement? ProgressBinding { get; set; }
    }
}
