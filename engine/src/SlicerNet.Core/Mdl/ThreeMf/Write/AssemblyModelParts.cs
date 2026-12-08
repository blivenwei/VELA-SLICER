using System;
using System.Text;
using SlicerNet.Core.Mdl.Zip;
using SlicerNet.Core.Session;

namespace SlicerNet.Core.Mdl.ThreeMf.Write;

/// <summary>
/// 独立装配模型条目 <c>Metadata/assembly_model.json</c>：认领源包里的同名条目（不再原样拷贝），
/// 写 <see cref="AssemblyModel.PackageText"/>——装配模型已派生时为它的序列化，否则为读入的原文；都没有不写〔Bambu Studio bbs_3mf.cpp：空则不写〕。
/// </summary>
public sealed class AssemblyModelParts : IPartPolicy
{
    public string Name => "assembly-model";

    public bool Claims(string entryName) => PartNames.FoldAscii(entryName) == PartNames.FoldAscii(AssemblyModel.EntryName);

    public void Write(PackageWriteContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (AssemblyModel.PackageText(context.State) is { } text)
        {
            context.AddEntry(AssemblyModel.EntryName, Encoding.UTF8.GetBytes(text));
        }
    }
}
