using System;
using System.Collections.Generic;
using SlicerNet.Core.Model;
using SlicerNet.Core.ToolChange;

namespace SlicerNet.Core.GCode;

/// <summary>S1 开打调平前后预热的输入：用到的头（升序）、首层用到的头、各头停放温度与首层温度（按耗材）。</summary>
internal sealed record HeaterStart(IReadOnlyList<int> Heads, IReadOnlyList<int> FirstLayer, IReadOnlyList<double> Parked, IReadOnlyList<double> FirstLayerTemp);

/// <summary>
/// S1 换头热管理在写出器中的三处挂点（<c>u1tco_heater_planner</c>）：开打模板调平前后预热其余头；换刀模板的换入等温挪到 <c>T</c> 之后；
/// 预热回扫的窗口按逐次换刀的决定（第一遍不插预热、不删降温，供 S7 计时）。
/// </summary>
internal sealed partial class GcodeWriter
{
    /// <summary>S1 打开时非 null：开打与换刀模板按原版改写。</summary>
    internal HeaterStart? HeaterPlannerStart { get; init; }

    /// <summary>S1 第一遍：不解析预热需求（不插预热、降温照写），所得文本交 S7 计时求决定。</summary>
    internal bool HeaterFirstPass { get; init; }

    /// <summary>S1 第二遍：每条 <c>T{n}</c> 行（文件次序）一个决定；null 时预热窗口照 <c>preheat_time</c>。</summary>
    internal HeaterPlanner.Decision[]? HeaterDecisions { get; set; }

    /// <summary>
    /// S1 打开时预热回扫越过别的 <c>T</c> 行所计的换刀时间（µs，<c>machine_tool_change_time</c>）〔Lix GCodeProcessor.cpp process_T〕：S1 的保温窗口覆盖整段闲置、必然越过换出的
    /// <c>T</c> 行，不计则停到同号 <c>T</c> 而不写预热。
    /// 只在 S1 打开时给出；有 <see cref="BacktraceTimer"/> 的估时时不再另加（已含换刀时间），只在计时失败的退路中使用。
    /// </summary>
    internal long HeaterToolChangeUs { get; init; }

    private bool _waitMoved;      // 本次模板求值把换入等温挪到了 T 之后（拆段与无塔前置条件按挪动前的次序看）
    private int _toolScanEnd;     // ToolOrdinal 已扫到的行（不含）
    private int _toolScanCount;   // 其前的 T 行数

    /// <summary>预热需求实际用的提前量（µs）〔HeaterPlanner.cpp lead_for〕：锚点 <c>T</c> 行在文件中的序号取对应决定。</summary>
    private long LeadOf(TemperatureRequirement r, int anchor)
    {
        if (HeaterDecisions is not { } d)
        {
            return r.LeadUs;
        }

        int k = ToolOrdinal(anchor);
        return k < d.Length ? (long)Math.Floor((HeaterPlanner.LeadFor(d[k], r.LeadUs / 1e6) * 1e6) + 0.5) : r.LeadUs;
    }

    /// <summary>尚未写出锚点的预热需求的提前量上界（µs，流水定稿前缀用）。</summary>
    private long MaxLead(TemperatureRequirement r)
    {
        long m = r.LeadUs;
        foreach (HeaterPlanner.Decision x in HeaterDecisions ?? [])
        {
            if (x.Change && !x.Early)
            {
                m = Math.Max(m, (long)Math.Floor((x.LeadS * 1e6) + 0.5));
            }
        }

        return m;
    }

    /// <summary>第 <paramref name="line"/> 行之前的 <c>T{n}</c> 行数（与 S7 计时文本中的次序相同：预热行只挂在行后，不是 T 行）。</summary>
    private int ToolOrdinal(int line)
    {
        if (line < _toolScanEnd)
        {
            (_toolScanEnd, _toolScanCount) = (0, 0);
        }

        GcStream.LineList lines = Stream.Lines;
        for (; _toolScanEnd < line; _toolScanEnd++)
        {
            GcStreamLine l = lines[_toolScanEnd];
            if (!l.Dropped && IsToolCommand(l.Text))
            {
                _toolScanCount++;
            }

            foreach (byte[] a in l.After)
            {
                _toolScanCount += IsToolCommand(a) ? 1 : 0;
            }
        }

        return _toolScanCount;
    }

    /// <summary>命令词为 <c>T</c> 接 1–4 位数字（与 <see cref="HeaterPlanner.ForText"/> 同一判据）。</summary>
    private static bool IsToolCommand(ReadOnlySpan<byte> text)
    {
        ReadOnlySpan<byte> cmd = CommandWord(text);
        if (cmd.Length < 2 || cmd.Length > 5 || cmd[0] != (byte)'T')
        {
            return false;
        }

        foreach (byte b in cmd[1..])
        {
            if (b is < (byte)'0' or > (byte)'9')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// 模板展开文本的 S1 改写：开打模板调平前后插预热行，换刀模板挪换入等温；行下标类扫描事实随之平移（插入与挪动的行都不移动、不挤出、不是 T 行）。
    /// </summary>
    private TemplateOutcome HeaterRewrite(TemplateOutcome o, TemplateCall call)
    {
        _waitMoved = false;
        if (HeaterPlannerStart is not { } hs || o.Text.Length == 0)
        {
            return o;
        }

        if (call.Point == WriterInsertionPoint.MachineStart)
        {
            string text = HeaterPlanner.PreheatBeforeMesh(o.Text, hs.Heads, hs.FirstLayer, _job.InitialFilament.Value, hs.Parked, hs.FirstLayerTemp,
                out int mesh, out int before, out int after);
            if (mesh < 0)
            {
                return o;
            }

            int Shift(int i) => i < mesh ? i : i == mesh ? i + before : i + before + after;
            return o with
            {
                Text = text,
                HasHeaterCommands = true,
                FirstToolLine = o.FirstToolLine is int t ? Shift(t) : null,
                FirstExtrudingLine = o.FirstExtrudingLine is int e ? Shift(e) : null,
            };
        }

        if (call.Point == WriterInsertionPoint.ChangeFilament && call.NextFilament is FilamentId next)
        {
            string text = HeaterPlanner.WaitAfterToolchange(o.Text, next.Value, out int wait, out int tool);
            if (wait < 0)
            {
                return o;
            }

            // wait 与 tool 之间（含 tool）前移一行，M109 落到 tool 处之后；其余不动。
            int Shift(int i) => i > wait && i <= tool ? i - 1 : i == wait ? tool : i;
            _waitMoved = true;
            return o with
            {
                Text = text,
                FirstToolLine = o.FirstToolLine is int t ? Shift(t) : null,
                FirstExtrudingLine = o.FirstExtrudingLine is int e ? Shift(e) : null,
            };
        }

        return o;
    }
}
