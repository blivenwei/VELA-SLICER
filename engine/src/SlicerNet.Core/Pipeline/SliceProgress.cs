using System;
using System.Globalization;
using System.Threading;

namespace SlicerNet.Core.Pipeline;

/// <summary>一次切片进度：阶段文字与百分比，照原版 <c>PrintBase::set_status(percent, message)</c> 经桥交给 Worker 的那一对。<see cref="Layer"/> 为逐层阶段的层号（从 1
/// 起），其余阶段为 null。</summary>
/// <param name="Percent">百分比（原版取整数值，Worker 自己的三个阶段为 90 / 95 / 98）。</param>
/// <param name="Text">阶段文字，原版英文原文（不翻译）。</param>
/// <param name="Layer">逐层阶段的层号；不是逐层阶段为 null。</param>
public readonly record struct SliceProgressEvent(int Percent, string Text, int? Layer = null);

/// <summary>切片进度的上报口。接收方经 <see cref="Sink"/> 挂上（异步上下文内有效，流到工作线程；可能从多个线程同时调用，接收方须自行线程安全）；没挂时上报什么都不做。次序与百分比照原版〔Lix
/// <c>Print::process</c>、<c>Print::export_gcode</c>、<c>GCode::process_layers</c>〕；阶段内另按单元在两个原版锚点之间推进（<see cref="Band"/>）。</summary>
public static class SliceProgress
{
    /// <summary>当前切片的接收方；Worker 在调用引擎前挂上，结束后摘下。</summary>
    public static readonly AsyncLocal<Action<SliceProgressEvent>?> Sink = new();

    /// <summary>报一个阶段（不是逐层的）。</summary>
    public static void Report(int percent, string text) => Sink.Value?.Invoke(new SliceProgressEvent(percent, text));

    /// <summary>报 G-code 逐层阶段：<see cref="GcodeLayer"/>，层号从 1 起〔Lix GCode.cpp〕。百分比原版固定 80；本库随已写层数在
    /// <see cref="GcodeFrom"/>–<see cref="GcodeTo"/> − 1 之间走。</summary>
    public static void ReportGcodeLayer(int layer, int percent = GcodeFrom)
    {
        if (Sink.Value is { } sink)
        {
            sink(new SliceProgressEvent(percent, "Generating G-code: layer " + layer.ToString(CultureInfo.InvariantCulture), layer));
        }
    }

    /// <summary>阶段内区间：起点是原版在该步开头报的百分比，终点是下一步的锚点，区间内最高报到终点 − 1；没有区间的阶段为 null。</summary>
    internal static (int From, int To, string Text)? StageBand(int stageId) => stageId switch
    {
        StageIds.Slice => (5, PaintFrom, SlicingMesh),
        StageIds.Regions => (RegionUnitsFrom, 15, SlicingMesh), // P4 单元；其前的涂色分割报 PaintFrom–RegionUnitsFrom
        StageIds.Walls => (15, 25, GeneratingWalls),
        StageIds.Infill => (35, 50, GeneratingInfillToolpath), // P6 (C) 出线；(0)(A) 两段由 InfillStage 另开 25–34 的区间，(B) 结束报 34
        StageIds.PathOrder => (75, 80, OptimizingToolpath),
        _ => null,
    };

    internal const int PaintFrom = 7, RegionUnitsFrom = 13;

    internal const int InfillRegionsFrom = 25, InfillRegionsTo = 35;

    /// <summary>G-code 尾段的区间：逐层写出 <see cref="GcodeFrom"/>–<see cref="GcodeTo"/>；之后处理
    /// <see cref="WriterTailFrom"/>–<see cref="EstimatePercent"/>；P9 装配
    /// <see cref="EstimatePercent"/>–<see cref="PreviewPercent"/>；P10 预览 <see cref="PreviewPercent"/>–<see cref="PreviewTo"/>；收尾
    /// <see cref="CollectingPercent"/>（同 Worker 的 90）。</summary>
    internal const int GcodeFrom = 80, GcodeTo = 83, WriterTailFrom = 83, EstimatePercent = 85, PreviewPercent = 87, PreviewTo = 89;

    /// <summary>流水线出件之后、Worker 收尾之前：同 Worker 的 "Collecting slice results" 90。</summary>
    public const int CollectingPercent = 90;

    /// <summary>开一个阶段内区间：没挂接收方、总数不为正或区间内没有可报的值时返回 null（什么都不做）。</summary>
    internal static Band? Begin(int from, int to, string text, long total) =>
        Sink.Value is { } sink && total > 0 && to > from + 1 ? new Band(sink, from, to, text, total) : null;

    internal static long UnitWeight(Slicing.SliceUnitResult? unit)
    {
        long weight = 1;
        if (unit is null)
        {
            return weight;
        }

        foreach (Slicing.LayerRegion region in unit.Regions)
        {
            Geo.PolygonSet set = region.Compensated;
            weight += 200L * set.Count;
            for (int p = 0; p < set.Count; p++)
            {
                Geo.Polygon polygon = set[p];
                weight += polygon.Outer.Length;
                for (int h = 0; h < polygon.HoleCount; h++)
                {
                    weight += polygon.Hole(h).Length;
                }
            }
        }

        return weight;
    }

    /// <summary>
    /// 一段里程碑：把 [<paramref name="from"/>, <paramref name="to"/>) 的整数百分比按 0–1 的进度位置报出，只在变大时报。
    /// 没挂接收方或区间为空时为 null。单线程使用。
    /// </summary>
    internal static Milestones? BeginMilestones(int from, int to, string text) =>
        Sink.Value is not null && to > from ? new Milestones(from, to, text) : null;

    /// <summary><see cref="BeginMilestones"/> 的结果。</summary>
    internal sealed class Milestones(int from, int to, string text)
    {
        private int _reported = from - 1;

        public void At(double fraction)
        {
            int percent = Math.Min(to - 1, from + (int)((to - from) * Math.Clamp(fraction, 0, 1)));
            if (percent > _reported)
            {
                _reported = percent;
                Report(percent, text);
            }
        }

        public Band? Count(double f0, double f1, long total) =>
            Begin(from + (int)((to - from) * f0), from + (int)((to - from) * f1), text, total);
    }

    internal static Band? BeginStage(int stageId, long total) =>
        Sink.Value is not null && StageBand(stageId) is { } band ? Begin(band.From, band.To, band.Text, total) : null;

    /// <summary>阶段内区间计数器：可从多个线程同时 <see cref="Advance"/>；只在整数百分比变大时报一帧，所以一个区间最多报终点 − 起点 − 1 帧。只用于显示，不参与任何计算。</summary>
    internal sealed class Band
    {
        private readonly Action<SliceProgressEvent> _sink;
        private readonly int _from;
        private readonly int _to;
        private readonly string _text;
        private readonly long _total;
        private long _done;
        private int _reported;

        internal Band(Action<SliceProgressEvent> sink, int from, int to, string text, long total)
        {
            _sink = sink;
            _from = from;
            _to = to;
            _text = text;
            _total = total;
            _reported = from;
        }

        /// <summary>完成一个单元（权重 <paramref name="weight"/>，总数按同一口径）。</summary>
        public void Advance(long weight = 1)
        {
#pragma warning disable RS0030 // Interlocked 只用于进度计数（ADR-004 P7，审核清单 B7 允许；同 PipelineProgress）。
            long done = Interlocked.Add(ref _done, weight);
            int percent = (int)Math.Min(_to - 1, _from + ((_to - _from) * Math.Min(done, _total) / _total));
            int seen = Volatile.Read(ref _reported);
            while (percent > seen)
            {
                int previous = Interlocked.CompareExchange(ref _reported, percent, seen);
#pragma warning restore RS0030
                if (previous == seen)
                {
                    try
                    {
                        _sink(new SliceProgressEvent(percent, _text));
                    }
#pragma warning disable CA1031 // 进度上报失败不转为切片失败（显示用，同 PipelineRun.AnnounceStage）。
                    catch (Exception)
#pragma warning restore CA1031
                    {
                        // 只用于显示。
                    }

                    return;
                }

                seen = previous;
            }
        }
    }

    /// <summary>
    /// 包一层"只增不减"：锁内取本帧与已发最大值中较大者再交给 <paramref name="sink"/>，文字照原样；
    /// 原版本身的回退（71 之后的 70、填充之后的 40）显示为当时的最大值。<paramref name="sink"/> 在锁内调用，帧次序 = 百分比次序。
    /// </summary>
    public static Action<SliceProgressEvent> Monotonic(Action<SliceProgressEvent> sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        var gate = new object();
        int max = 0;
        return e =>
        {
            lock (gate)
            {
                max = Math.Max(max, e.Percent);
                sink(e with { Percent = max });
            }
        };
    }

    // —— 原版阶段表（文字原文、百分比）。G-code 两项由写出器报；其余由流水线报，次序以 Lix 源码为准。——

    /// <summary>"Slicing mesh"，5〔PrintObject::slice〕。</summary>
    public const string SlicingMesh = "Slicing mesh";

    /// <summary>"Generating walls"，15〔PrintObject::make_perimeters〕。</summary>
    public const string GeneratingWalls = "Generating walls";

    /// <summary>"Generating infill regions"，25〔PrintObject::prepare_infill〕。</summary>
    public const string GeneratingInfillRegions = "Generating infill regions";

    /// <summary>"Generating infill toolpath"，35〔PrintObject::infill〕。</summary>
    public const string GeneratingInfillToolpath = "Generating infill toolpath";

    /// <summary>"Checking support necessity"，50〔PrintObject::generate_support_material〕。</summary>
    public const string CheckingSupportNecessity = "Checking support necessity";

    /// <summary>"Z contouring"，40〔PrintObject::contour_z，Z 抗锯齿开着的物体〕；其后逐层 "Z contoured layer k/L (p%)"。</summary>
    public const string ZContouring = "Z contouring";

    /// <summary>"Generating support"，50〔PrintObject::generate_support_material：开了支撑且多于一层，或有筏〕。</summary>
    public const string GeneratingSupport = "Generating support";

    /// <summary>"Support: generate contact points"，56〔经典树 TreeSupport::generate，前后另有 55 / 60 / 65 / 70 "Generating support"〕。</summary>
    public const string SupportContactPoints = "Support: generate contact points";

    /// <summary>"Detect overhangs for auto-lift"，71〔Print::process〕（原版实测在 70 之前报出）。</summary>
    public const string DetectOverhangsForAutoLift = "Detect overhangs for auto-lift";

    /// <summary>"Generating skirt &amp; brim"，70〔Print.cpp〕。</summary>
    public const string GeneratingSkirtBrim = "Generating skirt & brim";

    /// <summary>"Optimizing toolpath"，75〔PrintObject.cpp，每个物体报三次〕。</summary>
    public const string OptimizingToolpath = "Optimizing toolpath";

    /// <summary>"Generating G-code"，80〔Print.cpp，桥带 result 时的文字〕：写出开始时报一次。</summary>
    public const string GeneratingGcode = "Generating G-code";

    /// <summary>"Exporting G-code"：P9 定稿装配〔照 Bambu GCode.cpp 写出最终文件时报的文字〕。</summary>
    public const string ExportingGcode = "Exporting G-code";

    /// <summary>"Generating G-code: layer {0}"，80，逐层〔GCode.cpp〕。</summary>
    public const string GcodeLayer = "Generating G-code: layer {0}";

    /// <summary>Worker 自己的三个阶段〔RC2 Worker WorkerHost.cs〕：引擎出件后 90、导出预览 95（请求带预览路径时）、提交输出 98。</summary>
    public const string CollectingSliceResults = "Collecting slice results", ExportingPreview = "Exporting the preview", SavingOutputFiles = "Saving the output files";
}
