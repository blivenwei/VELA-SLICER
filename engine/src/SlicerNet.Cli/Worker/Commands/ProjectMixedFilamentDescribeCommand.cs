using System;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-mixed-filament-describe</c> 与 <c>project-mixed-filament-preview</c>：读工程的混色配方状态，preview 在副本上预演一次编辑；只读，不加修订号。内联，次序与文字照应用
/// Worker〔WorkerHost.MixedFilament.cs〕：
/// Busy（message 为 null）→ 载荷 ≤ 262144 字节、字段恰为 <c>{sessionId, authorityId, expectedNativeRevision[, edit]}</c> → 类型 → 绑定（不查
/// <c>publishedSceneRevision</c>）→ 原生（<see cref="MixedFilamentEdit.ProjectQuery"/>）。data 为状态对象本身。
/// </summary>
internal sealed class ProjectMixedFilamentQueryCommand(string command, bool preview) : IWorkerCommand
{
    /// <summary>原版 <c>MixedFilamentProtocol.MaximumBytes</c>。</summary>
    private const int MaximumBytes = 262144;

    private static readonly string[] DescribeFields = ["sessionId", "authorityId", "expectedNativeRevision"];
    private static readonly string[] PreviewFields = ["sessionId", "authorityId", "expectedNativeRevision", "edit"];

    public WorkerCommandCapability Capability { get; } = ProjectCommandSupport.Capability(command, preview
        ? "previews one mixed filament recipe edit on a SliceCore project authority (read-only)"
        : "mixed filament recipes of a SliceCore project authority (read-only)");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectMixedFilamentQueryCommand("project-mixed-filament-describe", false));

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        if (ProjectCommandSupport.ReplyIfBusy(request, context))
        {
            return true;
        }

        JsonElement p = request.Payload;
        if (p.ValueKind != JsonValueKind.Object || Encoding.UTF8.GetByteCount(p.GetRawText()) > MaximumBytes
            || !ProjectEditCommandSupport.ExactFields(p, preview ? PreviewFields : DescribeFields))
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", "Mixed project query requires exact authority binding.");
            return true;
        }

        if (ProjectCommandSupport.ReplyIfRefused(request, context, ProjectContract.AuthorityRequest))
        {
            return true;
        }

        if (!ProjectCommandSupport.TryGuid(p, "sessionId", out Guid session, out string? bad)
            || !ProjectCommandSupport.TryGuid(p, "authorityId", out Guid id, out bad)
            || !ProjectCommandSupport.TryUInt64(p, "expectedNativeRevision", out ulong native, out bad))
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", ProjectCommandSupport.PayloadText(bad!));
            return true;
        }

        if (ProjectAuthorities.Bind(session, id, native) is not { } authority)
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", "Unknown mixed project authority or revision.");
            return true;
        }

        // 原生入口再核对修订号。
        DocumentState state = authority.Session.Current;
        if (state.Revision != native)
        {
            ProjectCommandSupport.Reply(request, context, "InvalidArgument", "Project revision conflict");
            return true;
        }

        (SessionOutcome r, byte[]? json) = MixedFilamentEdit.ProjectQuery(state, authority.Facts, preview ? p.GetProperty("edit") : null);
        if (!r.Succeeded)
        {
            ProjectCommandSupport.Reply(request, context, r.ErrorCode, r.Message);
            return true;
        }

        ProjectCommandSupport.ReplyBounded(request, context, w => w.WriteRawValue(json!, skipInputValidation: true));
        return true;
    }
}
