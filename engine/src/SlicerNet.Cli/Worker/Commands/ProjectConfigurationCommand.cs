using System.Runtime.CompilerServices;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-configuration</c>：一块盘的有效配置（组合结果 + 盘配置，去掉 <c>u1tco_machine_calibration</c>）。内联：Busy → 绑定 → <c>plateEntityId</c> → 有效配置。
/// data 为 <c>{authorityId, identity, publishedSceneRevision, nativeRevision, plateEntityId, configuration}</c>。
/// </summary>
internal sealed class ProjectConfigurationCommand : IWorkerCommand
{
    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability("project-configuration", "effective configuration of a plate of a SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectConfigurationCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        if (ProjectCommandSupport.ReplyIfBusy(request, context) || ProjectCommandSupport.Bind(request, context) is not { } authority
            || ProjectCommandSupport.PlateId(request, context) is not { } plate)
        {
            return true;
        }

        DocumentState state = authority.Session.Current;
        if (ProjectLoad.PlateConfiguration(state, authority.Facts, plate, out string code, out string? message) is not { } config)
        {
            ProjectCommandSupport.Reply(request, context, code, message);
            return true;
        }

        byte[] json = config.ToJson(serialized: true);
        ProjectCommandSupport.ReplyBounded(request, context, w =>
        {
            w.WriteStartObject();
            ProjectCommandSupport.WriteBinding(w, authority.Id, authority.Identity, authority.PublishedSceneRevision, state.Revision);
            w.WriteNumber("plateEntityId", plate);
            w.WritePropertyName("configuration");
            w.WriteRawValue(json, skipInputValidation: true);
            w.WriteEndObject();
        });
        return true;
    }
}
