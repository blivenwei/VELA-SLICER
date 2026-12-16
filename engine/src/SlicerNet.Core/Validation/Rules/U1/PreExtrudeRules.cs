using System;
using System.Linq;
using System.Collections.Generic;
using System.Text;
using SlicerNet.Core.Validation.Parsing;
using SlicerNet.Core.Validation.State;

namespace SlicerNet.Core.Validation.Rules.U1;

/// <summary>
/// V-A.10（拦截【安全】，两种模式）：<c>SM_PRINT_PREEXTRUDE_FILAMENT</c> 之后、下一条给出 X 或 Y 的运动之前，必须有一条**纯 Z 运动**把物理 Z 定到 ≥ H_max +
/// <c>rules.machine.tc_clear_min_mm</c>。
/// <c>G1 X… Y… Z…</c> 合写不算重申。H_max 取起挤宏执行时的值；不确定时按未重申处理。
/// 放行：宏执行时 Z 已知、门限确定、Z ≥ 门限，宏之后没有带 Z 的运动、这条给出 X / Y 的运动本身也不带 Z 时，这条运动代替纯 Z 重申（喷嘴仍在宏执行时的高度，已高于全部已打件 + 1 mm）。
/// 依据：官方 2.4.1 每次换头都在宏后直接走 XY、不补纯 Z，已在本机实打无故障；U1 固件起挤宏全程不动 Z。宏后的路径另由 V-A.9 与机头碰撞仿真把关。
/// 开打区放行（照原版）：宏执行时床上还没有挤出过（H_max 尚无且不是不确定），本条不判、不报〔官方 2.4.1 开打模板：<c>G28 X Y</c> 后首头起挤，再粗回零〕。
/// 宏后纯 Z 放行（对齐原版，负责人 12-15 批准，D-VAL-004 第 2 项）：H_max 确定时，宏后一条终点 Z 已知的纯 Z 运动即算重申，不再要求到 H_max + 1 mm。
/// 官方 2.4.1 无塔多色件每次换头都在宏后纯 Z 降到 H_max + 0.85 mm 再走 XY；纯 Z 已把床网补偿重新定准，其后的空驶由路径碰撞（V-A.9）与机头碰撞仿真把关，
/// 喷嘴低于已打件时由它们拦。Z 未知、H_max 不确定、宏后没有纯 Z 就给 X / Y 或执行会移动的命令照拦。
/// </summary>
public sealed class PreExtrudeLiftRule : ValidationRule
{
    private readonly List<(long Since, long Threshold, bool Known, long? ZAt)> pending = [];
    private bool zMoved;    // 宏之后已有带 Z 的运动（Z 不再是宏执行时的值）
    private long clearMin;
    private long candidateLine = -1;

    public override string Id => "V-A.10";

    public override RuleScope Scope => RuleScope.Safety;

    public override void OnBegin(RuleContext context) => clearMin = context.Rules.Machine("tc_clear_min_mm").Micros;

    public override void OnLine(RuleContext context, GcodeLine line)
    {
        candidateLine = -1;
        if (line.IsMalformed)
        {
            return;
        }

        if (line.Kind == CommandKind.Extended && line.CommandName == Interpreter.PreExtrudeName)
        {
            if (context.State.Hmax is null && !context.State.HmaxUncertain)
            {
                return;
            }

            pending.Add((line.LineNumber, (context.State.Hmax ?? 0) + clearMin, !context.State.HmaxUncertain, context.State.Position.Z));
            zMoved = false;
            return;
        }

        if (pending.Count > 0 && context.Interpreter.IsUncheckedMotion(line))
        {
            // 放行路径排查 B10（偏严）：待重申期间出现会移动的命令（G28、停放 / 清洁宏等），它会带着喷头横移，等同"给出 X / Y"。
            foreach (var (since, threshold, known, _) in pending)
            {
                context.Report(Id, Severity.Block, line.LineNumber, known ? "V-A.10.motion" : "V-A.10.motion_hmax_unknown",
                    known ? [("line", RuleText.Int(since)), ("clearance", RuleText.Mm(clearMin)), ("threshold", RuleText.Mm(threshold)), ("command", line.CommandName)]
                        : [("line", RuleText.Int(since)), ("clearance", RuleText.Mm(clearMin)), ("command", line.CommandName)]);
            }

            pending.Clear();
            return;
        }

        if (pending.Count == 0 || line.Kind != CommandKind.Standard || line.Letter != 'G' || line.Code is < 0 or > 3)
        {
            return;
        }

        bool xy = false, z = false;
        foreach (var p in line.Parameters)
        {
            xy |= p.Letter is 'X' or 'Y';
            z |= p.Letter == 'Z';
        }

        if (xy && !z && !zMoved)
        {
            pending.RemoveAll(p => p.Known && p.ZAt is long zAt && zAt >= p.Threshold);
        }

        if (xy)
        {
            foreach (var (since, threshold, known, _) in pending)
            {
                context.Report(Id, Severity.Block, line.LineNumber, known ? "V-A.10.xy" : "V-A.10.xy_hmax_unknown",
                    known ? [("line", RuleText.Int(since)), ("clearance", RuleText.Mm(clearMin)), ("threshold", RuleText.Mm(threshold))]
                        : [("line", RuleText.Int(since)), ("clearance", RuleText.Mm(clearMin))]);
            }

            pending.Clear();
        }
        else if (z)
        {
            candidateLine = line.LineNumber;
            zMoved = true;
        }
    }

    public override void OnMove(RuleContext context, in MoveEvent move)
    {
        if (pending.Count > 0 && move.Line == candidateLine && move.End.Z is long)
        {
            pending.RemoveAll(p => p.Known);
        }
    }
}

/// <summary>
/// V-B.9（拦截【安全】，两种模式）：<c>SM_PRINT_PREEXTRUDE_FILAMENT INDEX=i</c> 执行时（带不带 <c>FORCE</c> 一律按会执行），按"对逻辑号 i 的正向 E"检查：
/// i 的目标温度未知；或目标 &lt; <c>min_extrude_temp_c</c>（170 °C，与 V-B.3 同一门限）；或 i 升温未等到（V-B.4 的口径）；或有配置时目标 &gt; 该耗材
/// <c>nozzle_temperature_range_high</c> + <c>tolerances.temp_c</c>。
/// 无配置时耗材上限跳过。<c>INDEX</c> 缺失或不可解析、逻辑号无法换算到物理头时按"目标未知"拦截（fail-closed）。每条宏行最多报一条。
/// </summary>
public sealed class PreExtrudeTemperatureRule : ValidationRule
{
    private static readonly byte[] IndexKey = "INDEX"u8.ToArray();
    private long minExtrude;
    private long settle;
    private long tempTol;

    public override string Id => "V-B.9";

    public override RuleScope Scope => RuleScope.Safety;

    public override void OnBegin(RuleContext context)
    {
        var r = context.Rules;
        minExtrude = r.Machine("min_extrude_temp_c").Micros;
        settle = r.Machine("heat_settle_c").Micros;
        tempTol = r.Tolerance("temp_c").Micros;
    }

    public override void OnLine(RuleContext context, GcodeLine line)
    {
        if (line.IsMalformed || line.Kind != CommandKind.Extended || line.CommandName != Interpreter.PreExtrudeName)
        {
            return;
        }

        if (Check(context, line) is var (messageId, args))
        {
            // 超出耗材推荐上限只警告（同 V-B.6）；300 °C 硬件上限由 V-B.1 拦。
            context.Report(Id, messageId == "V-B.9.too_hot" ? Severity.Warn : Severity.Block, line.LineNumber, messageId, args);
        }
    }

    private (string MessageId, Messages.MessageArg[] Args)? Check(RuleContext context, GcodeLine line)
    {
        if (!line.TryGetExtendedParameter(IndexKey, out var iv) || !GcodeNumber.TryParse(iv, out var n) || !n.TryGetInt32(out int i) || i < 0)
        {
            return ("V-B.9.index", [("text", Encoding.UTF8.GetString(iv))]);
        }

        var s = context.State;
        int? physical = context.Interpreter.PhysicalOf(new ToolSelection(i, false));
        if (physical is not int p || s.HotendTarget(p) is not long tv)
        {
            return ("V-B.9.target_unknown", [("index", RuleText.Int(i))]);
        }

        long floor = minExtrude;

        if (tv < floor)
        {
            return ("V-B.9.too_cold", [("index", RuleText.Int(i)), ("target", RuleText.Mm(tv)), ("min", RuleText.Mm(floor))]);
        }

        if (s.HotendHeatingUnsettled(p, settle))
        {
            return ("V-B.9.unsettled", [("index", RuleText.Int(i)), ("target", RuleText.Mm(tv))]);
        }

        var high = context.Limits.NozzleTemperatureRangeHigh;
        long? highFor = high is not { Length: > 0 } ? null : i < high.Length ? high[i].Micros : high.Min(x => x.Micros);
        if (highFor is long hf && tv > hf + tempTol)
        {
            return ("V-B.9.too_hot", [("index", RuleText.Int(i)), ("target", RuleText.Mm(tv)), ("max", RuleText.Mm(hf))]);
        }

        return null;
    }
}

/// <summary>
/// X-S6.1、X-S6.2（拦截【安全】，两种模式）：带 <c>FORCE</c> 参数的 <c>SM_PRINT_PREEXTRUDE_FILAMENT</c>（料架起挤）。启用不看开关行：文件中出现带 <c>FORCE</c> 的行即判（fail-closed）。
/// <list type="bullet">
/// <item>X-S6.1（逐行，每行至多一条）：参数不是恰好 <c>INDEX</c>、<c>FORCE</c>、<c>LENGTH</c> 各一次，或 <c>FORCE</c> 不是非 0 的十进制整数；<c>INDEX</c> 不是宏执行前的当前逻辑工具；
/// <c>LENGTH</c> 不在 [<c>machine.dock_prime_length_min_mm</c>, <c>machine.dock_prime_length_max_mm</c>]。</item>
/// <item>X-S6.2：一组相连的带 <c>FORCE</c> 行（同号，中间只有空行与注释）的 <c>LENGTH</c> 之和 &gt; <c>machine.dock_prime_total_max_mm</c>，在超出的那一行报一次。</item>
/// </list>
/// 依据〔固件 u1-klipper〕：重复参数取最后一个值、<c>TEMP</c> 覆盖目标温度、<c>INDEX</c> 与当前头不同时宏内先执行 <c>T{INDEX}</c>；软料固定挤出 10 mm、末尾回抽缺省 0.5 mm；总长上限为规格口径（待验）。
/// 温度（V-B.9）、宏后纯 Z 重申（V-A.10）、回抽账（X-RETRACT.2）由既有规则判，本规则不重复。
/// </summary>
public sealed class DockPrimeRule : ValidationRule
{
    private long minLength;
    private long maxLength;
    private long maxTotal;
    private int groupIndex = -1;
    private long groupTotal;
    private bool groupReported;

    public override string Id => "X-S6";

    public override RuleScope Scope => RuleScope.Safety;

    public override void OnBegin(RuleContext context)
    {
        var r = context.Rules;
        minLength = r.Machine("dock_prime_length_min_mm").Micros;
        maxLength = r.Machine("dock_prime_length_max_mm").Micros;
        maxTotal = r.Machine("dock_prime_total_max_mm").Micros;
    }

    public override void OnLine(RuleContext context, GcodeLine line)
    {
        if (line.Kind == CommandKind.None)
        {
            return; // 空行与注释不断开相连的一组
        }

        if (line.IsMalformed || !line.IsExtended(Interpreter.PreExtrudeName) || !HasForce(line))
        {
            groupIndex = -1;
            return;
        }

        if (!Interpreter.OnlyIndexForceLength(line) || !NonZeroDecimal(line) || !Interpreter.TryGetIndex(line, out int index)
            || !line.TryGetExtendedParameter(Interpreter.LengthKey, out var lengthText) || !GcodeNumber.TryParse(lengthText, out var length))
        {
            context.Report("X-S6.1", Severity.Block, line.LineNumber, "X-S6.1.params", ("text", Encoding.UTF8.GetString(line.CommandPart).Trim()));
            groupIndex = -1;
            return;
        }

        if (context.State.Tool is not { } t || t != new ToolSelection(index, false))
        {
            context.Report("X-S6.1", Severity.Block, line.LineNumber, "X-S6.1.index", ("index", RuleText.Int(index)));
        }
        else if (length.Micros < minLength || length.Micros > maxLength)
        {
            context.Report("X-S6.1", Severity.Block, line.LineNumber, "X-S6.1.length",
                ("length", RuleText.Mm(length.Micros)), ("min", RuleText.Mm(minLength)), ("max", RuleText.Mm(maxLength)));
        }

        if (groupIndex != index)
        {
            groupIndex = index;
            groupTotal = 0;
            groupReported = false;
        }

        groupTotal += Math.Max(0, length.Micros);
        if (!groupReported && groupTotal > maxTotal)
        {
            context.Report("X-S6.2", Severity.Block, line.LineNumber, "X-S6.2.total",
                ("index", RuleText.Int(index)), ("total", RuleText.Mm(groupTotal)), ("max", RuleText.Mm(maxTotal)));
            groupReported = true;
        }
    }

    /// <summary>有键为 <c>FORCE</c> 的参数词（带不带 <c>=</c>，ASCII 不分大小写）。</summary>
    private static bool HasForce(GcodeLine line)
    {
        for (int i = 0; i < line.ExtendedTokenCount; i++)
        {
            ReadOnlySpan<byte> token = line.ExtendedToken(i);
            int eq = token.IndexOf((byte)'=');
            if (Ascii.EqualsIgnoreCase(eq < 0 ? token : token[..eq], Interpreter.ForceKey))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary><c>FORCE</c> 的值为不带符号、非 0 的十进制整数（与 X-RETRACT.2 的回填口径相同）。</summary>
    private static bool NonZeroDecimal(GcodeLine line)
    {
        if (!line.TryGetExtendedParameter(Interpreter.ForceKey, out var force) || force.IsEmpty)
        {
            return false;
        }

        bool nonZero = false;
        foreach (byte b in force)
        {
            if (b is < (byte)'0' or > (byte)'9')
            {
                return false;
            }

            nonZero |= b != (byte)'0';
        }

        return nonZero;
    }
}
