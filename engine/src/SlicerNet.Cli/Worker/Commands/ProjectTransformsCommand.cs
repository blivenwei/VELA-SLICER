using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker.Commands;

/// <summary>
/// <c>project-transforms</c>：工程里实例或部件换成新的完整矩阵（镜像、表面工具等），实体 ID 取自摘要。照应用 Worker〔WorkerHost.ModelCut.cs HandleProjectTransforms〕与原生〔RC2
/// project_cut.inc〕：恰好六个字段，编辑见 <see cref="ProjectGeomEdit.Transforms"/>。
/// 本库扩展：检查通过后回 accepted、在后台执行，可用 <c>cancel {jobId}</c> 取消；取消与发布同锁，发布前取消回 Cancelled，修订与撤销步都不产生（拖动时新的改动作废在途的提交）。
/// </summary>
internal sealed class ProjectTransformsCommand : IWorkerCommand
{
    private const string Command = "project-transforms";

    private static readonly string[] Fields = ["sessionId", "authorityId", "expectedNativeRevision", "expectedSceneRevision", "publishedSceneRevision", "transforms"];

    public WorkerCommandCapability Capability { get; } =
        ProjectCommandSupport.Capability(Command, "replaces instance or part transforms in a SliceCore project authority");

    [ModuleInitializer]
    internal static void Register() => WorkerCommandRegistry.Add(new ProjectTransformsCommand());

    public bool TryHandle(WorkerRequest request, WorkerCommandContext context)
    {
        if (!context.Standalone)
        {
            return false;
        }

        ProjectGeomEditSupport.Cancellable(request, context, Command, CancelledMessage, Conflict, () => Prepare(request));
        return true;
    }

    /// <summary>发布前被取消时的原文。</summary>
    internal const string CancelledMessage = "Project transforms cancelled before publication";

    private const string Conflict = "Project revision conflict or missing revision output";

    private static (string?, ProjectAuthority?, ProjectGeomEditSupport.Binding?, Func<DocumentState, ProjectFacts, System.Threading.CancellationToken, ProjectGeomOutcome>?) Prepare(WorkerRequest request)
    {
        JsonElement payload = request.Payload;
        if (!ProjectGeomEditSupport.ExactFields(payload, Fields))
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", "Project transforms need their exact authority binding and transforms."), null, null, null);
        }

        if (ProjectContract.TransformsInput.Refusal(request.Payload) is { } refused)
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", refused), null, null, null);
        }

        if (ProjectGeomEditSupport.ReadBinding(payload, out string? typeError) is not { } b)
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", ProjectCommandSupport.PayloadText(typeError!)), null, null, null);
        }

        JsonElement transforms = ProjectGeomEditSupport.Element(payload, "transforms").Clone();
        if (!b.Valid || !Valid(transforms))
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument",
                "Project transforms require distinct instance or volume entities, invertible affine matrices and a valid drop mode; one object cannot mix instance and volume edits."), null, null, null);
        }

        if (ProjectGeomEditSupport.Bind(b) is not { } authority)
        {
            return (ProjectGeomEditSupport.Result(request, "InvalidArgument", "Unknown authority, session, native or scene revision."), null, null, null);
        }

        return (null, authority, b, (state, facts, cancel) =>
        {
            cancel.ThrowIfCancellationRequested();
            return ProjectGeomEdit.Transforms(state, facts, transforms);
        });
    }

    /// <summary>
    /// 照原版 ValidProjectTransforms：对象恰为 {instances, drop} 或 {instances, volumes, drop}、≤ 1 MiB、drop 为 rotate / move / none；实例条目恰为
    /// {objectId, instanceId, transform}（正整数、不重复、可逆仿射矩阵）；
    /// 部件条目恰为 {objectId, volumeId, transform}，对象不得同时有实例条目；总数 1..4096（无部件时实例至少一条）。
    /// </summary>
    private static bool Valid(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        bool hasVolumes = value.TryGetProperty("volumes", out JsonElement volumes);
        // 可选 assemble：布尔，真时只改装配矩阵。
        bool hasAssemble = value.TryGetProperty("assemble", out JsonElement assemble);
        if (hasAssemble && assemble.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return false;
        }

        string[] fields = hasVolumes ? ["instances", "volumes", "drop"] : ["instances", "drop"];
        if (!ProjectGeomEditSupport.ExactFields(value, hasAssemble ? [.. fields, "assemble"] : fields)
            || Encoding.UTF8.GetByteCount(value.GetRawText()) > ProjectGeomEdit.MaxTransformBytes
            || value.GetProperty("drop") is not { ValueKind: JsonValueKind.String } drop || drop.GetString() is not ("rotate" or "move" or "none")
            || value.GetProperty("instances") is not { ValueKind: JsonValueKind.Array } entries || entries.GetArrayLength() > ProjectGeomEdit.MaxTransforms)
        {
            return false;
        }

        var seen = new HashSet<(ulong, ulong)>();
        var instanceObjects = new HashSet<ulong>();
        foreach (JsonElement entry in entries.EnumerateArray())
        {
            if (!ProjectGeomEditSupport.ExactFields(entry, ["objectId", "instanceId", "transform"]) || !Positive(entry, "objectId", out ulong o)
                || !Positive(entry, "instanceId", out ulong i) || !seen.Add((o, i)) || !Invertible(entry.GetProperty("transform")))
            {
                return false;
            }

            instanceObjects.Add(o);
        }

        if (!hasVolumes)
        {
            return entries.GetArrayLength() > 0;
        }

        if (volumes.ValueKind != JsonValueKind.Array || entries.GetArrayLength() + volumes.GetArrayLength() is < 1 or > ProjectGeomEdit.MaxTransforms)
        {
            return false;
        }

        var parts = new HashSet<(ulong, ulong)>();
        foreach (JsonElement entry in volumes.EnumerateArray())
        {
            if (!ProjectGeomEditSupport.ExactFields(entry, ["objectId", "volumeId", "transform"]) || !Positive(entry, "objectId", out ulong o)
                || !Positive(entry, "volumeId", out ulong v) || instanceObjects.Contains(o) || !parts.Add((o, v)) || !Invertible(entry.GetProperty("transform")))
            {
                return false;
            }
        }

        return true;
    }

    private static bool Positive(JsonElement entry, string key, out ulong value)
    {
        value = 0;
        return entry.GetProperty(key) is { ValueKind: JsonValueKind.Number } e && e.TryGetUInt64(out value) && value != 0;
    }

    /// <summary>照原版 ValidMatrix(rigid: false)：16 个有限数、|v| ≤ 1e6、末行 0 0 0 1、|det| &gt; 1e-12。</summary>
    private static bool Invertible(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 16)
        {
            return false;
        }

        double[] m = new double[16];
        int k = 0;
        foreach (JsonElement item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetDouble(out double n) || !double.IsFinite(n) || Math.Abs(n) > 1e6)
            {
                return false;
            }

            m[k++] = n;
        }

        double det = (m[0] * ((m[5] * m[10]) - (m[6] * m[9]))) - (m[1] * ((m[4] * m[10]) - (m[6] * m[8]))) + (m[2] * ((m[4] * m[9]) - (m[5] * m[8])));
        return m[12] == 0 && m[13] == 0 && m[14] == 0 && m[15] == 1 && double.IsFinite(det) && Math.Abs(det) > 1e-12;
    }
}
