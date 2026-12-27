using System.Runtime.CompilerServices;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-scene</c>：一块盘的派生场景摘要。内联：Busy → 绑定 → <c>plateEntityId</c> → 派生（<see cref="ProjectLoad.Derive"/>）→ 模型模式的场景摘要
/// （<see cref="SceneSummaryWriter"/>，下标为盘内下标，带 <c>object_id</c> / <c>volume_id</c> / <c>instance_id</c>）。data 为 <c>{authorityId,
/// identity, publishedSceneRevision, nativeRevision, plateEntityId, scene}</c>。
/// </summary>
internal sealed class ProjectSceneCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability("project-scene", "scene summary of a plate of a SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectSceneCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        if (ProjectCommandSupport.ReplyIfBusy(request, context) || ProjectCommandSupport.Bind(request, context) is not { } authority
            || ProjectCommandSupport.PlateId(request, context, offPlate: true) is not { } plate
            || ProjectCommandSupport.Derive(request, context, authority, plate, out _) is not { } derived)
        {
            return true;
        }

        byte[] scene = SceneSummaryWriter.Write(derived);
        ProjectCommandSupport.ReplyBounded(request, context, w =>
        {
            w.WriteStartObject();
            ProjectCommandSupport.WriteBinding(w, authority.Id, authority.Identity, authority.PublishedSceneRevision, derived.Revision);
            w.WriteNumber("plateEntityId", plate);
            w.WritePropertyName("scene");
            w.WriteRawValue(scene, skipInputValidation: true);
            w.WriteEndObject();
        });
        return true;
    }
}
