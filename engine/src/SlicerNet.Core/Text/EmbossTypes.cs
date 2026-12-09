using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Text;

internal enum HorizontalAlign
{
    Left = 0,
    Center,
    Right,
}

internal enum VerticalAlign
{
    Top = 0,
    Center,
    Bottom,
}

/// <summary>
/// 字体的用户属性（原版 <c>FontProp</c>〔Lix：TextConfiguration.hpp〕中文字轮廓生成用到的字段；family / face_name / style / weight
/// 只作界面与序列化用，未移植）。缺省值同原版：字号 10 mm，水平、垂直都居中，其余可选项为空。
/// </summary>
internal sealed class FontProp
{
    public FontProp(float lineHeight = 10f) => SizeInMm = lineHeight;

    /// <summary>字距增量 [字体单位]，加到每个字形的步进宽上。</summary>
    public int? CharGap { get; set; }

    /// <summary>行距增量 [字体单位]。</summary>
    public int? LineGap { get; set; }

    /// <summary>加粗量 [mm]：字形外扩（offset_ex，斜接）后求并。</summary>
    public float? Boldness { get; set; }

    /// <summary>倾斜比 x:y。</summary>
    public float? Skew { get; set; }

    /// <summary>字体集（TTC）中的字体序号；空为 0。</summary>
    public uint? CollectionNumber { get; set; }

    /// <summary>逐字形沿曲面排布（文字轮廓生成本身不用）。</summary>
    public bool PerGlyph { get; set; }

    public HorizontalAlign AlignHorizontal { get; set; } = HorizontalAlign.Center;

    public VerticalAlign AlignVertical { get; set; } = VerticalAlign.Center;

    /// <summary>字号（行高）[mm]。</summary>
    public float SizeInMm { get; set; }

    /// <summary>逐字段复制（Bambu 后备字体按副本改加粗）。</summary>
    public FontProp Clone() => (FontProp)MemberwiseClone();
}

/// <summary>已载入的字体文件（原版 <c>Emboss::FontFile</c>〔Lix：Emboss.hpp〕）：文件字节与集合中每个字体的纵向度量。</summary>
internal sealed class FontFile
{
    /// <summary>纵向位置为 scale·(ascent − descent + lineGap)；<see cref="UnitPerEm"/> 用于字体单位换算。</summary>
    internal readonly record struct Info(int Ascent, int Descent, int Linegap, int UnitPerEm);

    public FontFile(byte[] data, List<Info> infos)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(infos);
        Data = data;
        Infos = infos;
    }

    /// <summary>字体文件原始字节（调用方交出所有权，不得再改）。</summary>
    public byte[] Data { get; }

    public IReadOnlyList<Info> Infos { get; }
}

/// <summary>
/// 一个字符的轮廓（原版 <c>Emboss::Glyph</c>）。<see cref="Shape"/> 以 SHAPE_SCALE（0.001）放大存为整数坐标；步进宽与左侧距在字形缓存中同样已放大。
/// </summary>
internal sealed class Glyph
{
    public PolygonSet Shape { get; set; } = PolygonSet.Empty;

    public int AdvanceWidth { get; set; }

    public int LeftSideBearing { get; set; }
}

/// <summary>
/// 字体文件加字形缓存（原版 <c>Emboss::FontFileWithCache</c>）。缓存按码位键，
/// 与原版一样不随 <see cref="FontProp"/> 变化而失效：属性改变时调用方换一个新实例（原版界面即换新的缓存指针）。不是线程安全的。
/// </summary>
internal sealed class FontFileWithCache
{
    public FontFileWithCache()
    {
    }

    public FontFileWithCache(FontFile fontFile)
    {
        ArgumentNullException.ThrowIfNull(fontFile);
        FontFile = fontFile;
        Cache = [];
    }

    public FontFile? FontFile { get; }

    public Dictionary<int, Glyph>? Cache { get; }

    public bool HasValue => FontFile is not null && Cache is not null;
}

/// <summary>带标识的一组带孔多边形（原版 <c>ExPolygonsWithId</c>，字体侧以 Geo.PolygonSet 表示）。文字中 <see cref="Id"/> 为该字符的码位。</summary>
internal sealed class LetterShapes
{
    public LetterShapes(uint id, PolygonSet expoly)
    {
        ArgumentNullException.ThrowIfNull(expoly);
        Id = id;
        ExPoly = expoly;
    }

    public uint Id { get; }

    /// <summary>只含直线段的整数轮廓（曲线已展平）。</summary>
    public PolygonSet ExPoly { get; set; }

    /// <summary>是否已完全修复（无重复点、无自交）；text2vshapes 不改它（恒为 true）。</summary>
    public bool IsHealed { get; set; } = true;
}

/// <summary>
/// 字形轮廓修复的挂接点：原版 <c>Emboss::heal_polygons(shape, is_non_zero, max_iteration)</c>；
/// 字形路径只用其带孔多边形结果（is_healed 被丢弃，同原版）。
/// </summary>
internal delegate PolygonSet HealPolygonsHandler(List<Point2[]> shape, bool isNonZero, uint maxIteration);
