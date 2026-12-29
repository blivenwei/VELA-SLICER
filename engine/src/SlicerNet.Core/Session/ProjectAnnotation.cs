using System;
using System.Collections.Immutable;
using System.Linq;
using System.Text.Json;

namespace SlicerNet.Core.Session;

/// <summary>
/// 工程模式的涂色标注（<c>project-paint-preview</c> / <c>project-paint-commit</c>）：把应用的整份涂色文件导入一次性副本（共用 <see cref="PaintEdit.Read"/> /
/// <see cref="PaintEdit.Import"/>）；预览在副本上画一笔（共用 <see cref="PaintStroke.Apply"/>，写出增量）、不改权威；提交把副本的涂色作为候选（锁定盘上的对象涂色不得变）。
/// </summary>
public static class ProjectAnnotation
{
    private static readonly PaintTarget[] Targets = [PaintTarget.Color, PaintTarget.Support, PaintTarget.Seam, PaintTarget.FuzzySkin];

    /// <summary>应用给的编号不认识，或权威的状态已被别的编辑换掉：什么都不改，应用改走 <c>paintPath</c>。</summary>
    public const string UnknownStep = "Unknown paint step";

    /// <summary>
    /// 从 <paramref name="basis"/>（空串为权威现在的涂色）接着画一笔并按 <paramref name="step"/> 留住结果；增量照 <see cref="Run"/> 写出。权威不变。
    /// </summary>
    public static bool Preview(ProjectAuthority authority, DocumentState state, JsonElement stroke, string basis, string step, out string code, out string? message)
    {
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(basis);
        ArgumentNullException.ThrowIfNull(step);
        if (!Usable(authority.Facts, out code, out message))
        {
            return false;
        }

        if (authority.PaintSteps.Basis(state, basis) is not { } from)
        {
            code = "InvalidArgument";
            message = UnknownStep;
            return false;
        }

        DocumentState? painted = Guarded(() => Stroke(state, from, stroke, Materials(state, authority.Facts)), out code, out message);
        if (painted is null)
        {
            return false;
        }

        authority.PaintSteps.Keep(state, step, painted);
        return true;
    }

    /// <summary>编号 <paramref name="step"/> 那一步作为提交的候选（锁定盘上的对象涂色不得变）；提交成功后调用方以 <see cref="Committed"/> 记下。</summary>
    public static DocumentState? Candidate(ProjectAuthority authority, DocumentState state, string step, out string code, out string? message)
    {
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(step);
        if (!Usable(authority.Facts, out code, out message))
        {
            return null;
        }

        return authority.PaintSteps.Candidate(state, step) is not { } next ? ProjectEditSupport.Fail<DocumentState>("InvalidArgument", UnknownStep, out code, out message)
            : LockedPaintChanged(state, next) ? ProjectEditSupport.Fail<DocumentState>("InvalidArgument", Locked, out code, out message)
            : next;
    }

    public static void Committed(ProjectAuthority authority, string step, DocumentState committed)
    {
        ArgumentNullException.ThrowIfNull(authority);
        authority.PaintSteps.Committed(step, committed);
    }

    /// <summary>
    /// 原生入口（Worker 已查过绑定、路径与 stroke 形状）。成功时：预览返回 <paramref name="state"/> 本身（增量已写出），提交返回候选状态；
    /// 失败时 null 与 <paramref name="code"/> / <paramref name="message"/>（涂色检查的码与文字同模型模式）。
    /// </summary>
    public static DocumentState? Run(DocumentState state, ProjectFacts facts, string paintPath, JsonElement? stroke, bool commit, out string code, out string? message)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(paintPath);
        if (!Usable(facts, out code, out message))
        {
            return null;
        }

        if (!commit && stroke is not { ValueKind: JsonValueKind.Object })
        {
            return ProjectEditSupport.Fail<DocumentState>("InvalidArgument", "Project preview needs paintPath and stroke", out code, out message);
        }

        return Guarded(
            () =>
            {
                int materials = Materials(state, facts);
                DocumentState staging;
                using (JsonDocument json = PaintEdit.Read(paintPath))
                {
                    staging = PaintEdit.Import(state, json.RootElement, materials);
                }

                if (!commit)
                {
                    Stroke(state, staging, stroke!.Value, materials);
                    return state;
                }

                // 导入只换各部件的涂色通道，对象与部件结构不变：副本即候选（原生把副本的四个通道抄到全量克隆上）。
                return LockedPaintChanged(state, staging) ? throw Reject(Locked) : staging;
            },
            out code,
            out message);
    }

    private const string Locked = "Objects on a locked plate cannot be painted";

    private static PaintException Reject(string message) => new(message) { Code = "InvalidArgument" };

    private static bool Usable(ProjectFacts facts, out string code, out string? message)
    {
        bool usable = facts.MembershipVerified && facts.ConfigurationSupported;
        code = usable ? SessionOutcome.Success : "Unsupported";
        message = usable ? null : "Unsupported project reconstruction";
        return usable;
    }

    /// <summary>工程打开时的自动生成开关算在内。</summary>
    private static int Materials(DocumentState state, ProjectFacts facts) => MixedFilamentEdit.MaterialCount(ProjectLoad.WithAutoGenerate(state.Config, facts));

    /// <summary>在底稿 <paramref name="from"/> 上画一笔，写出增量，返回画完的状态。锁定的盘按权威 <paramref name="state"/> 判断。</summary>
    private static DocumentState Stroke(DocumentState state, DocumentState from, JsonElement stroke, int materials)
    {
        foreach (string key in (ReadOnlySpan<string>)["object", "volume"])
        {
            if (!stroke.TryGetProperty(key, out _))
            {
                // 原生 stroke.at(key)：nlohmann out_of_range。
                throw Reject("[json.exception.out_of_range.403] key '" + key + "' not found");
            }
        }

        long o = PaintEdit.Index(stroke.GetProperty("object"), "object");
        PaintEdit.Volume(from, o, PaintEdit.Index(stroke.GetProperty("volume"), "volume"));
        ulong objectId = from.Objects[(int)o].Id;
        foreach (DocumentPlate plate in state.Plates)
        {
            if (plate.Locked && plate.Members is { } members && members.Any(m => m.ObjectId == objectId))
            {
                throw Reject(Locked);
            }
        }

        PaintStrokeResult result = PaintStroke.Apply(from, stroke, materials);
        if (result.Delta is { } delta)
        {
            PaintStroke.WriteDelta(result.DeltaPath!, delta);
        }

        return result.State;
    }

    /// <summary>锁定盘上某个成员对象的部件，四个通道里有一个变了。</summary>
    private static bool LockedPaintChanged(DocumentState state, DocumentState next)
    {
        foreach (DocumentPlate plate in state.Plates)
        {
            if (!plate.Locked || plate.Members is not { } members)
            {
                continue;
            }

            foreach ((ulong objectId, ulong instanceId) in members)
            {
                if (ProjectEditSupport.Index(state, objectId, instanceId) is not { } at)
                {
                    continue;
                }

                ImmutableArray<DocumentVolume> before = state.Objects[at.Object].Volumes;
                ImmutableArray<DocumentVolume> after = next.Objects[at.Object].Volumes;
                for (int k = 0; k < before.Length; k++)
                {
                    foreach (PaintTarget target in Targets)
                    {
                        if (!PaintEdit.SameStrings(PaintEdit.Strings(before[k], target), PaintEdit.Strings(after[k], target)))
                        {
                            return true;
                        }
                    }
                }
            }
        }

        return false;
    }

    /// <summary>涂色检查的失败换成码与文字。</summary>
    private static DocumentState? Guarded(Func<DocumentState> work, out string code, out string? message)
    {
        try
        {
            DocumentState result = work();
            code = SessionOutcome.Success;
            message = null;
            return result;
        }
        catch (PaintException e)
        {
            return ProjectEditSupport.Fail<DocumentState>(e.Code, e.Message, out code, out message);
        }
        catch (MixedFilamentException e)
        {
            // 同模型模式 paint 命令：材料数读混色定义失败回 InternalError。
            return ProjectEditSupport.Fail<DocumentState>("InternalError", e.Message, out code, out message);
        }
    }
}
