using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using SlicerNet.Core;
using SlicerNet.Core.Config;
using SlicerNet.Core.GCode;
using SlicerNet.Core.Mdl.ThreeMf.Write;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker;

/// <summary>
/// 场景校验里要切片管线中间结果的项：多头层高的逐区域告警（W-RLH-*，原版 Print::validate 逐对象循环里 extruder_layer_height 一段
/// 〔照 Lix Print.cpp〕）。照会话切片的同一份输入——owned 3MF（只含几何）加会话配置 JSON（同 <c>configuration</c> 的应答）——
/// 执行到 P3，取按区域合层的 validate 告警。只在有头设了首选层高时由 <see cref="SceneValidation"/> 调用；任何失败都只是不带告警，不改变校验结果。
/// </summary>
internal static class SessionEngineChecks
{
    /// <summary>（对象下标，消息），对象下标同 <see cref="DocumentState.Objects"/>（owned 3MF 按会话对象次序写出，P1 的工程物体序号即会话下标）。</summary>
    public static IReadOnlyList<(int Object, string Message)> RegionHeightWarnings(DocumentState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        DirectoryInfo? dir = null;
        try
        {
            dir = Directory.CreateTempSubdirectory("slicecore-validate-");
            string model = Path.Combine(dir.FullName, "model.3mf");
            ThreeMfPackageWriter.Write(DecalDerivation.Refresh(state), DocumentSessionHost.StagingGenerator, model, PartPolicyTable.Geometry(), null, replaceExisting: false,
                stageAsThreeMf: false, System.IO.Compression.CompressionLevel.Fastest, CancellationToken.None, PackageUse.EngineOnly);
            byte[] bytes = File.ReadAllBytes(model);
            string full = EngineInfo.Version;
            int plus = full.IndexOf('+', StringComparison.Ordinal);
            var task = new GcodeTaskInputs(DateTime.UnixEpoch, EngineInfo.Name, plus < 0 ? full : full[..plus], plus < 0 ? string.Empty : full[(plus + 1)..], RunMode.Cli);
#pragma warning disable RS0030 // 线程数只影响调度，不进入任何输出（同 PipelineBackend）。
            int threads = Environment.ProcessorCount;
#pragma warning restore RS0030
            var options = new RunOptions(threads, ScheduleMode.Identity, CancellationToken.None);
            // 原版 Print::validate 对整个模型（不按盘）：逐盘执行到 P3（会话切片的输入按盘取对象），合并后同类全作业一条，取对象次序最前的
            //（同原版逐对象循环）；空盘跳过。
            var best = new SortedDictionary<string, (int Object, int Seq, string Message)>(StringComparer.Ordinal);
            int seq = 0;
            for (int plate = 1; plate <= Math.Max(1, state.Plates.Length); plate++)
            {
                M4InputsResult prepared = M4Inputs.Prepare(bytes, "model.3mf", M4ConfigBase.ConfigFile, state.MixConfig.ToJson(), [], plate, task, options, ConfirmedDimensions.Production,
                    sessionOwnedInput: true, appSlice: true);
                if (!prepared.IsOk)
                {
                    continue;
                }

                var request = new SliceRequest(prepared.Scene!, prepared.Config!, prepared.Scene!.Objects, prepared.Warnings, threads, ScheduleMode.Identity, wantEstimate: false, wantPreview: false)
                {
                    ProjectObjects = prepared.FinalProjects, // 会话场景序号（会话自写的 3MF 含全部盘，导入序号即会话序号）
                };
                foreach (RegionValidateWarning w in SliceRunner.RegionValidateWarnings(request, CancellationToken.None))
                {
                    if (!best.TryGetValue(w.Code, out (int Object, int Seq, string Message) seen) || w.ProjectObject < seen.Object)
                    {
                        best[w.Code] = (w.ProjectObject, seq, w.Message);
                    }

                    seq++;
                }
            }

            return [.. best.Values.OrderBy(v => v.Object).ThenBy(v => v.Seq).Select(v => (v.Object, v.Message))]; // 同对象按出现次序
        }
#pragma warning disable CA1031 // 告警只是提示：管线出任何错都不带告警，不让校验失败。
        catch (Exception)
#pragma warning restore CA1031
        {
            return [];
        }
        finally
        {
            try
            {
                dir?.Delete(recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
