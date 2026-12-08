using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;

namespace SlicerNet.Core.Session;

/// <summary>
/// 工程模式的自动朝向（<c>project-orient</c>）〔照 RC2 <c>orca_project_orient_json</c>、Lix Jobs/OrientJob.cpp〕：所列实例按"最小支撑面积"转到最优朝向并落床，
/// 每个实例用其所在盘的有效配置；盘成员表与盘实体 ID 不变（超出盘的对象仍留在原盘）。朝向数学与模型模式共用 <see cref="ModelPlateEdit.OrientInstances"/>。
/// </summary>
public static class ProjectOrient
{
    public const int MaxInstances = 4096;

    /// <summary>原生入口的请求上限（原版 <c>std::strlen(input)&gt;262144</c>）。</summary>
    public const int MaxRequestBytes = 262144;

    /// <summary>
    /// 在 <paramref name="state"/> 上朝向 <paramref name="targets"/>（对象 ID、实例 ID，请求次序）。判定次序与文字照原生入口：
    /// 成员表或预设不可重建 → 请求超长 → 逐项（未知实体、重复、成员关系、锁定盘）→ 可打印目标的盘配置 → 没有可打印目标 → 朝向（可取消）。
    /// 成功时返回转后的状态（只改实例变换），<paramref name="code"/> 为 Success；失败时返回 null。进度 0、0..85、90、98。
    /// </summary>
    public static DocumentState? Run(DocumentState state, ProjectFacts facts, IReadOnlyList<(ulong ObjectId, ulong InstanceId)> targets, int requestBytes,
        Action<int>? progress, CancellationToken cancel, out string code, out string? message)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(targets);
        if (!facts.MembershipVerified || !facts.ConfigurationSupported)
        {
            return Fail("Unsupported", "Project membership or configuration reconstruction unsupported", out code, out message);
        }

        if (requestBytes > MaxRequestBytes)
        {
            return Fail("InvalidArgument", "Orient request must be bounded UTF-8 JSON", out code, out message);
        }

        if (targets.Count is < 1 or > MaxInstances)
        {
            return Fail("InvalidArgument", "instances requires 1..4096 entries", out code, out message);
        }

        // 逐项：实体 → 下标、不重复、成员关系唯一、所在盘未锁定。
        var chosen = new SortedDictionary<(int Object, int Instance), DocumentPlate>();
        foreach ((ulong objectId, ulong instanceId) in targets)
        {
            if (Index(state, objectId, instanceId) is not { } target)
            {
                return Fail("InvalidArgument", "Unknown project object or instance identity", out code, out message);
            }

            if (chosen.ContainsKey(target))
            {
                return Fail("InvalidArgument", "Duplicate orient instance", out code, out message);
            }

            DocumentPlate? plate = null;
            foreach (DocumentPlate p in state.Plates)
            {
                if (p.Members is { } members && members.Contains((objectId, instanceId)))
                {
                    if (plate is not null)
                    {
                        return Fail("InvalidArgument", "Project instance has ambiguous plate membership", out code, out message);
                    }

                    plate = p;
                }
            }

            if (plate is null)
            {
                return Fail("InvalidArgument", "Project instance has no verified plate membership", out code, out message);
            }

            if (plate.Locked)
            {
                return Fail("InvalidArgument", "Objects on a locked plate cannot be selected or edited.", out code, out message);
            }

            chosen.Add(target, plate);
        }

        // 可打印的目标（按下标升序，同原生 std::set），各用其盘的有效配置。
        var selected = new List<(int Object, int Instance)>();
        var configs = new List<SessionConfig>();
        var configOfPlate = new Dictionary<ulong, SessionConfig>();
        foreach (((int o, int i), DocumentPlate plate) in chosen)
        {
            if (!state.Objects[o].Instances[i].Printable)
            {
                continue;
            }

            if (!configOfPlate.TryGetValue(plate.EntityId, out SessionConfig? config))
            {
                config = ProjectLoad.PlateConfiguration(state, facts, plate.EntityId, out code, out message);
                if (config is null)
                {
                    return null;
                }

                configOfPlate[plate.EntityId] = config;
            }

            selected.Add((o, i));
            configs.Add(config);
        }

        if (selected.Count == 0)
        {
            return Fail("InvalidArgument", "No printable objects to auto-orient.", out code, out message);
        }

        ImmutableArray<DocumentObject> objects = state.Objects;
        if (ModelPlateEdit.OrientInstances(ref objects, selected, n => configs[n], progress, cancel) is null)
        {
            return Fail("Cancelled", "Orient cancelled", out code, out message);
        }

        // 应用转动后、换入前各报一次进度（90、98），其间可取消。
        progress?.Invoke(90);
        if (cancel.IsCancellationRequested)
        {
            return Fail("Cancelled", "Orient cancelled", out code, out message);
        }

        progress?.Invoke(98);
        if (cancel.IsCancellationRequested)
        {
            return Fail("Cancelled", "Orient cancelled", out code, out message);
        }

        code = SessionOutcome.Success;
        message = null;
        return state with { Objects = objects };
    }

    private static (int Object, int Instance)? Index(DocumentState state, ulong objectId, ulong instanceId)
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

    private static DocumentState? Fail(string errorCode, string text, out string code, out string? message)
    {
        code = errorCode;
        message = text;
        return null;
    }
}
