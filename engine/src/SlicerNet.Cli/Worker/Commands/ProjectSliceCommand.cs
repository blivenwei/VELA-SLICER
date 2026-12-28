using System;
using System.Buffers;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Linq;
using System.Threading;
using SlicerNet.Core.Mdl.ThreeMf.Write;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-slice</c>：切工程权威的一块盘。受理前照应用 Worker：Busy（message 为 null）→ 绑定 → <c>plateEntityId</c>（0 回 InvalidArgument、无 message）→ 载荷 →
/// 场景修订号与两个输出路径（"Invalid published scene revision or output path."）→ 输出预留核对 → accepted。
/// 受理后：释放留存作业 → 派生该盘（<see cref="ProjectLoad.Derive"/>）→ 交模型模式 <c>slice</c> 同一条切片路径（<see cref="WorkerSliceJob.Judge"/>：派生盘平移到盘原点为
/// 0、写成暂存 3MF，有效配置作 <c>configurationJson</c>，请求的 <c>tco</c> 原样）。
/// 应答同普通 slice，另带 <c>authorityId</c>、<c>identity</c>、<c>nativeRevision</c>、<c>plateEntityId</c>。只在独立运行时自处理；有原版时转发。
/// </summary>
internal sealed class ProjectSliceCommand : IWorkerCommand
{
    private const string Command = "project-slice";

    /// <summary>原版逐字。</summary>
    private const string InvalidSlice = "Invalid published scene revision or output path.";

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(Command, "slices a plate of a SliceCore project authority (accepted, cancellable; same slice path and verdicts as slice)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectSliceCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone || context.AcceptSliceJob is not { } accept)
        {
            return false;
        }

        // 原版 NativeBusy：切片作业或会话长操作在途。
        if (context.SliceJobActive?.Invoke() == true)
        {
            ProjectCommandSupport.Reply(request, context, "Busy", null);
            return true;
        }

        if (ProjectCommandSupport.ReplyIfBusy(request, context) || ProjectCommandSupport.Bind(request, context) is not { } authority
            || ProjectCommandSupport.PlateId(request, context) is not { } plate)
        {
            return true;
        }

        ulong revision = authority.NativeRevision;
        if (ProjectCommandSupport.ReplyIfRefused(request, context, ProjectContract.WorkerSliceInput))
        {
            return true;
        }

        if (!ProjectCommandSupport.TryInt64(request.Payload, "sceneRevision", 0, nullable: false, out long sceneRevision, out _, out string? bad)
            || !ProjectCommandSupport.TryString(request.Payload, "outputPath", out string? output, out bad)
            || !ProjectCommandSupport.TryString(request.Payload, "previewOutputPath", out string? preview, out bad)
            || (ProjectCommandSupport.Find(request.Payload, "tco") is { ValueKind: not (JsonValueKind.Object or JsonValueKind.Null) } && (bad = "tco") is not null))
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", ProjectCommandSupport.PayloadText(bad!));
            return true;
        }

        if (sceneRevision != authority.PublishedSceneRevision || !Usable(output) || (preview is not null && !Usable(preview)))
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", InvalidSlice);
            return true;
        }

        JsonElement? tco = ProjectCommandSupport.Find(request.Payload, "tco") is { ValueKind: JsonValueKind.Object } t ? t.Clone() : null;

        // G-code 缩略图（我方扩展字段）：原样交模型模式 slice 的同一核对（WorkerSliceJob）。
        JsonElement? thumbnails = ProjectCommandSupport.Find(request.Payload, "gcodeThumbnails") is { ValueKind: not JsonValueKind.Null } g ? g.Clone() : null;

        // 尺寸校准套用表：物体号为工程物体号，派生盘之后换成暂存场景的序号；缺失或 null 为不带表。
        JsonElement? dimensionCalibration = ProjectCommandSupport.Find(request.Payload, "dimensionCalibration") is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } dc ? dc.Clone() : null;

        // 作业机制按规范字段名读预留路径与 sceneRevision（载荷不分大小写）：交规范化的请求，requestId 与原文不变。
        WorkerRequest job = Normalized(request, sceneRevision, output!, preview);
        accept(job, new SliceJobSpec(
            (stage, cancel) => Judge(request, authority, revision, plate, sceneRevision, output!, preview, tco, thumbnails, dimensionCalibration, stage, cancel),
            w =>
            {
                w.WriteString("authorityId", authority.Id.ToString("D"));
                w.WritePropertyName("identity");
                ProjectCommandSupport.WriteIdentity(w, authority.Identity);
                w.WriteNumber("nativeRevision", revision);
                w.WriteNumber("plateEntityId", plate);
            }) { SessionId = authority.Identity.SessionId });
        return true;
    }

    /// <summary>规范化的请求：载荷只有作业机制要读的 <c>outputPath</c>、<c>previewOutputPath</c>、<c>sceneRevision</c>（规范字段名）。</summary>
    private static WorkerRequest Normalized(WorkerRequest request, long sceneRevision, string output, string? preview)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("outputPath", output);
            if (preview is not null)
            {
                w.WriteString("previewOutputPath", preview);
            }

            w.WriteNumber("sceneRevision", sceneRevision);
            w.WriteEndObject();
        }

        using JsonDocument doc = JsonDocument.Parse(buffer.WrittenMemory);
        return request with { Payload = doc.RootElement.Clone() };
    }

    /// <summary>原版 <c>ValidPath</c> 且不是受保护输入。</summary>
    private static bool Usable(string? path)
    {
        if (!ProjectCommandSupport.ValidPath(path))
        {
            return false;
        }

        try
        {
            return !DocumentSessionHost.IsOwnedPath(Path.GetFullPath(path!));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>受理后的判定（作业线程）：派生该盘，按模型模式 <c>slice</c> 的同一条路径切片。</summary>
    private static SliceVerdict Judge(WorkerRequest request, ProjectAuthority authority, ulong revision, ulong plate, long sceneRevision, string output, string? preview,
        JsonElement? tco, JsonElement? thumbnails, JsonElement? dimensionCalibration, string stage, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();

        // 上一作业先释放（原版 ReleaseRetainedJob("next slice")）；独立运行不留存作业，为空操作。
        if (DocumentSessionHost.ReleaseUpstreamJobs() is { } released)
        {
            return Refused("Busy", "Retained TCO job release failed (next slice): " + released);
        }

        // 原生派生入口核对修订号：受理期间编辑命令回 Busy，修订号不会变；变了照原版回其文字。
        DocumentState current = authority.Session.Current;
        if (current.Revision != revision)
        {
            return Refused("InvalidArgument", "Project revision conflict or missing revision output");
        }

        if (ProjectLoad.Derive(current, authority.Facts, plate, out string code, out string? message, out ProjectPlatePlan? plan) is not { } derived)
        {
            return Refused(code, message);
        }

        // 派生失败的贴花对象拒切：对象里是上一次成功的派生零件，与贴花不符。
        if (DecalDerivation.SliceError(derived) is { } decalFailed)
        {
            return Refused("ConfigurationInvalid", decalFailed);
        }

        // 原版派生的 Context 带 plate_origin；本库平移到原点为 0 的床（同场景检查，ValidationView），按会话自写的写法写成暂存 3MF 并按会话自写的输入切片（不比床）。
        // 暂存 3MF 只有这一块盘，盘记录照写（盘级键由切片路径从盘记录读，与模型模式的 owned 3MF 相同）。层高曲线、高度范围等按对象序号存的条目（按 SourceObject 改号）与该盘的逐层自定义 G-code（写为第 1 盘）照带；源包其余条目不带。
        DocumentState view = ProjectLoad.ValidationView(derived, plan!) with { Plates = [ProjectLoad.FindPlate(current, plate)!] };
        string dir = Path.Combine(stage, "project");
        Directory.CreateDirectory(dir);
        string model = Path.Combine(dir, "plate.3mf");
        ThreeMfPackageWriter.Write(view, DocumentSessionHost.StagingGenerator, model, PartPolicyTable.Geometry().Add(StagedPlatePolicy), null, true, false, System.IO.Compression.CompressionLevel.Fastest, System.Threading.CancellationToken.None,
            PackageUse.EngineOnly);
        if (new FileInfo(model).Length is var modelBytes && modelBytes > DocumentImport.MaxFileBytes)
        {
            // 暂存包超过一个字节数组的容量（约 2 GB）读不进来：回同 import 的"文件太大"（负责人 2026-12-18 选甲撤掉 500 MB 后只剩这一项）。
            return Refused("Unsupported", DocumentImport.FileTooLarge(modelBytes));
        }

        byte[] bytes = File.ReadAllBytes(model);
        string configuration = Encoding.UTF8.GetString(derived.Config.ToJson());

        var buffer = new ArrayBufferWriter<byte>(4096);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("protocolVersion", WorkerFrames.ProtocolVersion);
            w.WriteString("requestId", request.RequestId);
            w.WriteString("command", "slice");
            w.WriteStartObject("payload");
            w.WriteString("inputPath", model);
            w.WriteString("configurationJson", configuration);
            w.WriteString("outputPath", output);
            if (preview is not null)
            {
                w.WriteString("previewOutputPath", preview);
            }

            w.WriteNumber("sceneRevision", sceneRevision);

            // 生成行的软件名与版本：同模型模式（应用经 worker --software-name / --software-version 给出，DocumentSessionHost.Generator）。
            if (DocumentSessionHost.Enabled)
            {
                GeneratorIdentity g = DocumentSessionHost.Generator;
                if (SliceOptions.IsSoftwareText(g.ApplicationName, allowSpace: true, SliceOptions.MaxSoftwareName))
                {
                    w.WriteString("softwareName", g.ApplicationName);
                }

                if (SliceOptions.IsSoftwareText(g.ApplicationVersion, allowSpace: false, SliceOptions.MaxSoftwareVersion))
                {
                    w.WriteString("softwareVersion", g.ApplicationVersion);
                }
            }

            if (tco is { } t)
            {
                w.WritePropertyName("tco");
                t.WriteTo(w);
            }

            if (thumbnails is { } pictures)
            {
                w.WritePropertyName("gcodeThumbnails");
                pictures.WriteTo(w);
            }

            w.WriteEndObject();
            w.WriteEndObject();
        }

        WorkerRequest slice = WorkerFrames.ParseRequest(Encoding.UTF8.GetString(buffer.WrittenSpan))
            ?? throw new InvalidOperationException("internal error: project slice request could not be built");
        // Worker 侧唯一的物体映射：派生视图的物体次序即暂存场景的物体序号；每项记工程物体号与它在工程摘要中的序号（同原版 WithObjectIndices）。尺寸校准表按同一份映射改号，应答写出时换回一次。
        var staged = new System.Collections.Generic.List<(ulong Id, int SummaryIndex)>(view.Objects.Length);
        foreach (DocumentObject o in view.Objects)
        {
            int at = -1;
            for (int i = 0; i < current.Objects.Length; i++)
            {
                if (current.Objects[i].Id == o.Id)
                {
                    at = i;
                    break;
                }
            }

            staged.Add((o.Id, at));
        }

        return WorkerSliceJob.Judge(slice, stage, cancel, bytes, sessionOwnedInput: true, project: ProjectObjectMap.ForProject(staged, dimensionCalibration),
            memory: new SliceMemorySlot(new SliceMemoryStore.Key(authority.Id, plate)));
    }

    /// <summary>
    /// 暂存一盘 3MF 的收尾策略（排在 <see cref="PartPolicyTable.Geometry"/> 之后）：认领其余全部源包条目，只照原文写 Prusa 的 <c>custom_gcode_per_print_z.xml</c>（不分盘）。
    /// 该盘的逐层自定义 G-code 由几何层的 <see cref="CustomGcodeParts"/> 从会话的盘记录写（盘号 1）；工程配置等其余条目不拷贝（切片配置由 <c>configurationJson</c> 给出）。
    /// </summary>
    /// <summary>暂存一盘 3MF 的收尾策略（热床即时检查同用，<see cref="SessionBedTypeCheck"/>）。</summary>
    internal static IPartPolicy StagedPlatePolicy { get; } = new StagedPlateParts();

    private sealed class StagedPlateParts : IPartPolicy
    {
        private const string PrusaPerZ = "Metadata/prusa_slicer_custom_gcode_per_print_z.xml";

        public string Name => "staged-plate";

        public bool Claims(string entryName) => true;

        public void Write(PackageWriteContext context)
        {
            if (context.TryReadSourceEntry(PrusaPerZ, out byte[] perZ))
            {
                context.AddEntry(PrusaPerZ, perZ);
            }
        }
    }

    /// <summary>受理后的拒绝：照原版回其码与文字（不回退）。</summary>
    private static SliceVerdict Refused(string code, string? message) =>
        new(SliceClass.R3, null, [new WorkerReason("input", code, string.Empty, message ?? string.Empty)], message) { ReplyCode = code };
}
