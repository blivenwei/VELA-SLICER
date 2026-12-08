using System;
using System.Runtime.CompilerServices;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-geometry-tools</c>：工程里一个对象（须单实例）的拆成对象 / 拆成部件 / 简化 / 布尔运算，实体 ID 取自摘要。照应用 Worker〔Orca.Worker/WorkerHost.GeometryTools.cs
/// HandleProjectGeometryTools〕
/// 与原生〔RC2 project_geometry_tools.inc <c>orca_project_geometry_tools_json</c>〕：Busy → 恰好八个字段 → 载荷 → 绑定形状、实体 ID 与选项 → 绑定 → 释放留存作业 →
/// 编辑（<see cref="ProjectGeomEdit.GeometryTools"/>）→ 提交 → 读回。内联。
/// </summary>
internal sealed class ProjectGeometryToolsCommand : IWorkerCommand
{
    private const string Command = "project-geometry-tools";

    private static readonly string[] Fields =
        ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "objectId", "instanceId", "options"];

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(Command, "splits, simplifies or booleans an object of a SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectGeometryToolsCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        ProjectGeomEditSupport.Inline(request, context, () => Handle(request));
        return true;
    }

    private static string Handle(WorkerRequest request)
    {
        JsonElement payload = request.Payload;
        if (!ProjectGeomEditSupport.ExactFields(payload, Fields))
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Project geometry tools require the exact authority binding, target entities and options.");
        }

        if (ProjectContract.GeometryToolsInput.Refusal(request.Payload) is { } refused)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", refused);
        }

        if (ProjectGeomEditSupport.ReadBinding(payload, out string? typeError) is not { } b
            || !ProjectCommandSupport.TryUInt64(payload, "objectId", out ulong objectId, out typeError)
            || !ProjectCommandSupport.TryUInt64(payload, "instanceId", out ulong instanceId, out typeError))
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!));
        }

        JsonElement options = ProjectGeomEditSupport.Element(payload, "options");
        if (!b.Valid || objectId == 0 || instanceId == 0 || GeometryToolsEdit.ParseOptions(options, 0, 0) is null)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument",
                "Project geometry tools require a valid authority binding, target entities and geometry options.");
        }

        if (ProjectGeomEditSupport.Bind(b) is not { } authority)
        {
            return ProjectGeomEditSupport.Result(request, "InvalidArgument", "Unknown authority, session, native or scene revision.");
        }

        return ProjectGeomEditSupport.Release(request, Command)
            ?? ProjectGeomEditSupport.Edit(request, authority, b, "Project revision conflict or missing revision output",
                (state, facts) => ProjectGeomEdit.GeometryTools(state, facts, objectId, instanceId, options));
    }
}
