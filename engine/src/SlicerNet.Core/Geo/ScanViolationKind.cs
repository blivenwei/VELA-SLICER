namespace SlicerNet.Core.Geo;

/// <summary>
/// 共享前置扫描器的中性违例种类。与 <see cref="GeoErrorCode"/> 同处管理：数值即同一违例点上的种类序号（小者优先），不得改动；新增只能追加。原因码映射由各使用方完成。
/// 自相交族（1～4）在 T 形（5）之前，满足“同一点上自相交优先”；7～10 为条件类，条件类之间先按种类序号比较。
/// </summary>
internal enum ScanViolationKind
{
    None = 0,

    /// <summary>同环两顶点坐标相同。违例点为组坐标；元素为同环两顶点。</summary>
    DuplicateVertex = 1,

    /// <summary>共线重叠（子类见 <see cref="ScanOverlapSubtype"/>）。违例点为重叠区间在事件序中的起点；元素为两边。</summary>
    Overlap = 2,

    /// <summary>两边内部真交叉。违例点为有理交点；元素为两边。</summary>
    Crossing = 3,

    /// <summary>扇区 Laminar 失败：两个环副本在共享点处交错。违例点为组坐标；元素为两副本各一条边。</summary>
    Interleave = 4,

    /// <summary>顶点落在另一条边的开内部。违例点为该顶点；元素为（边，顶点）。</summary>
    TContact = 5,

    /// <summary>使用方扇区判据（StrictPairing）失败。违例点为组坐标；元素为该组规范序最小的两条边。</summary>
    PolicySector = 6,

    /// <summary>方向不符（条件类）。无违例点，只按环号比较；元素为环。</summary>
    Orientation = 7,

    /// <summary>卷绕标号越界（条件类）。违例点为检出的事件点；元素为越界边所在的环与西侧紧邻边所在的环。</summary>
    Winding = 8,

    /// <summary>入边与出边不严格交替（条件类）。违例点为组坐标；元素为该组规范序最小的两条边。</summary>
    Alternation = 9,

    /// <summary>嵌套（条件类）：孔的第一个事件处，西侧紧邻边缺失或不属于同一分量。元素为孔与 e_L 所在的环。</summary>
    Nesting = 10,
}

/// <summary>共线重叠的子类。</summary>
internal enum ScanOverlapSubtype
{
    None = 0,

    /// <summary>在组处开始（同向，SameDirection）。</summary>
    AtGroup = 1,

    /// <summary>段内重叠。</summary>
    Interior = 2,
}
