using System;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Warnings;

namespace SlicerNet.Core.GCode;

/// <summary>阶段 90 的阶段体：**过渡装配，非 P9 实现**。读阶段 80 的 <see cref="GcStreamOutput"/>，只写首末 <c>M73 P0 R0</c> / <c>M73 P100 R0</c>，
/// 预计时间 <c>0s</c>，不估算任何时间，发 W-GC-030，写入产品：只有 G-code（<c>output.gcode</c>），
/// 估算与预览为 null，<see cref="RunProducts.InterimAssembly"/> 为真（build_info.json 记 <c>interim_assembly</c>）。
/// **仅供测试，生产路径不用**：工厂已在阶段 90 注册 <see cref="Estimate.EstimateStage"/>。</summary>
public sealed class InterimAssemblyStage : StageBody
{
    public InterimAssemblyStage()
        : base(StageIds.Estimate)
    {
    }

    public override void Execute(PipelineRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        GcStreamOutput p8 = run.Upstream<GcStreamOutput>(StageIds.Gcode);
        AssembledGcode assembled;
        try
        {
            assembled = InterimAssembly.Assemble(p8.Stream, p8.Facts);
        }
        catch (Exception) when (p8.Checks is not null)
        {
            p8.Checks.ThrowIfFailed(); // 同 EstimateStage：P8 的出口校验失败照原样报 P8
            throw;
        }

        p8.Checks?.ThrowIfFailed();
        (p8.Early as IDisposable)?.Dispose(); // 过渡装配不用提前消费

        // W-GC-030（每个作业一次）：没有估算时间。
        run.StageWarnings.Warn(GcWarnings.NoEstimatedTime, default, Messages.MessageTable.Text("W-GC-030"));
        run.SetProducts(new RunProducts(MoonrakerTail.Pad(assembled.Bytes), estimate: null, preview: null, assembled.LineMap, interimAssembly: true));
    }
}
