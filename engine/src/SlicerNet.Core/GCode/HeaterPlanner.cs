using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using SlicerNet.Core.Estimate;

namespace SlicerNet.Core.GCode;

/// <summary>换头热管理（<c>u1tco_heater_planner</c>）。照原版逐行翻译〔U1-TCO Core HeaterPlanner.cpp、HeaterPlanner.hpp〕：
/// 按 S7 时间线逐次换刀定预热提前量或保温，开打调平前后预热其余头，换入等温挪到 <c>T</c> 之后。</summary>
internal static class HeaterPlanner
{
    internal const string SwitchKey = "u1tco_heater_planner";

    /// <summary>一条 <c>T{n}</c> 行：工具号、规划器时刻与报告时刻（秒）〔TimeModel.hpp ToolLine〕。</summary>
    internal readonly record struct ToolLine(int Tool, double TimeS, double ModelTimeS);

    /// <summary>一次 <c>M104</c> / <c>M109</c>：报告时刻、头、目标〔TimeModel.hpp HeaterEvent〕。</summary>
    internal readonly record struct HeaterEvent(double ModelTimeS, int Head, double Target);

    /// <summary>每条 <c>T{n}</c> 行一个决定（文件次序）〔HeaterPlanner.hpp PreheatDecision〕。</summary>
    internal readonly record struct Decision(bool Change, bool Hold, double LeadS, bool Early);

    /// <summary>规划参数〔HeaterPlanner.hpp HeaterPlannerConfig〕：按耗材的打印温度、停放温度、保温阈值，与 S7 表的升温参数。</summary>
    internal sealed record Config(
        IReadOnlyList<double> PrintTemp,
        IReadOnlyList<double> IdleTemp,
        IReadOnlyList<double> HoldThresholdS,
        TcoTimeTable Model,
        double Ambient = 25,
        double SafetyFactor = 1.3,
        double SafetyMarginS = 5,
        double CooldownMarginS = 5);

    private static double At(IReadOnlyList<double> v, int i, double fallback) => i >= 0 && i < v.Count ? v[i] : fallback;

    /// <summary>逐次换刀的保温 / 提前量〔HeaterPlanner.cpp plan_preheat〕：闲置不长于 max(回温 × 1.3 + 5 s, 保温阈值) 时保温（窗口覆盖整段闲置），
    /// 否则提前回温 × 1.3 + 5 s 预热；同时预热不超过 <c>max_concurrent_heating</c>，超出的往前挪 0.5 s 一步，挪到换出之前则改保温。</summary>
    internal static Decision[] PlanPreheat(IReadOnlyList<ToolLine> toolLines, Config cfg, IReadOnlyList<HeaterEvent> heaters)
    {
        ArgumentNullException.ThrowIfNull(toolLines);
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentNullException.ThrowIfNull(heaters);
        var output = new Decision[toolLines.Count];
        var released = new double[16];
        Array.Fill(released, -1.0);   // 各头被换出的时刻；−1：未用过
        var heatTime = new double[toolLines.Count];
        var needs = new double[toolLines.Count];
        int current = 0;   // Klipper 以第一个挤出头开机
        TcoTimeTable m = cfg.Model;
        for (int k = 0; k < toolLines.Count; k++)
        {
            int n = toolLines[k].Tool;
            double t = toolLines[k].TimeS;
            if (n == current || n < 0 || n >= released.Length)
            {
                continue;
            }

            int head = Math.Min(n, 3);
            double first = cfg.Ambient;   // 首次使用：室温，或此前给它设过的目标
            foreach (HeaterEvent h in heaters)
            {
                if (h.Head == n && h.ModelTimeS <= toolLines[k].ModelTimeS)
                {
                    first = h.Target > 0 ? Math.Min(h.Target, At(cfg.PrintTemp, n, h.Target)) : cfg.Ambient;
                }
            }

            double from = released[n] < 0 ? first : At(cfg.IdleTemp, n, 0) > 0 ? At(cfg.IdleTemp, n, 0) : At(cfg.PrintTemp, n, 0);
            double rate = Math.Max(0.1, m.HeatRate[head]);
            // 表有 PID 尾段时与 S7 等温同一回温时间（heat_up_time）；v0 按线性速率升满。
            heatTime[k] = m.TailBand > 0 ? HeatUpTime(m, head, from, At(cfg.PrintTemp, n, 0))
                : (Math.Max(0, At(cfg.PrintTemp, n, 0) - from) / rate) + m.HeatLag[head];
            double need = (heatTime[k] * cfg.SafetyFactor) + cfg.SafetyMarginS;
            needs[k] = need;
            bool hold = released[n] >= 0 && t - released[n] <= Math.Max(need, At(cfg.HoldThresholdS, n, 0));
            output[k] = new Decision(true, hold, hold ? t - released[n] + cfg.CooldownMarginS : need, false);
            released[current] = t;
            current = n;
        }

        // 同时预热至多 max_concurrent_heating 个：后来者往前挪，或改保温。
        var heating = new List<(double Start, double End)>();
        Array.Fill(released, -1.0);
        current = 0;
        for (int k = 0; k < toolLines.Count; k++)
        {
            int n = toolLines[k].Tool;
            double t = toolLines[k].TimeS;
            Decision d = output[k];
            if (!d.Change)
            {
                continue;
            }

            if (!d.Hold)
            {
                double earliest = released[n] < 0 ? 0 : released[n] + cfg.CooldownMarginS;
                double start = t - d.LeadS;
                while (Overlaps(heating, start, start + heatTime[k]) >= m.MaxConcurrentHeating && start > earliest)
                {
                    start -= 0.5;
                }

                if (start < earliest && released[n] >= 0 && t - released[n] <= needs[k] + HoldMarginS)
                {
                    output[k] = d with { Hold = true, LeadS = t - released[n] + cfg.CooldownMarginS };
                }
                else if (start < earliest && released[n] >= 0)
                {
                    // 保留的温度防护：原版此时一律改保温、不看闲置长度；闲置超过 P + 10 s 时照常降温、
                    // 不写预热（提前量 0），换入后的 M109 等温，不产生超限保温段。
                    output[k] = d with { LeadS = 0 };
                }
                else
                {
                    start = Math.Max(start, 0);
                    output[k] = d with { LeadS = t - start };
                    heating.Add((start, start + heatTime[k]));
                }
            }

            released[current] = t;
            current = n;
        }

        // 写出侧断言：每段保温 ≤ max(P(e) + 10 s, 该材料保温阈值)；不满足为内部错误（退出码 70），不输出。
        // 闲置不长于标定表材料的保温阈值时原版保温（可长于 P），上限因此取两者之大〔Core HeaterPlanner.cpp〕。
        Array.Fill(released, -1.0);
        current = 0;
        for (int k = 0; k < toolLines.Count; k++)
        {
            int n = toolLines[k].Tool;
            if (output[k].Change)
            {
                if (output[k].Hold && toolLines[k].TimeS - released[n] > Math.Max(needs[k] + HoldMarginS, At(cfg.HoldThresholdS, n, 0)))
                {
                    throw new InvalidOperationException("S1 hold longer than the preheat lead + 10 s and the material hold threshold (S-TCO-002 3.6.3)");
                }

                released[current] = toolLines[k].TimeS;
                current = n;
            }
        }

        return output;
    }

    /// <summary>保温时长上限的余量（s）：P(e) + 10 s。</summary>
    private const double HoldMarginS = 10;

    /// <summary>窗口伸进首层之前（开打序列）的标记〔HeaterPlanner.cpp for_file〕：原版回溯遇开打序列的 <c>G28</c> 即停、不插预热，此时保留缺省提前量。</summary>
    internal static Decision[] MarkEarly(Decision[] decisions, IReadOnlyList<ToolLine> toolLines, double? firstLayerModelTimeS)
    {
        ArgumentNullException.ThrowIfNull(decisions);
        ArgumentNullException.ThrowIfNull(toolLines);
        for (int k = 0; k < decisions.Length; k++)
        {
            Decision d = decisions[k];
            decisions[k] = d with { Early = d.Change && firstLayerModelTimeS is double fl && toolLines[k].ModelTimeS - d.LeadS < fl };
        }

        return decisions;
    }

    /// <summary>对整份文本（未插预热、未删降温的第一遍写出）求决定〔HeaterPlanner.cpp for_file：S7 <c>estimate_time_file</c> 后 plan_preheat 再标 early〕。
    /// 时刻取 S7 计时（<see cref="TimeBasis.TcoTable"/>）的逐行累计：<c>T</c> 行与 <c>M104</c> / <c>M109</c> 行取其前一行之后的时刻（原版在该行排空后记时）。
    /// 原版报告时刻另按偏差缩放；本实现规划时刻与报告时刻同取累计时刻。头：<c>T</c> 参数，否则当前工具（初始为 0，原版 <c>m_tool{0}</c>）。</summary>
    internal static Decision[] ForText(IReadOnlyList<string> text, TimeResult time, Config cfg)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(time);
        var tools = new List<ToolLine>();
        var heaters = new List<HeaterEvent>();
        int current = 0;
        for (int k = 0; k < text.Count; k++)
        {
            double at = k > 0 ? time.ElapsedAfter[k - 1] : 0;
            List<string> w = Words(text[k]);
            if (w.Count == 0)
            {
                continue;
            }

            if (ToolOf(w[0]) is int tool)
            {
                tools.Add(new ToolLine(tool, at, at));
                current = tool;
            }
            else if (w[0] is "M104" or "M109")
            {
                int head = current;
                double? target = null;
                for (int j = 1; j < w.Count; j++)
                {
                    if (w[j].Length > 0 && w[j][0] == 'T')
                    {
                        head = (int)Atof(w[j].AsSpan(1));
                    }
                    else if (w[j].Length > 0 && w[j][0] == 'S')
                    {
                        target = Atof(w[j].AsSpan(1));
                    }
                }

                if (target is double s)
                {
                    heaters.Add(new HeaterEvent(at, head, s));
                }
            }
        }

        double? firstLayer = time.Layers.Count > 0 ? time.Layers[0].Start : null;
        return MarkEarly(PlanPreheat(tools, cfg, heaters), tools, firstLayer);
    }

    /// <summary>命令词是否 <c>T</c> 接 1–4 位数字〔TimeModel.cpp tool_of〕。</summary>
    private static int? ToolOf(string cmd)
    {
        if (cmd.Length < 2 || cmd.Length > 5 || cmd[0] != 'T')
        {
            return null;
        }

        for (int i = 1; i < cmd.Length; i++)
        {
            if (!char.IsAsciiDigit(cmd[i]))
            {
                return null;
            }
        }

        return int.Parse(cmd.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture);
    }

    /// <summary>C <c>atof</c> 的前缀解析：取最长的合法十进制前缀，没有时为 0。</summary>
    private static double Atof(ReadOnlySpan<char> s)
    {
        int e = 0;
        if (e < s.Length && s[e] is '+' or '-')
        {
            e++;
        }

        while (e < s.Length && (char.IsAsciiDigit(s[e]) || s[e] == '.'))
        {
            e++;
        }

        for (; e > 0; e--)
        {
            if (double.TryParse(s[..e], NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
            {
                return v;
            }
        }

        return 0;
    }

    /// <summary>一条 <c>T{n}</c> 行实际用的窗口（秒）〔HeaterPlanner.cpp lead_for〕：不换头的行取缺省；伸进开打序列的取 min(提前量, 缺省)。</summary>
    internal static double LeadFor(Decision d, double defaultLeadS) => !d.Change ? defaultLeadS : d.Early ? Math.Min(d.LeadS, defaultLeadS) : d.LeadS;

    /// <summary>尾段档的回温时间〔TimeModel.cpp heat_up_time〕：满功率升到离目标 <c>tail_band</c>，之后指数逼近到 min(settle_delta, settle_slope × τ)。</summary>
    internal static double HeatUpTime(TcoTimeTable cfg, int head, double from, double to)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        int i = Math.Clamp(head, 0, 3);
        double rate = Math.Max(0.1, cfg.HeatRate[i]);
        if (to <= from)
        {
            return 0;
        }

        if (cfg.TailBand <= 0)
        {
            return (Math.Max(0, to - cfg.SettleDelta - from) / rate) + cfg.HeatLag[i];
        }

        double done = Math.Min(cfg.SettleDelta, cfg.SettleSlope * cfg.TailTau);
        double gap0 = Math.Min(cfg.TailBand, to - from);
        double tail = gap0 > done ? cfg.TailTau * Math.Log(gap0 / done) : 0;
        return cfg.HeatLag[i] + (Math.Max(0, to - cfg.TailBand - from) / rate) + tail;
    }

    private static int Overlaps(List<(double Start, double End)> list, double start, double end)
    {
        int n = 0;
        foreach ((double s, double e) in list)
        {
            n += s < end && start < e ? 1 : 0;
        }

        return n;
    }

    /// <summary><c>T{n}</c> 行〔HeaterPlanner.cpp is_tool_line〕：去前导空白后以 <c>T</c> 开头，接 1–4 位数字，其后为行尾、空白或 <c>;</c>。</summary>
    internal static bool IsToolLine(string line, out int tool)
    {
        tool = -1;
        int b = 0;
        while (b < line.Length && line[b] is ' ' or '\t')
        {
            b++;
        }

        if (b == line.Length || line[b] != 'T')
        {
            return false;
        }

        int e = b + 1;
        while (e < line.Length && char.IsAsciiDigit(line[e]))
        {
            e++;
        }

        if (e == b + 1 || e - b - 1 > 4 || (e < line.Length && !IsSpace(line[e]) && line[e] != ';'))
        {
            return false;   // 没有数字、多于 4 位，或是别的命令
        }

        tool = int.Parse(line.AsSpan(b + 1, e - b - 1), NumberStyles.None, CultureInfo.InvariantCulture);
        return true;
    }

    /// <summary>停放温度（按耗材）〔HeaterPlanner.cpp parked_temperatures〕：<c>idle_temperature</c> &gt; 0 取之，否则 <c>standby_temperature_delta</c> ≠ 0 时
    /// 取 max(0, 打印温度 + delta)，都不适用为 0（不降温）。标定表 <c>materials</c> 块的 <c>parked_temperature_c</c> 生效时由调用方覆盖（<see
    /// cref="Machine.CalibrationMaterials"/>）。</summary>
    internal static double[] ParkedTemperatures(IReadOnlyList<int> idle, IReadOnlyList<int> nozzle, double standbyDelta)
    {
        ArgumentNullException.ThrowIfNull(idle);
        ArgumentNullException.ThrowIfNull(nozzle);
        var o = new double[nozzle.Count];
        for (int i = 0; i < o.Length; i++)
        {
            int id = i < idle.Count ? idle[i] : idle.Count > 0 ? idle[0] : 0;   // get_at：越界取首值
            o[i] = id > 0 ? id : standbyDelta != 0 ? Math.Max(0, nozzle[i] + standbyDelta) : 0;
        }

        return o;
    }

    /// <summary>开打调平前后预热其余头〔HeaterPlanner.cpp preheat_before_mesh〕：开打文本恰有一行 <c>BED_MESH_CALIBRATE</c> 时，对 <paramref name="heads"/> 中
    /// 除初始工具外的头，首层用到的在调平行之后写 <c>M104 T{n} S{首层温度}</c>，其余有停放温度的在调平行之前写 <c>M104 T{n} S{停放温度}</c>（温度四舍五入取整）。</summary>
    /// <param name="mesh">改写时为调平行原下标，否则 −1；<paramref name="before"/>、<paramref name="after"/> 为其前、后插入的行数。</param>
    internal static string PreheatBeforeMesh(string startGcode, IReadOnlyList<int> heads, IReadOnlyList<int> firstLayer, int initial,
        IReadOnlyList<double> parkedTemp, IReadOnlyList<double> firstLayerTemp, out int mesh, out int before, out int after)
    {
        ArgumentNullException.ThrowIfNull(startGcode);
        ArgumentNullException.ThrowIfNull(heads);
        (mesh, before, after) = (-1, 0, 0);
        List<string> lines = SplitLines(startGcode);
        int at = -1, count = 0;
        for (int i = 0; i < lines.Count; i++)
        {
            if (FirstWordUpper(lines[i]) == "BED_MESH_CALIBRATE")
            {
                at = i;
                count++;
            }
        }

        if (count != 1)
        {
            return startGcode;
        }

        var pre = new StringBuilder();
        var post = new StringBuilder();
        foreach (int n in heads)
        {
            if (n == initial)
            {
                continue;
            }

            bool soon = Contains(firstLayer, n);
            double temp = At(soon ? firstLayerTemp : parkedTemp, n, 0);
            if (temp <= 0)
            {
                continue;
            }

            string line = "M104 T" + n.ToString(CultureInfo.InvariantCulture) + " S" + ((long)Math.Floor(temp + 0.5)).ToString(CultureInfo.InvariantCulture);
            if (soon)
            {
                post.Append(line).Append(" ; U1-TCO S1: heat for the first layer after the bed mesh\n");
                after++;
            }
            else
            {
                pre.Append(line).Append(" ; U1-TCO S1: warm the parked head during the bed mesh\n");
                before++;
            }
        }

        if (before == 0 && after == 0)
        {
            return startGcode;
        }

        mesh = at;
        var o = new StringBuilder(startGcode.Length + pre.Length + post.Length);
        for (int i = 0; i < lines.Count; i++)
        {
            if (i == at)
            {
                o.Append(pre);
            }

            o.Append(lines[i]).Append('\n');
            if (i == at)
            {
                o.Append(post);
            }
        }

        if (startGcode.Length > 0 && startGcode[^1] != '\n')
        {
            o.Length--;
        }

        return o.ToString();
    }

    /// <summary>换入等温挪到 <c>T</c> 之后〔HeaterPlanner.cpp wait_after_toolchange〕：换刀文本中第一条 <c>T{filament}</c> 行之前、最近一行首词为 <c>M109</c>
    /// 且某个词恰为 <c>T{filament}</c> 的行，移到该 <c>T</c> 行之后，行尾加 <c> ; U1-TCO S1: wait after the tool change</c>。找不到时原样返回。</summary>
    /// <param name="wait">挪动时为 <c>M109</c> 行原下标，否则 −1；<paramref name="toolLine"/> 为 <c>T</c> 行原下标（挪动后它前移一行，<c>M109</c> 紧随其后）。</param>
    internal static string WaitAfterToolchange(string toolchangeGcode, int filament, out int wait, out int toolLine)
    {
        ArgumentNullException.ThrowIfNull(toolchangeGcode);
        (wait, toolLine) = (-1, -1);
        List<string> lines = SplitLines(toolchangeGcode);
        string token = "T" + filament.ToString(CultureInfo.InvariantCulture);
        int tLine = lines.Count;
        for (int i = 0; i < lines.Count; i++)
        {
            if (IsToolLine(lines[i], out int tool) && tool == filament)
            {
                tLine = i;
                break;
            }
        }

        if (tLine == lines.Count)
        {
            return toolchangeGcode;
        }

        int found = lines.Count;
        for (int i = tLine; i-- > 0;)
        {
            List<string> w = Words(lines[i]);
            bool forFilament = false;
            for (int j = 1; j < w.Count; j++)
            {
                forFilament |= w[j] == token;
            }

            if (w.Count > 0 && w[0] == "M109" && forFilament)
            {
                found = i;
                break;
            }
        }

        if (found == lines.Count)
        {
            return toolchangeGcode;
        }

        (wait, toolLine) = (found, tLine);
        string m109 = lines[found];
        lines.RemoveAt(found);
        tLine--;
        lines.Insert(tLine + 1, m109 + " ; U1-TCO S1: wait after the tool change");
        var o = new StringBuilder(toolchangeGcode.Length + 48);
        foreach (string l in lines)
        {
            o.Append(l).Append('\n');
        }

        if (toolchangeGcode.Length > 0 && toolchangeGcode[^1] != '\n')
        {
            o.Length--;
        }

        return o.ToString();
    }

    private static bool Contains(IReadOnlyList<int> list, int v)
    {
        foreach (int x in list)
        {
            if (x == v)
            {
                return true;
            }
        }

        return false;
    }

    private static List<string> SplitLines(string s)
    {
        // std::getline：最后一个 '\n' 之后的空串不成行（不去 '\r'，原版此处不去）。
        var o = new List<string>();
        int start = 0;
        while (start < s.Length)
        {
            int nl = s.IndexOf('\n', start);
            int end = nl < 0 ? s.Length : nl;
            o.Add(s[start..end]);
            start = end + 1;
        }

        return o;
    }

    private static List<string> Words(string line)
    {
        int c = line.IndexOf(';', StringComparison.Ordinal);
        string body = c < 0 ? line : line[..c];
        var o = new List<string>();
        int i = 0;
        while (i < body.Length)
        {
            while (i < body.Length && IsSpace(body[i]))
            {
                i++;
            }

            int start = i;
            while (i < body.Length && !IsSpace(body[i]))
            {
                i++;
            }

            if (i > start)
            {
                o.Add(body[start..i]);
            }
        }

        return o;
    }

    private static string FirstWordUpper(string line)
    {
        List<string> w = Words(line);
        if (w.Count == 0)
        {
            return string.Empty;
        }

        var b = new StringBuilder(w[0].Length);
        foreach (char ch in w[0])
        {
            b.Append(ch is >= 'a' and <= 'z' ? (char)(ch - 32) : ch);
        }

        return b.ToString();
    }

    private static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\v' or '\f' or '\r';
}
