using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using SlicerNet.Core.GCode;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Pipeline.Warnings;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Estimate;

/// <summary>装配记录：插入的 M73 行号与尾部首行；<paramref name="M73Disabled"/> 为真时不插 M73（<c>disable_m73</c>）。</summary>
internal sealed record AssemblyRecord(IReadOnlyList<long> M73Lines, long TailStart, bool M73Disabled = false)
{
    /// <summary>插入的 <c>M73 C</c>（到下一次停顿的分钟数）的物理行号（从 1 起），不计入 <see cref="M73Lines"/>。</summary>
    public IReadOnlyList<long> StopLines { get; init; } = [];
}

/// <summary>
/// P9 的装配结果。<paramref name="Firmware"/>：S7 打开时的固件口径结果（<c>estimate.json</c> 的总时长与首层时长取它），关闭时 null。
/// </summary>
internal sealed record EstimateAssembly(
    byte[] Bytes, LineMap LineMap, AssemblyRecord Record, EstimateConfig Config, LedgerScan Ledger, TimeResult Time, ScanTrace Trace, TimeResult? Firmware = null,
    TimeResult? LaneTime = null)
{
    /// <summary>文件名模板用的打印统计：与尾部统计段同一账本、同一估时文字，不取整。</summary>
    internal Pipeline.OutputStatistics? Statistics { get; init; }

    /// <summary>计时行下标 → <see cref="Bytes"/> 的物理行号（从 1 起；插入的 <c>M73</c> 之后），作业报告的行号与字节偏移用。</summary>
    internal long[]? FinalLine { get; init; }

    private byte[]? _output;

    private byte[]? _validation;

    /// <summary>
    /// 交给调用方的 G-code 字节，照原版次序：<c>gcode_skip_config_block</c> = 1 时去掉配置块，<c>gcode_add_line_number</c> = 1 时再逐行加行号；两者都关时即 <see cref="Bytes"/>。
    /// 估时、预览与行号映射都按 <see cref="Bytes"/>（加行号不改行数；去掉配置块不动可执行行的行号）。最后按 U1 主机读文件尾的方式补齐末行（<see cref="GCode.MoonrakerTail"/>）。
    /// </summary>
    public byte[] Output => _output ??= OutputOf(Bytes, Config);

    /// <summary>校验器读的字节：去掉了配置块时为未去掉的 <see cref="Bytes"/>（照样加行号），否则 null（校验 <see cref="Output"/>）。校验器与原版一样只收带配置块的文件。</summary>
    public byte[]? ValidationBytes => Config.SkipConfigBlock ? _validation ??= Numbered(Bytes, Config) : null;

    /// <summary><see cref="Output"/> 的求法（定稿即通知时在装配中先求）。</summary>
    internal static byte[] OutputOf(byte[] bytes, EstimateConfig config) =>
        GCode.MoonrakerTail.Pad(Numbered(config.SkipConfigBlock ? GCode.ConfigBlock.Strip(bytes) : bytes, config));

    /// <summary><see cref="ValidationBytes"/> 的求法（同上）。</summary>
    internal static byte[]? ValidationOf(byte[] bytes, EstimateConfig config) => config.SkipConfigBlock ? Numbered(bytes, config) : null;

    /// <summary>给定装配中已求出的 <see cref="Output"/> 与 <see cref="ValidationBytes"/>：之后两者返回这两个数组本身，交出的产品与已通知的字节是同一引用。</summary>
    internal EstimateAssembly WithDerived(byte[]? output, byte[]? validation)
    {
        _output ??= output;
        _validation ??= validation;
        return this;
    }

    private static byte[] Numbered(byte[] text, EstimateConfig config) => config.LineNumbers ? GCode.LineNumbers.Apply(text) : text;
}

/// <summary>
/// P9 的两遍装配：第一遍对未插入 <c>M73</c> 的物理行序求账本与时间；第二遍写出并插入 <c>M73</c>、预计时间与尾部统计段；之后出口自检与 ScanTrace 行字节断言。
/// 任何一项不成立都抛内部错误，不写出。
/// </summary>
internal static class EstimateAssembler
{
    private const string ExecEnd = "; EXECUTABLE_BLOCK_END";

    /// <summary>
    /// 装配。<paramref name="finalized"/> 非 null 时，第二遍写成定稿字节后（出口自检之前）以交给调用方的字节与校验器读的字节调用一次；之后仍可能抛出。
    /// </summary>
    public static EstimateAssembly Assemble(
        GcStream stream, GcStreamFacts facts, EstimateFirstPass? early = null, TcoTimeTable? timeTable = null, BacktraceTiming? backtrace = null, ToolChange.Lane.LaneReport.Scan? laneScan = null,
        Action<byte[], byte[]?>? finalized = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(facts);
        FilamentMap effective = facts.EffectiveMap ?? throw new InvalidOperationException("P9 needs GcStreamFacts.EffectiveMap (ADR-042 D3)");

        // 提前消费：与最终流逐行核对引用，相同才沿用其物理行序、解码文本与（配置块相同时）账本、估时。
        FirstPassProducts? fp = early?.TryTake(stream);

        // 第一遍的行序（k）与宿主下标：定稿写出流上的只读视图，不复制行、不先解码。提前消费的行序已与最终流逐行核对相同。
        var pre = new FinalLines(stream);
        IReadOnlyList<string> text = pre.Text;

        // 配置块（与独立运行同一条路径），并与 P8 的事实互相核对（统计参数同源）。
        Dictionary<string, string> keys = EstimateConfig.ReadKeys(text) ?? throw new EstimateInputException("the G-code has no config block");
        EstimateConfig config = EstimateConfig.FromKeys(keys);
        if (config.MapState == MapState.Present ? !ConfigBlockMap.SameAs(config.Map!, effective) : config.FilamentCount >= 2 || config.MapState == MapState.Unparsable)
        {
            throw new InvalidOperationException("config block filament_map does not match GcStreamFacts.EffectiveMap (ADR-042 D3)");
        }

        CheckStats(config, facts);

        // 第二次估时（S7 固件口径；作业数据另计的 laneTime）只读行视图与配置块得出的输入、不读第一遍的结果：核对配置块通过后即在后台起跑，与第一遍并行。
        // shown 在第一遍之后的原位置汇合（第一遍先抛的照原样先抛）；laneTime 失败为 null，在返回前汇合。
        // S7：M73 的位置照现行口径定，数值、预计时间与尾部总时长改用固件口径〔原版：定稿后原位改写数值，不增删行〕；S8 标记行照常计时（原版 S7 在最终文件上计时）。
        // estimate.json 的总时长、首层时长与预览摘要总时长取固件口径，其余分项仍为现行口径〔源码 TimeExport.cpp 只换 modes[Normal].time 与 prepare_time〕。
        // 分道塔作业数据按 TCO 表计时（没有表取内置 v0）；失败时不出作业数据（不影响写出）。估时输入若抛出则不起跑，到原位置再抛。
        TimeInputs? tcoInputs = null;
        System.Runtime.ExceptionServices.ExceptionDispatchInfo? inputsError = null;
        try
        {
            tcoInputs = TimeInputsOf(config, facts.InitialFilament.Value) with { Basis = TimeBasis.TcoTable, Table = timeTable };
        }
#pragma warning disable CA1031 // 在原位置重抛（AssembleAfterConfig），这里只记下。
        catch (Exception e)
#pragma warning restore CA1031
        {
            inputsError = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e);
        }

        bool shareLane = laneScan is not null && stream.TimeModel && timeTable is not null;
        System.Threading.Tasks.Task<TimeResult>? shownTask = stream.TimeModel && tcoInputs is not null
            ? System.Threading.Tasks.Task.Run(() => TimeEstimator.Run(text, tcoInputs, shareLane ? laneScan!.Observe : null))
            : null;
        System.Threading.Tasks.Task<TimeResult?>? laneTask = laneScan is not null && !shareLane && tcoInputs is not null
            ? System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    return (TimeResult?)TimeEstimator.Run(text, tcoInputs with { Table = timeTable ?? TcoTimeTable.V0 }, laneScan.Observe);
                }
#pragma warning disable CA1031 // 原版 JobReport 的计时失败不出作业数据；切片结果不受影响。
                catch (Exception)
#pragma warning restore CA1031
                {
                    return null;
                }
            })
            : null;
        bool joined = false;
        try
        {
            EstimateAssembly result = AssembleAfterConfig(stream, facts, fp, pre, text, keys, config, backtrace, inputsError, shownTask, laneTask, shareLane, finalized);
            joined = true;
            return result;
        }
        finally
        {
            if (!joined)
            {
                // 中途抛出：等后台估时结束，结果与异常一并丢弃（不留后台任务；照原顺序报的是先抛的那个错误）。
                WaitQuietly(shownTask);
                WaitQuietly(laneTask);
            }
        }
    }

    private static void WaitQuietly(System.Threading.Tasks.Task? task)
    {
        if (task is null)
        {
            return;
        }

        try
        {
            task.Wait();
        }
        catch (AggregateException)
        {
            // 丢弃。
        }
    }

    /// <summary>核对配置块之后的装配（第一遍、汇合第二次估时、第二遍、出口自检）；后台估时由 <see cref="Assemble"/> 起跑与兜底等待。</summary>
    private static EstimateAssembly AssembleAfterConfig(
        GcStream stream, GcStreamFacts facts, FirstPassProducts? fp, FinalLines pre, IReadOnlyList<string> text, Dictionary<string, string> keys, EstimateConfig config,
        BacktraceTiming? backtrace, System.Runtime.ExceptionServices.ExceptionDispatchInfo? inputsError, System.Threading.Tasks.Task<TimeResult>? shownTask,
        System.Threading.Tasks.Task<TimeResult?>? laneTask, bool shareLane, Action<byte[], byte[]?>? finalized)
    {
        int[] firstK = pre.FirstK;
        LedgerScan ledger;
        TimeResult time;
        if (fp is not null && SameKeys(keys, fp.ConfigKeys))
        {
            // 提前算得：按现行顺序报错（账本先，其后断言，最后估时）。
            if (fp.LedgerError is { } le)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(le).Throw();
            }

            ledger = fp.Ledger!;
            CheckPreToolOwner(ledger, facts);
            if (fp.TimeError is { } te)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(te).Throw();
            }

            time = fp.Time!;
        }
        else
        {
            if (fp is not null)
            {
                EstimateFirstPass.CountFallback(); // 配置块与提前交出的不同：照现行路径重算
            }

            // 预热回扫已对插预热之前的流按同一口径计时：核对通过即换算沿用，不再计时。
            TimeResult? reused = backtrace is not null && backtrace.InitialFilament == facts.InitialFilament.Value ? BacktraceTiming.Remap(backtrace, pre) : null;
            (ledger, time) = ScanAndTime(pre, pre.TimingText, config, facts, reused);
        }

        inputsError?.Throw(); // 估时输入的错误：原位置
        Pipeline.SliceProgress.Report(Pipeline.SliceProgress.EstimatePercent + 1, Pipeline.SliceProgress.ExportingGcode); // 第一遍（账本与估时）完成，其后写定稿字节（只用于显示）

        // 汇合 S7 的固件口径计时（原位置：第一遍之后；其异常原样重抛）。
        TimeResult? laneTime = null;
        TimeResult shown = time;
        if (shownTask is not null)
        {
            shown = shownTask.GetAwaiter().GetResult();
            laneTime = shareLane ? shown : null;
        }

        // 第二遍：写出。
        (int first, int last) = Anchors(stream);
        double total = time.Total;
        double totalRounded = Math.Floor(total + 0.5);   // 中点向 +∞（total ≥ 0）
        double shownTotal = shown.Total;
        double shownRounded = Math.Floor(shownTotal + 0.5);
        // 写出行序只记插入行（M73、M73 C）与其位置，不收全部行的引用：先定插入与行号，再求总长、一次分配、按序拷入。
        long physical = 0;
        var inserted = new List<(long Before, byte[] Text)>();
        var finalLine = new long[pre.Count];
        var map = new long[stream.Lines.Count];
        var unwritten = new bool[stream.Lines.Count];
        var m73 = new List<long>();
        var m73Stop = new List<long>();
        (int P, long R)? previous = null;
        StopPlan stops = StopPlan.Of(stream, firstK, time, shown);

        // 位置按现行口径的 (p, r) 是否变化定；写出的数值为 S7 的固件口径（S7 关闭时两者相同）。
        void WriteM73(int p, long r, int shownP, long shownR)
        {
            previous = (p, r);
            if (config.DisableM73)
            {
                return; // disable_m73：原版各处 M73 都不写
            }

            inserted.Add((physical, Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"M73 P{shownP} R{shownR}"))));
            physical++;
            m73.Add(physical);
        }

        void WriteStop(string? line)
        {
            if (line is not null)
            {
                inserted.Add((physical, Encoding.ASCII.GetBytes(line)));
                physical++;
                m73Stop.Add(physical);
            }
        }

        long size = 0;
        GcStream.LineList lines = stream.Lines;
        for (int i = 0; i < lines.Count; i++)
        {
            GcStreamLine l = lines[i];
            if (i == last)
            {
                WriteM73(100, 0, 100, 0);                                 // 序 6a：紧接 ; EXECUTABLE_BLOCK_END 之前
            }

            if (!l.Dropped)
            {
                physical++; // 风扇重排挪走的行不写
                size += l.Text.Length + 1;
            }

            map[i] = Math.Max(1, physical);
            unwritten[i] = l.Dropped;
            int k = firstK[i];
            finalLine[k] = physical;
            if (i == first)
            {
                WriteM73(0, (long)Math.Floor(totalRounded / 60), 0, (long)Math.Floor(shownRounded / 60));   // 序 3a
                WriteStop(stops.AtHeader(i, config.DisableM73));
            }
            else if (l.IsMotion && i > first && i < last)
            {
                if (total > 0)
                {
                    (int p, long r) = Progress(time.ElapsedAfter[k], total);
                    if (previous is not (int pp, long rr) || pp != p || rr != r)
                    {
                        (int sp, long sr) = ReferenceEquals(shown, time) ? (p, r) : shownTotal > 0 ? Progress(shown.ElapsedAfter[k], shownTotal) : (0, 0);
                        WriteM73(p, r, sp, sr);
                    }
                }

                WriteStop(stops.AtMotion(i, config.DisableM73));
            }

            IReadOnlyList<byte[]> after = l.After;
            for (int a = 0; a < after.Count; a++)
            {
                physical++;
                size += after[a].Length + 1;
                finalLine[k + 1 + a] = physical;
            }
        }

        foreach ((long _, byte[] t) in inserted)
        {
            size += t.Length + 1;
        }

        long tailStart = physical + 1;
        string tail = FilamentTail.Render(ledger.Ledger, Stats(config), facts.TotalLayers, Duration(shownTotal), Duration(FirstLayerSeconds(shown)), facts.OmitToolchangeTotal);
        byte[] tailBytes = Encoding.ASCII.GetBytes(tail);

        // 一次分配成品（各行加 LF，再接尾部统计段）。
        size += tailBytes.Length;
        var bytes = new byte[checked((int)size)];
        int at = 0;
        long written = 0;
        int next = 0;
        void Put(ReadOnlySpan<byte> line)
        {
            line.CopyTo(bytes.AsSpan(at));
            at += line.Length;
            bytes[at++] = (byte)'\n';
            written++;
        }

        void PutInserted()
        {
            while (next < inserted.Count && inserted[next].Before == written)
            {
                Put(inserted[next++].Text);
            }
        }

        for (int i = 0; i < lines.Count; i++)
        {
            GcStreamLine l = lines[i];
            PutInserted();
            if (!l.Dropped)
            {
                Put(l.Text);
            }

            PutInserted();
            IReadOnlyList<byte[]> after = l.After;
            for (int a = 0; a < after.Count; a++)
            {
                Put(after[a]);
            }
        }

        PutInserted();
        if (next != inserted.Count || written != physical)
        {
            throw new InvalidOperationException("assembly placed the inserted M73 lines inconsistently");
        }

        tailBytes.CopyTo(bytes, at);

        // 定稿即通知：交给调用方的字节与校验器读的字节此后不再改动（出口自检、Rebase、作业报告、预览都只读）。
        byte[]? output = null;
        byte[]? validation = null;
        if (finalized is not null)
        {
            output = EstimateAssembly.OutputOf(bytes, config);
            validation = EstimateAssembly.ValidationOf(bytes, config);
            finalized(output, validation);
        }

        var record = new AssemblyRecord(m73, tailStart, config.DisableM73) { StopLines = m73Stop };
        var lineMap = new LineMap(map, unwritten);

        AssemblyCheck.Run(bytes, record, stream, lineMap);
        ScanTrace trace = Rebase(time, finalLine, bytes, pre, shownTotal, physical); // B-1
        if (laneTask is not null)
        {
            laneTime = laneTask.GetAwaiter().GetResult(); // 作业数据另计的那次（失败为 null，不抛）
        }

        (double lengthMm, double volumeMm3, double weightG, double cost) = FilamentTail.Totals(ledger.Ledger, Stats(config));
        var statistics = new Pipeline.OutputStatistics(Duration(shownTotal), lengthMm, volumeMm3, weightG, cost, facts.HasWipeTower ? facts.TemplateToolchanges : 0, facts.InitialFilament.Value);
        return new EstimateAssembly(bytes, lineMap, record, config, ledger, time, trace, stream.TimeModel ? shown : null, laneTime) { FinalLine = finalLine, Statistics = statistics }.WithDerived(output, validation);
    }

    /// <summary>中间行 <c>M73</c> 的 (P, R)：P 截断且不到 100（原版同样只在末条出现 P100）；R 照原版先求剩余秒数再舍入成整分钟，⌊(T − t + 0.5)/60⌋。</summary>
    private static (int P, long R) Progress(double elapsed, double total)
    {
        double t = Math.Min(elapsed, total);
        return (Math.Min((int)Math.Floor(100 * t / total), 99), Math.Max(0, (long)Math.Floor((total - t + 0.5) / 60)));
    }

    /// <summary>预计首层时长：现行口径为开打区的运动耗时；S7 为第一层到第二层的时长，只有一层时为总时长减第一层起点，没有层时为 0。</summary>
    internal static double FirstLayerSeconds(TimeResult t) =>
        t.Basis != TimeBasis.TcoTable ? t.PreFirstLayerMotion
        : t.Layers.Count == 0 ? 0
        : t.Layers.Count == 1 ? t.Total - t.Layers[0].Start
        : t.Layers[0].Duration;

    /// <summary>预计时间的 <c>[Nd ][Nh ][Nm ]Ns</c>：自最高非零段起写，低位段为 0 也写，秒截断。不足 1 分钟且不超过 1 秒时照原版写定点 6 位小数加 <c>s</c>（get_time_dhms）。</summary>
    internal static string Duration(double seconds)
    {
        long s = (long)seconds;
        long d = s / 86400, h = s / 3600 % 24, m = s / 60 % 60, sec = s % 60;
        var sb = new StringBuilder();
        if (d > 0)
        {
            sb.Append(d.ToString(CultureInfo.InvariantCulture)).Append("d ");
        }

        if (d > 0 || h > 0)
        {
            sb.Append(h.ToString(CultureInfo.InvariantCulture)).Append("h ");
        }

        if (d > 0 || h > 0 || m > 0)
        {
            sb.Append(m.ToString(CultureInfo.InvariantCulture)).Append("m ");
        }
        else if (seconds <= 1)
        {
            Span<byte> buf = stackalloc byte[NumberFormatter.MaxExactLength];
            int n = NumberFormatter.FormatDoubleExact(Math.Max(0, seconds), 6, buf, new NumberFormatOptions(trimTrailingZeros: false));
            return Encoding.ASCII.GetString(buf[..n]) + "s";
        }

        return sb.Append(sec.ToString(CultureInfo.InvariantCulture)).Append('s').ToString();
    }

    /// <summary>草稿条目的 k 换算为定稿行号；每个条目指向的定稿行字节必须等于第一遍的那一行。<paramref name="totalSeconds"/> 为预览摘要的总时长（S7 打开时取固件口径）。</summary>
    private static ScanTrace Rebase(TimeResult time, long[] finalLine, byte[] bytes, FinalLines pre, double totalSeconds, long physicalLines)
    {
        // 行起点表：按物理行数一次定长（尾部统计段的行另计）。
        var starts = new List<int>(checked((int)physicalLines + 64)) { 0 };
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == (byte)'\n')
            {
                starts.Add(i + 1);
            }
        }

        TraceTable entries = time.Trace;
        var lines = new long[entries.Count];
        for (int n = 0; n < entries.Count; n++)
        {
            int k = entries.KAt(n);
            long line = finalLine[k];
            int s = starts[(int)line - 1], end = starts[(int)line] - 1;
            if (!bytes.AsSpan(s, end - s).SequenceEqual(pre.Bytes(k)))
            {
                throw new InvalidOperationException("scan trace entry does not point at its command in the final G-code (B-1)");
            }

            int layer = entries.LayerAt(n);
            _ = layer == 0 ? time.StartSequence : time.Layers[layer - 1].Duration; // 同原先逐条求层时长的位置（层号越界照原样在此报错）
            lines[n] = line;
        }

        return new ScanTrace(entries, lines, time.StartSequence, time.Layers, totalSeconds);
    }

    private static (int First, int Last) Anchors(GcStream stream)
    {
        int first = -1, last = -1;
        for (int i = 0; i < stream.Lines.Count; i++)
        {
            GcStreamLine l = stream.Lines[i];
            if (l.Section == StreamSection.Header)
            {
                first = i;
            }
            else if (l.Section == StreamSection.Trailer && last < 0)
            {
                last = i;
            }

            if (l.Origin == LineOrigin.Engine && AssemblyGrammar.IsM73(l.Text))
            {
                throw new InvalidOperationException("the engine must not write M73 into the command stream (S-GC-000 3.3.10)");
            }
        }

        if (first < 0 || last <= first || Encoding.UTF8.GetString(stream.Lines[last].Text) != ExecEnd)
        {
            throw new InvalidOperationException("command stream lacks the M73 anchors (header end / executable block end)");
        }

        return (first, last);
    }

    /// <summary>估时的输入（与提前消费同一构造）。</summary>
    internal static TimeInputs TimeInputsOf(EstimateConfig config, int initialFilament)
    {
        ArgumentNullException.ThrowIfNull(config);
        IReadOnlyList<int?> heads = config.HeadsOf();
        return new TimeInputs(config.FilamentCount, config.HeadCount, ScannerHeads(heads), initialFilament,
            Basis: TimeBasis.Benchmark, ConfigScv: config.JerkX, ConfigToolchangeS: config.ToolChangeTime);
    }

    /// <summary>现行第一遍的账本扫描与估时：估时在后台先跑，账本照原位置扫描与断言（断言失败时照原样先报，估时结果丢弃）。<paramref name="text"/> 为计时视图（不计时行已屏蔽）。</summary>
    private static (LedgerScan Ledger, TimeResult Time) ScanAndTime(FinalLines pre, IReadOnlyList<string> text, EstimateConfig config, GcStreamFacts facts, TimeResult? reused = null)
    {
        TimeInputs timeInputs = TimeInputsOf(config, facts.InitialFilament.Value);
        System.Threading.Tasks.Task<TimeResult> timeTask = reused is not null ? System.Threading.Tasks.Task.FromResult(reused) : System.Threading.Tasks.Task.Run(() => TimeEstimator.Run(text, timeInputs));
        LedgerScan ledger;
        try
        {
            ledger = LedgerScanner.Scan(pre, config.LedgerInputs(facts.InitialFilament.Value));
            CheckPreToolOwner(ledger, facts);
        }
        catch
        {
            try
            {
                timeTask.Wait();
            }
            catch (AggregateException)
            {
                // 账本先失败：照原顺序报账本的错误，估时的结果与错误一并丢弃。
            }

            throw;
        }

        try
        {
            return (ledger, timeTask.Result);
        }
        catch (AggregateException ae) when (ae.InnerExceptions.Count == 1)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ae.InnerExceptions[0]).Throw();
            throw;
        }
    }

    /// <summary>窄断言：只有这种情况下按文本归属会偏离"初始工具"。</summary>
    private static void CheckPreToolOwner(LedgerScan ledger, GcStreamFacts facts)
    {
        if (ledger.HasPreToolExtrusion && (ledger.FirstTool ?? 0) != facts.InitialFilament.Value)
        {
            throw new InvalidOperationException("extrusion before the first T, and the first T differs from the initial filament");
        }
    }

    private static bool SameKeys(Dictionary<string, string> a, Dictionary<string, string> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        foreach (KeyValuePair<string, string> kv in a)
        {
            if (!b.TryGetValue(kv.Key, out string? v) || !string.Equals(v, kv.Value, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private static int[] ScannerHeads(IReadOnlyList<int?> heads)
    {
        var r = new int[heads.Count];
        for (int i = 0; i < r.Length; i++)
        {
            r[i] = heads[i] ?? -1;   // −1：该耗材头号未知（扫描器的 HeadOf 返回 null）
        }

        return r;
    }

    private static FilamentStatsInfo[] Stats(EstimateConfig c)
    {
        var s = new FilamentStatsInfo[c.FilamentCount];
        for (int i = 0; i < s.Length; i++)
        {
            s[i] = new FilamentStatsInfo(c.Diameter[i], c.Density[i], c.Cost[i]);
        }

        return s;
    }

    /// <summary>配置块的统计参数与 P8 的事实逐项相同（同源核对；不同即内部错误）。</summary>
    private static void CheckStats(EstimateConfig c, GcStreamFacts facts)
    {
        if (facts.Filaments.Count != c.FilamentCount)
        {
            throw new InvalidOperationException("filament count differs between the config block and GcStreamFacts");
        }

        for (int i = 0; i < c.FilamentCount; i++)
        {
            FilamentStatsInfo f = facts.Filaments[i];
            if (f.DiameterMm != c.Diameter[i] || f.Density != c.Density[i] || f.Cost != c.Cost[i])
            {
                throw new InvalidOperationException("filament statistics parameters differ between the config block and GcStreamFacts");
            }
        }
    }
}
