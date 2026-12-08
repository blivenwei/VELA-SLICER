using System;
using SlicerNet.Core.Mdl.Zip;

namespace SlicerNet.Core.Mdl.ThreeMf.Write;

/// <summary>
/// owned 几何 3MF 的层高曲线条目 <c>Metadata/layer_heights_profile.txt</c>：由会话各对象的曲线重新生成，键为新的 3MF 对象 id
/// （与工程保存同一写法，见 <see cref="ProjectArtefactParts"/>）。原版的几何写出也走 store_bbs_3mf，曲线总按模型重写
/// 〔RC2 write_geometry_3mf_records；Lix bbs_3mf.cpp〕；源包里的旧条目不拷贝（对象 id 已重编）。
/// </summary>
public sealed class LayerHeightProfileParts : IPartPolicy
{
    public string Name => "layer-heights";

    public bool Claims(string entryName) =>
        PartNames.FoldAscii(entryName) == PartNames.FoldAscii(ProjectArtefactParts.LayerHeightsEntry);

    public void Write(PackageWriteContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (ProjectArtefactParts.LayerHeights(context) is { } profile)
        {
            context.AddEntry(ProjectArtefactParts.LayerHeightsEntry, profile);
        }
    }
}
