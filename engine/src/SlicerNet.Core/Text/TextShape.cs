using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Text;

/// <summary>
/// 文字轮廓与平面拉伸〔RC2 model_text_tools.inc bridge_text_candidate〕：读字体、检查缺字、<c>text2shapes</c>（须已修复）、
/// 取字形缩放（<see cref="Outline"/>，两分支共用）；非表面分支再 <c>polygons2model</c>（<c>ProjectTransform(ProjectZ(depth / scale), Scaling(scale))</c>）。
/// </summary>
internal static class TextShape
{
    /// <summary>原版 <c>SHAPE_SCALE</c>：text2shapes 的 delta = 1 / SHAPE_SCALE。</summary>
    private const double ShapeScale = 0.001;

    private const uint MaxHealIteration = 10;

    /// <summary>平面拉伸：<c>polygons2model(shapes, ProjectTransform(ProjectZ(depth / scale), Scaling(scale)))</c>。</summary>
    public static EmbossMesh Extrude(TextOutline outline, double depth)
    {
        double scale = outline.Scale;
        var projection = new ProjectTransform(new ProjectZ(depth / scale), new Affine34(scale, 0, 0, 0, 0, scale, 0, 0, 0, 0, scale, 0));
        return EmbossModel.Polygons2Model(outline.Expolygons, projection);
    }

    /// <summary>挂接字形修复（<see cref="Emboss.HealPolygons"/>）。</summary>
    internal static void EnsureHeal() => Emboss.HealPolygons ??= HealGlyph;

    /// <summary>字体文件里的字体数（TTC 字体集；单个字体为 1）；读不出时 0。</summary>
    public static int CollectionCount(byte[] font) => Emboss.CreateFontFile(font)?.Infos.Count ?? 0;

    /// <summary>字体 → 修复后的文字轮廓（字体单位）与 <c>get_text_shape_scale</c>（只有字号，其余排版取缺省）。</summary>
    public static TextOutline Outline(byte[] font, string text, float size) => Outline(font, text, new FontProp(size));

    /// <summary>
    /// 字体 → 修复后的文字轮廓（字体单位）与 <c>get_text_shape_scale</c>，排版按 <paramref name="prop"/>（字距、行距、加粗、倾斜、对齐、字体集序号）。
    /// 字体集序号超出字体数、字体缺字、轮廓修不好都抛 <see cref="TextToolsException"/>。
    /// </summary>
    public static TextOutline Outline(byte[] font, string text, FontProp prop)
    {
        ArgumentNullException.ThrowIfNull(prop);
        Emboss.HealPolygons ??= HealGlyph;
        FontFile file = Emboss.CreateFontFile(font) ?? throw new TextToolsException("Font could not be opened by the text engine");
        uint index = prop.CollectionNumber ?? 0;
        if (index >= (uint)file.Infos.Count)
        {
            throw new TextToolsException("Font collection index is out of range for this font");
        }

        var withCache = new FontFileWithCache(file);

        // 不悄悄替换缺失字形（中文字体尤其重要）。
        if (Emboss.CreateRangeTextHasUnknown(text, file, (int)index))
        {
            throw new TextToolsException("This font does not contain every requested character; choose another font");
        }

        // text2shapes：逐字形轮廓 → union_with_delta(delta = 1 / SHAPE_SCALE)。
        List<LetterShapes> letters = Emboss.Text2VShapes(withCache, text, prop);
        var shapes = new List<ExPolygonsWithId>(letters.Count);
        foreach (LetterShapes letter in letters)
        {
            shapes.Add(new ExPolygonsWithId(letter.Id, ToExPolygons(letter.ExPoly), letter.IsHealed));
        }

        HealedExPolygons healed = EmbossUnion.UnionWithDelta(shapes, (float)(1.0 / ShapeScale), MaxHealIteration);
        if (healed.Expolygons.Count == 0 || !healed.IsHealed)
        {
            throw new TextToolsException("Text has no printable outline or its outline cannot be healed");
        }

        double scale = Emboss.GetTextShapeScale(prop, file);
        if (!double.IsFinite(scale) || scale <= 0)
        {
            throw new TextToolsException("Font has an invalid unit scale");
        }

        return new TextOutline(healed.Expolygons, scale, healed.IsHealed);
    }

    /// <summary>字形修复的挂接：<see cref="EmbossHeal.HealPolygons"/> 的带孔多边形结果按原次序转成 <see cref="PolygonSet"/>。</summary>
    private static PolygonSet HealGlyph(List<Point2[]> shape, bool isNonZero, uint maxIteration)
    {
        var input = new List<List<Point2>>(shape.Count);
        foreach (Point2[] ring in shape)
        {
            input.Add([.. ring]);
        }

        List<ExPolygon> healed = EmbossHeal.HealPolygons(input, isNonZero, maxIteration).Expolygons;
        var polygons = new Polygon[healed.Count];
        for (int i = 0; i < healed.Count; i++)
        {
            var holes = new Point2[healed[i].Holes.Count][];
            for (int h = 0; h < holes.Length; h++)
            {
                holes[h] = [.. healed[i].Holes[h]];
            }

            polygons[i] = Polygon.CreateTrusted([.. healed[i].Contour], holes);
        }

        return PolygonSet.CreateRaw(polygons);
    }

    private static List<ExPolygon> ToExPolygons(PolygonSet set)
    {
        var result = new List<ExPolygon>(set.Count);
        for (int i = 0; i < set.Count; i++)
        {
            Polygon p = set[i];
            var holes = new List<List<Point2>>(p.HoleCount);
            for (int h = 0; h < p.HoleCount; h++)
            {
                holes.Add([.. p.Hole(h)]);
            }

            result.Add(new ExPolygon([.. p.Outer], holes));
        }

        return result;
    }
}

/// <summary>修复后的文字轮廓（<c>HealedExPolygons</c>）与字形缩放。</summary>
internal sealed record TextOutline(List<ExPolygon> Expolygons, double Scale, bool Healed);

/// <summary>文字轮廓失败（缺字、字体读不出、轮廓修不好），消息原样给用户（贴花编辑回 ImportFailed）。</summary>
public class TextToolsException : Exception
{
    public TextToolsException()
    {
    }

    public TextToolsException(string message)
        : base(message)
    {
    }

    public TextToolsException(string message, Exception inner)
        : base(message, inner)
    {
    }
}
