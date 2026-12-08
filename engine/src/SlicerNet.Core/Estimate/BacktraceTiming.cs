using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Estimate;

/// <summary>
/// 预热回扫的那次计时：插预热之前的写出流的物理行序（引用）与按标杆口径的计时结果。P9 的估时与它同一口径，两份文本只差温度解析插入或改写的
/// <c>M104</c> 行等不计时行，所以 P9 由它换算出最终流的计时（<see cref="Remap"/>）。核对不通过时返回 null，照现行路径重算。
/// </summary>
internal sealed record BacktraceTiming(GCode.GcStream Stream, List<GCode.GcLineRef> Pre, bool[] PreNeutral, TimeResult Time, int InitialFilament)
{
    /// <summary>
    /// 换算到最终流 <paramref name="pre"/>。两边除"中性行"之外的行须逐行同一引用、次序相同；中性行（空行、<c>M104 </c> 开头、<c>; removed M104</c>、
    /// <paramref name="markers"/> 内的不计时行）不推进时钟，时刻等于前一行；开打区按运动时钟，中性行同样取前一行的时刻。
    /// </summary>
    internal static TimeResult? Remap(BacktraceTiming bt, FinalLines pre)
    {
        ArgumentNullException.ThrowIfNull(bt);
        ArgumentNullException.ThrowIfNull(pre);
        TimeResult t = bt.Time;
        int n = bt.Pre.Count;
        if (t.Basis != TimeBasis.Benchmark || t.ElapsedAfter.Length != n || !ReferenceEquals(bt.Stream, pre.Stream))
        {
            return null;
        }

        var map = new int[n];
        Array.Fill(map, -1);
        var elapsed = new double[pre.Count];
        int i = 0;
        for (int j = 0; j < pre.Count; j++)
        {
            GCode.GcLineRef r = pre.Ref(j);
            while (i < n && bt.Pre[i] != r && bt.PreNeutral[i])
            {
                i++;
            }

            if (i < n && bt.Pre[i] == r)
            {
                map[i] = j;
                elapsed[j] = t.ElapsedAfter[i];
                i++;
            }
            else if (Neutral(pre.Bytes(j)) || pre.IsMarker(j))
            {
                elapsed[j] = j > 0 ? elapsed[j - 1] : 0;
            }
            else
            {
                return null;
            }
        }

        for (; i < n; i++)
        {
            if (!bt.PreNeutral[i])
            {
                return null;
            }
        }

        int startLines = t.StartRegionLines < n ? map[t.StartRegionLines] : pre.Count;
        if (startLines < 0)
        {
            return null;
        }

        // 开打区按运动时钟分配（同 TimeEstimator.Finish）：中性行与不计时行不推进时钟，已在上面取前一行的时刻，无需重分。

        TraceTable? trace = t.Trace.WithK(map);
        if (trace is null)
        {
            return null;
        }

        return new TimeResult
        {
            ElapsedAfter = elapsed,
            StartRegionLines = startLines,
            StartSequence = t.StartSequence,
            Motion = t.Motion,
            Restart = t.Restart,
            Dwell = t.Dwell,
            Toolchange = t.Toolchange,
            HeatWait = t.HeatWait,
            Preextrude = t.Preextrude,
            Macro = t.Macro,
            EndSequence = t.EndSequence,
            TowerMotion = t.TowerMotion,
            PreFirstLayerMotion = t.PreFirstLayerMotion,
            PlainComparable = t.PlainComparable,
            RestartCount = t.RestartCount,
            Layers = t.Layers,
            Toolchanges = t.Toolchanges,
            UnknownCommands = t.UnknownCommands,
            Trace = trace,
            Model = t.Model,
            Basis = t.Basis,
            ConfigScv = t.ConfigScv,
            ConfigToolchangeS = t.ConfigToolchangeS,
        };
    }

    // 空行：风扇重排挪走的行（GcStreamLine.Dropped）在 P9 的计时文本中是空行，回扫的文本中没有。
    internal static bool Neutral(ReadOnlySpan<byte> line) => line.Length == 0 || line.StartsWith("M104 "u8) || line.SequenceEqual("; removed M104"u8);
}
