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

    /// <summary>
    /// 原生入口（Worker 已查过绑定、路径与 stroke 形状）。成功时：预览返回 <paramref name="state"/> 本身（增量已写出），提交返回候选状态；
    /// 失败时 null 与 <paramref name="code"/> / <paramref name="message"/>（涂色检查的码与文字同模型模式）。
    /// </summary>
    public static DocumentState? Run(DocumentState state, ProjectFacts facts, string paintPath, JsonElement? stroke, bool commit, out string code, out string? message)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(paintPath);
        if (!facts.MembershipVerified || !facts.ConfigurationSupported)
        {
            return ProjectEditSupport.Fail<DocumentState>("Unsupported", "Unsupported project reconstruction", out code, out message);
        }

        if (!commit && stroke is not { ValueKind: JsonValueKind.Object })
        {
            return ProjectEditSupport.Fail<DocumentState>("InvalidArgument", "Project preview needs paintPath and stroke", out code, out message);
        }

        try
        {
            int materials = MixedFilamentEdit.MaterialCount(ProjectLoad.WithAutoGenerate(state.Config, facts)); // 工程打开时的自动生成开关
            DocumentState staging;
            using (JsonDocument json = PaintEdit.Read(paintPath))
            {
                staging = PaintEdit.Import(state, json.RootElement, materials);
            }

            if (!commit)
            {
                JsonElement s = stroke!.Value;
                foreach (string key in (ReadOnlySpan<string>)["object", "volume"])
                {
                    if (!s.TryGetProperty(key, out _))
                    {
                        // 原生 stroke.at(key)：nlohmann out_of_range。
                        return ProjectEditSupport.Fail<DocumentState>("InvalidArgument", "[json.exception.out_of_range.403] key '" + key + "' not found", out code, out message);
                    }
                }

                long o = PaintEdit.Index(s.GetProperty("object"), "object");
                long v = PaintEdit.Index(s.GetProperty("volume"), "volume");
                PaintEdit.Volume(staging, o, v);
                ulong objectId = staging.Objects[(int)o].Id;
                foreach (DocumentPlate plate in state.Plates)
                {
                    if (plate.Locked && plate.Members is { } members && members.Any(m => m.ObjectId == objectId))
                    {
                        return ProjectEditSupport.Fail<DocumentState>("InvalidArgument", "Objects on a locked plate cannot be painted", out code, out message);
                    }
                }

                PaintStrokeResult result = PaintStroke.Apply(staging, s, materials);
                if (result.Delta is { } delta)
                {
                    PaintStroke.WriteDelta(result.DeltaPath!, delta);
                }

                code = SessionOutcome.Success;
                message = null;
                return state;
            }

            // 锁定盘上各成员对象的各部件四个通道不得变。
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
                    ImmutableArray<DocumentVolume> after = staging.Objects[at.Object].Volumes;
                    for (int k = 0; k < before.Length; k++)
                    {
                        foreach (PaintTarget target in Targets)
                        {
                            if (!PaintEdit.SameStrings(PaintEdit.Strings(before[k], target), PaintEdit.Strings(after[k], target)))
                            {
                                return ProjectEditSupport.Fail<DocumentState>("InvalidArgument", "Objects on a locked plate cannot be painted", out code, out message);
                            }
                        }
                    }
                }
            }

            // 导入只换各部件的涂色通道，对象与部件结构不变：副本即候选（原生把副本的四个通道抄到全量克隆上）。
            code = SessionOutcome.Success;
            message = null;
            return staging;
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
