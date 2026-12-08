using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.GCode;

/// <summary>多头预热预冷（<c>enable_pre_heating</c>）的写出器设置：各头的升温 / 降温速率（°C/s，按头号）与各耗材的预冷温度、预热温差（按耗材号）〔Lix GCodeProcessor.cpp PreCoolingInjector〕。</summary>
internal sealed record PreHeatingSettings(IReadOnlyList<double> HeatingRate, IReadOnlyList<double> CoolingRate, IReadOnlyList<int> PreCoolingTemperature, IReadOnlyList<double> PreheatTemperatureDelta);

internal sealed partial class GcodeWriter
{
    private const float RoomTemperature = 25f;   // 原版 room_temperature〔Lix GCodeProcessor.cpp〕

    /// <summary>预热注入的逐行估时（µs，按写出流行下标）：参数为注入之前的写出流（已含回扫预热），返回各行（含附属行）的时长；未给出或返回 null 时用 <see cref="GcStreamLine.DurationUs"/>
    /// 的简化估时。由阶段按 P9 的标杆口径计时给出（与回扫同一求法）。</summary>
    internal Func<GcStream, long[]?>? PreHeatingTimer { get; init; }

    /// <summary>一个空闲窗口（原版 <c>ExtruderFreeBlock</c>，只有按耗材块的分支；U1 没有 <c>NOZZLE_CHANGE_*</c> 标记，按头块的分支不可达）。</summary>
    private readonly record struct FreeBlock(int Lower, int Upper, int LastFilament, int NextFilament, int LastNozzle, int NextNozzle, int Extruder);

    /// <summary>一个耗材使用块（原版 <c>FilamentUsageBlock</c>）：[<see cref="Lower"/>, <see cref="Upper"/>) 用该耗材；行号为写出流下标，<see cref="int.MaxValue"/> 即原版的无符号 −1。</summary>
    private sealed class UsageBlock(int filament, int extruder, int nozzle, int lower, int upper)
    {
        public int Filament { get; } = filament;

        public int Extruder { get; } = extruder;

        public int Nozzle { get; } = nozzle;

        public int Lower { get; } = lower;

        public int Upper { get; set; } = upper;
    }

    /// <summary>
    /// 预热注入〔Lix GCodeProcessor.cpp PreCoolingInjector〕：按 <c>; MACHINE_START_GCODE_END</c> / <c>; MACHINE_END_GCODE_START</c> 两个标记与其间的换刀行求各头的使用块与空闲窗口，
    /// 在窗口开头写降温、在按升温速率倒推的运动之后写预热。注入的行登记为不计时行（<see cref="GcStream.MarkerLines"/>）：原版在估时之后插入。
    /// </summary>
    private void InjectPreHeating()
    {
        if (_s.PreHeating is not { } ph || HeaterFirstPass)
        {
            return;
        }

        GcStream.LineList lines = Stream.Lines;
        long[]? us = PreHeatingTimer?.Invoke(Stream);

        // 用块（原版 build_usage_blocks；标记之外的换刀不计）与可跳过区段（SKIPPABLE_START / _END）。
        var blocks = new List<UsageBlock>();
        var skippable = new List<(int First, int Second)>();
        int startMarker = -1;
        int endMarker = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            if (!lines[i].Dropped)
            {
                ScanUsageLine(lines[i].Text, i, blocks, skippable, ref startMarker, ref endMarker);
            }

            foreach (byte[] a in lines[i].After)
            {
                ScanUsageLine(a, i, blocks, skippable, ref startMarker, ref endMarker);
            }
        }

        if (blocks.Count > 0)
        {
            blocks[^1].Upper = endMarker < 0 ? int.MaxValue : endMarker;
        }

        // 运动（原版 MoveVertex：G0–G3 与换刀 T）及其累计时刻（秒，float，原版逐移动时长的前缀和）。
        var moves = new List<int>();
        var times = new List<float>();
        long cum = 0;
        for (int i = 0; i < lines.Count; i++)
        {
            cum += us is { } t ? t[i] : lines[i].DurationUs;
            if (!lines[i].Dropped && IsMoveVertex(lines[i].Text))
            {
                moves.Add(i);
                times.Add((float)(cum / 1e6));
            }
        }

        // 空闲窗口（原版 build_by_filament_blocks）与逐窗口注入（process_pre_cooling_and_heating）。
        List<FreeBlock> free = FreeBlocks(blocks, startMarker < 0 ? int.MaxValue : startMarker, endMarker < 0 ? int.MaxValue : endMarker);
        var inserted = new SortedDictionary<int, List<byte[]>>();
        var perExtruder = new SortedDictionary<int, List<FreeBlock>>();
        foreach (FreeBlock b in free)
        {
            if (!perExtruder.TryGetValue(b.Extruder, out List<FreeBlock>? list))
            {
                perExtruder[b.Extruder] = list = [];
            }

            list.Add(b);
        }

        var ctx = new InjectContext(moves, times, skippable, ph, inserted);
        foreach (List<FreeBlock> list in perExtruder.Values)
        {
            for (int k = 0; k < list.Count; k++)
            {
                bool isEnd = k + 1 == list.Count;
                FreeBlock b = list[k];
                // 按耗材块的分支 ignore_cooling_before_tower 恒为真：目标温度不减预热温差。
                float curr = NozzleTemp(b.LastFilament, true, false, ph);
                float target = NozzleTemp(b.NextFilament, false, false, ph);
                Inject(ctx, b, curr, target, preHeating: !isEnd);
            }
        }

        // 写入：注入行挂在宿主行（拆分时为整条原行）之后、其余附属行之前〔原版插在该行号之后〕。
        Stream.MarkerLines ??= new HashSet<byte[]>(ReferenceEqualityComparer.Instance);
        foreach (KeyValuePair<int, List<byte[]>> e in inserted)
        {
            GcStreamLine host = lines[e.Key];
            int at = host.SplitAfter + 1;
            var after = new List<byte[]>(host.After.Count + e.Value.Count);
            for (int k = 0; k < at; k++)
            {
                after.Add(host.After[k]);
            }

            after.AddRange(e.Value);
            for (int k = at; k < host.After.Count; k++)
            {
                after.Add(host.After[k]);
            }

            host.ReplaceAfter(after, host.SplitAfter);
            foreach (byte[] l in e.Value)
            {
                Stream.MarkerLines.Add(l);
            }
        }
    }

    private void ScanUsageLine(ReadOnlySpan<byte> text, int i, List<UsageBlock> blocks, List<(int First, int Second)> skippable, ref int startMarker, ref int endMarker)
    {
        ReadOnlySpan<byte> t = text;
        if (t.Length > 1 && t[0] == (byte)';')
        {
            ReadOnlySpan<byte> tag = t[1..];
            if (tag.SequenceEqual(" SKIPPABLE_START"u8))
            {
                skippable.Add((i, 0));
            }
            else if (tag.SequenceEqual(" SKIPPABLE_END"u8) && skippable.Count > 0)
            {
                skippable[^1] = (skippable[^1].First, i);
            }

            if (tag.SequenceEqual(" MACHINE_START_GCODE_END"u8))
            {
                startMarker = i;
                return;
            }

            if (tag.SequenceEqual(" MACHINE_END_GCODE_START"u8))
            {
                endMarker = i;
                return;
            }
        }

        ReadOnlySpan<byte> s = t.TrimStart(" \t"u8);
        int fid;
        if (s.StartsWith("T"u8))
        {
            if (!LeadingInt(s[1..], out fid))
            {
                return;
            }
        }
        else if (s.StartsWith(";VT"u8))
        {
            if (!LeadingInt(s[3..], out fid))
            {
                return;
            }
        }
        else if (s.StartsWith("M1020"u8))
        {
            int sp = t.IndexOf((byte)'S');
            if (sp < 0 || !LeadingInt(t[(sp + 1)..], out fid))
            {
                return;
            }
        }
        else
        {
            return;
        }

        // 原版只要求 0 ≤ n < 255；耗材号超出本作业耗材数的换刀行（只可能来自模板）原版按它下标读温度、越界未定义，这里不计。
        if (fid < 0 || fid >= 255 || fid >= _s.Filaments.Count)
        {
            return;
        }

        // 开打模板之内（尚未见开打标记）与结束模板之后的换刀不计。
        if (startMarker < 0 || (endMarker >= 0 && i > endMarker))
        {
            return;
        }

        if (blocks.Count > 0)
        {
            blocks[^1].Upper = i;
        }

        // 静态分组：喷嘴号即头号（每头一个喷嘴）；分组里没有的耗材喷嘴为 −1、头取 0。
        int head = fid < _s.FilamentHeads.Count ? _s.FilamentHeads[fid] : -1;
        blocks.Add(new UsageBlock(fid, head < 0 ? 0 : head, head, i, int.MaxValue));
    }

    /// <summary>原版 <c>istringstream &gt;&gt; int</c>：跳过前导空白，可带正负号，至少一位数字。</summary>
    private static bool LeadingInt(ReadOnlySpan<byte> s, out int value)
    {
        value = 0;
        int k = 0;
        while (k < s.Length && s[k] is (byte)' ' or (byte)'\t' or (byte)'\v' or (byte)'\f')
        {
            k++;
        }

        bool negative = false;
        if (k < s.Length && s[k] is (byte)'+' or (byte)'-')
        {
            negative = s[k] == (byte)'-';
            k++;
        }

        int digits = 0;
        long v = 0;
        while (k < s.Length && s[k] >= (byte)'0' && s[k] <= (byte)'9')
        {
            v = (v * 10) + (s[k] - (byte)'0');
            if (v > int.MaxValue)
            {
                return false;
            }

            k++;
            digits++;
        }

        value = (int)(negative ? -v : v);
        return digits > 0;
    }

    /// <summary>原版的移动顶点：<c>G0</c>–<c>G3</c> 与换刀 <c>T{n}</c>（Tool_change 顶点）。</summary>
    private static bool IsMoveVertex(ReadOnlySpan<byte> text)
    {
        ReadOnlySpan<byte> cmd = CommandWord(text);
        if (cmd.Length == 2 && cmd[0] is (byte)'G' or (byte)'g' && cmd[1] is >= (byte)'0' and <= (byte)'3')
        {
            return true;
        }

        return cmd.Length >= 2 && cmd[0] == (byte)'T' && LeadingInt(cmd[1..], out _);
    }

    private static List<FreeBlock> FreeBlocks(List<UsageBlock> blocks, int startMarker, int endMarker)
    {
        var perExtruder = new SortedDictionary<int, List<UsageBlock>>();
        foreach (UsageBlock b in blocks)
        {
            if (!perExtruder.TryGetValue(b.Extruder, out List<UsageBlock>? list))
            {
                perExtruder[b.Extruder] = list = [];
            }

            list.Add(b);
        }

        var free = new List<FreeBlock>();
        foreach (KeyValuePair<int, List<UsageBlock>> e in perExtruder)
        {
            var seq = new List<UsageBlock>(e.Value.Count + 2) { new(-1, -1, -1, 0, startMarker) };
            seq.AddRange(e.Value);
            seq.Add(new UsageBlock(-1, -1, -1, endMarker, int.MaxValue));
            for (int k = 0; k + 1 < seq.Count; k++)
            {
                UsageBlock a = seq[k];
                UsageBlock n = seq[k + 1];
                free.Add(new FreeBlock(a.Upper, n.Lower, a.Filament, n.Filament, a.Nozzle == -1 ? n.Nozzle : a.Nozzle, n.Nozzle, e.Key));
            }
        }

        StableSort.Sort(free, Comparer<FreeBlock>.Create((a, b) => a.Lower != b.Lower ? a.Lower.CompareTo(b.Lower) : a.Upper.CompareTo(b.Upper)));
        return free;
    }

    /// <summary>原版 get_nozzle_temp（只用其余层温度）：耗材 −1 时为 140（换出侧）/ 0（换入侧）；可减预热温差，截断取整。</summary>
    private int NozzleTemp(int filament, bool from, bool withDelta, PreHeatingSettings ph)
    {
        if (filament == -1)
        {
            return from ? 140 : 0;
        }

        double temp = _s.Filament(new Model.FilamentId(filament)).NozzleTemperature;
        return withDelta ? (int)(temp - At(ph.PreheatTemperatureDelta, filament)) : (int)temp;
    }

    private static T At<T>(IReadOnlyList<T> v, int i) => i >= 0 && i < v.Count ? v[i] : v[0];

    private static float Max(float a, float b) => a < b ? b : a;   // std::max

    private static float Min(float a, float b) => b < a ? b : a;   // std::min

    private sealed record InjectContext(List<int> Moves, List<float> Times, List<(int First, int Second)> Skippable, PreHeatingSettings Ph, SortedDictionary<int, List<byte[]>> Inserted);

    /// <summary>第一个行下标不小于 <paramref name="id"/> 的运动（原版 lower_bound by gcode_id）。</summary>
    private static int LowerBound(List<int> moves, int from, int to, int id)
    {
        int lo = from;
        int hi = to;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (moves[mid] < id)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }

    /// <summary>可跳过区段的起点（原版 find_skip_block_start：所在区段 [first, second] 的 first，不在区段中为 0）。</summary>
    private static int SkipBlockStart(List<(int First, int Second)> blocks, int id)
    {
        int lo = 0;
        int hi = blocks.Count;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) / 2);
            if (id < blocks[mid].First)
            {
                hi = mid;
            }
            else
            {
                lo = mid + 1;
            }
        }

        if (lo > 0)
        {
            (int first, int second) = blocks[lo - 1];
            if (id >= first && id <= second)
            {
                return first;
            }
        }

        return 0;
    }

    /// <summary>
    /// 逐窗口注入（原版 inject_cooling_heating_command；降温恒开，<paramref name="preHeating"/> 为非末窗口）。只降温：目标低于当前时在窗口开头降到 max(25, 目标)；
    /// 先降后升：中间温度 = max(25, (当前·h + 目标·c − 窗口·c·h) ÷ (c + h))，升温起点 = 窗口末运动时刻 − (目标 − 中间) ÷ h，落在其前最后一个运动之后（退出可跳过区段）；实际降温 = int(降温时长·c)。
    /// </summary>
    private void Inject(InjectContext c, FreeBlock b, float curr, float target, bool preHeating)
    {
        List<int> mv = c.Moves;
        List<float> mt = c.Times;
        int n = mv.Count;
        int lo = LowerBound(mv, 0, n, b.Lower);
        int up = LowerBound(mv, 0, n, b.Upper);
        if (lo == n || up == 0)
        {
            return;
        }

        up--;
        float gap = lo == 0 ? mt[up] : mt[up] - mt[lo - 1];

        // 按耗材块的分支部分空闲区间退化为窗口下界一点。
        int plo = lo;
        int pup = lo;
        if (pup == 0)
        {
            return;
        }

        pup--;
        float partialGap = plo == 0 ? mt[pup] : mt[pup] - mt[plo - 1];
        if (lo >= up)
        {
            return;
        }

        PreHeatingSettings ph = c.Ph;
        bool partial = PreCoolingValid(b.LastFilament, ph);
        if (partial ? partialGap + gap < 0f : gap < 0f)
        {
            return; // 原版阈值恒 0
        }

        int extruder = b.LastNozzle >= 0 ? b.LastNozzle : 0;   // get_valid_extruder_id：静态分组喷嘴号即头号，没有时取 0
        float h = (float)At(ph.HeatingRate, extruder);
        float cr = (float)At(ph.CoolingRate, extruder);

        // 降温行的耗材：换出侧（开打窗口为 −1 时取换入侧）；预热行取换入侧。
        int coolFilament = b.LastFilament >= 0 ? b.LastFilament : b.NextFilament;
        if (partial)
        {
            float thres = (float)(_s.Filament(new Model.FilamentId(b.LastFilament)).NozzleTemperature - At(ph.PreCoolingTemperature, b.LastFilament));
            float maxCooling = Min(curr, Min(thres, partialGap * cr));
            curr = Max(RoomTemperature, curr - maxCooling);
            Add(c, b.Lower, "preheat.cool_post", coolFilament, (int)curr, null);
        }

        if (!preHeating)
        {
            if (target >= curr)
            {
                return;
            }

            Add(c, b.Lower, "preheat.cool", coolFilament, Math.Max((int)RoomTemperature, (int)target), null);
            return;
        }

        float mid = Max(RoomTemperature, ((curr * h) + (target * cr) - (gap * cr * h)) / (cr + h));
        float heatingStart = mt[up] - ((target - mid) / h);
        int k = lo;
        while (k <= up && !(heatingStart < mt[k]))
        {
            k++;
        }

        if (k == lo)
        {
            return;
        }

        k--;
        while (k != lo)
        {
            int s = SkipBlockStart(c.Skippable, mv[k]);
            if (s == 0)
            {
                break;
            }

            int nk = LowerBound(mv, lo, k, s);
            if (nk == lo)
            {
                break;
            }

            k = nk - 1;
        }

        float realCooling = mt[k] - mt[lo];
        int realDelta = Math.Min((int)(realCooling * cr), (int)curr);
        if (realDelta == 0)
        {
            return;
        }

        Add(c, b.Lower, "preheat.cool", coolFilament, Math.Max((int)RoomTemperature, (int)curr - realDelta), null);
        Add(c, mv[k], "preheat.heat", b.NextFilament, (int)target, b.NextFilament);
    }

    /// <summary>原版 is_pre_cooling_valid：耗材号有效且 0 &lt; 预冷温度 &lt; 喷嘴温度。</summary>
    private bool PreCoolingValid(int filament, PreHeatingSettings ph)
    {
        if (filament < 0)
        {
            return false;
        }

        int pre = At(ph.PreCoolingTemperature, filament);
        return pre > 0 && pre < _s.Filament(new Model.FilamentId(filament)).NozzleTemperature;
    }

    /// <summary>
    /// 一组注入行（原版 add_M104_lines / format_line_M104）：预热时 <c>M632 S{耗材} W</c>，然后 <c>M400</c>、<c>M104 T{n} S{t} N0 ;注释</c>，预热时再 <c>M633</c>。
    /// U1 不支持动态喷嘴映射、每头一个喷嘴：<c>M632</c> 不带 <c>H</c> 与 <c>N R</c>。
    /// </summary>
    private void Add(InjectContext c, int line, string family, int filament, int temp, int? select)
    {
        if (!c.Inserted.TryGetValue(line, out List<byte[]>? list))
        {
            c.Inserted[line] = list = [];
        }

        if (select is int f)
        {
            list.Add(_e.Render("preheat.select", GcEmitter.A("f", f)));
        }

        list.Add(_e.Render("wait.m400"));
        list.Add(_e.Render(family, GcEmitter.A("n", filament), GcEmitter.A("t", temp)));
        if (select is not null)
        {
            list.Add(_e.Render("preheat.release"));
        }
    }
}
