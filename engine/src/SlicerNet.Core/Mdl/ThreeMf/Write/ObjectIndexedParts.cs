using System;

namespace SlicerNet.Core.Mdl.ThreeMf.Write;

/// <summary>
/// owned 几何 3MF 中按对象序号存的条目（<c>layer_config_ranges.xml</c>、<c>cut_information.xml</c>、<c>brim_ear_points.txt</c>）：
/// 与工程保存同一改号写法（<see cref="ProjectArtefactParts.WriteObjectIndexed"/>）。原版几何写出按模型重写这些条目；
/// 照源包拷贝的话，对象被拆分、删除或重排后序号就对不上。
/// </summary>
public sealed class ObjectIndexedParts : IPartPolicy
{
    public string Name => "object-indexed";

    public bool Claims(string entryName) => ProjectArtefactParts.IsObjectIndexed(entryName);

    public void Write(PackageWriteContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ProjectArtefactParts.WriteObjectIndexed(context);
    }
}
