using System;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace SlicerNet.Core.Session;

/// <summary>工程编辑（混色、文字、涂色标注）共用的实体与盘查找，照原生 <c>bridge_project_instance</c> / <c>bridge_member_plate</c>；文字照原生。</summary>
internal static class ProjectEditSupport
{
    /// <summary>实体 ID → 下标；没有为 null（原生 "Unknown project object or instance identity"）。</summary>
    public static (int Object, int Instance)? Index(DocumentState state, ulong objectId, ulong instanceId)
    {
        for (int o = 0; o < state.Objects.Length; o++)
        {
            if (state.Objects[o].Id != objectId)
            {
                continue;
            }

            ImmutableArray<DocumentInstance> instances = state.Objects[o].Instances;
            for (int i = 0; i < instances.Length; i++)
            {
                if (instances[i].Id == instanceId)
                {
                    return (o, i);
                }
            }
        }

        return null;
    }

    /// <summary>
    /// 实例的成员盘：恰好一块盘的成员表含它时返回该盘；多块回 "Project instance has ambiguous plate membership"，没有回 "Project instance has no verified plate
    /// membership"（<paramref name="problem"/>，码为 InvalidArgument）。
    /// </summary>
    public static DocumentPlate? MemberPlate(DocumentState state, ulong objectId, ulong instanceId, out string? problem)
    {
        DocumentPlate? found = null;
        foreach (DocumentPlate p in state.Plates)
        {
            if (p.Members is { } members && members.Contains((objectId, instanceId)))
            {
                if (found is not null)
                {
                    problem = "Project instance has ambiguous plate membership";
                    return null;
                }

                found = p;
            }
        }

        problem = found is null ? "Project instance has no verified plate membership" : null;
        return found;
    }

    public static SortedSet<int> PlateObjects(DocumentState state, DocumentPlate plate)
    {
        var set = new SortedSet<int>();
        if (plate.Members is not { } members)
        {
            return set;
        }

        foreach ((ulong objectId, ulong instanceId) in members)
        {
            if (Index(state, objectId, instanceId) is { } at)
            {
                set.Add(at.Object);
            }
        }

        return set;
    }

    /// <summary>
    /// 逐盘校验（盘有效配置 + validate_plate_settings）：第一块不合的盘回 ConfigurationInvalid（原版 InvalidConfiguration）与 "&lt;key&gt;: &lt;message&gt;"；盘
    /// 有效配置读不出时回其码与文字。全部通过返回 true。
    /// </summary>
    public static bool ValidatePlates(DocumentState state, ProjectFacts facts, out string code, out string? message)
    {
        foreach (DocumentPlate plate in state.Plates)
        {
            if (ProjectLoad.PlateConfiguration(state, facts, plate.EntityId, out code, out message) is not { } effective)
            {
                return false;
            }

            if (ModelPlateEdit.ValidatePlateSettings(effective.ExactMap.ToBuilder(), state.Objects, PlateObjects(state, plate)) is { } problem)
            {
                code = "ConfigurationInvalid";
                message = problem;
                return false;
            }
        }

        code = SessionOutcome.Success;
        message = null;
        return true;
    }

    /// <summary>失败的共用写法。</summary>
    public static T? Fail<T>(string errorCode, string? text, out string code, out string? message)
        where T : class
    {
        code = errorCode;
        message = text;
        return null;
    }
}
