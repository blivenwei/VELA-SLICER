using System;
using System.Text;
using SlicerNet.Core.Mdl.Zip;
using SlicerNet.Core.Session;

namespace SlicerNet.Core.Mdl.ThreeMf.Write;

/// <summary>
/// 装配视图分组爆炸的方案条目 <c>Metadata/u1_explosion_plan.json</c>（D-UI-024 第 11 节）：认领源包里的同名条目（不再原样拷贝，
/// 所以清掉方案后旧条目不会回来），会话里有方案时照原文写，没有不写。
/// </summary>
public sealed class ExplosionPlanParts : IPartPolicy
{
    public string Name => "explosion-plan";

    public bool Claims(string entryName) => PartNames.FoldAscii(entryName) == PartNames.FoldAscii(ExplosionPlanEntry.Name);

    public void Write(PackageWriteContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!string.IsNullOrEmpty(context.State.ExplosionPlan))
        {
            context.AddEntry(ExplosionPlanEntry.Name, Encoding.UTF8.GetBytes(context.State.ExplosionPlan));
        }
    }
}
