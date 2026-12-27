using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-paint-export</c>：一块盘派生场景的多色涂色导出（<c>orca-paint/1</c>，下标为盘内下标；同模型模式 <c>paint-export</c> 的整场景导出）。内联：
/// Busy → 绑定 → <c>plateEntityId</c> → 载荷（<c>outputPath</c> 为合法绝对路径且不是受保护输入，否则 InvalidArgument "Invalid or protected paint output path."）→ 派生 → 写出。
/// 可选 <c>effective</c>（契约 <c>bool</c>，缺省 false）为 true 时只写多色通道、串取有效涂色。data 为 <c>{authorityId, identity, publishedSceneRevision,
/// nativeRevision, plateEntityId, outputPath}</c>。
/// </summary>
internal sealed class ProjectPaintExportCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability("project-paint-export", "paint of a plate of a SliceCore project authority (orca-paint/1)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectPaintExportCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        if (ProjectCommandSupport.ReplyIfBusy(request, context) || ProjectCommandSupport.Bind(request, context) is not { } authority
            || ProjectCommandSupport.PlateId(request, context, offPlate: true) is not { } plate)
        {
            return true;
        }

        if (ProjectCommandSupport.ReplyIfRefused(request, context, ProjectContract.WorkerPaintInput))
        {
            return true;
        }

        string? output = ProjectCommandSupport.OutputPath(request, absolute: true, out bool typeError);
        if (typeError)
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", ProjectCommandSupport.PayloadText("outputPath"));
            return true;
        }

        if (output is null)
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", "Invalid or protected paint output path.");
            return true;
        }

        if (ProjectCommandSupport.Derive(request, context, authority, plate, out _) is not { } derived)
        {
            return true;
        }

        try
        {
            bool effective = ProjectCommandSupport.Find(request.Payload, "effective") is { ValueKind: JsonValueKind.True };
            File.WriteAllBytes(output, PaintEdit.Export(derived, -1, -1, effective));
        }
        catch (PaintException e)
        {
            ProjectCommandSupport.Reply(request, context, e.Code, e.Message);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 同模型模式 paint-export 的写出失败（PaintCommand.Write）。
            ProjectCommandSupport.Reply(request, context, "IoError", "Paint output cannot be written");
            return true;
        }

        ProjectCommandSupport.Reply(request, context, SessionOutcome.Success, null, w =>
        {
            w.WriteStartObject();
            ProjectCommandSupport.WriteBinding(w, authority.Id, authority.Identity, authority.PublishedSceneRevision, derived.Revision);
            w.WriteNumber("plateEntityId", plate);
            w.WriteString("outputPath", output);
            w.WriteEndObject();
        });
        return true;
    }
}
