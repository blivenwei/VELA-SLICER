using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using SlicerNet.Core.Validation.Data;

namespace SlicerNet.Core.GCode;

using LineKind = SlicerNet.Core.GCode.GcodeTextParser.LineKind;

/// <summary>
/// 对象片段出口的写出后断言（只看写出的文本，不依赖生成逻辑，也不按行来源区分）：
/// <list type="bullet">
/// <item>行文法与白名单：认得的只有 <c>G0</c>～<c>G3</c>（参数限 X Y Z E F，圆弧另加 I J R）、<c>G90</c>、只带 E 的 <c>G92</c>、<c>M82</c> / <c>M83</c>、对象标记、<c>T</c> 行，
/// 以及校验器数据文件登记为不移动的命令（<see cref="ValRulesData.NonMovingCommands"/>，去掉改挤出量的 <c>M221</c>，<c>M221 S100</c> 认得）。
/// 其余一律"认不出"：落在对象片段内、(ii) 找到第一条改变 E 的行之前、或 (iii) 区间内即失败。</item>
/// <item>状态跟踪：坐标模式、E 模式（只切换模式、不清坐标）与 E 坐标（<c>G92 E</c>；相对模式也累加）。认不出的命令之后 E 坐标视为未知，模式按宏登记。
/// 区间内的运动须在绝对坐标、E 模式已知之下，否则认不出。</item>
/// <item>(i) 每个 <c>EXCLUDE_OBJECT_START … END</c> 内，按写出的 E 文本精确累计（十进制，不经浮点）的前缀和，末值 = 最大值。</item>
/// <item>(ii)(iii) 出口区间的正向文法见 <see cref="CheckExit"/>；出口没有回抽时，(ii) 在那条 XY 之后继续扫到下一个 START、<c>T</c> 行、结束模板或塔段 / 换刀块起点：
/// 第一条改变 E 的行为负、或其前有认不出的命令即失败。</item>
/// <item>内联记录（<see cref="ExitRecord"/>）：回抽与纯 Z 必须就是登记的那一行（回抽量与登记值差不超过一个 E 写出单位，Z 与目标差不超过 0.5 µm）；未登记而出现、登记了而未出现都失败。</item>
/// <item>结束模板（<see cref="StreamSection.EndTemplate"/> 起）由固件照常执行（<c>PRINT_END</c> 自行回抽、抬升、停放），不属出口次序：区间在其第一行处结束，只允许登记的回抽，不得有纯 Z。</item>
/// </list>
/// 任一失败抛 <see cref="InvalidOperationException"/>（内部错误，退出码 70）。
/// </summary>
internal static class ExitOrderCheck
{
    /// <summary>E 写出单位（nm，<see cref="ExtrusionAccumulator.PlainUnitNm"/>）：回抽量的核对容差。</summary>
    private const decimal EToleranceNm = ExtrusionAccumulator.PlainUnitNm;

    /// <summary>Z 写出为 3 位小数（1 µm），核对容差取其一半。</summary>
    private const decimal ZToleranceNm = 500;

    /// <summary>一个 END 的出口记录：原地回抽行与其回抽量（nm，正数），出口纯 Z 行与其目标 Z（nm，写出的 G-code 坐标，即打印坐标 + <c>z_offset</c>）；未写为 null。</summary>
    /// <param name="Spiral">
    /// 出口通向螺旋花瓶启用层：该层已经后处理（空驶删去、换层 Z 改写为上一层层顶、首条挤出带 Z），出口文法与内联记录不适用，
    /// 只查区间内没有认不出的命令、另一个 END 或 <c>T</c> 行（原版同样的输出不得拦）。
    /// </param>
    /// <param name="XyLiftFloorNm">
    /// 出口抬升推迟到其后的空驶：不写纯 Z，结束区间的第一条 XY 可以同时带 Z（原版螺旋 / 斜线抬升的第一点），
    /// 但须在原地回抽之后，且 Z 不低于此值（出口时的层顶，G-code 坐标）。null 为照旧。
    /// </param>
    internal readonly record struct ExitRecord(int? RetractLine, long? RetractNm, int? ZLine, long? ZNm, bool Spiral = false, long? XyLiftFloorNm = null, long? InSegmentRetractNm = null);

    /// <summary>按写出流检查；<paramref name="records"/> 以 END 行在流中的下标为键。结束模板区段的第一行为区间终点。</summary>
    public static void Verify(GcStream stream, IReadOnlyDictionary<int, ExitRecord> records)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(records);
        // 逐行流式：不建全文件的行表与解析表；只先求出各登记位置在物理行序（宿主行 → 附属行）中的下标，
        // 解析结果放进前看窗口，主循环前进后丢弃已过的行。写出流此时已定稿、只读。
        int count = 0;
        int endTemplate = int.MaxValue;
        var blockStarts = new HashSet<int>(stream.TowerBlockStarts);
        var towerlessSet = new HashSet<int>(stream.TowerlessToolchangeStarts);
        var heldStartSet = new HashSet<int>(stream.HeldSegmentStarts);
        var heldEndSet = new HashSet<int>(stream.HeldSegmentEnds);
        var heldStarts = new HashSet<int>();
        var heldEnds = new HashSet<int>();
        var towerStarts = new List<int>(blockStarts.Count);
        var towerlessStarts = new List<int>(towerlessSet.Count);
        GcStream.LineList all = stream.Lines;
        for (int i = 0; i < all.Count; i++)
        {
            GcStreamLine l = all[i];
            if (endTemplate == int.MaxValue && l.Section >= StreamSection.EndTemplate)
            {
                endTemplate = count;
            }

            if (blockStarts.Contains(i))
            {
                towerStarts.Add(count);
            }

            if (towerlessSet.Contains(i))
            {
                towerlessStarts.Add(count);
            }

            if (heldStartSet.Contains(i))
            {
                heldStarts.Add(count);
            }

            if (heldEndSet.Contains(i))
            {
                heldEnds.Add(count);
            }

            count += 1 + l.After.Count;
        }

        Verify(new Window(new StreamSource(stream, count)), records, requireRecords: true, endTemplate, towerStarts, towerlessStarts, heldStarts, heldEnds);
    }

    /// <summary>按文本行检查（单元测试直接调用）。<paramref name="requireRecords"/> 为真时每个 END 都须有记录；<paramref name="endTemplate"/> 为结束模板第一行在 <paramref
    /// name="lines"/> 中的位置（没有时为 int.MaxValue）。</summary>
    /// <param name="towerlessStarts">无塔换刀块起点：出口区间到此为止，文法为 [原地回抽]? → [纯 Z]?，不要求 XY（其后是换刀块自己的原地回抽、纯 Z 抬升与模板）。</param>
    internal static void Verify(IReadOnlyList<(int Index, string Text)> lines, IReadOnlyDictionary<int, ExitRecord> records, bool requireRecords, int endTemplate = int.MaxValue,
        IReadOnlyList<int>? towerStarts = null, IReadOnlyList<int>? towerlessStarts = null, IReadOnlySet<int>? heldStarts = null, IReadOnlySet<int>? heldEnds = null)
    {
        ArgumentNullException.ThrowIfNull(lines);
        Verify(new Window(new ListSource(lines)), records, requireRecords, endTemplate, towerStarts, towerlessStarts, heldStarts, heldEnds);
    }

    /// <summary>
    /// 检查本体：主循环与前看都只按下标向后取（取到的下标都 ≥ 主循环当前行），窗口按需往后解析、主循环前进后丢弃已过的行。
    /// 解析用同一解析器、同一状态依次传下，每行只解析一次。
    /// </summary>
    private static void Verify(Window parsed, IReadOnlyDictionary<int, ExitRecord> records, bool requireRecords, int endTemplate,
        IReadOnlyList<int>? towerStarts, IReadOnlyList<int>? towerlessStarts, IReadOnlySet<int>? heldStarts, IReadOnlySet<int>? heldEnds)
    {
        ArgumentNullException.ThrowIfNull(records);
        WindowLines lines = parsed.Lines;
        try
        {
            Scan(lines, parsed, records, requireRecords, endTemplate, towerStarts, towerlessStarts, heldStarts, heldEnds);
        }
        catch (Exception) when (!parsed.Faulted)
        {
            // 检查失败之前若其后某行解析会抛出，报的应是那个解析错误。失败时把余下各行解析完（不存），保持这一先后。
            parsed.DrainParse();
            throw;
        }
    }

    private static void Scan(WindowLines lines, Window parsed, IReadOnlyDictionary<int, ExitRecord> records, bool requireRecords, int endTemplate,
        IReadOnlyList<int>? towerStarts, IReadOnlyList<int>? towerlessStarts, IReadOnlySet<int>? heldStarts, IReadOnlySet<int>? heldEnds)
    {
        int stop = Math.Min(endTemplate, parsed.Length);

        bool inSegment = false;
        decimal sum = 0, peak = 0;
        int tailRetracts = 0; // 最后一次正向 E 之后的回抽行数（片段内出口回抽分在擦嘴各段上，逐行取整）
        for (int k = 0; k < parsed.Length; k++)
        {
            parsed.Release(k);   // 此后只读下标 ≥ k 的行
            Line l = parsed[k];
            if (heldStarts is not null && heldStarts.Contains(k))
            {
                // 无塔换刀留在片段内的一段（照原版）：打印到此为止，(i) 在此判；其后的换刀行到推迟的 END 为止不属片段，也不属出口次序。
                if (inSegment && sum != peak)
                {
                    Fail("the object segment held open across the tool change at line " + Where(lines, k) + " does not stop at its running E peak (sum " + Dec(sum) + ", peak " + Dec(peak) + ")", "(i)");
                }

                inSegment = false;
            }

            if (heldEnds is not null && heldEnds.Contains(k))
            {
                if (l.Kind != LineKind.End)
                {
                    Fail("the held EXCLUDE_OBJECT_END is not at line " + Where(lines, k), "(i)");
                }

                continue; // 推迟的 END 紧接下一片段的 START（原版同位），没有出口次序可查
            }

            switch (l.Kind)
            {
                case LineKind.Start:
                    inSegment = true;
                    sum = 0;
                    peak = 0;
                    tailRetracts = 0;
                    break;
                case LineKind.End:
                    ExitRecord? rec = lines[k].Index >= 0 && records.TryGetValue(lines[k].Index, out ExitRecord r) ? r : null;
                    if (inSegment && sum != peak && !EndsAtRecordedRetract(rec, peak - sum, tailRetracts))
                    {
                        Fail("the object segment ending at line " + Where(lines, k) + " does not end at its running E peak (sum " + Dec(sum) + ", peak " + Dec(peak) + ")", "(i)");
                    }

                    inSegment = false;
                    if (rec is null && requireRecords)
                    {
                        Fail("no exit record for the EXCLUDE_OBJECT_END at line " + Where(lines, k), "inline");
                    }

                    int towerless = NextTowerStart(towerlessStarts, k);
                    CheckExit(lines, parsed, k, rec, Math.Max(Math.Min(stop, towerless), k + 1), NextTowerStart(towerStarts, k), towerless < stop);
                    break;
                case LineKind.Unknown when inSegment:
                    Fail("unrecognised command inside an object segment at line " + Where(lines, k) + " (" + l.Why + ")", "(i)");
                    break;
                case LineKind.Motion when inSegment && l.E is decimal e:
                    sum += e;
                    if (sum > peak)
                    {
                        peak = sum;
                    }

                    tailRetracts = e > 0 ? 0 : e < 0 ? tailRetracts + 1 : tailRetracts;

                    break;
            }
        }
    }

    /// <summary>
    /// (i) 的收窄：出口回抽登记为片段内（END 之前回抽、边擦边回抽）时，片段末值可低于峰值，差须恰为登记的全额回抽 r
    /// （逐行取整，每条回抽行容差一个 E 写出单位）。原版每个片段都以全额 r 结束，固件离开被排除片段时的补偿为 0。
    /// </summary>
    private static bool EndsAtRecordedRetract(ExitRecord? rec, decimal depthMm, int retractLines) =>
        rec is { InSegmentRetractNm: long r } && retractLines > 0 && Math.Abs(depthMm * 1_000_000m - r) <= EToleranceNm * retractLines;

    /// <summary>
    /// 出口区间的正向文法：从 END 之后到第一条带 X / Y 的行（含）为止，运动行只能依次是 [只带 E、E &lt; 0 的回抽]? → [纯 Z（带 Z、不带 X / Y、E 不变）]? → 一条带 X / Y、不带 Z、E 不变的行；
    /// 不移动也不改 E 的运动行（只带 F、E0）不计。其间的非运动行只能是白名单命令与对象标记（跨过下一个 START）；认不出的命令、另一个 END、<c>T</c> 行与不合上述次序的运动行都失败。
    /// 有记录时：回抽、纯 Z 必须就是登记的那一行且量相符；未登记而出现或登记了而未出现都失败。区间在结束模板（或文件结束）处结束而没有 XY 时为打印结束出口：不得有纯 Z。
    /// </summary>
    private static void CheckExit(WindowLines lines, Window parsed, int end, ExitRecord? rec, int stop, int towerStart, bool toolchangeEnd = false)
    {
        if (rec is { Spiral: true })
        {
            for (int k = end + 1; k < stop; k++)
            {
                Line l = parsed[k];
                switch (l.Kind)
                {
                    case LineKind.Unknown:
                        Fail("unrecognised command before the first XY move after the EXCLUDE_OBJECT_END at line " + Where(lines, end) + ": line " + Where(lines, k) + " (" + l.Why + ")", "(ii)");
                        break;
                    case LineKind.End:
                        Fail("another EXCLUDE_OBJECT_END (line " + Where(lines, k) + ") before the first XY move after line " + Where(lines, end), "(iii)");
                        break;
                    case LineKind.Tool:
                        Fail("a tool change (line " + Where(lines, k) + ") before the first XY move after the EXCLUDE_OBJECT_END at line " + Where(lines, end), "(iii)");
                        break;
                }

                if (l.HasXy)
                {
                    return;
                }
            }

            return;
        }

        int retractAt = -1, zAt = -1, closeAt = -1;
        bool closed = false;
        for (int k = end + 1; k < stop && !closed; k++)
        {
            Line l = parsed[k];
            switch (l.Kind)
            {
                case LineKind.Neutral or LineKind.Start:
                    continue;
                case LineKind.Unknown:
                    Fail("unrecognised command before the first XY move after the EXCLUDE_OBJECT_END at line " + Where(lines, end) + ": line " + Where(lines, k) + " (" + l.Why + ")", "(ii)");
                    break;
                case LineKind.End:
                    Fail("another EXCLUDE_OBJECT_END (line " + Where(lines, k) + ") before the first XY move after line " + Where(lines, end), "(iii)");
                    break;
                case LineKind.Tool:
                    Fail("a tool change (line " + Where(lines, k) + ") before the first XY move after the EXCLUDE_OBJECT_END at line " + Where(lines, end), "(iii)");
                    break;
            }

            bool eChange = l.E is decimal ev && ev != 0;
            bool hasZ = l.Z is not null;
            if (!l.HasXy && !hasZ && !eChange)
            {
                continue; // 只带 F 或 E0：不移动、不改 E
            }

            if (!l.HasXy && !hasZ && l.E < 0 && retractAt < 0 && zAt < 0)
            {
                retractAt = k; // 原地回抽
                continue;
            }

            if (!l.HasXy && hasZ && !eChange && zAt < 0)
            {
                zAt = k; // 纯 Z（按效果：E 不变）
                continue;
            }

            bool liftXy = hasZ && (retractAt >= 0 || rec is { InSegmentRetractNm: not null }) && zAt < 0 && rec is { XyLiftFloorNm: long floor } && l.Z!.Value * 1_000_000m >= floor - ZToleranceNm;
            // 带 Z 而 Z 与其前的纯 Z 相同（不改 Z）：螺旋抬升贴边退化为竖直抬升时原版 travel_to_xyz 的写法。
            bool sameZ = hasZ && zAt >= 0 && parsed[zAt].Z == l.Z;
            if (l.HasXy && (!hasZ || liftXy || sameZ) && !eChange)
            {
                closed = true; // 结束区间的那条 XY（推迟抬升时为抬升空驶的第一点，带 Z、不低于出口层顶）
                closeAt = k;
                continue;
            }

            Fail(Describe(l, retractAt >= 0, zAt >= 0) + " at line " + Where(lines, k) + " after the EXCLUDE_OBJECT_END at line " + Where(lines, end), Clause(l, retractAt >= 0, zAt >= 0));
        }

        if (closed && retractAt < 0)
        {
            CheckRetractAfterXy(lines, parsed, end, closeAt, Math.Min(stop, towerStart));
        }

        // 逐件打印的打印结束出口记录了纯 Z 抬升（WriterSettings.ByObjectEndLift）：按记录核对，不按 (a) 拒。
        bool endLiftRecorded = rec is ExitRecord er && er.ZLine is int erz && zAt >= 0 && lines[zAt].Index == erz;
        if (!closed && zAt >= 0 && !toolchangeEnd && !endLiftRecorded)
        {
            Fail("the exit after line " + Where(lines, end) + " reaches the end of the print without an XY move but lifts Z (line " + Where(lines, zAt) + "); the print-end exit does not lift (3.9.2a item 3 (a))", "(iii)");
        }

        if (rec is not ExitRecord r)
        {
            return;
        }

        if (r.RetractLine is int want)
        {
            if (retractAt < 0 || lines[retractAt].Index != want)
            {
                Fail("the recorded in-place retract after the EXCLUDE_OBJECT_END at line " + Where(lines, end) + " is not where the exit grammar expects it", "inline");
            }

            decimal got = parsed[retractAt].E!.Value * 1_000_000m;
            decimal expected = -(decimal)(r.RetractNm ?? throw new InvalidOperationException("exit record has a retract line but no retract length"));
            if (Math.Abs(got - expected) > EToleranceNm)
            {
                Fail("the exit retract at line " + Where(lines, retractAt) + " writes E " + Dec(got / 1_000_000m) + " mm, recorded " + Dec(expected / 1_000_000m) + " mm", "inline");
            }
        }
        else if (retractAt >= 0)
        {
            Fail("an unrecorded retract (line " + Where(lines, retractAt) + ") follows the EXCLUDE_OBJECT_END at line " + Where(lines, end), "inline");
        }

        if (r.ZLine is int zLine)
        {
            if (zAt < 0 || lines[zAt].Index != zLine)
            {
                Fail("the recorded exit Z move after the EXCLUDE_OBJECT_END at line " + Where(lines, end) + " is not the single pure Z move before the first XY move", "(iii)");
            }

            decimal got = parsed[zAt].Z!.Value * 1_000_000m;
            decimal expected = r.ZNm ?? throw new InvalidOperationException("exit record has a Z line but no target Z");
            if (Math.Abs(got - expected) > ZToleranceNm)
            {
                Fail("the exit Z move at line " + Where(lines, zAt) + " goes to Z " + Dec(got / 1_000_000m) + " mm, recorded " + Dec(expected / 1_000_000m) + " mm", "(iii)");
            }
        }
        else if (zAt >= 0)
        {
            // 写出器写的出口纯 Z 都登记（含换层未登记抬升、写到新层层顶的那一行，B-2″）。
            Fail("a pure Z move (line " + Where(lines, zAt) + ") follows the EXCLUDE_OBJECT_END at line " + Where(lines, end) + " but no exit Z move was recorded", "(iii)");
        }
    }

    /// <summary>断言 (ii) 的尾段：出口没有回抽时，结束文法的那条 XY 之后继续扫，到下一个 START、<c>T</c> 行、结束模板或塔段 / 换刀块起点（<see
    /// cref="GcStream.TowerBlockStarts"/>）为止。其间第一条改变 E 的行若为负即失败；找到它之前遇到认不出的命令也失败。</summary>
    private static void CheckRetractAfterXy(WindowLines lines, Window parsed, int end, int closeAt, int tailStop)
    {
        for (int k = closeAt + 1; k < tailStop; k++)
        {
            Line l = parsed[k];
            if (l.Kind is LineKind.Start or LineKind.Tool)
            {
                return;
            }

            if (l.Kind == LineKind.Unknown)
            {
                Fail("unrecognised command after the exit's first XY move but before its first E change (line " + Where(lines, k) + ", " + l.Why + ") after the EXCLUDE_OBJECT_END at line " + Where(lines, end), "(ii)");
            }

            if (l.Kind == LineKind.Motion && l.E is decimal e && e != 0)
            {
                if (e < 0)
                {
                    Fail("the first E change after the EXCLUDE_OBJECT_END at line " + Where(lines, end) + " is a retract after an XY move (line " + Where(lines, k) + ")", "(ii)");
                }

                return;
            }
        }
    }

    private static int NextTowerStart(IReadOnlyList<int>? towerStarts, int end)
    {
        if (towerStarts is null)
        {
            return int.MaxValue;
        }

        foreach (int t in towerStarts)
        {
            if (t > end)
            {
                return t;
            }
        }

        return int.MaxValue;
    }

    /// <summary>不合出口文法的运动行的说明。</summary>
    private static string Describe(Line l, bool retracted, bool lifted)
    {
        bool eChange = l.E is decimal ev && ev != 0;
        if (l.HasXy && l.E < 0 && !retracted)
        {
            return "the exit retract must carry only E (wipe-style retract with XY)";
        }

        if (l.HasXy && l.Z is not null)
        {
            return "the first XY move also changes Z";
        }

        if (l.HasXy && eChange)
        {
            return "the first XY move carries E";
        }

        if (l.Z is not null && eChange)
        {
            return "a Z move that also changes E";
        }

        if (l.Z is not null)
        {
            return "more than one pure Z move before the first XY move";
        }

        if (l.E < 0)
        {
            return lifted ? "a retract after the exit Z move" : "a second retract before the first XY move";
        }

        return "an E increase before the first XY move";
    }

    // 出口回抽的次序类（带 XY 的回抽、尚未回抽而先有 Z 之后的回抽）归 (ii)，其余（第二次回抽、Z 与 XY 的次序等）归 (iii)。
    private static string Clause(Line l, bool retracted, bool lifted) =>
        !retracted && l.E < 0 && (l.HasXy || (l.Z is null && lifted)) ? "(ii)" : "(iii)";

    /// <summary>本检查用到的解析结果（<see cref="GcodeTextParser.Line"/> 的 Kind、HasXy、Z、E、Why；其余八个可空小数本检查不读，一行由约 200 字节减到 64 字节）。</summary>
    private readonly record struct Line(LineKind Kind, bool HasXy, decimal? Z, decimal? E, string? Why);

    private abstract class LineSource
    {
        public abstract int Count { get; }

        public abstract (int Index, long Handle, string Text) Next();

        public abstract string TextOf(long handle);
    }

    /// <summary>单元测试的文本行表。</summary>
    private sealed class ListSource(IReadOnlyList<(int Index, string Text)> lines) : LineSource
    {
        private int _next;

        public override int Count => lines.Count;

        public override (int Index, long Handle, string Text) Next()
        {
            int k = _next++;
            (int index, string text) = lines[k];
            return (index, k, text);
        }

        public override string TextOf(long handle) => lines[(int)handle].Text;
    }

    /// <summary>写出流按物理行序（宿主行 → 附属行）：游标顺序前进，文本读时按 ASCII 解码（同原先）。</summary>
    private sealed class StreamSource(GcStream stream, int count) : LineSource
    {
        private int _host;
        private int _after = -1;

        public override int Count => count;

        public override (int Index, long Handle, string Text) Next()
        {
            GcStreamLine l = stream.Lines[_host];
            while (_after + 1 > l.After.Count)
            {
                _host++;
                _after = -1;
                l = stream.Lines[_host];
            }

            int a = _after++;
            long handle = ((long)_host << 32) | (uint)(a + 1);
            return (a < 0 ? _host : -1, handle, TextOf(handle));
        }

        public override string TextOf(long handle)
        {
            GcStreamLine l = stream.Lines[(int)(handle >> 32)];
            int a = (int)(handle & 0xFFFFFFFF) - 1;
            return Encoding.ASCII.GetString(a < 0 ? l.Text : l.After[a]);
        }
    }

    /// <summary>
    /// 前看窗口：解析结果按下标 [<see cref="_base"/>, 已解析) 存在环形缓冲里；取下标时按需往后解析，<see cref="Release"/> 丢弃之前的行。
    /// </summary>
    private sealed class Window
    {
        private readonly LineSource _source;
        private GcodeTextParser.State _st;
        private Entry[] _ring = new Entry[64];
        private int _head;     // _base 所在的环形下标
        private int _count;    // 窗口内的行数
        private int _base;     // 窗口第一行的下标
        private int _parsed;   // 已解析的行数（含已丢弃与只解析不存的）

        public Window(LineSource source)
        {
            _source = source;
            Lines = new WindowLines(this);
        }

        public int Length => _source.Count;

        /// <summary>
        /// 窗口自身出错过：某行解析抛出、来源取行抛出或越窗访问（这些异常照原样向外传，不再续解析）。只有检查本身的失败才在报出之前把余下各行解析完。
        /// </summary>
        public bool Faulted { get; private set; }

        /// <summary>把余下未解析的行依次解析完、不存（同一状态接着传）：只在检查失败时用，使其后的解析错误照原先的次序先报。</summary>
        public void DrainParse()
        {
            while (_parsed < _source.Count)
            {
                (int _, long _, string text) = Next();
                Parse(text);
            }
        }

        private (int Index, long Handle, string Text) Next()
        {
            try
            {
                return _source.Next();
            }
            catch
            {
                Faulted = true;
                throw;
            }
        }

        private GcodeTextParser.Line Parse(string text)
        {
            try
            {
                GcodeTextParser.Line l = GcodeTextParser.Parse(text, ref _st);
                _parsed++;
                return l;
            }
            catch
            {
                Faulted = true;
                throw;
            }
        }

        public WindowLines Lines { get; }

        public Line this[int k] => At(k).Parsed;

        public int IndexOf(int k) => At(k).Index;

        public string TextOf(int k) => At(k).Text ?? _source.TextOf(At(k).Handle);

        /// <summary>丢弃下标 &lt; <paramref name="below"/> 的行（只丢已解析的）。</summary>
        public void Release(int below)
        {
            while (_count > 0 && _base < below)
            {
                _ring[_head] = default;
                _head = (_head + 1) % _ring.Length;
                _count--;
                _base++;
            }
        }

        private ref Entry At(int k)
        {
            if (k < _base || k >= _source.Count)
            {
                Faulted = true;
                throw new InvalidOperationException("exit-order window access outside the look-ahead window (D-PERF-004 section 5)");
            }

            while (k >= _base + _count)
            {
                (int index, long handle, string text) = Next();
                GcodeTextParser.Line l = Parse(text);
                if (_count == _ring.Length)
                {
                    var grown = new Entry[_ring.Length * 2];
                    for (int i = 0; i < _count; i++)
                    {
                        grown[i] = _ring[(_head + i) % _ring.Length];
                    }

                    _ring = grown;
                    _head = 0;
                }

                // 宿主为流的行不留字符串（失败信息时再解码）；单元测试的文本行照留。
                _ring[(_head + _count) % _ring.Length] = new Entry(index, handle, _source is ListSource ? text : null, new Line(l.Kind, l.HasXy, l.Z, l.E, l.Why));
                _count++;
            }

            return ref _ring[(_head + (k - _base)) % _ring.Length];
        }

        private record struct Entry(int Index, long Handle, string? Text, Line Parsed);
    }

    /// <summary>窗口里的行（流下标与文本），供失败信息与出口记录核对。</summary>
    private sealed class WindowLines(Window window)
    {
        public (int Index, string Text) this[int k] => (window.IndexOf(k), window.TextOf(k));
    }

    private static string Where(WindowLines lines, int k) =>
        (lines[k].Index >= 0 ? lines[k].Index : k).ToString(CultureInfo.InvariantCulture) + " ('" + lines[k].Text + "')";

    private static string Dec(decimal d) => d.ToString(CultureInfo.InvariantCulture);

    private static void Fail(string what, string clause) =>
        throw new InvalidOperationException("object segment exit check " + clause + " failed: " + what + " (S-GC-001 3.9.2a)");
}
