using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Pipeline.Warnings;

namespace SlicerNet.Core.Pipeline;

public enum SlotState : byte
{
    Pending = 0,
    Ok = 1,
    Failed = 2,
    Skipped = 3,
}

/// <summary>一个工作单元的槽位：结果或失败，以及本单元发出的警告。</summary>
public struct UnitSlot<T>
    where T : class
{
    public SlotState State { get; internal set; }

    public T? Value { get; internal set; }

    public FailureRecord? Failure { get; internal set; }

    public WarningRecord[]? Warnings { get; internal set; }

    public UnitRecords? Records { get; internal set; }
}

/// <summary>乱序钩子：只改变调度，不得改变输出。</summary>
public readonly record struct ScheduleMode(ScheduleKind Kind, ulong Seed)
{
    public static ScheduleMode Identity => new(ScheduleKind.Identity, 0);
}

public enum ScheduleKind : byte
{
    Identity = 0,
    Shuffle = 1,
    Reverse = 2,
    Yield = 3,
}

/// <summary>运行级的调度参数（不进入任何指纹）。</summary>
public sealed class RunOptions
{
    public RunOptions(int maxDegreeOfParallelism, ScheduleMode schedule, CancellationToken cancellation, PipelineProgress? progress = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDegreeOfParallelism, 1);
        MaxDegreeOfParallelism = maxDegreeOfParallelism;
        Schedule = schedule;
        Cancellation = cancellation;
        Progress = progress;
    }

    public PipelineProgress? Progress { get; }

    public int MaxDegreeOfParallelism { get; }

    public ScheduleMode Schedule { get; }

    public CancellationToken Cancellation { get; }
}

/// <summary>阶段体在一个工作单元中可用的上下文：键、警告接收器、取消令牌。</summary>
public sealed class UnitContext : IWarningSink
{
    /// <summary>只有 P8（指令流）与 P9（装配）可以给出流位置。</summary>
    private static bool MaySetStreamPosition(int stageId) => stageId is 80 or 90;

    private readonly int _stageId;
    private List<WarningRecord>? _warnings;

    internal UnitContext(int stageId, int index, long key, CancellationToken cancellation)
    {
        _stageId = stageId;
        Index = index;
        Key = key;
        Cancellation = cancellation;
    }

    /// <summary>单元在本阶段中的下标（按单元阶段为槽位号，按输出层阶段为输出层号）。</summary>
    public int Index { get; }

    public long Key { get; }

    public CancellationToken Cancellation { get; }

    /// <summary>长循环中的取消检查：每 <paramref name="every"/> 次调用检查一次，抛出携带同一令牌的异常。</summary>
    public void CheckCancel(ref int counter, int every)
    {
        if (++counter >= every)
        {
            counter = 0;
            Cancellation.ThrowIfCancellationRequested();
        }
    }

    public void Warn(WarningCode code, in WarningLocation location, Messages.MessageText message)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(message);
        if (!WarningRegistry.IsRegistered(code) || !code.AllowsStage(_stageId)
            || (location.StreamPosition.HasValue && !MaySetStreamPosition(_stageId)))
        {
            throw new PipelineFailureException(
                Geo.GeoErrorCategory.Internal,
                Messages.MessageTable.Text("E-WARN-UNREGISTERED.stage", ("code", code.Code)));
        }

        _warnings ??= [];
        _warnings.Add(WarningRecord.Of(code, Key, _warnings.Count, location, null, message));
    }

    internal WarningRecord[]? TakeWarnings() => _warnings is null ? null : [.. _warnings];

    private List<RecordedR1>? _r1;
    private List<SafetyCheckNotDone>? _notDone;

    /// <summary>
    /// 记录一条判出但不在此终止运行的 R1（先判后报）。本单元随后照常产出完整结果；记录进入 <see cref="RunResult.RecordedR1"/>，不论本单元或更早的单元是否失败。
    /// </summary>
    public void RecordR1(SupportReason reason)
    {
        ArgumentNullException.ThrowIfNull(reason.Key);
        ArgumentNullException.ThrowIfNull(reason.Message);
        (_r1 ??= []).Add(new RecordedR1(Key, reason));
    }

    /// <summary>记录本单元某项安全检查"未判"（<see cref="SafetyCheckNotDone"/>）。</summary>
    public void RecordSafetyCheckNotDone(string check, string stage, string cause, string detail)
    {
        ArgumentNullException.ThrowIfNull(check);
        ArgumentNullException.ThrowIfNull(stage);
        ArgumentNullException.ThrowIfNull(cause);
        ArgumentNullException.ThrowIfNull(detail);
        (_notDone ??= []).Add(new SafetyCheckNotDone(check, stage, cause, Key, detail));
    }

    internal UnitRecords? TakeRecords() => _r1 is null && _notDone is null ? null : new UnitRecords([.. _r1 ?? []], [.. _notDone ?? []]);
}

/// <summary>
/// 不执行、由别的槽位的结果得出的槽位（D-PERF-011 副本）。
/// </summary>
/// <param name="SourceOf">槽位 → 来源槽位；−1 为照常执行。来源本身必须照常执行。</param>
/// <param name="Move">（槽位，来源的结果）→ 本槽位的结果。</param>
/// <param name="Warnings">（槽位，本槽位的单元键，来源的警告）→ 本槽位的警告；来源发不出警告的阶段为 null。</param>
internal sealed record CopiedSlots<T>(Func<int, int> SourceOf, Func<int, T, T> Move, Func<int, long, WarningRecord[]?, WarningRecord[]?>? Warnings = null)
    where T : class;

/// <summary>
/// 并行阶段执行器。循环体只写自己的槽位；失败写入槽位；键大于已知最小安全拒绝键（E-SAFETY-REJECT）的单元可直接跳过
/// （非安全类失败不跳过）；取消路径不置完成。
/// </summary>
public static class StageExecutor
{
    /// <param name="stageId">阶段 ID。</param>
    /// <param name="rankOf">单元下标 → 合并序（按输出层阶段为该层首单元的合并序）。</param>
    /// <param name="body">阶段体：纯函数，只读不可变上游。</param>
    /// <param name="slotAt">非 null 时按它给出的次序逐项动态取，代替按段分块（P4 按合并序，各组最重的第 0 层单元一开始就各占一个线程）。只改开工次序，槽位、键与结果的取用不变。</param>
    /// <summary>仅供测试：单元**完成**时（正常返回、或抛出后已写入失败槽位；被跳过、被取消的不计）调用一次（阶段号、槽位号），与 <see cref="PipelineRun.UnitPlanProbe"/>
    /// 独立推出的预期单元比对。生产代码不设置；AsyncLocal。</summary>
    internal static readonly AsyncLocal<Action<int, int>?> UnitRunProbe = new();

    public static UnitSlot<T>[] RunParallel<T>(
        int stageId,
        string stageName,
        int count,
        Func<int, int> rankOf,
        Func<UnitContext, T> body,
        RunOptions options,
        Func<int, int>? slotAt = null,
        Func<int, long>? progressWeight = null)
        where T : class => RunParallel(stageId, stageName, count, rankOf, body, options, null, slotAt, progressWeight);

    /// <summary>同上；<paramref name="copies"/> 给出的槽位不执行 <paramref name="body"/>，全部其余单元结束后由来源槽位填出。来源失败或被跳过的记为跳过（失败仍由来源报出）。</summary>
    internal static UnitSlot<T>[] RunParallel<T>(
        int stageId,
        string stageName,
        int count,
        Func<int, int> rankOf,
        Func<UnitContext, T> body,
        RunOptions options,
        CopiedSlots<T>? copies,
        Func<int, int>? slotAt = null,
        Func<int, long>? progressWeight = null)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(rankOf);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(options);
        var slots = new UnitSlot<T>[count];
        int[] permutation = Permutation(count, stageId, options.Schedule);
        long minFailed = long.MaxValue;
        CancellationToken token = options.Cancellation;
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = options.MaxDegreeOfParallelism, CancellationToken = token };

        // 阶段内进度：没挂接收方或该阶段没有区间时为 null；权重只在挂了接收方时求。
        long[]? weights = null;
        SliceProgress.Band? band = null;
        if (SliceProgress.Sink.Value is not null && SliceProgress.StageBand(stageId) is not null)
        {
            long total = count;
            if (progressWeight is not null || copies is not null)
            {
                weights = new long[count];
                total = 0;
                for (int t = 0; t < count; t++)
                {
                    // 副本槽位不占进度：填出的时间可以不计。
                    total += weights[t] = copies is not null && copies.SourceOf(t) >= 0 ? 0 : Math.Max(1, progressWeight?.Invoke(t) ?? 1);
                }
            }

            band = SliceProgress.BeginStage(stageId, total);
        }

        void Unit(int k)
        {
            int t = slotAt is null ? permutation[k] : slotAt(permutation[k]);
            if (copies is not null && copies.SourceOf(t) >= 0)
            {
                return; // 由 Fill 填出
            }

            long key = UnitKey.Of(stageId, rankOf(t));
            if (options.Schedule.Kind == ScheduleKind.Yield)
            {
                YieldFor(options.Schedule.Seed, stageId, t);
            }

            bool finished = false;
            UnitContext? ctx = null;
            try
            {
                if (key > Volatile.Read(ref minFailed))
                {
                    slots[t].State = SlotState.Skipped; // 更小键已失败
                    finished = true;
                    return;
                }

                token.ThrowIfCancellationRequested(); // 单元入口检查点，携带同一令牌
                ctx = new UnitContext(stageId, t, key, token);
                slots[t].Value = body(ctx) ?? throw new InvalidOperationException("stage body returned null");
                slots[t].Warnings = ctx.TakeWarnings();
                slots[t].Records = ctx.TakeRecords();
                slots[t].State = SlotState.Ok;
                finished = true;
                UnitRunProbe.Value?.Invoke(stageId, t);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
#pragma warning disable CA1031 // 失败写入槽位而不穿出循环体（ADR-004 P4-4.1）。
            catch (Exception ex)
#pragma warning restore CA1031
            {
                slots[t].Failure = FailureRecord.FromException(ex, key, stageName, default);
                slots[t].State = SlotState.Failed;
                slots[t].Records = ctx?.TakeRecords(); // 先判后报：失败单元在失败前写下的记录同样保留
                UnitRunProbe.Value?.Invoke(stageId, t);

                // 红线：E-SAFETY-REJECT 优先于一切其他失败；非安全类失败不得让键更大的单元跳过，
                // 否则这些单元中的安全拒绝查不到，Worker 会回退原版。跳过是"可"，不跳只多花时间。
                if (slots[t].Failure!.ReasonCode == PipelineRun.SafetyRejectCode)
                {
                    UpdateMin(ref minFailed, key);
                }
                finished = true;
            }
            finally
            {
                if (finished)
                {
                    options.Progress?.UnitFinished(stageId); // 取消路径不计
                    band?.Advance(weights is null ? 1 : weights[t]);
                }
            }
        }

        if (slotAt is null)
        {
            Parallel.For(0, count, parallel, Unit);
        }
        else
        {
            Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(Positions(count), System.Collections.Concurrent.EnumerablePartitionerOptions.NoBuffering), parallel, Unit);
        }

        if (copies is not null)
        {
            Fill(slots, copies, stageId, stageName, rankOf, options, parallel);
        }

        return slots;
    }

    /// <summary>由来源槽位填出副本槽位：值经 <see cref="CopiedSlots{T}.Move"/>，警告经 <see cref="CopiedSlots{T}.Warnings"/>，旁路记录照抄、换成本单元的键。</summary>
    private static void Fill<T>(UnitSlot<T>[] slots, CopiedSlots<T> copies, int stageId, string stageName, Func<int, int> rankOf, RunOptions options, ParallelOptions parallel)
        where T : class
    {
        Parallel.For(0, slots.Length, parallel, t =>
        {
            int source = copies.SourceOf(t);
            if (source < 0)
            {
                return;
            }

            long key = UnitKey.Of(stageId, rankOf(t));
            UnitSlot<T> from = slots[source];
            if (from.State != SlotState.Ok)
            {
                slots[t].State = SlotState.Skipped;
            }
            else
            {
                try
                {
                    slots[t].Value = copies.Move(t, from.Value!);
                    slots[t].Warnings = copies.Warnings?.Invoke(t, key, from.Warnings);
                    slots[t].Records = from.Records?.WithKey(key);
                    slots[t].State = SlotState.Ok;
                }
#pragma warning disable CA1031 // 同单元体：失败写入槽位而不穿出循环体（ADR-004 P4-4.1）。
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    slots[t].Failure = FailureRecord.FromException(ex, key, stageName, default);
                    slots[t].State = SlotState.Failed;
                }

                UnitRunProbe.Value?.Invoke(stageId, t);
            }

            options.Progress?.UnitFinished(stageId);
        });
    }

    /// <summary>收集各阶段槽位中的失败，返回键最小的一条（E-SAFETY-REJECT 优先）。</summary>
    public static FailureRecord? MinFailure<T>(ReadOnlySpan<UnitSlot<T>> slots, FailureRecord? current)
        where T : class
    {
        FailureRecord? best = current;
        foreach (UnitSlot<T> s in slots)
        {
            if (s.State != SlotState.Failed)
            {
                continue;
            }

            // E-SAFETY-REJECT 优先于一切其他失败（与 PipelineRun.Record 同口径）；同类之内键小者优先。
            bool safe = s.Failure!.ReasonCode == PipelineRun.SafetyRejectCode;
            bool bestSafe = best is not null && best.ReasonCode == PipelineRun.SafetyRejectCode;
            if (best is null || (safe && !bestSafe) || (safe == bestSafe && s.Failure.UnitKey < best.UnitKey))
            {
                best = s.Failure;
            }
        }

        return best;
    }

    private static IEnumerable<int> Positions(int count)
    {
        for (int k = 0; k < count; k++)
        {
            yield return k;
        }
    }

    /// <summary>乱序钩子的排列 π，在顺序代码中生成。</summary>
    internal static int[] Permutation(int count, int stageId, ScheduleMode mode)
    {
        var p = new int[count];
        for (int i = 0; i < count; i++)
        {
            p[i] = mode.Kind == ScheduleKind.Reverse ? count - 1 - i : i;
        }

        if (mode.Kind == ScheduleKind.Shuffle)
        {
            var rng = new Xoshiro256(Xoshiro256.SplitMix64Mix(mode.Seed, (ulong)stageId));
            for (int i = count - 1; i > 0; i--)
            {
                int j = (int)rng.NextBelow((ulong)i + 1);
                (p[i], p[j]) = (p[j], p[i]);
            }
        }

        return p;
    }

    private static void YieldFor(ulong seed, int stageId, int slot)
    {
        var rng = new Xoshiro256(Xoshiro256.SplitMix64Mix(seed, (ulong)stageId, (ulong)slot));
        ulong r = rng.NextBelow(4);
        if (r == 0)
        {
            Thread.Yield();
        }
        else if (r == 1)
        {
            Thread.Sleep((int)rng.NextBelow(3));
        }
    }

    private static void UpdateMin(ref long target, long value)
    {
        long current = Volatile.Read(ref target);
        while (value < current)
        {
            long seen = Interlocked.CompareExchange(ref target, value, current);
            if (seen == current)
            {
                return;
            }

            current = seen;
        }
    }
}
