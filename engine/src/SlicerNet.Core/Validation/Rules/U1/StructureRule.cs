using System;
using System.Collections.Generic;
using System.Text;
using SlicerNet.Core.Validation.Parsing;
using SlicerNet.Core.Validation.State;

namespace SlicerNet.Core.Validation.Rules.U1;

/// <summary>
/// 禁用写法【安全】：X-STRUCTURE.1–3、.6；X-STRUCTURE.4 不可解析的行，X-STRUCTURE.7 参数之间无空白或行首 <c>N</c> 行号（照固件读法解析并照常检查，写法本身拦截），
/// X-STRUCTURE.8 固件不执行的命令号写法（G/M 的前导零 <c>G01</c>、<c>M0104</c>；T 类由 V-A.5 管），X-STRUCTURE.9 固件确定拒绝的圆弧写法，
/// X-STRUCTURE.13（G4 只给 S）、.14（运动 F ≤ 0）、.11（塔段标记嵌套或未闭合）。
/// 命令词匹配：标准命令不分大小写、数字按数值；扩展命令按大写（固件整行大写）。
/// </summary>
public sealed class StructureRule : ValidationRule
{
    private CommandSet forbidden = new([]);
    private CommandSet known = new([]);
    private CommandSet nonMoving = new([]);
    private long maxAbs;
    private int maxLineBytes;
    private long towerOpen = -1;
    private static readonly byte[] AdvanceKey = "ADVANCE"u8.ToArray();
    private bool lineNumbers;

    public override string Id => "X-STRUCTURE";

    public override RuleScope Scope => RuleScope.Safety;

    public override void OnBegin(RuleContext context)
    {
        var r = context.Rules;
        forbidden = new CommandSet(r.ForbiddenCommands);
        known = new CommandSet(r.KnownCommands);
        nonMoving = new CommandSet(r.NonMovingCommands, firmwareIgnoredWords: true);
        lineNumbers = context.Config is { } c && c.TryGet("gcode_add_line_number", out string ln) && ln.Trim() is "1" or "true";
        maxAbs = r.Machine("max_abs_value").Micros;
        r.Machine("max_line_bytes").TryGetInt32(out maxLineBytes);
    }

    /// <summary>
    /// X-STRUCTURE.1 的腔温例外（按红线 Orca 标准）：只放行原版写法——第一个 <c>;LAYER_CHANGE</c> 之前的 <c>M191 S{正整数}</c> 与最后一个 <c>PRINT_END</c> 之后的 <c>M141 S0</c>；
    /// U1 固件只回 Unknown command，不停机。
    /// </summary>
    private static bool OriginalChamberLine(RuleContext context, GcodeLine line)
    {
        if (line.IsMalformed || line.Kind != CommandKind.Standard || line.Letter != 'M' || line.Parameters.Length != 1
            || line.Parameters[0].Letter is not ('S' or 's') || !line.Parameters[0].HasValue)
        {
            return false;
        }

        long micros = line.Parameters[0].Value.Micros;
        return line.Code switch
        {
            191 => context.State.Layer == 0 && micros > 0 && micros % 1_000_000L == 0,
            141 => context.Structure.LastPrintEndLine is long end && line.LineNumber > end && micros == 0,
            _ => false,
        };
    }

    public override void OnLine(RuleContext context, GcodeLine line)
    {
        long n = line.LineNumber;
        if (line.Kind == CommandKind.None && line.HasComment)
        {
            CheckTowerMarker(context, line);
        }

        if (line.Malformed == MalformedReason.Overlong)
        {
            context.Report("X-STRUCTURE.3", Severity.Block, n, "X-STRUCTURE.3.line_length", ("max", RuleText.Int(maxLineBytes)));
            return;
        }

        if ((line.Traits & LineTraits.LineNumberPrefix) != 0 && !(lineNumbers && LineNumberOf(line) == n))
        {
            context.Report("X-STRUCTURE.7", Severity.Warn, n, "X-STRUCTURE.7.line_number");
        }

        if (line.Kind == CommandKind.None)
        {
            if (line.IsMalformed)
            {
                ReportMalformed(context, n, line);
            }

            return;
        }

        if (line.IsMalformed)
        {
            ReportMalformed(context, n, line);
        }

        if ((line.Traits & (LineTraits.CommandGlued | LineTraits.AdjacentParameters)) != 0)
        {
            context.Report("X-STRUCTURE.7", Severity.Warn, n, "X-STRUCTURE.7.no_space", ("text", line.TextForDisplay(60)));
        }

        bool notExecuted = Interpreter.IsNotExecutedForm(line);
        if (notExecuted)
        {
            context.Report("X-STRUCTURE.8", Severity.Block, n, "X-STRUCTURE.8", ("text", line.TextForDisplay(20)));

            // 固件按原文查命令词，G01、G091 是未知命令，同按 X-STRUCTURE.6 拦截；状态不变（解释器不执行该行）。
            context.Report("X-STRUCTURE.6", Severity.Block, n, "X-STRUCTURE.6.leading_zero", ("text", line.TextForDisplay(20)));
        }

        if (!line.IsMalformed && !notExecuted && line.Kind == CommandKind.Standard && line.Letter == 'G' && line.Code is 2 or 3
            && Interpreter.IsRejectedArc(line, context.State.AbsoluteXyz))
        {
            context.Report("X-STRUCTURE.9", Severity.Block, n, "X-STRUCTURE.9");
        }

        if (!line.IsMalformed && !notExecuted && line.Kind == CommandKind.Standard && line.Letter == 'G')
        {
            // G4 只给 S：S 恰为 0 放行（官方 2.4.1 塔段写 G4 S0，固件 G4 只读 P，是空操作）；S 无值或非 0 拦截。写出器已把 G4 S{n} 改写成 G4 P{n×1000}，外来文件里只是停顿被跳过，降为警告。
            if (line.Code == 4 && line.TryGetParameter('S', out var g4s) && !line.TryGetParameter('P', out _) && !(g4s.HasValue && g4s.Value.Micros == 0))
            {
                context.Report("X-STRUCTURE.13", Severity.Warn, n, "X-STRUCTURE.13");
            }

            if (line.Code is >= 0 and <= 3 && line.TryGetParameter('F', out var f) && (!f.HasValue || f.Value.Micros <= 0))
            {
                context.Report("X-STRUCTURE.14", Severity.Block, n, "X-STRUCTURE.14");
            }
        }

        // SET_PRESSURE_ADVANCE 的 ADVANCE 为负或读不出时拦截：固件 get_float(minval=0.) 报错、打印中途停下；原版照写负的 ramming_pressure_advance_value。
        if (!line.IsMalformed && !notExecuted && line.IsExtended("SET_PRESSURE_ADVANCE")
            && FirmwareExtendedParameter(line.ArgumentText, "ADVANCE", out string? advance)
            && (advance is null || !FirmwareFloat(advance, out double pa) || pa < 0))
        {
            context.Report("X-STRUCTURE.27", Severity.Block, n, "X-STRUCTURE.27", ("value", advance ?? line.TextForDisplay(60)));
        }

        // 校验器不跟踪倍率：M221 S ≠ 100、M220 S > 100 拦截（U1 换刀会把 M221 清回 100；M220 ≤ 100 时按名义速度算流量偏保守，放行）。
        if (!line.IsMalformed && !notExecuted && line.Kind == CommandKind.Standard && line.Letter == 'M' && line.Code is 220 or 221
            && line.TryGetValue('S', out var factor) && (line.Code == 221 ? factor.Micros != 100_000_000L : factor.Micros > 100_000_000L))
        {
            context.Report("X-STRUCTURE.21", Severity.Warn, n, line.Code == 221 ? "X-STRUCTURE.21.flow" : "X-STRUCTURE.21.speed", ("command", line.CommandName), ("factor", RuleText.Num(factor)));
        }

        // 只有字母、没有值的参数：固件读法无证据（可能按 0 读，绝对 E 下即大回抽），一律按不可解析拦截（偏严）。
        if (!line.IsMalformed && !notExecuted && line.Kind == CommandKind.Standard && EmptyValue(line) is char empty)
        {
            context.Report("X-STRUCTURE.4", Severity.Block, n, "X-STRUCTURE.4.empty_value", ("command", line.CommandName), ("parameter", empty.ToString()));
        }

        if (forbidden.Contains(line) && !OriginalChamberLine(context, line))
        {
            context.Report("X-STRUCTURE.1", Severity.Block, n, "X-STRUCTURE.1", ("command", line.CommandName));
        }

        bool tClass = line.Kind == CommandKind.Standard && line.Letter == 'T';
        // 不在 known、也不在 nonmoving 中的命令（含未知 G、M 码）拦截："校验器不认识"不等于"固件不认识"。
        if (!tClass && !notExecuted && !forbidden.Contains(line) && !known.Contains(line))
        {
            bool block = !nonMoving.Contains(line);
            context.Report("X-STRUCTURE.6", block ? Severity.Block : Severity.Warn, n, block ? "X-STRUCTURE.6.unknown_moving" : "X-STRUCTURE.6.unknown", ("command", line.CommandName));
        }

        if ((line.Traits & LineTraits.ExponentNotation) != 0)
        {
            context.Report("X-STRUCTURE.2", Severity.Block, n, "X-STRUCTURE.2.scientific_e");
        }

        if (line.IsMalformed)
        {
            return;
        }

        if (line.Kind == CommandKind.Standard)
        {
            foreach (var p in line.Parameters)
            {
                if (p.HasValue && Math.Abs(p.Value.Micros) > maxAbs && !TowerFeedrate(line, p))
                {
                    context.Report("X-STRUCTURE.3", Severity.Block, n, "X-STRUCTURE.3.parameter", ("parameter", p.Letter.ToString()), ("value", RuleText.Num(p.Value)), ("max", RuleText.Mm(maxAbs)));
                }
            }

            return;
        }

        for (int i = 0; i < line.ExtendedTokenCount; i++)
        {
            var token = line.ExtendedToken(i);
            int eq = token.IndexOf((byte)'=');
            if (eq < 0)
            {
                continue;
            }

            var value = token[(eq + 1)..];
            if (IsScientific(value))
            {
                context.Report("X-STRUCTURE.2", Severity.Block, n, "X-STRUCTURE.2.scientific");
            }
            else if (GcodeNumber.TryParse(value, out var v) && Math.Abs(v.Micros) > maxAbs)
            {
                context.Report("X-STRUCTURE.3", Severity.Block, n, "X-STRUCTURE.3.value", ("value", RuleText.Num(v)), ("max", RuleText.Mm(maxAbs)));
            }
        }
    }

    /// <summary>X-STRUCTURE.11：<c>; WIPE_TOWER_START</c> / <c>; WIPE_TOWER_END</c> 嵌套、<c>END</c> 无对应 <c>START</c>，或文件结束时塔段未闭合 →
    /// 拦截。标记匹配为注释去掉 <c>;</c> 与首尾空白后精确匹配。</summary>
    /// <summary>
    /// X-STRUCTURE.3 的塔段 F 例外（按红线 Orca 标准）：塔段（<c>; WIPE_TOWER_START</c> 与 <c>; WIPE_TOWER_END</c> 之间）里 G0 / G1 的 F 不受 <c>max_abs_value</c> 限。
    /// 原版塔在极薄层（如 0.01 mm 的塔补层）上按体积流量换算的进给照写，可远超 100000 mm/min；固件按 max_velocity 截速度。
    /// 只放 F，其余参数与塔段外的行照拦；F ≤ 0 仍由 X-STRUCTURE.14 拦。
    /// </summary>
    private bool TowerFeedrate(GcodeLine line, GcodeParameter p) =>
        towerOpen >= 0 && p.Letter is 'F' or 'f' && line.Letter == 'G' && line.Code is 0 or 1;

    private void CheckTowerMarker(RuleContext context, GcodeLine line)
    {
        var marker = Markers.Classify(line, out _);
        if (marker == MarkerKind.TowerStart)
        {
            if (towerOpen >= 0)
            {
                context.Report("X-STRUCTURE.11", Severity.Block, line.LineNumber, "X-STRUCTURE.11.tower_nested", ("line", RuleText.Int(towerOpen)));
            }

            towerOpen = line.LineNumber;
        }
        else if (marker == MarkerKind.TowerEnd)
        {
            if (towerOpen < 0)
            {
                context.Report("X-STRUCTURE.11", Severity.Block, line.LineNumber, "X-STRUCTURE.11.tower_end");
            }

            towerOpen = -1;
        }
    }

    public override void OnEnd(RuleContext context)
    {
        if (towerOpen >= 0)
        {
            context.Report("X-STRUCTURE.11", Severity.Block, towerOpen, "X-STRUCTURE.11.tower_open");
        }

        // 放行路径排查 C18（偏严）：对象片段与 CP 块标记不成对时，V-A.7（对象片段内的 T）与卸料段判定会失准，同属结构标记不成对。
        if (context.Structure.UnbalancedObjectMarkers > 0)
        {
            context.Report("X-STRUCTURE.11", Severity.Block, 0, "X-STRUCTURE.11.object_markers", ("count", RuleText.Int(context.Structure.UnbalancedObjectMarkers)));
        }

        if (context.Structure.UnbalancedCpMarkers > 0)
        {
            context.Report("X-STRUCTURE.11", Severity.Block, 0, "X-STRUCTURE.11.cp_markers", ("count", RuleText.Int(context.Structure.UnbalancedCpMarkers)));
        }
    }

    /// <summary><c>[+-]?(d+[.d*]|.d+)[eE][+-]?d+</c>。</summary>
    internal static bool IsScientific(ReadOnlySpan<byte> v)
    {
        int e = v.IndexOfAny((byte)'e', (byte)'E');
        if (e <= 0 || !GcodeNumber.TryParse(v[..e], out _))
        {
            return false;
        }

        var exp = v[(e + 1)..];
        if (!exp.IsEmpty && (exp[0] == (byte)'+' || exp[0] == (byte)'-'))
        {
            exp = exp[1..];
        }

        if (exp.IsEmpty)
        {
            return false;
        }

        foreach (byte c in exp)
        {
            if (c < (byte)'0' || c > (byte)'9')
            {
                return false;
            }
        }

        return true;
    }

    private static void ReportMalformed(RuleContext context, long n, GcodeLine line)
    {
        string text = line.TextForDisplay(60);
        string? id = line.Malformed switch
        {
            MalformedReason.InvalidUtf8 => "X-STRUCTURE.4.invalid_utf8",
            MalformedReason.NonAsciiCommand => "X-STRUCTURE.4.non_ascii_command",
            MalformedReason.ControlCharacter => "X-STRUCTURE.4.control_character",
            MalformedReason.LoneCarriageReturn => "X-STRUCTURE.4.lone_cr",
            MalformedReason.BadNumber => "X-STRUCTURE.4.bad_number",
            MalformedReason.CommandNumberTooLong => "X-STRUCTURE.4.command_number_too_long",
            MalformedReason.DuplicateParameter => "X-STRUCTURE.4.duplicate_parameter",
            MalformedReason.ParameterWithoutLetter => "X-STRUCTURE.4.parameter_without_letter",
            MalformedReason.MultiLetterParameter => "X-STRUCTURE.4.multi_letter_parameter",
            MalformedReason.ExtendedParameterWithoutEquals => "X-STRUCTURE.4.extended_without_equals",
            _ => null,
        };
        if (id is null)
        {
            context.Report("X-STRUCTURE.4", Severity.Block, n, "X-STRUCTURE.4.other", ("reason", line.Malformed.ToString()), ("text", text));
        }
        else
        {
            context.Report("X-STRUCTURE.4", Severity.Block, n, id, ("text", text));
        }
    }

    /// <summary>
    /// 照固件取扩展命令参数：按空格 / TAB 切分，成对的 <c>"</c> 或 <c>'</c> 去掉、其间字符（含空格）照留；每段按第一个 <c>=</c> 拆成键值，键转大写，同名后者覆盖。
    /// 返回值：固件会执行本命令且 <paramref name="key"/> 给出时为真，<paramref name="value"/> 为其值；某段没有 <c>=</c>（固件报 Malformed、打印停下）
    /// 或引号未闭合（比固件严）时也为真，<paramref name="value"/> 为 null，按读不出处理。
    /// </summary>
    private static bool FirmwareExtendedParameter(ReadOnlySpan<byte> args, string key, out string? value)
    {
        value = null;
        bool found = false;
        var parts = new List<string>();
        var current = new StringBuilder();
        byte quote = 0;
        foreach (byte b in args)
        {
            if (quote != 0)
            {
                if (b == quote)
                {
                    quote = 0;
                }
                else
                {
                    current.Append((char)b);
                }
            }
            else if (b is (byte)'"' or (byte)'\'')
            {
                quote = b;
            }
            else if (b is (byte)' ' or (byte)'\t')
            {
                if (current.Length > 0)
                {
                    parts.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append((char)b);
            }
        }

        if (quote != 0)
        {
            return true;
        }

        if (current.Length > 0)
        {
            parts.Add(current.ToString());
        }

        foreach (string part in parts)
        {
            int eq = part.IndexOf('=', StringComparison.Ordinal);
            if (eq < 0)
            {
                value = null;
                return true;
            }

            if (string.Equals(part[..eq].ToUpperInvariant(), key, StringComparison.Ordinal))
            {
                value = part[(eq + 1)..];
                found = true;
            }
        }

        return found;
    }

    /// <summary>
    /// 固件 <c>get_float</c>（Python <c>float()</c>）的读法：十进制、可带指数（写出器 <c>%.4g</c> 对小值写 <c>1e-05</c>）；
    /// <c>-0</c> 读作 −0.0，不小于 0。非有限值（<c>inf</c>、<c>nan</c>）按读不出处理（比固件严）。
    /// </summary>
    private static bool FirmwareFloat(string text, out double value) =>
        double.TryParse(text.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

    /// <summary>行首 <c>N…</c> 的数值（固件跳过的行号）；读不出或超出 long 时为 −1。</summary>
    private static long LineNumberOf(GcodeLine line)
    {
        ReadOnlySpan<byte> b = line.Bytes;
        int i = 0;
        while (i < b.Length && b[i] is (byte)' ' or (byte)'\t')
        {
            i++;
        }

        if (i >= b.Length || (b[i] | 0x20) != 'n')
        {
            return -1;
        }

        long v = 0;
        int digits = 0;
        for (i++; i < b.Length && b[i] is >= (byte)'0' and <= (byte)'9'; i++)
        {
            if (++digits > 18)
            {
                return -1;
            }

            v = (v * 10) + (b[i] - '0');
        }

        return digits == 0 ? -1 : v;
    }

    private static char? EmptyValue(GcodeLine line)
    {
        string letters = line.Letter switch
        {
            'G' when line.Code is >= 0 and <= 3 => "XYZEIJ",
            'G' when line.Code == 92 => "XYZE",
            'M' when line.Code is 104 or 109 => "STA",              // 自查 Q-10：A 无值同样拦截
            'M' when line.Code is 140 or 190 => "ST",
            'M' when line.Code is 220 or 221 => "S",                // 自查 Q-10
            _ => string.Empty,
        };
        foreach (var p in line.Parameters)
        {
            if (!p.HasValue && letters.Contains(p.Letter, StringComparison.Ordinal))
            {
                return p.Letter;
            }
        }

        return null;
    }
}
