using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Support;

/// <summary>有机树生长（S4）的设置。长度为 nm。</summary>
public sealed record TreeGrowthSettings(
    OrganicTreeParameters Tree,
    CommonSupportParameters Common,
    Point2 LineOrigin = default)
{
    internal const long MaxLandingGapNm = 200_000;

    /// <summary>"最小 XY 模式"可用：xy &gt; xy_min。</summary>
    public bool MinXyMode => Tree.XyNm > Tree.XyMinNm;

    /// <summary>落模型的竖直间隙 g = z_b·h。</summary>
    public long LandingGapNm => Tree.BottomGapLayers * Tree.LayerHeightNm;

    /// <summary>g ≤ min(h, 0.2 mm)（nm 整数、含等号）。</summary>
    public bool LandingGapAllowed => LandingGapNm <= Math.Min(Tree.LayerHeightNm, MaxLandingGapNm);

    /// <summary>本次生长是否允许落在模型上：允许落模型（!<c>support_on_build_plate_only</c>）且满足 g 上限。不满足时整次按只到床生长（本引擎的树不落在模型上）。</summary>
    public bool RestsOnModel => Tree.RestsOnModel && LandingGapAllowed;

    /// <summary>
    /// 筏接触层：层号（= 筏层数 − 1，原版 first_tree_layer）、接触区（物体第 0 层 ⊕ <c>raft_expansion</c>）与外扩量；无筏时层号为 −1。
    /// 放尖端前作该层深度 0 的顶盖，放完后清掉其下各层的深度 0 顶盖与元素，并删接触层上落在接触区内且距边不超过 2 × 外扩的尖端〔Lix TreeSupport3D.cpp〕。
    /// </summary>
    public int RaftContactLayer { get; init; } = -1;

    /// <summary>筏接触区（见 <see cref="RaftContactLayer"/>）。</summary>
    public PolygonSet RaftContactArea { get; init; } = PolygonSet.Empty;

    public long RaftExpansionNm { get; init; }

    /// <summary>有机树照 Bambu：生长不扩底、合并伸展上限、成形照 Bambu。</summary>
    public bool Bambu { get; init; }
}

/// <summary>
/// 一个树节点（S4 的输出，供 S5 平滑与成管）：层号（物体层网格）、圆心（参照实例的任务坐标 nm）、绘制半径与碰撞半径、
/// 上层父节点（<see cref="TreeLayer.Nodes"/> 中上一层的下标）与下层子节点（下一层的下标，根为 −1）、状态。
/// </summary>
/// <param name="Layer">物体层号。</param>
/// <param name="Position">圆心。</param>
/// <param name="RadiusNm">绘制半径：r(有效离尖端层数, 扩底次数)。</param>
/// <param name="CollisionRadiusNm">碰撞半径（不大于绘制半径；超出部分由 S5 组装时减碰撞）。</param>
/// <param name="Parents">上一层中由本节点支撑的节点。</param>
/// <param name="Child">下一层中支撑本节点的节点；根为 −1。</param>
/// <param name="ToBuildPlate">到床的枝。</param>
/// <param name="RestsOnModel">本节点是落在模型上的根（S5 据此取底部接触种子；最低一片照原版不出线）。</param>
/// <param name="SupportsRoof">支撑顶盖。</param>
/// <param name="DistanceToTop">离所支撑的最高尖端的层数。</param>
/// <param name="FootIncreases">扩底次数 ef（可为小数）。</param>
/// <param name="Locked">原地不动的节点（顶盖下尖端在界面层数内不动）；S5 平滑照原版不按它锁定。</param>
/// <param name="MissingRoofLayers">尚未生成的顶盖层数（尖端强制成顶而未能向下延伸时，原版在成形时把树枝截面补作顶盖〔Lix〕；S5 用）。</param>
/// <param name="RoofRecoveryDepth">补作顶盖时的接触深度。</param>
/// <param name="RootGracious">落模型的根是"优雅落模型"（根挪到可落区内，原版 to_model_gracious）；S5 据此决定根部取底部接触还是向下补层。</param>
public sealed record TreeNode(
    int Layer,
    Point2 Position,
    long RadiusNm,
    long CollisionRadiusNm,
    IReadOnlyList<int> Parents,
    int Child,
    bool ToBuildPlate,
    bool RestsOnModel,
    bool SupportsRoof,
    int DistanceToTop,
    double FootIncreases,
    bool Locked,
    int MissingRoofLayers,
    int RoofRecoveryDepth,
    bool RootGracious = false);

/// <summary>顶盖区：层号、接触深度（0 = 顶部接触层，1 起为向下的界面层）与区域。S5 按深度归入顶部接触 / 界面 / 基体界面。</summary>
public sealed record TreeRoof(int Layer, int Depth, PolygonSet Area);

/// <summary>一层的树节点与顶盖（按层号）。节点次序为规范序（尖端插入序；合并后为原版空间分桶的结果次序），与线程数无关。</summary>
public sealed record TreeLayer(int Layer, IReadOnlyList<TreeNode> Nodes, IReadOnlyList<TreeRoof> Roofs);

/// <summary>
/// 未获支撑的悬垂（<c>W-SUP-OVERHANG-UNSUPPORTED</c> 的来源，S4 部分）：悬垂层号、未获支撑的面积（mm²）与舍去的尖端数。
/// 面积 = 尖端区内只由舍去的尖端覆盖、不被保留的尖端覆盖的部分（覆盖半径 ½·√(D_l² + L_c²)）+ 悬垂中连尖端区 ⊕ l/2 也够不到的部分。
/// </summary>
public sealed record UnsupportedOverhang(int OverhangLayer, double AreaMm2, int DroppedTips);

/// <summary>生长统计（送审用）。删除按原因分计：<see cref="LostBranches"/> 影响区下传失败；<see cref="ShortToModel"/> 落模型不足最少高度。</summary>
public sealed record TreeGrowthStats(
    int TipsInserted,
    int TipsDropped,
    int LostBranches,
    int ShortToModel,
    int Steps,
    int StepsOverSlow);

/// <summary>
/// 一个复用组的有机树生长结果（P6s 内部中间结果）：每层节点与顶盖（参照实例的任务坐标）、未获支撑的悬垂、统计；
/// <see cref="RestsOnModel"/> 为本次是否允许落模型（含落模型间隙上限）。
/// </summary>
public sealed record TreeGrowthResult(IReadOnlyList<TreeLayer> Layers, IReadOnlyList<UnsupportedOverhang> Unsupported, TreeGrowthStats Stats, bool RestsOnModel);
