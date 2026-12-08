namespace SlicerNet.Core.Pipeline.Stages;

/// <summary>
/// P6r 填充后报告（阶段 65）：P6 之后、P7 之前的全局屏障，"先判后报"的报告点。只读运行记录（P5 / P6 动态兜底项等已记录的 R1），按单元键取最小者为主原因码，
/// 以"不支持"结束；不读任何槽位，不新增、删除或改写任何判定。运行到这里即说明 P5、P6 全部单元已返回、无安全拒绝。
/// </summary>
public sealed class PostInfillReportStage : StageBody
{
    public PostInfillReportStage()
        : base(StageIds.PostInfillReport)
    {
    }

    /// <summary>
    /// 只供测试关闭暂行动态兜底项的报告（<see cref="M4StageBodies.WithoutInterimDynamicFallbacks"/>；旁路记录照写）：关闭时不报，生产为 true。
    /// </summary>
    internal bool ReportDynamicFallbacks { get; init; } = true;

    public override void Execute(PipelineRun run)
    {
        System.ArgumentNullException.ThrowIfNull(run);
        run.ReportRecordedR1(_ => ReportDynamicFallbacks);
        run.Publish(this);
    }
}
