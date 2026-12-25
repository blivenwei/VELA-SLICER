using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;

namespace SlicerNet.Core.Session;

/// <summary>一个文档会话：持有当前 <see cref="DocumentState"/>，编辑以 CAS 一次换入。修订号、配置修订号与输入代次由提交按引用比较自动推进，调用方不必（也不能）自己加。另有一个"长操作"槽：import / append
/// 在后台运行期间，其他状态命令回 Busy。</summary>
public sealed class DocumentSession
{
    private readonly object gate = new();
    private DocumentState current;
    private int operationBusy;

    /// <summary>
    /// 编辑开始的通知（D-PERF-010 第 5 期）：<see cref="TryBeginEdit"/> 占到槽时、<see cref="TryCommit"/> 进入时与换入成功后各调一次。
    /// worker 宿主给自己的会话（模型会话、工程权威的会话）接上，用它取消在途的切片前检查（检查看的是编辑前的状态，结果应用不会用）；未接时不调。
    /// </summary>
    public Action? EditStarting { get; init; }

    public DocumentSession(DocumentMode mode)
    {
        current = DocumentState.Empty(mode);
    }

    /// <summary>以 <paramref name="initial"/> 为当前状态（修订号照它）建会话：工程快照的 stage 候选用。</summary>
    internal DocumentSession(DocumentState initial)
    {
        ArgumentNullException.ThrowIfNull(initial);
        current = initial;
    }

    /// <summary>当前已发布的状态。</summary>
    public DocumentState Current
    {
        get
        {
            lock (gate)
            {
                return current;
            }
        }
    }

    /// <summary>以 <paramref name="expectedRevision"/> 为前提换入 <paramref name="next"/>；修订号不符时不换，返回 false，<paramref name="committed"/> 为当时的当前状态。
    /// 换入时修订号 +1，配置或预设选择换了引用时配置修订号 +1，对象、配置、预设或盘的切片输入（盘数、盘层配置）变了时输入代次 +1；只改盘名与锁定不算输入变化。换入的是 <see cref="DecalDerivation.Refresh"/> 之后的状态，
    /// 其中只有一个体积的对象不带体积自己的耗材号（<see cref="SoleVolumeFilament.MoveToObject(DocumentState)"/>）。
    /// </summary>
    public bool TryCommit(ulong expectedRevision, DocumentState next, out DocumentState committed)
    {
        ArgumentNullException.ThrowIfNull(next);
        EditStarting?.Invoke();

        // 贴花派生在进锁之前刷新：派生可能较慢，不在锁内做；CAS 失败时结果白算，记忆化使重试不重复计算。
        next = DecalDerivation.Refresh(next);
        // 装配位置补位：复制、粘贴、切割等得到的、未记录装配位置的实例照原版 set_assembly_pos 摆好。
        next = AssemblePose.Heal(next);
        // 零件 GUID：没有 GUID 的模型零件补一个（原版 ensure_part_guid）。
        next = AssemblyModel.EnsurePartGuids(next);
        // 只有一个体积的对象：这个体积自带的耗材号挪到对象上（读入会删掉它，带着它的状态存不了盘；D-SES-001 第 9 节）。排在刷新之后（派生零件的增减改变体积数）、
        // 补 GUID 之后（补出的 GUID 按零件记录记着，先换记录会让写文件与提交各补一个）。
        next = SoleVolumeFilament.MoveToObject(next);
        lock (gate)
        {
            DocumentState cur = current;
            if (cur.Revision != expectedRevision || next.Mode != cur.Mode)
            {
                committed = cur;
                return false;
            }

            bool configChanged = !ReferenceEquals(next.Config, cur.Config) || !ReferenceEquals(next.Presets, cur.Presets);
            // 只改装配位置不算切片输入变化（装配视图不进切片）。
            bool inputChanged = configChanged || (next.Objects != cur.Objects && !AssemblePose.OnlyAssembleChanged(cur.Objects, next.Objects))
                || PlateInputChanged(cur.Plates, next.Plates);
            committed = next with
            {
                Revision = cur.Revision + 1,
                ConfigRevision = cur.ConfigRevision + (configChanged ? 1UL : 0UL),
                InputEpoch = cur.InputEpoch + (inputChanged ? 1UL : 0UL),
                NextId = Math.Max(next.NextId, cur.NextId),
            };
            current = committed;
        }

        // 换入后再通知一次：在进入时的通知之后才登记、读到换入前状态的检查也被取消。
        EditStarting?.Invoke();
        return true;
    }

    /// <summary>盘的切片输入是否变了：盘数（max(1, 记录数)，截到 36）或任一盘的盘层配置不同（没有记录的盘按空配置）。</summary>
    private static bool PlateInputChanged(ImmutableArray<DocumentPlate> before, ImmutableArray<DocumentPlate> after)
    {
        if (before == after)
        {
            return false;
        }

        int count = Math.Min(PlateLayout.MaxPlates, Math.Max(1, before.Length));
        if (count != Math.Min(PlateLayout.MaxPlates, Math.Max(1, after.Length)))
        {
            return true;
        }

        for (int k = 0; k < count; k++)
        {
            ImmutableSortedDictionary<string, string>? a = k < before.Length ? before[k].Config : null;
            ImmutableSortedDictionary<string, string>? b = k < after.Length ? after[k].Config : null;
            if (ReferenceEquals(a, b))
            {
                continue;
            }

            if ((a?.Count ?? 0) != (b?.Count ?? 0))
            {
                return true;
            }

            if (a is not null && b is not null)
            {
                foreach (KeyValuePair<string, string> kv in a)
                {
                    if (!b.TryGetValue(kv.Key, out string? v) || !string.Equals(v, kv.Value, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>占用长操作槽；已被占用时返回 false（调用方回 Busy）。</summary>
    public bool TryBeginOperation() => Interlocked.CompareExchange(ref operationBusy, 1, 0) == 0;

    /// <summary>为一次编辑占用长操作槽（同 <see cref="TryBeginOperation"/>），占到时通知 <see cref="EditStarting"/>。只读的长操作（保存、导出、计划、切片）用 <see cref="TryBeginOperation"/>。</summary>
    public bool TryBeginEdit()
    {
        if (!TryBeginOperation())
        {
            return false;
        }

        EditStarting?.Invoke();
        return true;
    }

    /// <summary>释放长操作槽。</summary>
    public void EndOperation() => Volatile.Write(ref operationBusy, 0);

    /// <summary>长操作是否在进行。</summary>
    public bool OperationInProgress => Volatile.Read(ref operationBusy) != 0;
}
