using System;
using System.Threading;
using SlicerNet.Core.Geo.Scan;

namespace SlicerNet.Core.Geo.Region;

/// <summary>布尔管线的扫描策略：MinInEventOrder，推迟条件类；方向、嵌套、卷绕检查关闭（嵌套错误由建树判定）；扇区判据恒真（不做 TRI 的楔形包含）。</summary>
internal readonly struct BoolPolicy : IScanPolicy
{
    public StopRule Stop => StopRule.MinInEventOrder;

    public bool DeferConditional => true;

    public bool CheckOrientation => false;

    public bool CheckNesting => false;

    public bool CheckWinding => false;

    public bool SectorCriterion(ReadOnlySpan<DirEntry> entries) => true;
}

/// <summary>
/// <see cref="IDefectDetector"/> 的正式实现：调用共用扫描器 <c>Scan&lt;BoolPolicy, NoSink, byte&gt;</c>，把中性违例种类映射为布尔管线的缺陷类别：
/// - <c>DuplicateVertex</c> → D-P（元素为同环两顶点：Ring/Edge 为第一顶点，OtherRing/OtherEdge 为第二顶点）；
/// - <c>Overlap</c> → D-O，<c>Crossing</c> → D-X，<c>Interleave</c> → D-V（元素为两边）；
/// - <c>TContact</c> → D-T（Ring/Edge 为顶点，OtherRing/OtherEdge 为开内部含该点的边）；
/// - <c>PolicySector</c> 在扇区判据恒真时不会出现，防御性地按 D-V 报告；
/// - 条件类 <c>Alternation</c>（不同环在共享点处入边、出边不交替，即方向与深度不一致）不作为缺陷：它属于 D-N，由建树判定；方向、卷绕、嵌套三项检查关闭，不会出现。
/// 内部错误：前置条件（环长 ≥ 3、无零长边）不满足，或扫描器给出内部检查点（<see cref="ScanStatus.Internal"/>），都抛 <see cref="InvariantViolationException"/>，
/// 由管线转为 E-GEO-INTERNAL，不当作缺陷（否则 P4a 会静默进入修复）。<see cref="RingBuffer"/> 在加环时已删除相邻重复点、丢弃顶点数 &lt; 3 的环，
/// 检测器见到它们只能是管线自身的不变式被破坏（不先删再扫）。同环不相邻位置的重复坐标仍是输入缺陷 D-P，照常进入修复。
/// 违例点为扫描器给出的几何违例点（MinInEventOrder），约分到最简后报告。工作区随实例复用，无浮点。
/// </summary>
internal sealed class SharedScanDefectDetector : IDefectDetector
{
    private ScanWorkspace<byte> _ws = new();
    private int[] _lengths = new int[16];
    private ScanRingRole[] _roles = new ScanRingRole[16];
    private int[] _components = new int[16];
    private sbyte[] _orientation = new sbyte[16];

    public bool TryFindFirstDefect(RingBuffer rings, CancellationToken ct, out Defect defect)
    {
        int nr = rings.RingCount;
        if (nr == 0)
        {
            defect = default;
            return false;
        }

        Precondition(rings);

        if (_lengths.Length < nr)
        {
            int cap = Math.Max(nr, _lengths.Length * 2);
            _lengths = new int[cap];
            _roles = new ScanRingRole[cap]; // 全部 Unspecified
            _components = new int[cap];
            _orientation = new sbyte[cap];
        }

        for (int r = 0; r < nr; r++)
        {
            _lengths[r] = rings.Length(r);
        }

        var input = new ScanInput(rings.V, _lengths.AsSpan(0, nr), _roles.AsSpan(0, nr), _components.AsSpan(0, nr));
        var sink = default(NoSink<byte>);
        ScanResult res = SimpleRegionScanner.Scan<BoolPolicy, NoSink<byte>, byte>(input, ref _ws, ref sink, _orientation.AsSpan(0, nr), ct);
        return FromResult(res, out defect);
    }

    internal static bool FromResult(in ScanResult res, out Defect defect)
    {
        switch (res.Status)
        {
            case ScanStatus.Pass:
                defect = default;
                return false;
            case ScanStatus.Internal:
                throw new InvariantViolationException("scan", new Defect(DefectKind.TJunction, default, -1, -1, -1, -1), "SCAN-" + res.Checkpoint);
        }

        ScanViolation v = res.Violation;
        RationalPoint q = RationalPoint.Reduce(v.Point.X, v.Point.Y, v.Point.D);
        switch (v.Kind)
        {
            case ScanViolationKind.DuplicateVertex:
                defect = new Defect(DefectKind.Pinch, q, v.A.Ring, v.A.Index, v.B.Ring, v.B.Index);
                return true;
            case ScanViolationKind.Overlap:
                defect = new Defect(DefectKind.Overlap, q, v.A.Ring, v.A.Index, v.B.Ring, v.B.Index);
                return true;
            case ScanViolationKind.Crossing:
                defect = new Defect(DefectKind.Cross, q, v.A.Ring, v.A.Index, v.B.Ring, v.B.Index);
                return true;
            case ScanViolationKind.Interleave:
            case ScanViolationKind.PolicySector:
                defect = new Defect(DefectKind.VertexCross, q, v.A.Ring, v.A.Index, v.B.Ring, v.B.Index);
                return true;
            case ScanViolationKind.TContact:
                defect = new Defect(DefectKind.TJunction, q, v.B.Ring, v.B.Index, v.A.Ring, v.A.Index);
                return true;
            default:
                // 条件类（BOOL 配置下只可能是 Alternation）：D-N，由 P5-2 判定。
                defect = default;
                return false;
        }
    }

    private static void Precondition(RingBuffer rings)
    {
        ReadOnlySpan<Point2> all = rings.V;
        for (int r = 0; r < rings.RingCount; r++)
        {
            int s = rings.Start(r);
            int n = rings.Length(r);
            if (n < 3)
            {
                throw new InvariantViolationException("scan", new Defect(DefectKind.Overlap, RationalPoint.Of(all[s]), r, 0, r, n - 1), "SCAN-RING-LT-3");
            }

            for (int i = 0; i < n; i++)
            {
                int j = i + 1 == n ? 0 : i + 1;
                if (all[s + i] == all[s + j])
                {
                    throw new InvariantViolationException("scan", new Defect(DefectKind.Pinch, RationalPoint.Of(all[s + i]), r, i, r, j), "SCAN-ZERO-EDGE");
                }
            }
        }
    }
}
