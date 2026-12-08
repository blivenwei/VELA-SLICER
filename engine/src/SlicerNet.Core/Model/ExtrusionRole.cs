namespace SlicerNet.Core.Model;

/// <summary>
/// 挤出角色：18 个角色。序数是本引擎内部值，不等于预览文件的冻结序号；<c>;TYPE:</c> 文本与预览序号各有映射表。
/// 只能追加，不得改动已有序数（指纹稳定）。
/// </summary>
public enum ExtrusionRole : byte
{
    OuterWall = 0,
    InnerWall = 1,
    OverhangWall = 2,
    GapInfill = 3,
    SparseInfill = 4,
    InternalSolidInfill = 5,
    TopSurface = 6,
    BottomSurface = 7,
    Bridge = 8,
    InternalBridge = 9,
    Ironing = 10,
    Support = 11,
    SupportInterface = 12,
    SupportTransition = 13,
    Skirt = 14,
    Brim = 15,
    PrimeTower = 16,
    Custom = 17,
}

/// <summary>墙线环类型。</summary>
public enum LoopKind : byte
{
    /// <summary>孔洞树偶数深度、逆时针。</summary>
    Contour = 0,

    /// <summary>孔洞树奇数深度、顺时针（孔的墙）。</summary>
    Hole = 1,
}

/// <summary>填充图案。只能追加。</summary>
public enum InfillPattern : byte
{
    Rectilinear = 0,
    Grid = 1,
    Monotonic = 2,
    MonotonicLine = 3,

    /// <summary>Gyroid 稀疏填充。</summary>
    Gyroid = 4,

    /// <summary>窄内部实心的内部同心环（〔Lix ipConcentricInternal〕）。</summary>
    ConcentricInternal = 5,

    /// <summary>三角形稀疏（三族线，0° / 60° / 120°；〔Lix ipTriangles〕）。</summary>
    Triangles = 6,

    /// <summary>tri-hexagon 稀疏（三族线，第三族平移 1.5·s_f/d；〔Lix ipStars〕）。</summary>
    Stars = 7,

    /// <summary>立方体稀疏（三族线，各族按 ±√0.5·z 平移；〔Lix ipCubic〕）。</summary>
    Cubic = 8,

    /// <summary>对齐直线：rectilinear，层间不转 90°（〔Lix ipAlignedRectilinear，FillAlignedRectilinear::_layer_angle 恒 0〕）。</summary>
    AlignedRectilinear = 9,

    /// <summary>之字（只用于稀疏）：rectilinear，按物体扩展包围盒的线下标奇偶交替游走方向、不回连前一条线（〔Lix ipZigZag，has_consistent_pattern〕）。</summary>
    ZigZag = 10,

    /// <summary>直线（只用于稀疏）：每隔一条斜摆的竖线，近邻相连（〔Lix ipLine，FillLine〕）。</summary>
    Line = 11,

    /// <summary>阿基米德弦：阿基米德螺线裁剪后串接（〔Lix ipArchimedeanChords，FillPlanePath〕）。</summary>
    ArchimedeanChords = 12,

    /// <summary>交叉影线（只用于稀疏，〔Lix ipCrossHatch〕）。</summary>
    CrossHatch = 13,

    /// <summary>顶 / 底面同心（〔Lix ipConcentric，满密度时 Arachne 变宽〕）。</summary>
    Concentric = 14,

    /// <summary>自适应立方（只用于稀疏，〔Lix ipAdaptiveCubic，FillAdaptive〕）。</summary>
    AdaptiveCubic = 15,

    /// <summary>支撑立方（只用于稀疏）：同自适应立方，建树只插朝上网格三角形与内部桥候选面（〔Lix ipSupportCubic〕）。</summary>
    SupportCubic = 16,

    /// <summary>闪电（只用于稀疏，〔Lix ipLightning〕）。</summary>
    Lightning = 17,

    /// <summary>蜂窝（只用于稀疏，〔Lix ipHoneycomb〕）。</summary>
    Honeycomb = 18,

    /// <summary>3D 蜂窝（只用于稀疏，〔Lix ip3DHoneycomb〕）。</summary>
    Honeycomb3D = 19,

    /// <summary>希尔伯特曲线（〔Lix ipHilbertCurve，FillPlanePath〕）。</summary>
    HilbertCurve = 20,

    /// <summary>八角星螺线（〔Lix ipOctagramSpiral，FillPlanePath〕）。</summary>
    OctagramSpiral = 21,

    /// <summary>螺旋内收（只用于顶 / 底面）：满密度时为 Arachne 变宽墙（〔Lix ipSpiralInset〕）。</summary>
    SpiralInset = 22,

    /// <summary>交叉之字（只用于稀疏，〔Lix ipCrossZag，FillCrossZag〕）。</summary>
    CrossZag = 23,

    /// <summary>锁定之字（只用于稀疏）：骨架打转 90° 的 zigzag、皮层打 crosszag，两部分各用自己的密度与线宽（〔Lix ipLockedZag，FillLockedZag〕）。</summary>
    LockedZag = 24,

    /// <summary>四分之一立方（只用于稀疏）：四族线，dx 随层顶 z 来回、不逐层交替（〔Lix ipQuarterCubic，FillQuarterCubic〕）。</summary>
    QuarterCubic = 25,

    /// <summary>TPMS-D（只用于稀疏）：Schwarz D 极小曲面的水平切线（〔Lix ipTpmsD〕）。</summary>
    TpmsD = 26,

    /// <summary>TPMS-FK（只用于稀疏）：Fischer–Koch S 极小曲面的等值线（〔Lix ipTpmsFK〕）。</summary>
    TpmsFK = 27,

    /// <summary>侧向蜂窝（只用于稀疏）：竖线族按层顶 z 在三分之一段间切换，不逐层转角、奇数层全部折线反向（〔Lix ipLateralHoneycomb〕）。</summary>
    LateralHoneycomb = 28,

    /// <summary>侧向格栅（只用于稀疏）：两族竖线，不逐层转角、奇数层全部折线反向（〔Lix ipLateralLattice〕）。</summary>
    LateralLattice = 29,
}

/// <summary>挤出截面。只能追加。</summary>
public enum CrossSection : byte
{
    /// <summary>圆角矩形 A(w, h)。</summary>
    RoundedRectangle = 0,

    /// <summary>圆形 π·w²/4（内部桥）。</summary>
    Circle = 1,
}
