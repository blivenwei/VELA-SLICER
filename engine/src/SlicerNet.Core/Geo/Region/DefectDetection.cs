using System.Threading;

namespace SlicerNet.Core.Geo.Region;

/// <summary>缺陷类别。前四类属于"自相交"族，报告时优先于 T 形。</summary>
internal enum DefectKind
{
    /// <summary>D-X：两边内部交叉。</summary>
    Cross = 0,

    /// <summary>D-O：共线重叠（含同一环相邻两边的折返）。</summary>
    Overlap = 1,

    /// <summary>D-P：同一环中坐标重复出现（重复顶点，即两条不相邻边有公共端点的夹点）。</summary>
    Pinch = 2,

    /// <summary>D-V：不同环在共享坐标处交错（扇区检查不通过）。</summary>
    VertexCross = 3,

    /// <summary>D-T：一个顶点落在某条边的开内部。</summary>
    TJunction = 4,

    /// <summary>D-N：方向与孔洞树深度的奇偶不一致（由建树判定，不由扫描判定）。</summary>
    Nesting = 5,
}

/// <summary>
/// 一处缺陷：违例点 q 与肇事元素。Cross / Overlap / VertexCross 给出两条边 (Ring, Edge) &lt; (OtherRing, OtherEdge)；
/// Pinch 给出同环两顶点 (Ring, Edge = 顶点号) &lt; (OtherRing, OtherEdge = 顶点号)；
/// TJunction 给出顶点 (Ring, Edge = 顶点号) 与开内部含 q 的边 (OtherRing, OtherEdge)；Nesting 只给 Ring。边 i 为环中顶点 i → i + 1。
/// </summary>
internal readonly record struct Defect(DefectKind Kind, RationalPoint Point, int Ring, int Edge, int OtherRing, int OtherEdge)
{
    public string Code => Kind switch
    {
        DefectKind.Cross => "D-X",
        DefectKind.Overlap => "D-O",
        DefectKind.Pinch => "D-P",
        DefectKind.VertexCross => "D-V",
        DefectKind.TJunction => "D-T",
        _ => "D-N",
    };
}

/// <summary>
/// 缺陷检测的内部接口。实现为 <see cref="SharedScanDefectDetector"/>（GEO 共用前置扫描器），事件次序为 (y, x, …)。接口约定：
/// - 缺陷类别：<see cref="DefectKind"/>（D-N 由建树判定，不经本接口）；
/// - 报告：违例点按事件序 (y, x) 最小，不转置；同点上"自相交"族（重复顶点、重叠、交叉、交错）优先于 T 形，再取索引最小的肇事元素。
///   方向、嵌套、卷绕检查关闭；P4c 的卷绕数扫描仍为本模块自有；
/// - 内部错误：前置条件不满足或扫描器内部检查点抛 <see cref="InvariantViolationException"/>，管线报 E-GEO-INTERNAL；
/// - 错误映射：区域管线把检测到的缺陷一律映射为 <see cref="GeoErrorCode.Internal"/>（P4c 复核、P5 后置检查），
///   输入预检查（Voronoi、三角剖分）由各自模块映射到自己的原因码。
/// </summary>
internal interface IDefectDetector
{
    /// <summary>有缺陷时返回 true，并按上述全序给出最小的一处。</summary>
    public bool TryFindFirstDefect(RingBuffer rings, CancellationToken ct, out Defect defect);
}
