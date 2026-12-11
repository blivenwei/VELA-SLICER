using SlicerNet.Core.Pipeline.Warnings;

namespace SlicerNet.Core.Slicing;

/// <summary>切片模块的警告码。<see cref="All"/> 由 <c>WarningRegistry</c> 拼接。未截到分量与开头 / 中间空层由 P5a 以场景校验结果报告；L2 丢弃的开放链计入 P3
/// 槽位的层报告（`SliceMeshReport`），不另发警告。</summary>
public static class SlicingWarnings
{
    /// <summary>同一实例耗材不同的零件体积重叠。归属按零件体积比（≥ 1.5 时小者胜），否则按对象列表中的先后，与耗材号无关。现行写法每（实例，层）由写入者发一条；按零件对每对一条、附体积比与胜者的格式由 P5a 汇总，尚未做。</summary>
    public static readonly WarningCode PartOverlap = new("W-SLC-PART-OVERLAP", SlicingStages.RegionStageId, "S-SLC-001 3.4.2a");

    /// <summary>
    /// 多头独立层高：粗层截面按较厚一方让出，减除面积 &gt; A_ov（W-MT-008）。场景校验排序 RuleOrder = 1208（W-MT-00n = 1200 + n）。
    /// 消息字段：层号、组号、减除面积（不带余量的 area(R − (R − O))，不计余量带）、减除前与 O 的交集面积（供排障）。由 P4 发出。
    /// </summary>
    public static readonly WarningCode MultiHeadYield = new("W-MT-008", SlicingStages.RegionStageId, "S-MT-001 3.3.4, 3.8");

    /// <summary>本模块全部警告码（登记顺序）。</summary>
    /// <summary>物体带多色涂色且耗材数 &gt; 1 时 XY 轮廓 / 孔补偿不生效〔照 Lix PrintObjectSlice.cpp：CRITICAL 告警，文本照原版〕。</summary>
    public static readonly WarningCode XyCompensationPainted = new("W-SLC-XY-COMP-PAINTED", SlicingStages.RegionStageId, "S-SLC-001 3.5.2");

    /// <summary>U_all 中耗材收缩补偿取值不同：照切、照原版告警〔照 Lix Print.cpp，文本照原版〕。由 P2 发出。</summary>
    public static readonly WarningCode ShrinkMismatch = new("W-SLC-SHRINK-MISMATCH", Pipeline.StageIds.SupportAndPreSliceChecks, "S-SLC-001 3.9");

    /// <summary>加加速度过低：照切、照原版告警〔照 Lix Print.cpp，文本照原版〕。由 P2 发出。</summary>
    public static readonly WarningCode JerkLow = new("W-SLC-JERK-LOW", Pipeline.StageIds.SupportAndPreSliceChecks, "S-GC-001 3.3.2a");

    /// <summary>加加速度高于机器上限、写出时封顶：照切、照原版告警〔照 Lix Print.cpp，文本照原版〕。由 P2 发出。</summary>
    public static readonly WarningCode JerkCapped = new("W-SLC-JERK-CAPPED", Pipeline.StageIds.SupportAndPreSliceChecks, "S-GC-001 3.3.2a");

    /// <summary>多头独立层高按区域合层的 validate 告警 W-RLH-001–009〔照 Lix Print.cpp，文本照原版，各类全作业一次〕。由 P3 发出。</summary>
    public static readonly WarningCode[] RegionRun =
    [
        new("W-RLH-001", SlicingStages.SliceStageId, "D-RLH-001 2c"),
        new("W-RLH-002", SlicingStages.SliceStageId, "D-RLH-001 2c"),
        new("W-RLH-003", SlicingStages.SliceStageId, "D-RLH-001 2c"),
        new("W-RLH-004", SlicingStages.SliceStageId, "D-RLH-001 2c"),
        new("W-RLH-005", SlicingStages.SliceStageId, "D-RLH-001 2c"),
        new("W-RLH-006", SlicingStages.SliceStageId, "D-RLH-001 2c"),
        new("W-RLH-007", SlicingStages.SliceStageId, "D-RLH-001 2c"),
        new("W-RLH-008", SlicingStages.SliceStageId, "D-RLH-001 2c"),
        new("W-RLH-009", SlicingStages.SliceStageId, "D-RLH-001 2c"),
    ];

    /// <summary>官方 2.4.1 热床与耗材提示（照切）〔FilamentHotBedNozzleRules.cpp、Plater.cpp 13388–13430 与 22820–22945，D-BED-001〕。由 P2 发出。</summary>
    public static readonly WarningCode BedGraphicEffect = new("W-BED-001", Pipeline.StageIds.SupportAndPreSliceChecks, "S-SLC-001 3.9");

    /// <summary>光面 PEI 热床上用了非 PLA 耗材（无 TPU 时）。</summary>
    public static readonly WarningCode BedSmoothPeiNotPla = new("W-BED-002", Pipeline.StageIds.SupportAndPreSliceChecks, "S-SLC-001 3.9");

    /// <summary>光面 PEI 热床上用了 TPU。</summary>
    public static readonly WarningCode BedSmoothPeiTpu = new("W-BED-003", Pipeline.StageIds.SupportAndPreSliceChecks, "S-SLC-001 3.9");

    /// <summary>低温冷打钢板上用了 TPU（未拦切时；官方为严重警告）。</summary>
    public static readonly WarningCode BedCoolSteelTpu = new("W-BED-004", Pipeline.StageIds.SupportAndPreSliceChecks, "S-SLC-001 3.9");

    public static readonly WarningCode[] All = [PartOverlap, MultiHeadYield, XyCompensationPainted, ShrinkMismatch, JerkLow, JerkCapped, .. RegionRun, BedGraphicEffect, BedSmoothPeiNotPla, BedSmoothPeiTpu, BedCoolSteelTpu];
}
