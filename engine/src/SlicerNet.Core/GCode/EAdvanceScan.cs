using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 写出文本的逐行 E 增量（P8 兜底）。
/// <para>
/// <b>规范行</b>：去掉 <c>;</c> 起的注释与首尾空白后按空白分词。第一个词是标准命令（一个 ASCII 字母后接数字，字母不分大小写、数字按数值比较，<c>G01</c> 同 <c>G1</c>），
/// 其余每个词都是"一个字母 + 纯十进制数"（可带一个符号与一个小数点），且字母不重复。只有规范行才计入：
/// 定位模式按 <c>G90</c> / <c>G91</c>，挤出模式按 <c>M82</c> / <c>M83</c>（<b>E 只在 G90 且 M82 时是绝对坐标</b>）；<c>G92 E</c> 设定 E 坐标；
/// G0–G3 的 E 相对时为增量，绝对时增量 = 新坐标 − 当前坐标；<c>T{n}</c> 与不带参数的 <c>G92</c> 之后 E 坐标未知；会移动的扩展命令（宏）之后定位模式未知。
/// </para>
/// <para>
/// <b>fail-closed</b>（抛 <see cref="UnknownExtrusionStateException"/>，调用方判不支持，不猜）：
/// (1) 非规范行而可能被固件当作运动、换头或模式命令执行的写法——命令字与参数相连（<c>G1E-40</c>）、行首行号、重复参数、字母与数字之间有空白（<c>T 1</c>）、指数写法；
/// (2) 挤出倍率 <c>M221</c>（S ≠ 100）与已知会挤出或回抽的宏（<c>_CLIENT_EXTRUDE</c>、<c>_CLIENT_RETRACT</c>、<c>INNER_*</c>、带 <c>FORCE</c> 或
/// <c>RETRACT_LENGTH</c> 的 <c>SM_PRINT_PREEXTRUDE_FILAMENT</c>）；
/// (3) 绝对挤出模式下 E 坐标未知、或定位模式未知时出现带 E 的运动；(4) E 精度细于 1 nm（用户模板的写法，按不支持而非内部错误）。
/// 进入时为 G90、M83、E 坐标 0（写出器的接管保证）。
/// </para>
/// </summary>
internal sealed class EAdvanceScan
{
    private bool _absoluteE;
    private bool _absoluteXyz = true;
    private bool _xyzKnown = true;
    private long _positionNm;
    private bool _positionKnown = true;

    /// <summary>已知会挤出或回抽的宏名前缀与全名。</summary>
    private static readonly string[] ExtrudingMacros = ["_CLIENT_EXTRUDE", "_CLIENT_RETRACT"];

    private const string Preextrude = "SM_PRINT_PREEXTRUDE_FILAMENT";

    /// <summary>窗口内允许的暂停命令（不带参数）：U1 固件宏 M600 = PAUSE。</summary>
    private const string PauseCommand = "M600";

    /// <summary>暂停恢复后比暂停前多出的回抽上界（nm）：INNER_RESUME 的 retract 缺省 5 mm（_CLIENT_VARIABLE 未定义）。</summary>
    internal const long PauseExtraRetractNm = 5_000_000;

    /// <summary>U1 生效档案的 <c>firmware.commands.nonmoving</c>（<c>assets/val/val_rules.json</c> 的 30 个；测试逐项核对）。换刀窗口内的闭清单第 (2) 项。</summary>
    internal static readonly string[] NonMoving =
    [
        "DEFECT_DETECTION_DETECT", "EXCLUDE_OBJECT_DEFINE", "EXCLUDE_OBJECT_END", "EXCLUDE_OBJECT_START", "G4", "G92", "M104", "M106", "M107",
        "M109", "M117", "M118", "M140", "M190", "M204", "M220", "M221", "M400", "M73", "SET_PRINT_STATS_INFO", "SET_VELOCITY_LIMIT",
        "TEMPERATURE_WAIT", "TIMELAPSE_TAKE_FRAME", "G21", "G17", "SET_PRESSURE_ADVANCE",
        "SET_INPUT_SHAPER", // 输入整形校准件逐层写出
        "SET_PRINT_AUTO_BED_LEVELING", "SET_TIME_LAPSE_CAMERA", "M205", // U1 固件不认、只回 Unknown command
        "M141", "M191", "M632", "M633", // 腔温、多头预热组首尾行
    ];

    /// <summary>宏登记 A 表：基线级、<c>moves</c> = 假的宏（闭清单第 (3) 项）。</summary>
    internal static readonly string[] NonMovingMacros =
        ["TIMELAPSE_STOP", "TIMELAPSE_START", "DEFECT_DETECTION_START", "DEFECT_DETECT_NOODLE_FIRST", "SET_PURIFIER_MODE", "WAIT_CHAMBER_TEMP"];

    /// <summary>对象片段内允许的命令词：E 扫描的规范行，以及 <c>e_motion</c> = 假的命令（<c>firmware.commands.nonmoving</c> 的成员，<c>EXCLUDE_OBJECT_DEFINE</c>
    /// 除外——带 RESET 时会清掉当前对象；与 <c>moves</c> = 假的宏）。其余（会动 E 的宏、未登记的宏、T）在片段内判不支持：对象被排除时宏内部的 E 峰值进入固件排除侧的历史峰值，而扫描只见宏的净量。</summary>
    internal static bool AllowedInObjectSegment(string word)
    {
        if (word.Length == 0)
        {
            return true;
        }

        if (word.Length >= 2 && char.IsAsciiLetter(word[0]) && IsDigits(word.AsSpan(1)))
        {
            string upper = word.ToUpperInvariant();
            return Array.IndexOf(ScanCommands, upper) >= 0 || Array.IndexOf(NonMoving, upper) >= 0;
        }

        return word != "EXCLUDE_OBJECT_DEFINE" && (Array.IndexOf(NonMoving, word) >= 0 || Array.IndexOf(NonMovingMacros, word) >= 0);
    }

    /// <summary>片段外起挤宏结束时该头历史峰值高出当前坐标的量（nm）：宏内先挤后回抽 <c>RETRACT_LENGTH</c>，结束时峰值 = 当前 + RETRACT_LENGTH；带该参数的行已判不支持，所以恒取宏缺省 0.5 mm。不带
    /// FORCE 时运行时可能执行，同样计入。不是起挤行时为 null。</summary>
    internal static long? PreextrusionPeakAboveNm(ReadOnlySpan<byte> text)
    {
        string line = System.Text.Encoding.UTF8.GetString(text);
        int semi = line.IndexOf(';', StringComparison.Ordinal);
        string[] words = (semi >= 0 ? line[..semi] : line).Split([' ', '\t', '\r'], StringSplitOptions.RemoveEmptyEntries);
        return words.Length > 0 && string.Equals(words[0], Preextrude, StringComparison.OrdinalIgnoreCase) ? PreextrudeRetractNm : null;
    }

    private const long PreextrudeRetractNm = 500_000;

    /// <summary>闭清单第 (1) 项：E 扫描解析的规范行。</summary>
    private static readonly string[] ScanCommands = ["G0", "G1", "G2", "G3", "G4", "G21", "G90", "G91", "G92", "M82", "M83", "M221"];

    /// <summary>纯挤出单次上限（档案 <c>firmware.dialect</c>，U1 200 mm）。</summary>
    private const long PreextrudeMaxNm = 200_000_000;

    /// <summary>本行的 E 增量（nm）；本行不挤出或不是运动命令时为 null。窗口外调用（不查闭清单）。</summary>
    public long? Step(ReadOnlySpan<byte> text) => Step(text, inWindow: false, isAnchor: false, filament: null);

    /// <summary>
    /// 本行的 E 增量（nm）。<paramref name="inWindow"/> 为真时按换刀窗口的闭清单检查；<paramref name="isAnchor"/>
    /// 为真表示本行是写出器记录的换刀锚点 T 行（窗口内唯一允许的 T）。
    /// </summary>
    public long? Step(ReadOnlySpan<byte> text, bool inWindow, bool isAnchor) => Step(text, inWindow, isAnchor, filament: null);

    /// <summary>
    /// 同上；<paramref name="filament"/> 为本行所属的逻辑耗材（0 起）。起挤行的 <c>INDEX</c> 必须写出且等于它：
    /// INDEX 与当前头不一致时固件会先自行换头，挤出量记错耗材，也绕过"每事件一行 T 锚点"。为 null 时（单元测试）不查 INDEX。
    /// </summary>
    public long? Step(ReadOnlySpan<byte> text, bool inWindow, bool isAnchor, int? filament)
    {
        // 按 UTF-8 解码（对象标签中的对象名可含非 ASCII）；其余判断只比 ASCII 字符，与按 ASCII 解码时相同。
        string line = Encoding.UTF8.GetString(text);
        if (inWindow)
        {
            CheckClosedList(line, isAnchor);
        }

        long? pre = Preextrusion(line, inWindow ? filament : null);   // 窗口外的 E 不进入任何 Δ_k，INDEX 只在窗口内核对
        if (pre is not null)
        {
            _xyzKnown = false;      // 起挤宏会移动，之后定位模式不再视为已知
            return pre.Value == 0 ? null : pre;
        }

        int semi = line.IndexOf(';', StringComparison.Ordinal);
        string code = (semi >= 0 ? line[..semi] : line).Trim(' ', '\t', '\r');
        if (code.Length == 0)
        {
            return null;
        }

        string[] words = code.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (!TryStandard(words[0], out char letter, out int number))
        {
            Extended(words, line);
            return null;
        }

        if (letter is 'G' or 'M' or 'T' && words[0].Length > 2 && words[0][1] == '0')
        {
            // 前导零（G01、G091、M083、T01）：固件不一定按数值同义处理，模式与 E 一律不猜。
            throw new UnknownExtrusionStateException("command number with a leading zero (R-0083 C-1, Codex #4): " + line.Trim());
        }

        if (letter == 'N')
        {
            throw new UnknownExtrusionStateException("line number prefix (R-0083 C-1): " + line.Trim());
        }

        if (!Canonical(words))
        {
            if (MaybeMotion(letter, number, code))
            {
                throw new UnknownExtrusionStateException("non-canonical motion or mode line (R-0083 C-1): " + line.Trim());
            }

            return null;
        }

        switch (letter)
        {
            case 'T':
                _positionKnown = false;
                return null;
            case 'M' when number is 82 or 83:
                _absoluteE = number == 82;
                return null;
            case 'M' when number == 600 && words.Length == 1:
                // 暂停（D-TC-002）：G-code 的 E 坐标与模式由 RESUME 接回，不动 _positionNm；实物上 INNER_RESUME 在弃料位先挤 20 mm、再回抽 retract（缺省 5 mm，
                // 按暂停时已回抽量 e_pos 补到 e_pos + 5 或 5），RESUME_BASE EXTRUDE 缺省 0〔u1-klipper lava/fluidd.cfg 432–598〕：恢复后比暂停前多回抽至多 5 mm。
                // 按 −5 mm 计入本头（偏严：只可能使 Δ_k 变小）。
                return -PauseExtraRetractNm;
            case 'M' when number == 221:
                if (Word(words, 'S') is not long s || s != 100_000_000)
                {
                    throw new UnknownExtrusionStateException("M221 changes the extrusion factor (R-0083 C-3): " + line.Trim());
                }

                return null;
            case 'G' when number is 90 or 91:
                _absoluteXyz = number == 90;
                _xyzKnown = true;
                return null;
            case 'G' when number == 92:
                if (Word(words, 'E') is long set)
                {
                    _positionNm = set;
                    _positionKnown = true;
                }
                else
                {
                    _positionKnown = false;     // 不带 E 的 G92（含只带 F 等无关参数）：E 坐标不猜
                }

                return null;
            case 'G' when number is >= 0 and <= 3:
                break;
            default:
                return null;
        }

        if (Word(words, 'E') is not long v)
        {
            return null;
        }

        bool absolute = _absoluteE && _absoluteXyz;
        if (_absoluteE && !_xyzKnown)
        {
            throw new UnknownExtrusionStateException("E move under M82 while the positioning mode is unknown after a macro: " + line.Trim());
        }

        if (absolute && !_positionKnown)
        {
            throw new UnknownExtrusionStateException("absolute E move while the E position is unknown (after T or a bare G92): " + line.Trim());
        }

        long delta = absolute ? v - _positionNm : v;
        _positionNm = absolute ? v : _positionNm + v;
        return delta;
    }

    /// <summary>
    /// 换刀窗口内的闭清单：命令词须属于 E 扫描的规范命令、档案 nonmoving、moves = 假的宏、锚点 T 行（单独一词）、起挤宏或不带参数的 M600（暂停）之一；
    /// 任一行含引号即不支持。不在清单内 → 不支持。
    /// </summary>
    private static void CheckClosedList(string line, bool isAnchor)
    {
        int semi = line.IndexOf(';', StringComparison.Ordinal);
        string code = (semi >= 0 ? line[..semi] : line).Trim(' ', '\t', '\r');
        if (code.Length == 0)
        {
            return;
        }

        if (code.Contains('\'', StringComparison.Ordinal) || code.Contains('"', StringComparison.Ordinal))
        {
            throw new UnknownExtrusionStateException("quoted parameter inside the tool change window (S-TC-001 3.4.9 item 1b): " + code);
        }

        if (code.Contains('#', StringComparison.Ordinal) || code.Contains('*', StringComparison.Ordinal))
        {
            // 固件遇到 # 或 * 截断参数，扫描按整行读会多算：窗口内一律不猜。
            throw new UnknownExtrusionStateException("'#' or '*' inside the tool change window (S-TC-001 3.4.9 item 1b): " + code);
        }

        string[] words = code.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (!CanonicalGrammar(words))
        {
            throw new UnknownExtrusionStateException("line does not match the canonical grammar inside the tool change window (S-TC-001 3.4.9 item 1b; PM 2026-10-16): " + code);
        }

        string first = words[0];
        string upper = first.ToUpperInvariant();
        if (first == "EXCLUDE_OBJECT_DEFINE")
        {
            // 引擎只在文件头写 DEFINE；窗口内的 DEFINE（尤其带 RESET，任何非空值）会清掉当前对象并解除排除，使片段内的 E 计法失效。一律不支持。
            throw new UnknownExtrusionStateException("EXCLUDE_OBJECT_DEFINE inside the tool change window (S-TC-001 3.4.9 items 1b, 1c): " + code);
        }
        if (upper.Length >= 2 && upper[0] == 'T' && IsDigits(upper.AsSpan(1)))
        {
            bool noLeadingZero = upper.Length == 2 || upper[1] != '0';
            if (isAnchor && words.Length == 1 && noLeadingZero)
            {
                return;
            }

            throw new UnknownExtrusionStateException("T line that is not the tool change anchor, or with parameters (S-TC-001 3.4.9 item 1b): " + code);
        }

        // 标准命令（字母 + 数字）字母不分大小写；扩展命令只认原文大写（小写或混写判不支持，避免清单比对与对象片段识别的口径不一致）。
        bool standard = first.Length >= 2 && char.IsAsciiLetter(first[0]) && IsDigits(first.AsSpan(1));
        if (standard && (Array.IndexOf(ScanCommands, upper) >= 0 || Array.IndexOf(NonMoving, upper) >= 0))
        {
            return;
        }

        if (first == PauseCommand && words.Length == 1)
        {
            // 闭清单第 (6) 项（D-TC-002）：暂停（逐层暂停条目展开的 machine_pause_gcode，U1 档案为 M600）。U1 固件 M600 = PAUSE〔u1-klipper lava/fluidd.cfg 63–65〕，
            // PAUSE 存 G-code 状态、RESUME 恢复定位与挤出模式并把 E 坐标接回暂停前〔klippy/extras/pause_resume.py 77–140、gcode_move.py 298–320〕：
            // 对扫描 G-code 坐标与模式不变；实物多回抽的量按 −5 mm 计入（见 Step）。原版在同一位置照写〔官方 2.4.1 GCode.cpp emit_custom_gcode_per_print_z〕。
            return;
        }

        if (!standard && (Array.IndexOf(NonMoving, first) >= 0 || Array.IndexOf(NonMovingMacros, first) >= 0 || first == Preextrude))
        {
            return;
        }

        throw new UnknownExtrusionStateException("command outside the tool change window closed list (S-TC-001 3.4.9 item 1b): " + code);
    }

    /// <summary>
    /// 换刀窗口内整行的规范文法（第二层白名单）：命令词全大写；标准命令为"一个大写字母 + 无前导零的数字"，参数为"大写字母 + 规范十进制数"、字母不重复；
    /// 扩展命令名为 <c>[A-Z_][A-Z0-9_]*</c>，参数为 <c>KEY=规范十进制数</c>（<c>NAME=</c> 例外，取 <see cref="FileFrame.IsKept"/>
    /// 字符集），键名大写、不重复。引号、<c>#</c>、<c>*</c> 已在调用前拒绝。
    /// </summary>
    internal static bool CanonicalGrammar(string[] words)
    {
        string first = words[0];
        bool standard = first.Length >= 2 && char.IsAsciiLetterUpper(first[0]) && IsDigits(first.AsSpan(1));
        if (standard)
        {
            if (first.Length > 2 && first[1] == '0')
            {
                return false;
            }

            for (int i = 1; i < words.Length; i++)
            {
                string w = words[i];
                bool flag = first == "M220" && w is "B" or "R";   // 写出器的速度备份 / 恢复（塔段）
                if (!flag && (w.Length < 2 || !char.IsAsciiLetterUpper(w[0]) || !PlainNumber(w.AsSpan(1))) || LetterSeen(words, i))
                {
                    return false;
                }
            }

            return true;
        }

        if (!Identifier(first, upperOnly: true) || (first.Length >= 2 && char.IsAsciiLetter(first[0]) && char.IsAsciiDigit(first[1])))
        {
            return false;
        }

        for (int i = 1; i < words.Length; i++)
        {
            string w = words[i];
            int eq = w.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                return false;
            }

            string key = w[..eq], value = w[(eq + 1)..];
            if (!Identifier(key, upperOnly: true) || KeySeen(words, i, key))
            {
                return false;
            }

            bool ok = key == "NAME" ? ObjectName(value) : PlainNumber(value);
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>第 <paramref name="i"/> 个参数的字母已在前面的参数中出现（前面的参数都已通过检查；线性比较，不建集合）。</summary>
    private static bool LetterSeen(string[] words, int i)
    {
        char c = words[i][0];
        for (int j = 1; j < i; j++)
        {
            if (words[j][0] == c)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>扩展命令第 <paramref name="i"/> 个参数的键已在前面的参数中出现（同上；前面的参数都含 '=' 且已通过检查）。</summary>
    private static bool KeySeen(string[] words, int i, string key)
    {
        for (int j = 1; j < i; j++)
        {
            string w = words[j];
            if (w.AsSpan(0, w.IndexOf('=', StringComparison.Ordinal)).SequenceEqual(key))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// <c>NAME=</c> 的值：与写出器的对象名替换同一字符集（<see cref="FileFrame.IsKept"/>）。只认 <c>[A-Za-z0-9_]+</c> 会把对象名含 <c>-</c> 或 <c>.</c> 的多色作业在换刀窗口误判为"不能证明"。
    /// <c>-</c>、<c>.</c> 与保留的非 ASCII 字符不截断、不开启引号、不是空白，不影响固件的参数切分。
    /// </summary>
    private static bool ObjectName(string s)
    {
        if (s.Length == 0)
        {
            return false;
        }

        foreach (Rune r in s.EnumerateRunes())
        {
            if (!FileFrame.IsKept(r))
            {
                return false;
            }
        }

        return true;
    }

    private static bool Identifier(string s, bool upperOnly)
    {
        if (s.Length == 0)
        {
            return false;
        }

        foreach (char c in s)
        {
            bool letter = upperOnly ? char.IsAsciiLetterUpper(c) : char.IsAsciiLetter(c);
            if (!(letter || char.IsAsciiDigit(c) || c == '_'))
            {
                return false;
            }
        }

        return !char.IsAsciiDigit(s[0]) || !upperOnly;
    }

    private static bool IsDigits(ReadOnlySpan<char> s)
    {
        foreach (char c in s)
        {
            if (!char.IsAsciiDigit(c))
            {
                return false;
            }
        }

        return !s.IsEmpty;
    }

    /// <summary>
    /// 料架起挤的计入量（nm）：不是起挤行时为 null；不计时为 0；带 FORCE 时为 min(LENGTH, 10) − 0.5。
    /// 带 RETRACT_LENGTH、FORCE 写法不合、带 FORCE 而 LENGTH 缺省 / 不规范 / 越界、不带 FORCE 而 LENGTH 显式小于 0.5 或不规范：不支持。
    /// </summary>
    private static long? Preextrusion(string line, int? filament)
    {
        int semi = line.IndexOf(';', StringComparison.Ordinal);
        string code = (semi >= 0 ? line[..semi] : line).Trim(' ', '\t', '\r');
        string[] words = code.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0 || !string.Equals(words[0], Preextrude, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (words[0] != Preextrude || code.Contains('#', StringComparison.Ordinal) || code.Contains('*', StringComparison.Ordinal))
        {
            throw new UnknownExtrusionStateException("pre-extrusion written in a form whose parameters are not verified (Codex f98dc797 #1, #4): " + code);
        }

        bool force = false;
        long? length = null;
        long? index = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 1; i < words.Length; i++)
        {
            int eq = words[i].IndexOf('=', StringComparison.Ordinal);
            string key = (eq >= 0 ? words[i][..eq] : words[i]).ToUpperInvariant();
            string value = eq >= 0 ? words[i][(eq + 1)..] : string.Empty;
            if (!seen.Add(key))
            {
                throw new UnknownExtrusionStateException("repeated pre-extrusion parameter (Codex f98dc797 #1): " + code);
            }

            switch (key)
            {
                case "INDEX":
                    if (value.Length == 0 || !IsDigits(value) || value.Length > 1 && value[0] == '0')
                    {
                        throw new UnknownExtrusionStateException("INDEX is not a plain unsigned integer (Codex f98dc797 #2): " + code);
                    }

                    index = long.Parse(value, CultureInfo.InvariantCulture);
                    break;
                case "RETRACT_LENGTH":
                    throw new UnknownExtrusionStateException("pre-extrusion with RETRACT_LENGTH (S-TC-001 3.4.9 item 1a): " + code);
                case "FORCE":
                    if (value.Length == 0 || !IsDigits(value))
                    {
                        throw new UnknownExtrusionStateException("FORCE is not an unsigned integer (S-TC-001 3.4.9 item 1a): " + code);
                    }

                    force = value.TrimStart('0').Length > 0;
                    break;
                case "LENGTH":
                    if (value.Length == 0 || value[0] is '+' or '-' || !PlainNumber(value))
                    {
                        throw new UnknownExtrusionStateException("LENGTH is not a canonical decimal (S-TC-001 3.4.9 item 1a): " + code);
                    }

                    decimal nm = decimal.Parse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture) * 1_000_000m;
                    if (nm % 1 != 0)
                    {
                        throw new UnknownExtrusionStateException("LENGTH finer than 1 nm (S-TC-001 3.4.9 item 1a): " + code);
                    }

                    length = (long)nm;
                    break;
            }
        }

        if (filament is int f && index != f)
        {
            throw new UnknownExtrusionStateException(FormattableString.Invariant(
                $"pre-extrusion INDEX {(index is long ix ? ix.ToString(CultureInfo.InvariantCulture) : "missing")} differs from the current filament {f} (Codex f98dc797 #2): ") + code);
        }

        if (length is long l && l < 500_000)
        {
            throw new UnknownExtrusionStateException("pre-extrusion LENGTH below 0.5 mm (S-TC-001 3.4.9 item 1a): " + code);
        }

        if (!force)
        {
            return 0;
        }

        if (length is not long len || len > PreextrudeMaxNm)
        {
            throw new UnknownExtrusionStateException("forced pre-extrusion without a valid LENGTH (0.5–200 mm; S-TC-001 3.4.9 item 1a): " + code);
        }

        return Math.Min(len, 10_000_000) - 500_000;
    }

    /// <summary>扩展命令（宏）：已知的挤出 / 回抽宏判不支持；其余视为可能移动，定位模式置为未知（E 模式不受影响）。</summary>
    private void Extended(string[] words, string line)
    {
        string name = words[0].ToUpperInvariant();
        if (UnknownAssignment(name))
        {
            // 首词为"字母或下划线串 + ="（用户模板把宏参数写成单独一行，如 `ADAPTIVE=1 ADAPTIVE_MARGIN=0`）：固件取命令字为 `ADAPTIVE=1`，
            // 不对应任何命令，只回"Unknown command"提示，不动、不挤〔u1-klipper klippy/gcode.py 200–222 拆词、329–359 cmd_default〕。原版照写，本扫描按空行处理。
            return;
        }

        if (!ExtendedName(name))
        {
            // 首词既不是标准命令也不是扩展命令文法（如 `!G1 E-40`）：固件可能忽略前缀照常执行，一律不猜。
            throw new UnknownExtrusionStateException("first word is neither a standard nor an extended command (Codex #1): " + line.Trim());
        }

        // 带 E 类参数的扩展命令（如 SET_GCODE_OFFSET E_ADJUST=-40 MOVE=1）：可能改 E 偏移或带 E 运动，不猜。
        for (int i = 1; i < words.Length; i++)
        {
            string u = words[i].ToUpperInvariant();
            int eq = u.IndexOf('=', StringComparison.Ordinal);
            string key = eq >= 0 ? u[..eq] : u;
            if (key == "E" || key.StartsWith("E_", StringComparison.Ordinal))
            {
                throw new UnknownExtrusionStateException("extended command with an extruder parameter (Codex review): " + line.Trim());
            }
        }

        if (name == "RESTORE_GCODE_STATE")
        {
            // 恢复保存的模式与坐标（含挤出模式），不跟踪。
            throw new UnknownExtrusionStateException("RESTORE_GCODE_STATE restores modes and positions that are not tracked (Codex #3): " + line.Trim());
        }

        if (Array.IndexOf(ExtrudingMacros, name) >= 0 || name.StartsWith("INNER_", StringComparison.Ordinal))
        {
            throw new UnknownExtrusionStateException("macro that extrudes or retracts (R-0083 C-3): " + line.Trim());
        }

        if (name == Preextrude)
        {
            return; // 已由 Preextrusion 处理
        }

        // 第一个词以"字母 + 数字"开头后接其他字符（G1E-40、T1E5 等），或单个字母后跟数字词（T 1）：可能被固件当作标准命令执行。
        if (words[0].Length >= 2 && char.IsAsciiLetter(words[0][0]) && char.IsAsciiDigit(words[0][1]))
        {
            throw new UnknownExtrusionStateException("command word joined with its parameters (R-0083 C-1): " + line.Trim());
        }

        if (words[0].Length == 1 && char.IsAsciiLetter(words[0][0]) && words.Length > 1 && words[1].Length > 0 && (char.IsAsciiDigit(words[1][0]) || words[1][0] is '+' or '-'))
        {
            throw new UnknownExtrusionStateException("command letter separated from its number (R-0083 C-1): " + line.Trim());
        }

        _xyzKnown = false;
    }

    /// <summary>
    /// 首词（已大写）是"一串 ASCII 字母或下划线，紧接 ="：固件按 <c>([A-Z_]+|[A-Z*/])</c> 拆词，命令字 = 第一串字母 + 其后到下一个字母前的文本，必含 "="，
    /// 不会是任何已登记的命令〔u1-klipper klippy/gcode.py 200–222〕。字母后先跟数字（<c>G1=5</c>、<c>A1B=2</c>）或首字符不是字母 / 下划线的不算：
    /// 前者命令字可能是 <c>G1</c> 之类真命令。
    /// </summary>
    internal static bool UnknownAssignment(string name)
    {
        int i = 0;
        while (i < name.Length && (char.IsAsciiLetterUpper(name[i]) || name[i] == '_'))
        {
            i++;
        }

        return i > 0 && i < name.Length && name[i] == '=';
    }

    /// <summary>扩展命令名的文法：字母或下划线开头，只含 ASCII 字母、数字与下划线，且不是"字母 + 数字"开头（那是标准命令或相连写法）。</summary>
    private static bool ExtendedName(string name)
    {
        if (name.Length == 0 || !(char.IsAsciiLetterUpper(name[0]) || name[0] == '_'))
        {
            return false;
        }

        if (name.Length >= 2 && char.IsAsciiLetter(name[0]) && char.IsAsciiDigit(name[1]))
        {
            return false;
        }

        foreach (char c in name)
        {
            if (!(char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c) || c == '_'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>规范行：其余每个词为"字母 + 纯十进制数"，字母（不分大小写）不重复。</summary>
    private static bool Canonical(string[] words)
    {
        for (int i = 1; i < words.Length; i++)
        {
            string w = words[i];
            if (w.Length < 2 || !char.IsAsciiLetter(w[0]) || !PlainNumber(w.AsSpan(1)))
            {
                return false;
            }

            // 字母（不分大小写）不重复：前面的词都已通过检查，逐个比较。
            char c = char.ToUpperInvariant(w[0]);
            for (int j = 1; j < i; j++)
            {
                if (char.ToUpperInvariant(words[j][0]) == c)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// 非规范行是否可能被固件当作运动、换头或模式命令执行（这些命令的非规范写法一律不猜）。其余命令只在固件会解析出 <c>E</c> 参数时不猜：
    /// 不能按"整行含字母 E"判，否则原版 U1 起始模板的 <c>G28 Z Z_OFFSET -0.07</c>（高温板、Graphic Effect Plate）会因参数名含 E 被误判，多色作业整单判不支持。
    /// </summary>
    private static bool MaybeMotion(char letter, int number, string code) =>
        letter is 'N' or 'T'
        || (letter == 'G' && number is (>= 0 and <= 3) or 90 or 91 or 92)
        || (letter == 'M' && number is 82 or 83 or 221)
        || HasFirmwareEParameter(code);

    /// <summary>
    /// 固件把本行切分后是否有参数名恰为 <c>E</c>：照 Klipper 的切分——整行转大写，参数名为 <c>[A-Z_]+</c> 的最长连续段（或单个 <c>*</c>、<c>/</c>），其后到下一个参数名之前为值。
    /// 所以 <c>Z_OFFSET</c> 是一个参数名、不含 <c>E</c> 参数；<c>E-5</c>、<c>e 5</c>、<c>X1E2</c> 中的 E 照旧算 E 参数。
    /// </summary>
    internal static bool HasFirmwareEParameter(string code)
    {
        string upper = code.ToUpperInvariant();
        int i = 0;
        while (i < upper.Length)
        {
            if (!(char.IsAsciiLetterUpper(upper[i]) || upper[i] == '_'))
            {
                i++;
                continue;
            }

            int start = i;
            while (i < upper.Length && (char.IsAsciiLetterUpper(upper[i]) || upper[i] == '_'))
            {
                i++;
            }

            if (i - start == 1 && upper[start] == 'E')
            {
                return true;
            }
        }

        return false;
    }

    private static bool PlainNumber(ReadOnlySpan<char> t)
    {
        int i = t.Length > 0 && t[0] is '+' or '-' ? 1 : 0;
        bool digit = false, dot = false;
        for (; i < t.Length; i++)
        {
            if (char.IsAsciiDigit(t[i]))
            {
                digit = true;
            }
            else if (t[i] == '.' && !dot)
            {
                dot = true;
            }
            else
            {
                return false;
            }
        }

        return digit;
    }

    private static bool TryStandard(string word, out char letter, out int number)
    {
        letter = char.ToUpperInvariant(word[0]);
        number = -1;
        if (word.Length < 2 || !char.IsAsciiLetter(word[0]))
        {
            return false;
        }

        for (int i = 1; i < word.Length; i++)
        {
            if (!char.IsAsciiDigit(word[i]))
            {
                return false;
            }
        }

        string digits = word[1..].TrimStart('0');
        number = digits.Length == 0 ? 0 : digits.Length > 6 ? int.MaxValue : int.Parse(digits, CultureInfo.InvariantCulture);
        return true;
    }

    private static long? Word(string[] words, char key)
    {
        for (int i = 1; i < words.Length; i++)
        {
            if (char.ToUpperInvariant(words[i][0]) == key)
            {
                decimal mm = decimal.Parse(words[i].AsSpan(1), NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
                decimal nm = mm * 1_000_000m;
                if (nm % 1 != 0)
                {
                    throw new UnknownExtrusionStateException("value finer than 1 nm (R-0083 C-4): " + words[i]);
                }

                return (long)nm;
            }
        }

        return null;
    }
}

/// <summary>E 坐标无法确定（<see cref="EAdvanceScan"/>）；P8 兜底据此判不支持。</summary>
internal sealed class UnknownExtrusionStateException(string message) : Exception(message);
