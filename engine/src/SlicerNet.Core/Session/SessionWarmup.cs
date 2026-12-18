using System;
using System.Threading;

namespace SlicerNet.Core.Session;

/// <summary>
/// 打开（导入）之后在后台把克隆、粘贴第一次要算的记忆先算好（D-PERF-010 第 6 期 I3）：各实例的排布轮廓（部件投影凸包、涂色用到的耗材与有无未涂，
/// <see cref="ModelArrangeEdit.InstanceArrangePoly"/>）、部件包围盒（<see cref="AssemblePose.VolumeBox"/>）、涂色数组用到的状态
/// （<see cref="DocumentAppend.WarmPaintStates"/>）。只填记忆，不改状态；结果与现算相同，算到一半取消或出错都不影响之后的编辑。
/// 原版这些量挂在 <c>ModelVolume</c> 上，读入时随网格算好〔Snapmaker Orca 2.4.1 Model.hpp 1119–1125 凸包，Model.cpp 1682–1692 包围盒〕。
/// </summary>
public static class SessionWarmup
{
    public static void Warm(DocumentState state, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(state);
        foreach (DocumentObject obj in state.Objects)
        {
            cancel.ThrowIfCancellationRequested();
            foreach (DocumentVolume v in obj.Volumes)
            {
                DocumentAppend.WarmPaintStates(v);
                if (v.Type == DocumentVolumeType.ModelPart)
                {
                    _ = AssemblePose.VolumeBox(v.Mesh, v.Transform);
                }
            }

            foreach (DocumentInstance inst in obj.Instances)
            {
                cancel.ThrowIfCancellationRequested();
                _ = ModelArrangeEdit.InstanceArrangePoly(state.Config, obj, inst);
            }
        }
    }
}
