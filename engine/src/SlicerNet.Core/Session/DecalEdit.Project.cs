using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SlicerNet.Core.Session;

public static partial class DecalEdit
{
    /// <summary>
    /// <c>project-decal-edit</c> 的编辑：<paramref name="edit"/> 为 <c>decal-edit</c> 载荷去掉 <c>ownedPath</c>、<c>object</c> 换成实体 <c>objectId</c>。
    /// 工程成员表或配置不可重建 → Unsupported；实体不存在、目标物体任一实例没有唯一的成员盘或在锁定盘上、<c>plateId</c> 不合 → InvalidArgument。
    /// 编辑本身同模型模式（<see cref="Apply"/>）；新建独立对象放在 <c>plateId</c> 盘的床中心，实例加到该盘成员表末尾；删除独立对象的唯一贴花连对象删掉时，其成员从各盘去掉。
    /// 最后照工程各盘设置校验。只建候选，由调用方提交。
    /// </summary>
    public static ProjectGeomOutcome ProjectApply(DocumentState state, ProjectFacts facts, ulong plateId, JsonElement edit) =>
        ProjectApply(state, facts, plateId, edit, null, System.Threading.CancellationToken.None);

    /// <summary>
    /// 同上，可取消：派生经 <see cref="ApplyCancellable"/>，中途取消抛 <see cref="OperationCanceledException"/>，状态不变；
    /// <paramref name="progress"/> 收解码与派生阶段的进度（可能从多个线程来，由调用方夹住）。
    /// </summary>
    public static ProjectGeomOutcome ProjectApply(DocumentState state, ProjectFacts facts, ulong plateId, JsonElement edit, Action<int>? progress,
        System.Threading.CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        if (!facts.MembershipVerified || !facts.ConfigurationSupported)
        {
            return ProjectGeomOutcome.Fail("Unsupported", "Project membership or configuration unsupported");
        }

        // objectId → 对象下标，换成 decal-edit 的载荷再解码。
        JsonObject node = JsonNode.Parse(edit.GetRawText())!.AsObject();
        int? target = null;
        if (node.Remove("objectId", out JsonNode? idNode))
        {
            if (idNode is not JsonValue v || !v.TryGetValue(out ulong objectId))
            {
                return ProjectGeomOutcome.Fail("InvalidArgument", ShapeMessage);
            }

            for (int o = 0; o < state.Objects.Length && target is null; o++)
            {
                target = state.Objects[o].Id == objectId ? o : null;
            }

            if (target is null)
            {
                return ProjectGeomOutcome.Fail("InvalidArgument", "Unknown project object identity");
            }

            node["object"] = target.Value;
        }

        using JsonDocument translated = JsonDocument.Parse(node.ToJsonString());
        if (Decode(translated.RootElement, string.Empty, MixedFilamentEdit.MaterialCount(state.Config), out string code, out string? error) is not { } request)
        {
            return ProjectGeomOutcome.Fail(code, error);
        }

        // 编辑的物体：投影新建与转换为给出的物体，改删为贴花所在的物体；独立新建没有。
        if (request.Op is DecalEditOp.Update or DecalEditOp.Delete)
        {
            target = null;
            for (int o = 0; o < state.Objects.Length && target is null; o++)
            {
                foreach (DocumentDecal d in state.Objects[o].Decals)
                {
                    target = d.Id == request.DecalId ? o : target;
                }
            }
        }

        DocumentPlate? destination = ProjectLoad.FindPlate(state, plateId);
        if (destination is null)
        {
            return ProjectGeomOutcome.Fail("InvalidArgument", "Decal requires its destination plate identity");
        }

        bool created = request.Op == DecalEditOp.Create && target is null;
        if (target is int t)
        {
            // 整个对象都不在任何盘上时（D-MPL-005）没有所在盘可核对，盘只用来定位新建的对象，照样可以编辑。
            bool onPlate = false, anyPlate = false;
            DocumentObject owner = state.Objects[t];
            foreach (DocumentInstance inst in owner.Instances)
            {
                DocumentPlate? plate = ProjectGeomEdit.StoredPlate(state, owner.Id, inst.Id, out string? problem).Plate;
                if (problem is not null)
                {
                    return ProjectGeomOutcome.Fail("InvalidArgument", problem);
                }

                if (plate is null)
                {
                    continue;
                }

                anyPlate = true;
                if (plate.Locked)
                {
                    return ProjectGeomOutcome.Fail("InvalidArgument", "Objects on a locked plate cannot be edited");
                }

                onPlate |= plate.EntityId == plateId;
            }

            if (anyPlate && !onPlate)
            {
                return ProjectGeomOutcome.Fail("InvalidArgument", "Decal requires its actual destination plate identity");
            }
        }
        else if (created)
        {
            if (destination.Locked)
            {
                return ProjectGeomOutcome.Fail("InvalidArgument", "Objects on a locked plate cannot be edited");
            }

            if (ProjectLoad.PlateConfiguration(state, facts, plateId, out code, out error) is not { } effective)
            {
                return ProjectGeomOutcome.Fail(code, error);
            }

            if (PlateLayout.TryCreate(effective, state.Plates.Length, out string? layoutError) is not { } layout)
            {
                return ProjectGeomOutcome.Fail("InvalidArgument", layoutError);
            }

            ProjectPlatePlan? plan = facts.Plates.GetValueOrDefault(plateId);
            request = request with
            {
                Centre = ((plan?.OriginX ?? 0) + ((layout.BedMin.X + layout.BedMax.X) / 2), (plan?.OriginY ?? 0) + ((layout.BedMin.Y + layout.BedMax.Y) / 2)),
            };
        }

        cancel.ThrowIfCancellationRequested();
        progress?.Invoke(5);
        SessionOutcome outcome = ApplyCancellable(state, request, progress, cancel);
        cancel.ThrowIfCancellationRequested();
        if (!outcome.Succeeded || outcome.State is not { } candidate)
        {
            return ProjectGeomOutcome.Fail(outcome);
        }

        // 盘成员表：新建独立对象的实例加到 plateId 盘末尾；被删的对象从各盘去掉。
        var alive = new HashSet<ulong>();
        foreach (DocumentObject o in candidate.Objects)
        {
            alive.Add(o.Id);
        }

        ImmutableArray<DocumentPlate>.Builder plates = candidate.Plates.ToBuilder();
        for (int k = 0; k < plates.Count; k++)
        {
            ImmutableArray<(ulong ObjectId, ulong InstanceId)> members = plates[k].Members ?? [];
            ImmutableArray<(ulong ObjectId, ulong InstanceId)> kept = members.RemoveAll(m => !alive.Contains(m.ObjectId));
            if (created && plates[k].EntityId == plateId)
            {
                DocumentObject made = candidate.Objects[^1];
                kept = kept.Add((made.Id, made.Instances[0].Id));
            }

            if (kept != members)
            {
                plates[k] = plates[k] with { Members = kept };
            }
        }

        candidate = candidate with { Plates = plates.MoveToImmutable() };
        if (!ProjectEditSupport.ValidatePlates(candidate, facts, out code, out error))
        {
            return ProjectGeomOutcome.Fail(code, error);
        }

        return ProjectGeomOutcome.Ok(candidate);
    }

    /// <summary><c>project-decal-inspect</c>：实体 <paramref name="objectId"/> 换成下标后同 <see cref="Inspect(DocumentState, int, ulong?,
    /// string?, out string?)"/>。</summary>
    public static byte[]? ProjectInspect(DocumentState state, ulong objectId, ulong? part, string? fontPath, out string? error)
    {
        ArgumentNullException.ThrowIfNull(state);
        for (int o = 0; o < state.Objects.Length; o++)
        {
            if (state.Objects[o].Id == objectId)
            {
                return Inspect(state, o, part, fontPath, out error);
            }
        }

        error = "Unknown project object identity";
        return null;
    }
}
