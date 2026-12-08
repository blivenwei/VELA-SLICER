using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo.Region;
using SlicerNet.Core.Geo.Region.Clipper;

namespace SlicerNet.Core.Geo;

/// <summary>
/// 区域运算的工作区：持有复用的缓冲与库实例，按需增长、跨调用复用。不透明句柄。
/// 不含任何影响结果的状态：同一输入用新工作区、复用的工作区或"投毒"后的工作区，输出逐字节相同。一个工作区同一时刻只能被一个调用使用（每个工作单元独占）。
/// </summary>
public sealed class GeoWorkspace
{
    internal RingBuffer A { get; } = new();

    internal RingBuffer B { get; } = new();

    internal RingBuffer C { get; } = new();

    internal RingBuffer Clip { get; } = new();

    /// <summary>缺陷检测：共用前置扫描器（见 <see cref="SharedScanDefectDetector"/>）。只在测试中另行设置（故障注入：检测器内部错误须报 E-GEO-INTERNAL）。</summary>
    internal IDefectDetector Scanner { get; init; } = new SharedScanDefectDetector();

    internal SnapRounder Snap { get; } = new();

    internal ArrangementRebuilder Rebuild { get; } = new();

    internal HoleTreeBuilder Tree { get; } = new();

    internal ExactSimplifier Simplifier { get; } = new();

    internal OpenClipper Open { get; } = new();

    internal ContactSet Contacts { get; } = new();

    internal ClipperState Clipper { get; } = new();

    internal FinishScratch Finish { get; } = new();

    /// <summary>诊断计数（不影响结果）。</summary>
    public GeoDiagnostics Diagnostics { get; } = new();

    // ---- 只在测试中设置的钩子（故障注入、实验、分步计时）。发布产物中恒为默认值。

    /// <summary>测试：覆盖 P3 布尔的 PreserveCollinear（E-P4c 判定规则）。</summary>
    internal bool? PreserveCollinearOverride { get; set; }

    /// <summary>测试：每步结束时的观察者（分步计时、取库输出与修复输出做位移统计）。</summary>
    internal IRegionObserver? Observer { get; set; }

    /// <summary>测试：在 P4c 之后篡改环，用于验证 E-GEO-INTERNAL 的类别、消息与 1/N 线程一致。</summary>
    internal Action<RingBuffer>? AfterRebuildFault { get; set; }

    /// <summary>测试：把全部缓冲的有效区之外写成哨兵值。</summary>
    internal void Poison()
    {
        A.Poison();
        B.Poison();
        C.Poison();
        Clip.Poison();
    }
}

/// <summary>区域运算的诊断计数。只用于记录，不进入任何输出。</summary>
public sealed class GeoDiagnostics
{
    /// <summary>P4 精确修复（吸附 + 重建）被触发的次数。</summary>
    public int RepairCount { get; internal set; }

    /// <summary>圆弧容差被夹取的次数（I-GEO-ARC-CLAMP）。</summary>
    public int ArcClampCount { get; internal set; }

    /// <summary>简化候选因不满足安全条件而保留的次数（I-GEO-SIMPLIFY-KEPT）。</summary>
    public int SimplifyKeptCount { get; internal set; }

    /// <summary>经幂等快速通道直接返回输入的次数。</summary>
    public int FastPathCount { get; internal set; }

    /// <summary>丢弃的退化开放折线数：少于 2 个不同顶点（含全部点重合）的折线。</summary>
    public int DroppedPolylineCount { get; internal set; }

    /// <summary>单组并集 / 规范化的输入已严格简单、因而不经库直接进入 P5 的次数。</summary>
    public int SimpleInputCount { get; internal set; }

    public void Reset()
    {
        RepairCount = 0;
        ArcClampCount = 0;
        SimplifyKeptCount = 0;
        FastPathCount = 0;
        SimpleInputCount = 0;
        DroppedPolylineCount = 0;
    }
}

internal enum RegionStage
{
    Input = 0,
    Library = 1,
    Detect = 2,
    Repair = 3,
    Normalize = 4,
    Output = 5,
}

/// <summary>测试用观察者：每步结束时调用，<paramref name="rings"/> 为该步结束时的环（全局坐标），调用方不得修改。</summary>
internal interface IRegionObserver
{
    public void OnStage(RegionStage stage, RingBuffer rings);
}

/// <summary>每次运行一个的工作区池。借出次序与调度有关，但工作区不携带影响结果的状态。</summary>
internal sealed class GeoWorkspacePool
{
    private readonly Stack<GeoWorkspace> _free = new();
    private readonly object _gate = new();

    public GeoWorkspace Rent()
    {
        lock (_gate)
        {
            return _free.Count > 0 ? _free.Pop() : new GeoWorkspace();
        }
    }

    /// <summary>归还前清零诊断计数，使计数不跨单元累加、不随借出次序变化。</summary>
    public void Return(GeoWorkspace ws)
    {
        ArgumentNullException.ThrowIfNull(ws);
        ws.Diagnostics.Reset();
        lock (_gate)
        {
            _free.Push(ws);
        }
    }
}
