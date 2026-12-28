using System;
using System.Collections.Generic;
using SlicerNet.Core.Estimate;
using SlicerNet.Core.Model;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Pipeline.Warnings;

namespace SlicerNet.Core.Preview;

/// <summary>预览阶段（P10，阶段 100）的警告码静态登记表。</summary>
internal static class PrvWarnings
{
    /// <summary><c>;TYPE:</c> 取值不在序号表中，角色写 0；每种原文一次。</summary>
    public static readonly WarningCode UnknownRole = new("W-PRV-001", StageIds.Preview, "S-PRV-001 3.6.2");

    public static readonly WarningCode[] All = [UnknownRole];
}

/// <summary>
/// 阶段 100：P10 预览。读 P9 的 <see cref="EstimateOutput"/>（定稿字节、真实 ScanTrace、配置块输入）；物理头取配置块的生效映射
/// （缺失或不可解析时为未知，写 255，不套用估算侧的单耗材恒等）。产品在阶段 90 的基础上加上预览字节。
/// </summary>
public sealed class PreviewStage : StageBody
{
    public PreviewStage()
        : base(StageIds.Preview)
    {
    }

    public override void Execute(PipelineRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        EstimateOutput upstream = run.Upstream<EstimateOutput>(StageIds.Estimate);
        EstimateAssembly a = upstream.Assembly;
        EstimateConfig c = a.Config;
        int[]? heads = null;
        if (c.MapState == MapState.Present)
        {
            heads = new int[c.FilamentCount];
            for (int i = 0; i < heads.Length; i++)
            {
                heads[i] = c.Map!.ToolOf(new FilamentId(i)).Value;
            }
        }

        IReadOnlyList<byte[]> lines = LineView(a.Bytes);
        // 预览逐行推进 "Exporting the preview" 87–89（只用于显示）。
        Pipeline.SliceProgress.Band? progress = Pipeline.SliceProgress.Begin(Pipeline.SliceProgress.PreviewPercent, Pipeline.SliceProgress.PreviewTo + 1, Pipeline.SliceProgress.ExportingPreview, lines.Count);
        PreviewResult r = PreviewBuilder.Build(lines, new PreviewInputs(c.FilamentCount, c.HeadCount, heads, c.Diameter, c.ZOffset, c.HeadOffsets), a.Trace, progress: progress);
        foreach (string role in r.UnknownRoles)
        {
            run.StageWarnings.Warn(PrvWarnings.UnknownRole, default, Messages.MessageTable.Text("W-PRV-001", ("role", role)));
        }

        run.SetProducts(new RunProducts(a.Output, EstimateJson.Build(a), r.Bytes, a.LineMap) { TcoTowerJson = upstream.TcoTowerJson, TcoLane = upstream.TcoLane, TcoJob = upstream.TcoJob, TcoJobData = upstream.TcoJobData, ValidationGcode = a.ValidationBytes, OutputName = upstream.OutputName, OutputNamePattern = upstream.OutputNamePattern });
    }

    /// <summary>同 <see cref="Lines"/> 的只读视图：只存各行起点，按下标取行时才切出（同样的字节）；不先把全部行拷成数组。</summary>
    internal static IReadOnlyList<byte[]> LineView(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        int n = 0;
        foreach (byte b in bytes)
        {
            if (b == (byte)'\n')
            {
                n++;
            }
        }

        var ends = new int[n];
        n = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == (byte)'\n')
            {
                ends[n++] = i;
            }
        }

        return new Sliced(bytes, ends);
    }

    private sealed class Sliced(byte[] bytes, int[] ends) : IReadOnlyList<byte[]>
    {
        public int Count => ends.Length;

        public byte[] this[int index] => bytes[(index == 0 ? 0 : ends[index - 1] + 1)..ends[index]];

        public IEnumerator<byte[]> GetEnumerator()
        {
            for (int i = 0; i < ends.Length; i++)
            {
                yield return this[i];
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>定稿 G-code 按 LF 切行（不含末尾 LF 之后的空串），行号从 1 起与物理行号一致。</summary>
    internal static List<byte[]> Lines(byte[] bytes)
    {
        var lines = new List<byte[]>();
        int start = 0;
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == (byte)'\n')
            {
                lines.Add(bytes[start..i]);
                start = i + 1;
            }
        }

        return lines;
    }
}
