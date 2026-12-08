namespace SlicerNet.Core.Validation.State;

public enum ZUnknownCause : byte
{
    /// <summary>Z 已知。</summary>
    None,

    /// <summary>文件开头的初始未知。</summary>
    Initial,

    /// <summary><c>rules.commands.z_preserving</c> 中的宏（展开不含 Z 运动）之后。</summary>
    Preserving,

    Other,
}

public sealed class MachineState
{
    /// <summary>可跟踪的喷头号上限（不含）；更大的号作"未知喷头"处理。</summary>
    public const int MaxHotends = 64;

    private readonly long?[] hotendTarget = new long?[MaxHotends];
    private readonly long?[] hotendWaited = new long?[MaxHotends];
    private readonly long?[] hotendBound = new long?[MaxHotends];

    /// <summary>X 的逻辑坐标（G92 偏移后仍为逻辑值）；未知为 null。</summary>
    public long? LogicalX { get; internal set; }

    public long? LogicalY { get; internal set; }

    public long? LogicalZ { get; internal set; }

    /// <summary>X/Y/Z 是否经 G92 偏移（物理位置与逻辑坐标不一致，直到对该轴归零的 G28）。</summary>
    public bool XOffset { get; internal set; }

    public bool YOffset { get; internal set; }

    public bool ZOffset { get; internal set; }

    public long? GcodeOffsetX { get; internal set; } = 0;

    public long? GcodeOffsetY { get; internal set; } = 0;

    public long? GcodeOffsetZ { get; internal set; } = 0;

    /// <summary>可用于安全判断的物理 X：未知、经 G92 偏移或 <c>SET_GCODE_OFFSET</c> 偏移未知时为 null。</summary>
    public long? X => Physical(XOffset, LogicalX, GcodeOffsetX);

    public long? Y => Physical(YOffset, LogicalY, GcodeOffsetY);

    public long? Z => Physical(ZOffset, LogicalZ, GcodeOffsetZ);

    /// <summary>可用于安全判断的位置。</summary>
    public Position3 Position => new(X, Y, Z);

    /// <summary>E 逻辑坐标（nm）。</summary>
    public long E { get; internal set; }

    public bool EKnown { get; internal set; } = true;

    /// <summary>
    /// 当前工具由本文件中一次成功执行的 T 确定，且此后没有 recheck_after 类命令（M600 / PAUSE）、未登记的会移动宏、switches_tool 类宏
    /// （G28 的条件式工具口径，依据固件 homing_xyz_override.py）。为假时 G28 使当前工具未知。
    /// </summary>
    public bool ToolSetByT { get; internal set; }

    /// <summary>XYZ 绝对（G90）。</summary>
    public bool AbsoluteXyz { get; internal set; } = true;

    public bool XyzModeUnknown { get; internal set; }

    public bool EModeUnknown { get; internal set; }

    /// <summary>
    /// E 是否相对无法确定。E 相对当且仅当 G91 或 M83：M83 已知为真 → 确定；M82 / M83 未知 → 只有 XYZ 模式已知且为 G91 时确定；
    /// M82 已知 → 取决于 XYZ 模式，XYZ 模式未知即不确定。
    /// </summary>
    public bool EModeIndeterminate => EModeUnknown ? (XyzModeUnknown || AbsoluteXyz) : (!M83 && XyzModeUnknown);

    /// <summary>M83 生效。</summary>
    public bool M83 { get; internal set; }

    public bool RelativeE => !AbsoluteXyz || M83;

    /// <summary>G20 英寸模式。</summary>
    public bool Inches { get; internal set; }

    /// <summary>当前进给（nm/min）。</summary>
    public long? Feed { get; internal set; }

    public bool MovingMacroSinceTool { get; internal set; }

    /// <summary>当前工具；未知为 null。</summary>
    public ToolSelection? Tool { get; internal set; }

    /// <summary>已挤出最大高度（nm）：全部挤出运动（E 增量 &gt; 0 且有 XY 位移）终点 Z 的最大值；尚无为 null。</summary>
    public long? Hmax { get; internal set; }

    /// <summary>有挤出运动发生在 Z 未知或 Z 偏移时（H_max 不能证明）。</summary>
    public bool HmaxUncertain { get; internal set; }

    private readonly System.Collections.Generic.Dictionary<int, long> retractedByTool = new();

    public long Retracted
    {
        get => retractedByTool.TryGetValue(RetractKey(Tool), out long v) ? v : 0;
        internal set => retractedByTool[RetractKey(Tool)] = value;
    }

    public long RetractedForCheck
    {
        get
        {
            if (Tool is not null)
            {
                return Retracted;
            }

            long known = 0;
            foreach (var (k, v) in retractedByTool)
            {
                if (k != int.MinValue && v > known)
                {
                    known = v;
                }
            }

            return Retracted + known;
        }
    }

    /// <summary>当前工具的回抽深度键（见 <see cref="RetractKey"/>）。</summary>
    public int CurrentRetractKey => RetractKey(Tool);

    /// <summary>回抽深度的工具键：逻辑号 n；<c>A0</c> 物理头 p 为 −1 − p；未知为 <see cref="int.MinValue"/>。</summary>
    private static int RetractKey(ToolSelection? tool) => tool is not { } t ? int.MinValue : (t.Physical ? -1 - t.Number : t.Number);

    /// <summary>热床目标；未知为 null。</summary>
    public long? BedTarget { get; internal set; }

    /// <summary>热床最近一次等待时的目标；从未等待为 null。</summary>
    public long? BedWaited { get; internal set; }

    /// <summary>已见 <c>;LAYER_CHANGE</c> 个数。</summary>
    public int Layer { get; internal set; }

    /// <summary>首层 Z：只取第一层（第一个与第二个 <c>;LAYER_CHANGE</c> 之间）中第一个可解析的 <c>;Z:</c>；第一层结束时仍未取到即保持未知，后面各层不补值（fail-closed）。</summary>
    public long? FirstLayerZ { get; internal set; }

    public long? LayerZ { get; internal set; }

    public long? LayerHeight { get; internal set; }

    /// <summary>当前 <c>;TYPE:</c> 取值。</summary>
    public string? Type { get; internal set; }

    /// <summary>在 <c>; WIPE_TOWER_START</c> … <c>END</c> 之内。</summary>
    public bool InTower { get; internal set; }

    /// <summary>在 <c>; CP TOOLCHANGE START</c> … <c>END</c> 之内。</summary>
    public bool InCpBlock { get; internal set; }

    /// <summary>当前 <c>EXCLUDE_OBJECT_START NAME=</c> 片段名；片段外为 null。</summary>
    public string? CurrentObject { get; internal set; }

    /// <summary>喷头（物理号）的目标；未知为 null。</summary>
    public long? HotendTarget(int physical) => (uint)physical < MaxHotends ? hotendTarget[physical] : null;

    public long? HotendWaited(int physical) => (uint)physical < MaxHotends ? hotendWaited[physical] : null;

    public long? HotendUpperBound(int physical) => (uint)physical < MaxHotends ? hotendBound[physical] : null;

    /// <summary>
    /// 喷头是否处于"升温未等到"状态：目标 &gt; 0，且比最近一次等待时的目标高出 &gt; <paramref name="settleMicros"/>（从未等待视为高出）；
    /// 预热宏使目标未知而上限 &gt; 0 时也算。
    /// </summary>
    public bool HotendHeatingUnsettled(int physical, long settleMicros)
    {
        long? t = HotendTarget(physical);
        if (t is null && HotendUpperBound(physical) is > 0)
        {
            return true;
        }

        if (t is not > 0)
        {
            return false;
        }

        long? w = HotendWaited(physical);
        return w is null || t.Value - w.Value > settleMicros;
    }

    /// <summary>处于"升温未等到"状态的喷头数。</summary>
    public int CountHeatingUnsettled(long settleMicros)
    {
        int n = 0;
        for (int i = 0; i < MaxHotends; i++)
        {
            if (HotendHeatingUnsettled(i, settleMicros))
            {
                n++;
            }
        }

        return n;
    }

    /// <summary>目标 &gt; 0 的喷头个数。</summary>
    public int CountHotendsAboveZero()
    {
        int n = 0;
        for (int i = 0; i < MaxHotends; i++)
        {
            if (hotendTarget[i] is > 0)
            {
                n++;
            }
        }

        return n;
    }

    internal void SetHotend(int physical, long? target, bool wait)
    {
        if ((uint)physical >= MaxHotends)
        {
            ForgetHotends();
            return;
        }

        hotendTarget[physical] = target;
        hotendBound[physical] = null;
        if (wait)
        {
            hotendWaited[physical] = target;
        }
        else if (target is long t && hotendWaited[physical] is long w && t < w)
        {
            hotendWaited[physical] = t;
        }
    }

    internal void MarkHotendReached(int physical)
    {
        if ((uint)physical < MaxHotends && hotendTarget[physical] is long t)
        {
            hotendWaited[physical] = t;
        }
    }

    internal void ForgetHotends()
    {
        System.Array.Clear(hotendTarget);
        System.Array.Clear(hotendWaited);
        System.Array.Clear(hotendBound);
    }

    /// <summary>
    /// 一个喷头的目标与等温记录置未知；<paramref name="upperBound"/> 非 null 时记"未知、最高为该值"（预热宏），否则为完全未知。
    /// </summary>
    internal void ForgetHotend(int physical, long? upperBound)
    {
        if ((uint)physical >= MaxHotends)
        {
            ForgetHotends();
            return;
        }

        hotendTarget[physical] = null;
        hotendWaited[physical] = null;
        hotendBound[physical] = upperBound;
    }

    internal void SetBed(long? target, bool wait)
    {
        BedTarget = target;
        if (wait)
        {
            BedWaited = target;
        }
    }

    private static long? Physical(bool g92Offset, long? logical, long? gcodeOffset) =>
        g92Offset || logical is null || gcodeOffset is null ? null : logical.Value + gcodeOffset.Value;

    public ZUnknownCause LastForgetCause { get; private set; } = ZUnknownCause.Initial;

    /// <summary>
    /// 物理 Z 未知的原因：Z 已知为 <see cref="ZUnknownCause.None"/>；Z 经 G92 改过或 <c>SET_GCODE_OFFSET</c> 的 Z 偏移未知为
    /// <see cref="ZUnknownCause.Other"/>；否则为最近一次使位置未知的原因。
    /// </summary>
    public ZUnknownCause ZCause => Z is not null ? ZUnknownCause.None : (ZOffset || GcodeOffsetZ is null ? ZUnknownCause.Other : LastForgetCause);

    internal void ForgetAxes(bool x, bool y, bool z, ZUnknownCause cause)
    {
        if (x)
        {
            LogicalX = null;
        }

        if (y)
        {
            LogicalY = null;
        }

        if (z)
        {
            LogicalZ = null;
            LastForgetCause = cause;
        }
    }

    internal void ForgetPosition(ZUnknownCause cause = ZUnknownCause.Other)
    {
        LogicalX = null;
        LogicalY = null;
        LogicalZ = null;
        LastForgetCause = cause;
    }
}
