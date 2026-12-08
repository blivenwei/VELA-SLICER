using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using SlicerNet.Core.Estimate;
using SlicerNet.Core.Model;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Pipeline.Warnings;

namespace SlicerNet.Core.GCode;

/// <summary>尾部统计用的单个配置耗材参数：<c>filament_diameter</c>（mm，binary64）、<c>filament_density</c>、<c>filament_cost</c>。</summary>
internal sealed record FilamentStatsInfo(double DiameterMm, double Density, double Cost);

/// <summary>P8 交给 P9 / 过渡装配的事实：输出层数、初始耗材、每个配置耗材的统计参数，
/// 以及生效映射 <see cref="EffectiveMap"/>（由 <c>GcodeWriteStage</c> 用其 <c>FilamentMap</c> 构造参数填入；未填时为 null，P9-b 阶段体视为内部错误）。</summary>
/// <param name="OmitToolchangeTotal">无塔逐件打印：原版的全盘换刀次序为空，换刀总数为 0，尾部不写 <c>; total filament change</c>
/// 〔Lix GCode.cpp resolve_total_toolchanges〕。</param>
internal sealed record GcStreamFacts(int TotalLayers, FilamentId InitialFilament, IReadOnlyList<FilamentStatsInfo> Filaments, Slicing.FilamentMap? EffectiveMap = null, bool OmitToolchangeTotal = false)
{
    /// <summary>写出器给模板的换刀事件数（<c>total_toolchanges</c>，文件名统计用）。</summary>
    public int TemplateToolchanges { get; init; }

    /// <summary>本作业有擦拭塔（模板的 <c>has_wipe_tower</c>）。</summary>
    public bool HasWipeTower { get; init; }
}

/// <summary>阶段 80 发布的输出：指令流与事实。</summary>
/// <param name="Checks">P8 交给后台的出口校验（<see cref="Pipeline.PipelineRun.Defer"/>）；下游阶段产生任何副作用之前须汇合（<see cref="Pipeline.DeferredCheck.ThrowIfFailed"/>）。串行校验时为 null。</param>
/// <param name="Early">P9 第一遍的提前消费者；流水不生效时为 null。由阶段 90 汇合并释放。</param>
/// <param name="Backtrace">预热回扫的计时，P9 核对后换算沿用；没有回扫或计时失败时为 null。</param>
internal sealed record GcStreamOutput(GcStream Stream, GcStreamFacts Facts, Pipeline.DeferredCheck? Checks = null, IGcStreamObserver? Early = null, BacktraceTiming? Backtrace = null);

/// <summary>装配结果：定稿 G-code 字节与"指令序号 → 物理行号"映射。</summary>
internal sealed record AssembledGcode(byte[] Bytes, LineMap LineMap);

/// <summary>**过渡，非 P9 实现**。严格按"没有估算时间时"装配：只写首末两行 <c>M73 P0 R0</c> 与 <c>M73 P100 R0</c>，
/// 不写任何中间 <c>M73</c>，不估算任何时间，两行预计时间写 <c>0s</c>（W-GC-030 由阶段体发出）。
/// 每行之后紧接其 <see cref="GcStreamLine.After"/> 附属行；尾部统计段的耗材部分由 P9-a 的耗材账本（<see cref="LedgerScanner"/>、<see cref="FilamentTail"/>）从定稿文本求得。
/// <see cref="AssembleLegacy"/> 与 <see cref="Statistics"/> 是旧的统计实现，只供回归门禁比较，生产路径不用。
/// **仅供测试，生产路径不用**（阶段 90 已是 <see cref="Estimate.EstimateStage"/>）。</summary>
internal static class InterimAssembly
{
    public const string FirstProgressLine = "M73 P0 R0";

    public const string LastProgressLine = "M73 P100 R0";

    private const string ExecStart = "; EXECUTABLE_BLOCK_START";
    private const string ExecEnd = "; EXECUTABLE_BLOCK_END";
    private const string ObjectDefine = "EXCLUDE_OBJECT_DEFINE ";

    public static AssembledGcode Assemble(GcStream stream, GcStreamFacts facts) => AssembleCore(stream, facts, legacyTail: false);

    /// <summary>旧的统计实现（<see cref="Statistics"/> + <see cref="WriteTailLegacy"/>），只供回归门禁。</summary>
    internal static AssembledGcode AssembleLegacy(GcStream stream, GcStreamFacts facts) => AssembleCore(stream, facts, legacyTail: true);

    /// <summary>账本：管线中第一个 <c>T</c> 之前的挤出归 <c>Facts.InitialFilament</c>，与过渡实现相同；没有生效映射，不带物理头维度（单耗材除外）。</summary>
    internal static LedgerScan Ledger(IReadOnlyList<byte[]> physical, GcStreamFacts facts) =>
        LedgerScanner.Scan(physical, new LedgerInputs(facts.Filaments.Count, Math.Max(1, facts.Filaments.Count), FilamentMap: null, PreToolFilament: facts.InitialFilament.Value));

    private static AssembledGcode AssembleCore(GcStream stream, GcStreamFacts facts, bool legacyTail)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(facts);
        GcStream.LineList lines = stream.Lines;
        (int first, int last) = Anchors(lines);

        var physical = new List<byte[]>(lines.Count + 16);
        var map = new long[lines.Count];
        var unwritten = new bool[lines.Count];
        byte[] m73First = Encoding.ASCII.GetBytes(FirstProgressLine);
        byte[] m73Last = Encoding.ASCII.GetBytes(LastProgressLine);
        for (int i = 0; i < lines.Count; i++)
        {
            GcStreamLine l = lines[i];
            if (i == last)
            {
                physical.Add(m73Last);                 // 序 6a：紧接 ; EXECUTABLE_BLOCK_END 之前
            }

            if (!l.Dropped)
            {
                physical.Add(l.Text.ToArray());                  // 风扇重排挪走的行不写
            }

            map[i] = Math.Max(1, physical.Count);      // 物理行号从 1 起；未写出的行取之前最近写出的行
            unwritten[i] = l.Dropped;
            if (i == first)
            {
                physical.Add(m73First);                // 紧随最后一行对象声明（宿主行 → M73 → 附属行）
            }

            foreach (byte[] a in l.After)
            {
                physical.Add(a);
            }
        }

        using var ms = new MemoryStream();
        foreach (byte[] p in physical)
        {
            ms.Write(p);
            ms.WriteByte((byte)'\n');
        }

        if (legacyTail)
        {
            (Int128[] usedMm, int changes) = Statistics(physical, facts.Filaments.Count, facts.InitialFilament);
            WriteTailLegacy(ms, usedMm, changes, facts);
        }
        else
        {
            FilamentLedger ledger = Ledger(physical, facts).Ledger;
            ms.Write(Encoding.ASCII.GetBytes(FilamentTail.Render(ledger, facts.Filaments, facts.TotalLayers, "0s", "0s", facts.OmitToolchangeTotal)));
        }
        return new AssembledGcode(ms.ToArray(), new LineMap(map, unwritten));
    }

    /// <summary>首行 M73 的宿主（Header 区段末行）与末行 M73 的位置（Trailer 区段首行）；文本不符或流中有引擎写的 M73 即内部错误。</summary>
    private static (int First, int Last) Anchors(GcStream.LineList lines)
    {
        int first = -1, last = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            GcStreamLine l = lines[i];
            if (l.Section == StreamSection.Header)
            {
                first = i;
            }
            else if (l.Section == StreamSection.Trailer && last < 0)
            {
                last = i;
            }

            if (l.Origin == LineOrigin.Engine && IsM73(l.Text))
            {
                throw new InvalidOperationException("the engine must not write M73 into the command stream (S-GC-000 3.3.10(5))");
            }
        }

        if (first < 0 || last <= first)
        {
            throw new InvalidOperationException("command stream lacks the header or trailer section");
        }

        string host = Encoding.UTF8.GetString(lines[first].Text);
        if (host != ExecStart && !host.StartsWith(ObjectDefine, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("M73 P0 anchor is not the last object definition or the executable block start");
        }

        if (Encoding.UTF8.GetString(lines[last].Text) != ExecEnd)
        {
            throw new InvalidOperationException("M73 P100 anchor is not the executable block end");
        }

        return (first, last);
    }

    private static bool IsM73(ReadOnlySpan<byte> text) =>
        text.Length >= 3 && (text[0] | 0x20) == 'm' && text[1] == '7' && text[2] == '3' && (text.Length == 3 || text[3] == ' ' || text[3] == ';');

    /// <summary>用量与费用 f2（中点向 +∞），之后两个空行。</summary>
    private static void WriteTailLegacy(MemoryStream ms, Int128[] usedMm, int changes, GcStreamFacts facts)
    {
        int n = facts.Filaments.Count;
        var mm = new string[n];
        var cm3 = new double[n];
        var g = new double[n];
        var cost = new double[n];
        double totalG = 0, totalCost = 0;
        int usedCount = 0;
        for (int i = 0; i < n; i++)
        {
            FilamentStatsInfo f = facts.Filaments[i];
            mm[i] = F2(usedMm[i]);
            double l = ToDouble(usedMm[i]);
            double r = f.DiameterMm / 2;
            cm3[i] = l * Math.PI * (r * r) / 1000;
            g[i] = cm3[i] * f.Density;
            cost[i] = g[i] / 1000 * f.Cost;
            totalG += g[i];
            totalCost += cost[i];
            if (usedMm[i] > 0)
            {
                usedCount++;
            }
        }

        var sb = new StringBuilder();
        sb.Append("; filament used [mm] = ").Append(string.Join(", ", mm)).Append('\n');
        sb.Append("; filament used [cm3] = ").Append(Vector(cm3)).Append('\n');
        sb.Append("; filament used [g] = ").Append(Vector(g)).Append('\n');
        sb.Append("; filament cost = ").Append(Vector(cost)).Append('\n');
        sb.Append("; total filament used [g] = ").Append(F2(totalG)).Append('\n');
        sb.Append("; total filament cost = ").Append(F2(totalCost)).Append('\n');
        if (usedCount >= 2)
        {
            sb.Append("; total filament change = ").Append(changes.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        sb.Append("; total layers count = ").Append(facts.TotalLayers.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("; estimated printing time (normal mode) = 0s\n");
        sb.Append("; estimated first layer printing time (normal mode) = 0s\n");
        sb.Append("\n\n");
        ms.Write(Encoding.ASCII.GetBytes(sb.ToString()));
    }

    /// <summary>按当前耗材累加"E 增量为正且 X 或 Y 的值确实改变"的 G0–G3 移动的 E（10⁻⁹ mm 整数精确，输出文本为 5 位小数时即 10⁻⁵ mm 整数累加）；
    /// <c>M82</c> 区间的增量为与前一 E 坐标之差，<c>G92 E</c> 只重设坐标；第一个 <c>T</c> 之前归初始耗材；换刀次数不计第一个 <c>T</c>。
    /// <c>G91</c> 区间内 X / Y 非零即视为改变，回到 <c>G90</c> 后上一位置视为未知。</summary>
    internal static (Int128[] UsedNano, int Changes) Statistics(IReadOnlyList<byte[]> lines, int filamentCount, FilamentId initial)
    {
        var used = new Int128[filamentCount];
        int current = initial.Value, changes = 0, lastT = -1;
        bool absoluteE = false, relativeXy = false;
        Int128 eCoord = 0;
        Int128? lastX = null, lastY = null;
        foreach (byte[] raw in lines)
        {
            string line = Encoding.UTF8.GetString(raw);
            int semi = line.IndexOf(';', StringComparison.Ordinal);
            if (semi >= 0)
            {
                line = line[..semi];
            }

            string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                continue;
            }

            string cmd = parts[0].ToUpperInvariant();
            if (cmd.Length >= 2 && cmd[0] == 'T' && int.TryParse(cmd.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int t))
            {
                if (lastT >= 0 && t != lastT)
                {
                    changes++;
                }

                lastT = t;
                current = t;
                continue;
            }

            switch (cmd)
            {
                case "M82":
                    absoluteE = true;
                    continue;
                case "M83":
                    absoluteE = false;
                    continue;
                case "G90":
                    if (relativeXy)
                    {
                        lastX = lastY = null;
                    }

                    relativeXy = false;
                    continue;
                case "G91":
                    relativeXy = true;
                    continue;
                case "G92":
                    if (Word(parts, 'E') is Int128 reset)
                    {
                        eCoord = reset;
                    }

                    continue;
            }

            if (!IsMove(cmd))
            {
                continue;
            }

            Int128? x = Word(parts, 'X'), y = Word(parts, 'Y'), e = Word(parts, 'E');
            bool xyChanged;
            if (relativeXy)
            {
                xyChanged = (x is Int128 dx && dx != 0) || (y is Int128 dy && dy != 0);
            }
            else
            {
                xyChanged = (x is Int128 ax && ax != lastX) || (y is Int128 ay && ay != lastY);
                lastX = x ?? lastX;
                lastY = y ?? lastY;
            }

            if (e is not Int128 ev)
            {
                continue;
            }

            Int128 delta = absoluteE ? ev - eCoord : ev;
            eCoord = absoluteE ? ev : eCoord + ev;
            if (delta > 0 && xyChanged && current >= 0 && current < filamentCount)
            {
                used[current] += delta;
            }
        }

        return (used, changes);
    }

    private static bool IsMove(string cmd) =>
        cmd is "G0" or "G1" or "G2" or "G3" or "G00" or "G01" or "G02" or "G03";

    /// <summary>字（如 <c>E.42</c>）的数值，以 10⁻⁹ mm 为单位精确表示；不是十进制定点文本或小数多于 9 位时为 null。</summary>
    private static Int128? Word(string[] parts, char letter)
    {
        for (int i = 1; i < parts.Length; i++)
        {
            string p = parts[i];
            if (p.Length >= 2 && char.ToUpperInvariant(p[0]) == letter && TryParseNano(p.AsSpan(1), out Int128 v))
            {
                return v;
            }
        }

        return null;
    }

    internal static bool TryParseNano(ReadOnlySpan<char> s, out Int128 value)
    {
        value = 0;
        bool negative = false;
        int i = 0;
        if (i < s.Length && (s[i] == '-' || s[i] == '+'))
        {
            negative = s[i] == '-';
            i++;
        }

        Int128 v = 0;
        int digits = 0, decimals = -1;
        for (; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '.' && decimals < 0)
            {
                decimals = 0;
                continue;
            }

            if (c < '0' || c > '9' || digits >= 20)
            {
                return false;
            }

            v = (v * 10) + (c - '0');
            digits++;
            if (decimals >= 0 && ++decimals > NanoDecimals)
            {
                return false;
            }
        }

        if (digits == 0)
        {
            return false;
        }

        for (int k = Math.Max(decimals, 0); k < NanoDecimals; k++)
        {
            v *= 10;
        }

        value = negative ? -v : v;
        return true;
    }

    private const int NanoDecimals = 9;

    /// <summary>10⁻⁹ mm 整数 → mm 的 binary64（经精确十进制文本，正确舍入一次）。</summary>
    private static double ToDouble(Int128 nano)
    {
        Span<byte> buf = stackalloc byte[NumberFormatter.MaxLength];
        int n = NumberFormatter.FormatFixed(nano, NanoDecimals, buf);
        Span<char> chars = stackalloc char[n];
        for (int i = 0; i < n; i++)
        {
            chars[i] = (char)buf[i];
        }

        return Config.ConfigNumber.TryParseDouble(chars, out double d) ? d : throw new InvalidOperationException("filament length out of range");
    }

    private static string Vector(double[] v)
    {
        var parts = new string[v.Length];
        for (int i = 0; i < v.Length; i++)
        {
            parts[i] = F2(v[i]);
        }

        return string.Join(", ", parts);
    }

    /// <summary>2 位定长小数，精确十进制值中点向 +∞，另加"正值不写成零"：
    /// 未取整值 &gt; 0 而取整为 <c>0.00</c> 时写 <c>0.01</c>；未取整值 ≤ 0 时写 <c>0.00</c>。</summary>
    internal static string F2(double v)
    {
        if (!(v > 0))
        {
            return Zero;
        }

        Span<byte> buf = stackalloc byte[NumberFormatter.MaxExactLength];
        string s = Encoding.ASCII.GetString(buf[..NumberFormatter.FormatDoubleExact(v, 2, buf, NumberFormatOptions.TokenF)]);
        return s == Zero ? Smallest : s;
    }

    /// <summary>同 <see cref="F2(double)"/>，用于精确的长度 L_i（10⁻⁹ mm 整数）。</summary>
    internal static string F2(Int128 nano)
    {
        if (nano <= 0)
        {
            return Zero;
        }

        Span<byte> buf = stackalloc byte[NumberFormatter.MaxLength];
        string s = Encoding.ASCII.GetString(buf[..NumberFormatter.FormatFixed(Rounding.HalfUp(nano, 10_000_000), 2, buf, NumberFormatOptions.TokenF)]);
        return s == Zero ? Smallest : s;
    }

    private const string Zero = "0.00";

    private const string Smallest = "0.01";
}
