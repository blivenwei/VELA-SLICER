using System;
using System.Text;
using SlicerNet.Core.Validation.Parsing;

namespace SlicerNet.Core.Validation.State;

/// <summary>本行解释后产生的事件。</summary>
[Flags]
public enum InterpretedEvents : byte
{
    None = 0,
    Move = 1,
    ToolChange = 2,
    Heater = 4,
}

/// <summary>更新 <see cref="MachineState"/>，并给出本行的事件。只依据 G-code 本身。</summary>
public sealed class Interpreter
{
    private static readonly byte[] NameKey = "NAME"u8.ToArray();
    private static readonly byte[] SensorKey = "SENSOR"u8.ToArray();
    private static readonly byte[] IndexKey = "INDEX"u8.ToArray();
    private static readonly byte[] ExtruderKey = "EXTRUDER"u8.ToArray();
    private static readonly byte[] TempKey = "TEMP"u8.ToArray();

    /// <summary>圆弧几何可精确计算的坐标与 I/J 上限（nm，约 4 295 mm）；超出即视为外凸范围无法确定。</summary>
    internal const long ArcCoordinateLimit = 1L << 32;

    private readonly CommandSet nonMoving;
    private readonly CommandSet registered;
    private readonly System.Collections.Generic.IReadOnlyDictionary<string, Data.MacroBehavior>? macroRegistry;
    private readonly CommandSet toolSwitching;
    private readonly CommandSet known;
    private readonly CommandSet preheatBounded;
    private readonly CommandSet tempUnknown;
    private readonly CommandSet recheckAfter;
    private readonly CommandSet firmwarePause;
    private readonly CommandSet zPreserving;
    private readonly CommandSet levelMoving;
    private readonly long? preheatDefault;
    private readonly bool checkUnknownMacros;
    private readonly int[]? logicalToPhysical;

    /// <param name="nonMoving">不移动清单（不含模式命令，模式命令内建）。</param>
    /// <param name="logicalToPhysical">逻辑号 → 物理头（由配置 <c>filament_map</c> 得到）；null 为恒等。</param>
    /// <param name="macros">宏清单；null 时不按宏改变工具与温度。</param>
    /// <summary>生效映射的逻辑耗材数 N；无映射（恒等）为 null。</summary>
    public int? MappedFilamentCount => logicalToPhysical?.Length;

    public Interpreter(CommandSet nonMoving, int[]? logicalToPhysical, MacroEffects? macros = null)
    {
        ArgumentNullException.ThrowIfNull(nonMoving);
        this.nonMoving = nonMoving;
        this.logicalToPhysical = logicalToPhysical;
        toolSwitching = macros?.SwitchesTool ?? new CommandSet([]);
        known = macros?.Known ?? new CommandSet([]);
        preheatBounded = macros?.PreheatBounded ?? new CommandSet([]);
        tempUnknown = macros?.TempUnknown ?? new CommandSet([]);
        recheckAfter = macros?.RecheckAfter ?? new CommandSet([]);
        firmwarePause = macros?.FirmwarePause ?? new CommandSet([]);
        zPreserving = macros?.ZPreserving ?? new CommandSet([]);
        levelMoving = macros?.LevelMoving ?? new CommandSet([]);
        macroRegistry = macros?.Registry;
        registered = macros?.Registered ?? new CommandSet([]);
        preheatDefault = macros?.PreheatDefault;
        checkUnknownMacros = macros is not null;
    }

    public MachineState State { get; } = new();

    public MoveEvent LastMove { get; private set; }

    public ToolChangeEvent LastToolChange { get; private set; }

    public HeaterEvent LastHeater { get; private set; }

    /// <summary>逻辑号对应的物理头；映射中没有时为 null。</summary>
    public int? PhysicalOf(ToolSelection tool)
    {
        if (tool.Physical)
        {
            return tool.Number;
        }

        if (logicalToPhysical is null)
        {
            return tool.Number;
        }

        return (uint)tool.Number < (uint)logicalToPhysical.Length ? logicalToPhysical[tool.Number] : null;
    }

    /// <summary>解释一行。</summary>
    public InterpretedEvents Apply(GcodeLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        ApplyMarkers(line);
        if (line.Kind == CommandKind.None)
        {
            return InterpretedEvents.None;
        }

        if (line.IsMalformed)
        {
            ApplyMalformed(line);
            return InterpretedEvents.None;
        }

        if (line.Kind == CommandKind.Standard)
        {
            if (IsNotExecutedForm(line))
            {
                return InterpretedEvents.None;
            }

            if (recheckAfter.Contains(line))
            {
                State.ToolSetByT = false;
                State.MovingMacroSinceTool = true;
            }

            switch (line.Letter)
            {
                case 'G':
                    return ApplyG(line);
                case 'M':
                    return ApplyM(line);
                case 'T':
                    ApplyT(line);
                    return InterpretedEvents.ToolChange;
                default:
                    break;
            }
        }
        else
        {
            if (line.IsExtended("EXCLUDE_OBJECT_START"))
            {
                State.CurrentObject = line.TryGetExtendedParameter(NameKey, out var name) ? System.Text.Encoding.UTF8.GetString(name) : string.Empty;
            }
            else if (line.IsExtended("EXCLUDE_OBJECT_END"))
            {
                State.CurrentObject = null;
            }
            else if (line.IsExtended("TEMPERATURE_WAIT"))
            {
                ApplyTemperatureWait(line);
            }
            else if (line.IsExtended("SET_GCODE_OFFSET"))
            {
                ApplySetGcodeOffset(line);
            }
            else if (line.IsExtended("RESTORE_GCODE_STATE"))
            {
                State.EKnown = false;
                // 恢复的是保存时的坐标与挤出模式，校验器不跟踪保存的内容：两种模式都记为未知（排查 B2，偏严）。
                State.XyzModeUnknown = true;
                State.EModeUnknown = true;
            }

            ApplyMacro(line);
        }

        if (!nonMoving.Contains(line))
        {
            if (line.Kind == CommandKind.Extended && levelMoving.Contains(line))
            {
                State.ForgetAxes(true, true, false, ZUnknownCause.Other);
            }
            else if (line.Kind == CommandKind.Extended && zPreserving.Contains(line))
            {
                State.ForgetAxes(true, true, false, ZUnknownCause.Preserving);
            }
            else
            {
                State.ForgetPosition(ZUnknownCause.Other);
            }
        }

        return InterpretedEvents.None;
    }

    /// <summary>
    /// 宏对当前工具与温度的影响：<c>commands.switches_tool</c> 之后当前工具未知；<c>SM_PRINT_PREEXTRUDE_FILAMENT INDEX=i</c> 之前当前工具已知且为逻辑号 i 时保持，否则未知；
    /// <c>commands.preheat_bounded</c> 使头 e 的目标"未知、最高为 t"（缺省 <c>machine.preheat_temp_default_c</c>）；<c>commands.temp_unknown</c> 使头 e 的目标未知；
    /// 不在 known、也不在 nonmoving 清单中的宏：当前工具与全部喷头温度未知。
    /// </summary>
    private void ApplyMacro(GcodeLine line)
    {
        var s = State;
        ApplyRegisteredBehavior(line);
        if (line.IsExtended(PreExtrudeName))
        {
            if (!(TryGetIndex(line, out int index) && s.Tool is { } t && t == new ToolSelection(index, false)))
            {
                s.Tool = null;
            }
            else if (ForcedPreextrudeLength(line) is long length)
            {
                // 带 FORCE 的料架起挤一定执行：先挤出 L_eff（软料固定 10 mm，写出侧不可见，取 min(LENGTH, 10) 为下界），再回抽 0.5 mm。只计确定的部分：
                // 深度 ← max(0, 深度 − min(LENGTH, 10)) + 0.5。不带 FORCE 的行可能被跳过，不计。宏后只按这里的深度算超出量，Core 形态的 G1 E{r_in} 恢复由 X-RETRACT.3 拦截。
                s.Retracted = Math.Max(0, s.Retracted - Math.Min(length, PreextrudeSoftMicros)) + PreextrudeEndRetractMicros;
            }

            // 预挤出宏本身已按换刀检查。
            s.MovingMacroSinceTool = false;
            return;
        }

        if (!nonMoving.Contains(line))
        {
            s.MovingMacroSinceTool = true;
            s.EKnown = false; // 会移动的宏之后 E 坐标未知（宏内可能 G92 E0）
            if (!registered.Contains(line))
            {
                s.ToolSetByT = false; // 未登记的会移动宏之后，G28 的工具口径不再成立
            }
        }

        if (toolSwitching.Contains(line))
        {
            s.ToolSetByT = false;
        }

        if (toolSwitching.Contains(line))
        {
            s.Tool = null;
        }
        else if (preheatBounded.Contains(line))
        {
            long? bound = preheatDefault;
            if (line.TryGetExtendedParameter(TempKey, out var tv))
            {
                bound = GcodeNumber.TryParse(tv, out var tn) ? tn.Micros : null;
            }

            ForgetExtruderParameter(line, bound);
        }
        else if (tempUnknown.Contains(line))
        {
            ForgetExtruderParameter(line, null);
        }
        else if (checkUnknownMacros && !known.Contains(line) && !nonMoving.Contains(line))
        {
            s.Tool = null;
            s.ForgetHotends();
            s.XyzModeUnknown = true;
            s.EModeUnknown = true;
        }
    }

    /// <summary>
    /// 宏行为登记（与 S-MCH-001 基线登记同批生效）；登记未投放或 <c>macro_effects_moving_enabled</c> 为 false 时 macroRegistry 为 null，维持旧口径。
    /// known 中会移动的扩展宏执行之后按登记处理：<c>temps</c> = unknown 时全部喷头目标与"是否等过"未知；<c>coord_mode</c> / <c>extrude_mode</c> = unknown 时对应模式未知。
    /// 未登记的会移动宏一律按严格口径。PRINT_START 按登记处理（温度不变、模式保持；仍按会移动处理，位置未知）；PRINT_END 由收尾口径处理。
    /// </summary>
    private void ApplyRegisteredBehavior(GcodeLine line)
    {
        if (macroRegistry is not { } reg || nonMoving.Contains(line) || line.IsExtended("PRINT_END"))
        {
            return;
        }

        var s = State;
        bool has = reg.TryGetValue(line.CommandName, out var b);
        if (!has || b.Temps == "unknown")
        {
            s.ForgetHotends();
        }

        if (!has || b.CoordMode == "unknown")
        {
            s.XyzModeUnknown = true;
        }

        if (!has || b.ExtrudeMode == "unknown")
        {
            s.EModeUnknown = true;
        }
    }

    /// <summary>
    /// <c>EXTRUDER=e</c> 所指头的温度置未知。e 是物理号还是逻辑号未见规定：两者（物理 e 与逻辑 e 映射到的物理头）都置未知（保守）；
    /// 缺少或不可解析时全部喷头未知。
    /// </summary>
    private void ForgetExtruderParameter(GcodeLine line, long? bound)
    {
        if (!(line.TryGetExtendedParameter(ExtruderKey, out var ev) && GcodeNumber.TryParse(ev, out var en) && en.TryGetInt32(out int e) && e >= 0 && e < MachineState.MaxHotends))
        {
            State.ForgetHotends();
            return;
        }

        State.ForgetHotend(e, bound);
        if (PhysicalOf(new ToolSelection(e, false)) is int p && p != e)
        {
            State.ForgetHotend(p, bound);
        }
    }

    public static bool IsNotExecutedForm(GcodeLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        return line.Kind == CommandKind.Standard && line.Letter is 'G' or 'M' && (line.Traits & LineTraits.CommandLeadingZero) != 0;
    }

    public static bool IsRejectedArc(GcodeLine line, bool absoluteXyz)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (!absoluteXyz || line.TryGetParameter('R', out _))
        {
            return true;
        }

        int pairs = 0;
        foreach (char c in "IJK")
        {
            if (line.TryGetParameter(c, out var p))
            {
                if (!p.HasValue)
                {
                    return true;
                }

                pairs++;
            }
        }

        return pairs < 2;
    }

    /// <summary>换刀类宏名。</summary>
    internal const string PreExtrudeName = "SM_PRINT_PREEXTRUDE_FILAMENT";

    internal static readonly byte[] ForceKey = "FORCE"u8.ToArray();
    internal static readonly byte[] LengthKey = "LENGTH"u8.ToArray();

    private const long PreextrudeSoftMicros = 10 * GcodeNumber.Scale;

    private const long PreextrudeEndRetractMicros = GcodeNumber.Scale / 2;

    private const long PreextrudeMaxMicros = 200 * GcodeNumber.Scale;

    /// <summary>
    /// 一定执行的料架起挤的 <c>LENGTH</c>（µm）：参数恰为 <c>INDEX</c>、<c>FORCE</c>、<c>LENGTH</c> 各一次（不分大小写；重复参数时固件取最后一个值，
    /// 其余参数如 <c>TEMP</c>、<c>SPEED</c>、<c>RETRACT_LENGTH</c> 可能使宏在挤出前出错，都不计），<c>FORCE</c> 为不带符号的十进制整数且 ≠ 0、
    /// 0.5 ≤ <c>LENGTH</c> ≤ 200 mm；否则为 null（不计回填）。
    /// </summary>
    private static long? ForcedPreextrudeLength(GcodeLine line)
    {
        if (!OnlyIndexForceLength(line) || !line.TryGetExtendedParameter(ForceKey, out var force) || force.IsEmpty)
        {
            return null;
        }

        bool nonZero = false;
        foreach (byte b in force)
        {
            if (b is < (byte)'0' or > (byte)'9')
            {
                return null;
            }

            nonZero |= b != (byte)'0';
        }

        if (!nonZero || !line.TryGetExtendedParameter(LengthKey, out var lengthText) || !GcodeNumber.TryParse(lengthText, out var length))
        {
            return null;
        }

        return length.Micros >= PreextrudeEndRetractMicros && length.Micros <= PreextrudeMaxMicros ? length.Micros : null;
    }

    /// <summary>扩展参数恰为 <c>INDEX</c>、<c>FORCE</c>、<c>LENGTH</c> 各一个（都带 <c>=</c>）。</summary>
    internal static bool OnlyIndexForceLength(GcodeLine line)
    {
        if (line.ExtendedTokenCount != 3)
        {
            return false;
        }

        int seen = 0;
        for (int i = 0; i < 3; i++)
        {
            ReadOnlySpan<byte> token = line.ExtendedToken(i);
            int eq = token.IndexOf((byte)'=');
            if (eq <= 0)
            {
                return false;
            }

            ReadOnlySpan<byte> key = token[..eq];
            int bit = Ascii.EqualsIgnoreCase(key, IndexKey) ? 1 : Ascii.EqualsIgnoreCase(key, ForceKey) ? 2 : Ascii.EqualsIgnoreCase(key, LengthKey) ? 4 : 0;
            if (bit == 0 || (seen & bit) != 0)
            {
                return false;
            }

            seen |= bit;
        }

        return seen == 7;
    }

    internal static bool TryGetIndex(GcodeLine line, out int index)
    {
        index = -1;
        return line.TryGetExtendedParameter(IndexKey, out var v) && GcodeNumber.TryParse(v, out var n) && n.TryGetInt32(out index) && index >= 0;
    }

    private void ApplySetGcodeOffset(GcodeLine line)
    {
        var s = State;
        s.GcodeOffsetX = Offset(line, "X"u8, "X_ADJUST"u8, s.GcodeOffsetX);
        s.GcodeOffsetY = Offset(line, "Y"u8, "Y_ADJUST"u8, s.GcodeOffsetY);
        s.GcodeOffsetZ = Offset(line, "Z"u8, "Z_ADJUST"u8, s.GcodeOffsetZ);
    }

    private static long? Offset(GcodeLine line, ReadOnlySpan<byte> absKey, ReadOnlySpan<byte> adjKey, long? current)
    {
        long? v = current;
        if (line.TryGetExtendedParameter(absKey, out var a))
        {
            v = GcodeNumber.TryParse(a, out var n) ? n.Micros : null;
        }

        if (line.TryGetExtendedParameter(adjKey, out var d))
        {
            v = v is long cur && GcodeNumber.TryParse(d, out var n) ? cur + n.Micros : null;
        }

        return v;
    }

    /// <summary>本层已见过 <c>;Z:</c>（<see cref="MachineState.LayerZ"/> 只取第一个）。</summary>
    private bool layerZSeen;

    private void ApplyMarkers(GcodeLine line)
    {
        // 标记的唯一识别口径（Markers.Classify）：只认独立注释行。结构索引与各规则用同一函数。
        switch (Markers.Classify(line, out var payload))
        {
            case MarkerKind.LayerChange:
                State.Layer++;
                State.LayerHeight = null;
                State.LayerZ = null;
                layerZSeen = false;
                break;
            case MarkerKind.Type:
                State.Type = System.Text.Encoding.UTF8.GetString(payload);
                break;
            case MarkerKind.Z:
                if (State.Layer == 1 && State.FirstLayerZ is null && GcodeNumber.TryParse(payload, out var z))
                {
                    State.FirstLayerZ = z.Micros;
                }

                if (!layerZSeen)
                {
                    layerZSeen = true;
                    State.LayerZ = GcodeNumber.TryParse(payload, out var lz) ? lz.Micros : null;
                }

                break;
            case MarkerKind.Height:
                State.LayerHeight = GcodeNumber.TryParse(payload, out var h) && h.Micros > 0 ? h.Micros : null;
                break;
            case MarkerKind.TowerStart:
                State.InTower = true;
                break;
            case MarkerKind.TowerEnd:
                State.InTower = false;
                break;
            case MarkerKind.CpStart:
                State.InCpBlock = true;
                break;
            case MarkerKind.CpEnd:
                State.InCpBlock = false;
                break;
        }
    }

    private void ApplyMalformed(GcodeLine line)
    {
        if (line.Kind == CommandKind.Standard && line.Letter == 'M' && (line.Code is 104 or 109))
        {
            State.ForgetHotends();
            return;
        }

        if (line.Kind == CommandKind.Standard && line.Letter == 'M' && (line.Code is 140 or 190))
        {
            State.SetBed(null, false);
            return;
        }

        if (nonMoving.Contains(line) || IsModeCommand(line))
        {
            return;
        }

        State.ForgetPosition();
    }

    private static bool IsModeCommand(GcodeLine line) =>
        line.Kind == CommandKind.Standard &&
        ((line.Letter == 'G' && line.Code is 90 or 91 or 20 or 21) || (line.Letter == 'M' && line.Code is 82 or 83));

    private InterpretedEvents ApplyG(GcodeLine line)
    {
        switch (line.Code)
        {
            case 0:
            case 1:
            case 2:
            case 3:
                ApplyMove(line);
                return InterpretedEvents.Move;
            case 90:
                State.AbsoluteXyz = true;
                State.XyzModeUnknown = false;
                return InterpretedEvents.None;
            case 91:
                State.AbsoluteXyz = false;
                State.XyzModeUnknown = false;
                return InterpretedEvents.None;
            case 20:
                State.Inches = true;
                return InterpretedEvents.None;
            case 21:
                State.Inches = false;
                return InterpretedEvents.None;
            case 28:
                ApplyG28(line);
                if (!State.ToolSetByT)
                {
                    State.Tool = null; // S-MCH 0.1d：工具未由成功的 T 确定（或其后有暂停、未登记移动宏、换头宏）时，G28 可能换头
                }

                State.MovingMacroSinceTool = true; // 排查 C5：G28 之后的同号 T 也做换刀检查（偏严）
                return InterpretedEvents.None;
            case 92:
                ApplyG92(line);
                return InterpretedEvents.None;
            default:
                if (!nonMoving.Contains(line))
                {
                    State.ForgetPosition();
                    State.MovingMacroSinceTool = true; // 排查 C5
                }

                if (checkUnknownMacros && !known.Contains(line) && !nonMoving.Contains(line))
                {
                    // 自查 Q-13：未知的标准 G 码与未知 M 码（C9）同样处理——当前工具与全部喷头温度未知、模式未知（偏严）。
                    State.Tool = null;
                    State.ForgetHotends();
                    State.XyzModeUnknown = true;
                    State.EModeUnknown = true;
                }

                return InterpretedEvents.None;
        }
    }

    private void ApplyG28(GcodeLine line)
    {
        var s = State;
        bool x = line.TryGetParameter('X', out _);
        bool y = line.TryGetParameter('Y', out _);
        bool z = line.TryGetParameter('Z', out _);
        bool all = !x && !y && !z;
        s.ForgetAxes(all || x, all || y, all || z, ZUnknownCause.Other);
        s.XOffset &= !(all || x);
        s.YOffset &= !(all || y);
        s.ZOffset &= !(all || z);
    }

    private void ApplyMove(GcodeLine line)
    {
        var s = State;
        var start = s.Position;
        long? lx0 = s.LogicalX;
        long? ly0 = s.LogicalY;
        bool xGiven = line.TryGetParameter('X', out var px);
        bool yGiven = line.TryGetParameter('Y', out var py);
        s.LogicalX = Axis(s.LogicalX, xGiven, px);
        s.LogicalY = Axis(s.LogicalY, yGiven, py);
        if (line.TryGetParameter('Z', out var pz))
        {
            s.LogicalZ = Axis(s.LogicalZ, true, pz);
        }

        long eDelta = 0;
        if (line.TryGetParameter('E', out var pe))
        {
            if (pe.HasValue && !s.Inches)
            {
                long v = pe.Value.Micros;
                eDelta = s.RelativeE ? v : (s.EKnown ? v - s.E : 0);
                s.E = s.RelativeE ? s.E + v : v;
                s.EKnown |= !s.RelativeE;
            }
        }

        if (line.TryGetValue('F', out var f))
        {
            s.Feed = f.Micros;
        }

        bool xAbs = xGiven && px.HasValue && s.AbsoluteXyz && !s.Inches;
        bool yAbs = yGiven && py.HasValue && s.AbsoluteXyz && !s.Inches;
        bool displacement = xGiven || yGiven;

        if (eDelta < 0)
        {
            s.Retracted += -eDelta;
        }
        else if (eDelta > 0)
        {
            s.Retracted = Math.Max(0, s.Retracted - eDelta);
        }

        ArcGeometry? arc = line.Code is 2 or 3 ? Arc(line, start, s.Position) : null;

        if (arc is { } a)
        {
            displacement = a.Status != ArcStatus.Rejected && !(a.Status == ArcStatus.Determinable && a.I == 0 && a.J == 0);
        }

        bool axesGiven = xGiven || yGiven || line.TryGetParameter('Z', out _);
        var move = new MoveEvent(line.LineNumber, line.Code, start, s.Position, eDelta, xAbs, yAbs, displacement, s.Feed, arc, axesGiven);
        if (move.IsExtrusion)
        {
            long? z = s.Z;
            if (z is null || start.X is null || start.Y is null || start.Z is null)
            {
                s.HmaxUncertain = true;
            }

            long? top = z is long ze && start.Z is long zs ? Math.Max(ze, zs) : z;
            if (top is long tz && (s.Hmax is null || tz > s.Hmax.Value))
            {
                s.Hmax = tz;
            }
        }

        LastMove = move;
    }

    /// <summary>
    /// 按 U1 固件建模的暂停（<c>commands.firmware_pause</c>，V-A.9 (d)）：暂停前 Z 已知时，固件先回抽、Z 上抬再停放，
    /// RESUME 回到保存的位置，其后位置为暂停前的位置〔u1-klipper pause_resume.py〕。
    /// Z 未知时不按此建模（照会移动的命令：位置未知，V-A.9 (d) 拦截）。按执行前的状态判，规则的 OnLine 与解释器同一时刻调用。
    /// </summary>
    public bool IsFirmwarePause(GcodeLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        return !line.IsMalformed && line.Kind == CommandKind.Standard && firmwarePause.Contains(line) && State.Z is not null;
    }

    /// <summary>只做水平移动的宏（<c>commands.level_moving</c>，V-A.9 (d)），执行前 Z 已知时为真。按执行前的状态判，规则的 OnLine 与解释器同一时刻调用（同 <see
    /// cref="IsFirmwarePause"/>）。</summary>
    public bool IsLevelMove(GcodeLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        return !line.IsMalformed && line.Kind == CommandKind.Extended && levelMoving.Contains(line) && State.Z is not null;
    }

    /// <summary>
    /// 只回零 X / Y 的 <c>G28</c>（带 X 或 Y、不带 Z；V-A.9 (d)），执行前 Z 已知时为真。按执行前的状态判（同 <see cref="IsLevelMove"/>）。
    /// U1 固件〔u1-klipper homing_xyz_override.py cmd_G28〕只带 X / Y 时不探 Z，Z 已回零时只在 Z &lt; 10 mm 时向上抬到 10 mm，其余只水平移动：Z 只会向上。
    /// </summary>
    public bool IsXyHoming(GcodeLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        return !line.IsMalformed && line.Kind == CommandKind.Standard && line.Letter == 'G' && line.Code == 28
            && (line.TryGetParameter('X', out _) || line.TryGetParameter('Y', out _)) && !line.TryGetParameter('Z', out _) && State.Z is not null;
    }

    /// <summary>
    /// 会移动喷头、而路径无法逐点检查的命令：<c>G28</c>，以及不在不移动清单中的其余标准命令与扩展命令（含 known 中的会移动宏）。
    /// 不含：<c>G0</c>–<c>G3</c>（逐条检查）、<c>T</c> 类（换刀检查）、<c>commands.z_preserving</c>（起挤宏，由 V-A.2 / V-A.10 管）、<c>PRINT_END</c>（收尾）、
    /// 模式命令（<c>G90 G91 G20 G21 M82 M83</c>）、无命令行与畸形行（X-STRUCTURE.4）。
    /// </summary>
    public bool IsUncheckedMotion(GcodeLine line)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (line.IsMalformed || line.Kind == CommandKind.None || nonMoving.Contains(line))
        {
            return false;
        }

        if (line.Kind == CommandKind.Standard)
        {
            return line.Letter switch
            {
                'G' => line.Code is not (0 or 1 or 2 or 3 or 90 or 91 or 20 or 21),
                'M' => line.Code is not (82 or 83),
                _ => false, // T 类
            };
        }

        return !zPreserving.Contains(line) && !line.IsExtended("PRINT_END");
    }

    private ArcGeometry Arc(GcodeLine line, Position3 start, Position3 end)
    {
        bool cw = line.Code == 2;
        if (IsRejectedArc(line, State.AbsoluteXyz))
        {
            return new ArcGeometry(cw, ArcStatus.Rejected, 0, 0);
        }

        long i = line.TryGetValue('I', out var pi) ? pi.Micros : 0;
        long j = line.TryGetValue('J', out var pj) ? pj.Micros : 0;
        bool ok = !State.Inches
            && start.X is long sx && start.Y is long sy && end.X is long ex && end.Y is long ey
            && InArcRange(sx) && InArcRange(sy) && InArcRange(ex) && InArcRange(ey) && InArcRange(i) && InArcRange(j);
        return ok ? new ArcGeometry(cw, ArcStatus.Determinable, i, j) : new ArcGeometry(cw, ArcStatus.Undeterminable, 0, 0);
    }

    private static bool InArcRange(long v) => v >= -ArcCoordinateLimit && v <= ArcCoordinateLimit;

    private long? Axis(long? current, bool given, GcodeParameter p)
    {
        if (!given)
        {
            return current;
        }

        if (!p.HasValue || State.Inches)
        {
            return null;
        }

        if (State.AbsoluteXyz)
        {
            return p.Value.Micros;
        }

        return current.HasValue ? current.Value + p.Value.Micros : null;
    }

    private void ApplyG92(GcodeLine line)
    {
        var s = State;
        if (line.Parameters.Length == 0)
        {
            s.LogicalX = 0;
            s.LogicalY = 0;
            s.LogicalZ = 0;
            s.E = 0;
            s.EKnown = true;
            s.XOffset = true;
            s.YOffset = true;
            s.ZOffset = true;
            return;
        }

        if (!line.TryGetParameter('E', out _))
        {
            s.EKnown = false; // 不带 E 的 G92：E 坐标视为未知（偏严）
        }

        foreach (var p in line.Parameters)
        {
            long? v = p.HasValue && !s.Inches ? p.Value.Micros : null;
            switch (p.Letter)
            {
                case 'X':
                    s.LogicalX = v;
                    s.XOffset = true;
                    break;
                case 'Y':
                    s.LogicalY = v;
                    s.YOffset = true;
                    break;
                case 'Z':
                    s.LogicalZ = v;
                    s.ZOffset = true;
                    break;
                case 'E':
                    s.E = v ?? 0;
                    s.EKnown = v is not null;
                    break;
                default:
                    break;
            }
        }
    }

    private InterpretedEvents ApplyM(GcodeLine line)
    {
        var s = State;
        switch (line.Code)
        {
            case 82:
                s.M83 = false;
                s.EModeUnknown = false;
                return InterpretedEvents.None;
            case 83:
                s.M83 = true;
                s.EModeUnknown = false;
                return InterpretedEvents.None;
            case 104:
            case 109:
            case 140:
            case 190:
                ApplyHeater(line);
                return InterpretedEvents.Heater;
            default:
                if (IsFirmwarePause(line))
                {
                    s.MovingMacroSinceTool = true; // 暂停期间工具头移动：其后同号 T 照换刀检查
                }
                else if (!nonMoving.Contains(line))
                {
                    s.ForgetPosition();
                    s.MovingMacroSinceTool = true; // 排查 C5
                }

                if (checkUnknownMacros && !known.Contains(line) && !nonMoving.Contains(line))
                {
                    // 排查 C9：未知的标准 M 码与未知扩展命令同样处理——可能加热、可能换头，全部喷头温度与当前工具置未知（偏严）。
                    s.Tool = null;
                    s.ForgetHotends();
                }

                return InterpretedEvents.None;
        }
    }

    private void ApplyHeater(GcodeLine line)
    {
        var s = State;
        bool bed = line.Code is 140 or 190;
        bool wait = line.Code is 109 or 190;
        bool hasS = line.TryGetValue('S', out var sv);
        bool hasR = line.TryGetParameter('R', out _);
        var target = hasS ? sv : default;
        var command = line.Code switch
        {
            104 => HeaterCommand.SetHotend,
            109 => HeaterCommand.WaitHotend,
            140 => HeaterCommand.SetBed,
            _ => HeaterCommand.WaitBed,
        };

        if (bed)
        {
            s.SetBed(target.Micros, wait);
            LastHeater = new HeaterEvent(line.LineNumber, command, HeaterEvent.Bed, target, !hasS, hasR && !hasS, false);
            return;
        }

        bool physical = line.TryGetValue('A', out var a) && a.Micros == 0;
        ToolSelection? tool = s.Tool;
        if (line.TryGetValue('T', out var tv))
        {
            tool = tv.TryGetInt32(out int n) && n >= 0 ? new ToolSelection(n, physical) : null;
        }

        int? heater = tool is { } t ? PhysicalOf(t) : null;
        if (heater is int h && (uint)h < MachineState.MaxHotends)
        {
            s.SetHotend(h, target.Micros, wait);
        }
        else
        {
            heater = null;
            s.ForgetHotends();
        }

        LastHeater = new HeaterEvent(line.LineNumber, command, heater, target, !hasS, hasR && !hasS, physical, tool);
    }

    private void ApplyTemperatureWait(GcodeLine line)
    {
        if (!line.TryGetExtendedParameter(SensorKey, out var sensor))
        {
            return;
        }

        if (!line.TryGetExtendedParameter("MINIMUM"u8, out var minText) || !GcodeNumber.TryParse(minText, out var minimum))
        {
            return;
        }

        if (Ascii.EqualsIgnoreCase(sensor, "heater_bed"u8))
        {
            State.BedWaited = State.BedTarget is long bt ? Math.Min(bt, minimum.Micros) : null;
            return;
        }

        // 喷头（SENSOR=extruder…）一律不记为等过：原版 V-B 中 TEMPERATURE_WAIT 只警告、不算到温确认；
        // 我方仍报 V-B.8 警告，其后挤出按升温未等到判定（V-B.4）。
    }

    private void ApplyT(GcodeLine line)
    {
        State.EKnown = false; // 换头（固件宏）之后 E 坐标未知（dev-3 写出侧扫描口径；偏严，只影响绝对 E 模式）
        var s = State;
        bool leadingZero = (line.Traits & LineTraits.CommandLeadingZero) != 0;
        var kind = ToolChangeKind.Logical;
        if (line.Code < 0 || leadingZero)
        {
            kind = ToolChangeKind.NotExecuted;
        }
        else if (line.TryGetParameter('A', out var a))
        {
            if (a.HasValue && a.Value.Micros == 0)
            {
                kind = ToolChangeKind.Physical;
            }
            else if (!(a.HasValue && a.Value.Micros == GcodeNumber.Scale))
            {
                kind = ToolChangeKind.NotExecuted;
            }
        }

        var evt = new ToolChangeEvent(line.LineNumber, kind, line.Code, leadingZero, s.Tool, s.Position, s.Hmax, s.HmaxUncertain, s.MovingMacroSinceTool);
        if (evt.Executes)
        {
            s.Tool = new ToolSelection(line.Code, kind == ToolChangeKind.Physical);
            s.MovingMacroSinceTool = false;
            s.ToolSetByT = kind == ToolChangeKind.Logical; // S-MCH 0.1d：成功执行的（逻辑号）T 确定当前工具
            if (s.Tool is { } selected && PhysicalOf(selected) is int reached)
            {
                s.MarkHotendReached(reached);
            }
        }

        s.LogicalX = null;
        s.LogicalY = null;
        LastToolChange = evt;
    }
}
