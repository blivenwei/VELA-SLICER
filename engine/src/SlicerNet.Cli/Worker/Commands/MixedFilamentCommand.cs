using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Config;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>mixed-filament-describe</c> / <c>mixed-filament-preview</c>：读会话（或给定配置）的混色配方状态，preview 在副本上预演一次编辑；应答为状态对象本身。
/// 检查次序照原版 Worker〔RC2 WorkerHost.MixedFilament.cs〕：忙 → 载荷形状 → 查询（<see cref="MixedFilamentEdit"/>）。
/// </summary>
internal sealed class MixedFilamentQueryCommand(string command, bool preview) : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability(command, CommandHandling.Self, "document session: mixed filament recipes from SliceCore's session");

    [ModuleInitializer]
    internal static void Register()
    {
        WorkerCommandRegistry.Add(new MixedFilamentQueryCommand("mixed-filament-describe", false));
        WorkerCommandRegistry.Add(new MixedFilamentQueryCommand("mixed-filament-preview", true));
    }

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!DocumentSessionHost.Enabled)
        {
            return false;
        }

        if (DocumentSessionHost.ReplyIfBusy(request, context))
        {
            return true;
        }

        if (!MixedFilamentEdit.ValidQuery(request.Payload, preview))
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", MixedFilamentEdit.QueryShapeMessage);
            return true;
        }

        (SessionOutcome r, byte[]? state) = MixedFilamentEdit.Query(DocumentSessionHost.Session.Current, request.Payload);
        if (!r.Succeeded)
        {
            DocumentSessionHost.Reply(request, context, r.ErrorCode, r.Message);
            return true;
        }

        DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null, w => w.WriteRawValue(state!));
        return true;
    }
}

/// <summary>
/// <c>mixed-filament-edit</c>：改混色配方或重映射模型引用，写 owned 3MF 后换入；应答 <c>{state, sceneValidation}</c>。检查次序照原版 Worker〔RC2 WorkerHost.MixedFilament.cs〕。
/// 同步设备配方时按改过的选择请求重新组合预设（<see cref="PresetSelection.Select"/>）。
/// </summary>
internal sealed class MixedFilamentEditCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability =>
        DocumentSessionHost.Capability("mixed-filament-edit", CommandHandling.Self, "document session: edits mixed filament recipes in SliceCore's session");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new MixedFilamentEditCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!DocumentSessionHost.Enabled)
        {
            return false;
        }

        if (DocumentSessionHost.ReplyIfBusy(request, context))
        {
            return true;
        }

        if (MixedFilamentEdit.ParseEditPath(request.Payload, out string? shape) is not { } ownedPath)
        {
            DocumentSessionHost.Reply(request, context, "InvalidArgument", shape);
            return true;
        }

        // 同原版：留存作业在编辑之前释放，被拒的编辑同样释放。
        if (DocumentSessionHost.ReleaseUpstreamJobs() is { } failed)
        {
            DocumentSessionHost.Reply(request, context, "Busy", failed);
            return true;
        }

        DocumentSession session = DocumentSessionHost.Session;
        DocumentState cur = session.Current;
        SessionOutcome r = MixedFilamentEdit.Apply(cur, request.Payload.GetProperty("edit"), (s, selection, json) => Select(context, s, selection, json));
        if (!r.Succeeded)
        {
            DocumentSessionHost.Reply(request, context, r.ErrorCode, r.Message);
            return true;
        }

        // 换入之前写 owned 3MF（G4）：写失败回 IoError，状态不变，写出器不留文件。
        if (DocumentSessionHost.WriteOwned(r.State!, ownedPath, System.Threading.CancellationToken.None, out _, out DocumentSessionHost.OwnedRegistration? written) is { } writeFailed)
        {
            DocumentSessionHost.Reply(request, context, "IoError", writeFailed);
            return true;
        }

        if (!session.TryCommit(cur.Revision, r.State!, out DocumentState committed))
        {
            DocumentSessionHost.DiscardOwned(written!); // 未发布：撤销登记并删文件（G4）
            DocumentSessionHost.Reply(request, context, "Busy", DocumentSessionHost.BusyMessage);
            return true;
        }

        byte[]? state = MixedFilamentEdit.CurrentState(committed);
        DocumentSessionHost.Reply(request, context, SessionOutcome.Success, null, w =>
        {
            w.WriteStartObject();
            written!.WriteSha(w);
            w.WritePropertyName("state");
            if (state is null)
            {
                w.WriteNullValue();
            }
            else
            {
                w.WriteRawValue(state);
            }

            w.WritePropertyName("sceneValidation");
            SceneValidation.WriteValue(w, committed);
            w.WriteEndObject();
        });
        return true;
    }

    private static SessionOutcome Select(WorkerCommandContext context, DocumentState s, PresetSelectionRequest selection, string json)
    {
        if (PresetCommandSupport.Library(context) is not { } library)
        {
            return SessionOutcome.Fail("ConfigurationInvalid", PresetCommandSupport.NoResources);
        }

        try
        {
            return PresetSelection.Select(s, selection, json, library.Vendor(selection.Vendor), SessionResources.FlushDataDir);
        }
        catch (PresetLibraryException e)
        {
            return SessionOutcome.Fail("ConfigurationInvalid", e.Message);
        }
    }
}
