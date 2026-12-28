using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Globalization;
using SlicerNet.Core.GCode;
using SlicerNet.Core.Pipeline;

namespace SlicerNet.Core.Estimate;

/// <summary>阶段 90 发布给阶段 100 的输出：装配结果（定稿字节、ScanTrace、配置块输入）。</summary>
internal sealed record EstimateOutput(EstimateAssembly Assembly, string? TcoTowerJson = null, (string Input, string Plan)? TcoLane = null,
    IReadOnlyList<KeyValuePair<string, string>>? TcoJob = null, ToolChange.Report.TcoJobData? TcoJobData = null)
{
    /// <summary>照 <c>filename_format</c> 求出的输出文件名；没有时 null。</summary>
    public string? OutputName { get; init; }

    /// <summary>同一文件名，物体名处留字面 <c>{input_filename_base}</c>；没有时 null。</summary>
    public string? OutputNamePattern { get; init; }
}

/// <summary>阶段 90：P9 估算与装配，取代过渡实现 <see cref="InterimAssemblyStage"/>。失败一律按内部错误结束。<c>estimate.json</c> 目前只在内部测试中生成，对外仍 <c>--no-estimate</c>。</summary>
public sealed class EstimateStage : StageBody
{
    public EstimateStage()
        : base(StageIds.Estimate)
    {
    }

    public override void Execute(PipelineRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        GcStreamOutput p8 = run.Upstream<GcStreamOutput>(StageIds.Gcode);
        EstimateAssembly a;
        TcoTimeTable reportTable = run.TimeTable ?? TcoTimeTable.V0;
        ToolChange.Report.JobScan? jobScan = p8.Stream.JobReport is null ? null
            : new ToolChange.Report.JobScan { PreextrudeFirstRuns = reportTable.PreextrudeFirstRuns, PreextrudeFirstLength = reportTable.PreextrudeFirstLength };
        var early = p8.Early as EstimateFirstPass;
        try
        {
            // 定稿即通知：有监听者时，第二遍写成定稿字节就通知，校验与碰撞模拟与本阶段余下的工作并行。
            a = EstimateAssembler.Assemble(p8.Stream, p8.Facts, early, run.TimeTable, p8.Backtrace, jobScan, run.HasGcodeListener ? run.AnnounceGcode : null);
        }
        catch (Exception) when (p8.Checks is not null)
        {
            p8.Checks.ThrowIfFailed(); // P8 的出口校验失败时照原样报 P8（原顺序：P8 校验通过后才有本阶段）
            throw;
        }
        finally
        {
            early?.Dispose();
        }

        p8.Checks?.ThrowIfFailed(); // 汇合 P8 后台校验，之后才发布、写产品与警告
        if (!a.Ledger.Ledger.HeadsKnown)
        {
            run.StageWarnings.Warn(EstWarnings.HeadsUnknown, default, Messages.MessageTable.Text(
                "W-EST-001",
                ("state", a.Config.MapState.ToString()),
                ("elements", (a.Config.Map?.Count ?? 0).ToString(CultureInfo.InvariantCulture)),
                ("filaments", a.Config.FilamentCount.ToString(CultureInfo.InvariantCulture))));
        }

        // 分道塔作业数据（只在分道塔开关打开时）：与作业报告同一次扫描，旁听装配中按 TCO 时间模型的那次计时。只因调用方要而产出时成文失败不出数据，切片结果不受影响；文件（TcoLane）仍只在有开关行时交 CLI。
        (string Input, string Plan)? lane = null;
        if (p8.Stream.LaneReport is { } ctx && jobScan is not null && a.JobTime is { } laneTime)
        {
            if (p8.Stream.JobReportFiles)
            {
                lane = ToolChange.Lane.LaneReport.Build(ctx, jobScan, laneTime, reportTable);
            }
            else
            {
                try
                {
                    lane = ToolChange.Lane.LaneReport.Build(ctx, jobScan, laneTime, reportTable);
                }
#pragma warning disable CA1031 // 调用方要的附加数据失败不改变切片结果。
                catch (Exception)
#pragma warning restore CA1031
                {
                    lane = null;
                }
            }
        }

        // U1-TCO 作业报告：同一次扫描，行号与字节偏移对最终文件（去配置块、加行号之后；两者都只动可执行段之外的行或行首，计时行的行号不变）。
        // 文件只在有开关行时交 CLI；只因调用方要而产出时只交作业数据。
        ToolChange.Report.TcoJobData? job = null;
        if (p8.Stream.JobReport is { } jctx && jobScan is not null && a.JobTime is { } jobTime && a.FinalLine is { } finalLine)
        {
            if (p8.Stream.JobReportFiles)
            {
                job = ToolChange.Report.JobReport.Build(jctx, jobScan, jobTime, reportTable, finalLine, a.Output, lane);
            }
            else
            {
                // 只因调用方要而产出：成文失败时不出作业数据，切片结果不受影响（同计时失败）。
                try
                {
                    job = ToolChange.Report.JobReport.Build(jctx, jobScan, jobTime, reportTable, finalLine, a.Output, lane);
                }
#pragma warning disable CA1031 // 调用方要的附加数据失败不改变切片结果。
                catch (Exception)
#pragma warning restore CA1031
                {
                    job = null;
                }
            }
        }

        IReadOnlyList<KeyValuePair<string, string>>? jobFiles = p8.Stream.JobReportFiles ? job?.Files() : null;
        (string Input, string Plan)? laneFiles = p8.Stream.JobReportFiles ? lane : null;
        (string? outputName, string? outputPattern) = OutputNamesOf(run, a);
        run.Publish(new EstimateOutput(a, p8.Stream.TcoTowerJson, laneFiles, jobFiles, job) { OutputName = outputName, OutputNamePattern = outputPattern });
        // estimate.json 总是生成；是否交给调用方由 SliceRunner 按 WantEstimate 决定（对外仍 --no-estimate）。
        run.SetProducts(new RunProducts(a.Output, EstimateJson.Build(a), preview: null, a.LineMap) { TcoTowerJson = p8.Stream.TcoTowerJson, TcoLane = laneFiles, TcoJob = jobFiles, TcoJobData = job, ValidationGcode = a.ValidationBytes, OutputName = outputName, OutputNamePattern = outputPattern });
    }

    /// <summary>文件名模板的配置（正式装配给出；不给时不求文件名）。</summary>
    internal Config.ExpandedConfig? NameConfig { get; init; }

    /// <summary>文件名模板的物体与盘占位。</summary>
    internal Pipeline.OutputNameInputs? NameInputs { get; init; }

    /// <summary>文件名模板的 <c>version</c>（本引擎版本）。</summary>
    internal string NameVersion { get; init; } = string.Empty;

    /// <summary>文件名模板的时间变量（作业时间，与 G-code 头部同一时刻；官方取本地时间）。</summary>
    internal DateTime NameTime { get; init; }

    /// <summary>照官方 <c>Print::output_filename</c> 求文件名：统计取本次装配。求值失败出黄色 <c>W-NOTAPPLIED.filename_format</c>，返回 null（应用退回自己的缺省名）。
    /// 第二个是同一模板、物体名处留字面 <c>{input_filename_base}</c> 的结果，应用上传时填工程名（与原版不同，负责人 2026-12-27）。</summary>
    private (string? Name, string? Pattern) OutputNamesOf(Pipeline.PipelineRun run, EstimateAssembly a)
    {
        if (NameConfig is null || NameInputs is null)
        {
            return (null, null);
        }

        string user = Environment.GetEnvironmentVariable("USER") ?? Environment.GetEnvironmentVariable("USERNAME") ?? string.Empty;
        (string? name, string? error) = Pipeline.OutputFileName.Evaluate(NameConfig, NameInputs, a.Statistics, NameVersion, NameTime, user);
        if (error is not null)
        {
            run.StageWarnings.Warn(Config.ConfigWarnings.NotApplied, default, Messages.MessageTable.Text("W-NOTAPPLIED.filename_format", ("detail", error)));
        }

        string? pattern = name is null ? null
            : Pipeline.OutputFileName.Evaluate(NameConfig, NameInputs with { FirstObjectName = "{input_filename_base}" }, a.Statistics, NameVersion, NameTime, user).Name;
        return (name, pattern);
    }
}
