namespace SlicerNet.Core.Validation.State;

/// <summary>三轴位置（nm），null 表示未知（含 G92 偏移后的轴）。</summary>
public readonly record struct Position3(long? X, long? Y, long? Z);

/// <summary>工具选择：号与是否以 <c>A0</c> 直接指物理头。</summary>
public readonly record struct ToolSelection(int Number, bool Physical);

public enum ArcStatus : byte
{
    /// <summary>外凸范围可精确确定。</summary>
    Determinable,

    /// <summary>U1 固件确定拒绝的写法（G91 下、R 形式、缺圆心参数对、圆心参数无值）：X-STRUCTURE.9。</summary>
    Rejected,

    /// <summary>写法合法但外凸范围无法确定（起点或终点 X/Y 未知或偏移、坐标超出精确范围）：X-BOUNDS.5。</summary>
    Undeterminable,
}

/// <summary>圆弧（G2/G3）的几何：圆心相对起点的偏移 I、J（nm，只在 <see cref="ArcStatus.Determinable"/> 时有意义）。</summary>
public readonly record struct ArcGeometry(bool Clockwise, ArcStatus Status, long I, long J);

/// <summary>一条运动（G0–G3）。解释之后发出。</summary>
/// <param name="Start">起点（解释之前，可用于安全判断的值）。</param>
/// <param name="EDelta">本条 E 增量（nm 线材）；没有 E 参数时为 0。</param>
/// <param name="XyDisplacement">有 XY 位移：给出 X 或 Y，且起点未知或终点与起点不同。</param>
/// <param name="Feed">当前进给（nm/min），未设定为 null。</param>
/// <param name="Arc">G2/G3 的圆弧几何；G0/G1 为 null。</param>
/// <param name="AxesGiven">给出了 X、Y 或 Z（V-A.9 用；只含 E 的运动为 false）。</param>
public readonly record struct MoveEvent(
    long Line,
    int Code,
    Position3 Start,
    Position3 End,
    long EDelta,
    bool XGivenAbsolute,
    bool YGivenAbsolute,
    bool XyDisplacement,
    long? Feed,
    ArcGeometry? Arc = null,
    bool AxesGiven = false)
{
    public bool IsExtrusion => EDelta > 0 && XyDisplacement;
}

public enum ToolChangeKind : byte
{
    /// <summary>合格换头行：固件按逻辑号换头。</summary>
    Logical,

    /// <summary><c>A0</c>：固件直接换到物理头。</summary>
    Physical,

    /// <summary>不合格（<c>T02</c>、单独 <c>T</c>、其他 <c>A</c> 值）：固件不换头。</summary>
    NotExecuted,
}

/// <summary>一次 T 类命令词。解释之后发出；位置与 H_max 为执行时（之前）的值。</summary>
/// <param name="Number">号；单独的 <c>T</c> 为 −1。</param>
/// <param name="AfterMovingMacro">上一条 T 类命令词之后执行过会移动的宏。</param>
public readonly record struct ToolChangeEvent(
    long Line,
    ToolChangeKind Kind,
    int Number,
    bool LeadingZero,
    ToolSelection? Previous,
    Position3 Before,
    long? Hmax,
    bool HmaxUncertain,
    bool AfterMovingMacro = false)
{
    /// <summary>固件是否执行换头命令。</summary>
    public bool Executes => Kind != ToolChangeKind.NotExecuted;

    public bool IsChange => Executes && (Previous is null || Previous.Value != new ToolSelection(Number, Kind == ToolChangeKind.Physical));

    /// <summary>是否做换刀检查（V-A.1–4、V-A.6）：换刀，或会移动的宏之后执行的同号 T（宏实际换了头时也不漏掉 Z 检查）。工具身份与温度状态不受影响。</summary>
    public bool NeedsToolChangeCheck => Executes && (IsChange || AfterMovingMacro);
}

/// <summary>加热命令的种类。</summary>
public enum HeaterCommand : byte
{
    /// <summary>M104。</summary>
    SetHotend,

    /// <summary>M109。</summary>
    WaitHotend,

    /// <summary>M140。</summary>
    SetBed,

    /// <summary>M190。</summary>
    WaitBed,
}

/// <summary>一次加热命令。解释之后发出。</summary>
/// <param name="Heater">物理喷头号；热床为 <see cref="Bed"/>；喷头号未知为 null。</param>
/// <param name="Target">目标温度（×10⁶ °C）。</param>
/// <param name="SMissing">未写 S（按 0 处理）。</param>
/// <param name="Tool">命令所指的工具（<c>T</c> 参数，缺省为当前工具；<c>A0</c> 时为物理头）；无法确定为 null。热床为 null。</param>
public readonly record struct HeaterEvent(
    long Line,
    HeaterCommand Command,
    int? Heater,
    GcodeNumber Target,
    bool SMissing,
    bool RWithoutS,
    bool PhysicalAddress,
    ToolSelection? Tool = null)
{
    public const int Bed = -1;

    public bool IsBed => Command is HeaterCommand.SetBed or HeaterCommand.WaitBed;
}
