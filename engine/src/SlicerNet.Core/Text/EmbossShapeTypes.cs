using System.Collections.Generic;

namespace SlicerNet.Core.Text;

/// <summary>带"是否已完全修复"标志的带孔多边形集合〔Lix：EmbossShape.hpp〕。</summary>
internal sealed class HealedExPolygons
{
    public HealedExPolygons(List<ExPolygon> expolygons, bool isHealed)
    {
        Expolygons = expolygons;
        IsHealed = isHealed;
    }

    /// <summary>expolygons。</summary>
    public List<ExPolygon> Expolygons { get; set; }

    /// <summary>is_healed。</summary>
    public bool IsHealed { get; set; }
}

/// <summary>按标识分组的形状（文字中为逐字形，标识为字符的 Unicode 值；SVG 中为路径号）〔Lix：EmbossShape.hpp〕。</summary>
internal sealed class ExPolygonsWithId
{
    public ExPolygonsWithId(uint id, List<ExPolygon> expoly, bool isHealed = true)
    {
        Id = id;
        Expoly = expoly;
        IsHealed = isHealed;
    }

    /// <summary>id：形状标识。</summary>
    public uint Id { get; set; }

    /// <summary>expoly：整数点、只含直线段的形状（曲线已折线化）。</summary>
    public List<ExPolygon> Expoly { get; set; }

    /// <summary>is_healed：是否已完全修复（无重复点），缺省 true。</summary>
    public bool IsHealed { get; set; }
}
