using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Text;

/// <summary>Bambu 的 <c>text2vshapes</c> 结果〔Bambu 2.9.2.62 EmbossShape.hpp 的文字字段：shapes_with_ids、text_cursors、text_absolute_cursors、
/// text_align_offsets、align_type、line_height、first_line_offset_y〕。长度单位 mm（已乘 standard_scale），形状为字体整数坐标。</summary>
internal sealed class BambuShapes
{
    public List<LetterShapes> Shapes { get; } = [];

    /// <summary>每字的步进（mm），换行为 0。</summary>
    public List<float> Cursors { get; } = [];

    /// <summary>每字步进后的光标 x（mm）。</summary>
    public List<float> AbsoluteCursors { get; } = [];

    /// <summary>每字的对齐位移（mm）。</summary>
    public List<(float X, float Y)> AlignOffsets { get; } = [];

    public HorizontalAlign AlignHorizontal { get; set; }

    public VerticalAlign AlignVertical { get; set; }

    /// <summary>行距（mm）。</summary>
    public float LineHeight { get; set; }

    /// <summary>首行基线相对单行时的位移（mm），单行为 0。</summary>
    public float FirstLineOffsetY { get; set; }

    /// <summary>字形缩放（mm / 字体整数单位）。</summary>
    public double Scale { get; set; }
}

/// <summary>
/// Bambu Studio 2.9.2.62 对 Emboss 的改动〔Bambu Emboss.cpp〕：<c>text2vshapes</c> 记录逐字光标与对齐位移（1429–1517）、空格按 <c>i</c> 取字形后清空、
/// 缺字走后备字体（<c>letter2shapes</c> 的 bfc 分支 1239–1328，<c>align_shape</c> 的后备分支 2257–2325）、竖直居中的 ASCENT_CENTER = 1/2.5（27）、
/// <c>get_line_ranges</c>（1565–1577）。Lix 原有函数（字形、修复、行高）原样复用。
/// </summary>
internal static partial class Emboss
{
    /// <summary>Bambu 的 ASCENT_CENTER〔Bambu Emboss.cpp:27〕。</summary>
    private const double BambuAscentCenter = 1 / 2.5;

    /// <summary>
    /// Bambu <c>DataBase::create_shape</c>〔Bambu GLGizmoText.cpp:4604–4630〕：按 <paramref name="fallbacks"/>（后备字体，缺省开）生成逐字形状；只有一个字且字形为空时改为 "?"。
    /// <paramref name="standardScale"/> 为主字体的 <see cref="GetTextShapeScale"/>。
    /// </summary>
    internal static BambuShapes BambuCreateShape(FontFileWithCache font, string text, FontProp prop, IReadOnlyList<FontFileWithCache> fallbacks, Func<bool>? wasCanceled = null)
    {
        ArgumentNullException.ThrowIfNull(font);
        ArgumentNullException.ThrowIfNull(prop);
        double standardScale = GetTextShapeScale(prop, font.FontFile!);
        BambuShapes shape = BambuText2VShapes(font, ToCodePoints(text), prop, standardScale, fallbacks, wasCanceled);
        if (shape.Shapes.Count == 1 && shape.Shapes[0].ExPoly.Count == 0)
        {
            shape = BambuText2VShapes(font, ['?'], prop, standardScale, fallbacks, wasCanceled);
        }

        return shape;
    }

    /// <summary>Bambu <c>text2vshapes</c> 的后备字体分支〔Bambu Emboss.cpp:1429–1517〕。</summary>
    internal static BambuShapes BambuText2VShapes(FontFileWithCache fontWithCache, int[] text, FontProp fontProp, double standardScale, IReadOnlyList<FontFileWithCache> fallbacks,
        Func<bool>? wasCanceled = null)
    {
        var shape = new BambuShapes { Scale = standardScale };
        FontFile font = fontWithCache.FontFile!;
        uint fontIndex = fontProp.CollectionNumber ?? 0;
        if (!IsValid(font, fontIndex))
        {
            return shape;
        }

        int counter = 0;
        long cursorX = 0, cursorY = 0;
        float lastX = 0f;
        StbTrueType.FontInfo? fontInfoCache = null;
        var textScales = new List<float>(text.Length);
        var textMapFont = new List<FontFileWithCache?>(text.Length);
        foreach (int original in text)
        {
            if (++counter == CancelCheck)
            {
                counter = 0;
                if (wasCanceled is not null && wasCanceled())
                {
                    return new BambuShapes { Scale = standardScale };
                }
            }

            int letter = original == ' ' ? 'i' : original;
            uint id = unchecked((uint)letter);
            float realScale = -1f;
            PolygonSet exps = BambuLetterToShapes(standardScale, out FontFileWithCache? realUseFont, ref realScale, letter, ref cursorX, ref cursorY, fontWithCache, fontProp,
                ref fontInfoCache, fallbacks);
            shape.Shapes.Add(new LetterShapes(id, exps));
            textScales.Add(realScale);
            textMapFont.Add(realUseFont);
            float curX = (float)(cursorX * standardScale);
            // '\n' resets cursor to line start, it is not an advance
            shape.Cursors.Add(letter == '\n' ? 0f : curX - lastX);
            shape.AbsoluteCursors.Add(curX);
            lastX = curX;
        }

        var offsetXy = new List<(long X, long Y)>(text.Length);
        BambuAlignShape(shape.Shapes, offsetXy, textScales, (float)standardScale, textMapFont, text, fontProp, font);
        for (int i = 0; i < textScales.Count; i++)
        {
            (long x, long y) = i < offsetXy.Count ? offsetXy[i] : (0, 0);
            shape.AlignOffsets.Add(((float)((float)x * standardScale), (float)((float)y * standardScale)));
        }

        for (int i = 0; i < shape.Shapes.Count; i++)
        {
            if (text[i] == ' ')
            {
                shape.Shapes[i].ExPoly = PolygonSet.Empty;
            }
        }

        shape.AlignHorizontal = fontProp.AlignHorizontal;
        shape.AlignVertical = fontProp.AlignVertical;
        uint countLines = GetCountLines(text);
        shape.LineHeight = (float)(GetLineHeight(font, fontProp) * standardScale);
        shape.FirstLineOffsetY = countLines > 1
            ? (float)(BambuAlignYOffsetInMm(fontProp.AlignVertical, countLines, font, fontProp) - BambuAlignYOffsetInMm(fontProp.AlignVertical, 1, font, fontProp))
            : 0f;
        return shape;
    }

    /// <summary>Bambu <c>letter2shapes</c> 的后备字体版〔Bambu Emboss.cpp:1239–1328〕：主字体没有或为空字形时依次试后备字体（加粗取 ascent/4），按两种缩放之比缩放并推进光标；都没有时不推进。</summary>
    private static PolygonSet BambuLetterToShapes(double curScale, out FontFileWithCache? realUseFont, ref float realScale, int letter, ref long cursorX, ref long cursorY,
        FontFileWithCache fontWithCache, FontProp fontProp, ref StbTrueType.FontInfo? fontInfoCache, IReadOnlyList<FontFileWithCache> fallbacks)
    {
        realUseFont = null;
        if (!fontWithCache.HasValue)
        {
            return PolygonSet.Empty;
        }

        Dictionary<int, Glyph> cache = fontWithCache.Cache!;
        FontFile font = fontWithCache.FontFile!;
        if (letter == '\n')
        {
            cursorX = 0;
            // 2d shape has opposit direction of y
            cursorY -= GetLineHeight(font, fontProp);
            return PolygonSet.Empty;
        }

        if (letter == '\t')
        {
            // '\t' = 4*space => same as imgui
            const int CountSpaces = 4;
            Glyph? space = GetGlyph(' ', font, fontProp, cache, ref fontInfoCache);
            if (space is null)
            {
                return PolygonSet.Empty;
            }

            cursorX += CountSpaces * space.AdvanceWidth;
            return PolygonSet.Empty;
        }

        if (letter == '\r')
        {
            return PolygonSet.Empty;
        }

        int unicode = letter;
        Glyph? glyphPtr = cache.TryGetValue(unicode, out Glyph? found) ? found : GetGlyph(unicode, font, fontProp, cache, ref fontInfoCache);
        if (glyphPtr is null || glyphPtr.Shape.Count == 0)
        {
            bool canGenFromBackFont = false;
            foreach (FontFileWithCache tempFont in fallbacks)
            {
                if (!tempFont.HasValue)
                {
                    continue;
                }

                Dictionary<int, Glyph> curCache = tempFont.Cache!;
                curCache.Clear();
                FontFile curFont = tempFont.FontFile!;
                var tempFontProp = fontProp.Clone();
                FontFile.Info fontInfo = GetFontInfo(curFont, tempFontProp);
                // from GLGizmoText::set_default_boldness
                tempFontProp.Boldness = fontProp.Boldness > 0 ? fontInfo.Ascent / 4f : 0f;
                double newScale = GetTextShapeScale(fontProp, curFont);
                StbTrueType.FontInfo? curFontInfoCache = null;
                glyphPtr = GetGlyph(unicode, curFont, tempFontProp, curCache, ref curFontInfoCache);
                if (glyphPtr is not null)
                {
                    realUseFont = tempFont;
                    realScale = (float)newScale;
                    canGenFromBackFont = true;
                    break;
                }
            }

            if (!canGenFromBackFont)
            {
                return PolygonSet.Empty;
            }
        }

        // move glyph to cursor position
        if (realScale > 0)
        {
            double ratio = realScale / curScale;
            PolygonSet scaled = MapPoints(glyphPtr!.Shape, p => new Point2((long)(p.X * ratio), (long)(p.Y * ratio)));
            PolygonSet moved = Translate(scaled, cursorX, cursorY);
            double newAdvanceWidth = glyphPtr.AdvanceWidth * ratio;
            cursorX = (long)(cursorX + newAdvanceWidth);
            return moved;
        }

        PolygonSet expolygons = Translate(glyphPtr!.Shape, cursorX, cursorY);
        cursorX += glyphPtr.AdvanceWidth;
        return expolygons;
    }

    /// <summary>Bambu 的竖直对齐位移（字体整数单位）〔Bambu Emboss.cpp:2181–2196〕，ASCENT_CENTER = 1/2.5。</summary>
    private static float BambuAlignYOffset(VerticalAlign align, uint countLines, FontFile ff, FontProp fp)
    {
        int lineHeight = GetLineHeight(ff, fp);
        int ascent = (int)(GetFontInfo(ff, fp).Ascent / ShapeScale);
        float lineCenter = (float)RoundHalfAway(ascent * BambuAscentCenter);
        uint spread = unchecked((uint)lineHeight * (countLines - 1));
        switch (align)
        {
            case VerticalAlign.Bottom:
                return spread;
            case VerticalAlign.Top:
                return -ascent;
            case VerticalAlign.Center:
            default:
                return (float)(-lineCenter + (spread / 2.0));
        }
    }

    /// <summary>Bambu <c>get_align_y_offset_in_mm</c>。</summary>
    internal static double BambuAlignYOffsetInMm(VerticalAlign align, uint countLines, FontFile ff, FontProp fp) =>
        GetTextShapeScale(fp, ff) * BambuAlignYOffset(align, countLines, ff, fp);

    /// <summary>Bambu <c>align_shape</c> 的后备字体版〔Bambu Emboss.cpp:2257–2325〕：逐字记下位移（换行也占一项）；后备字体的字竖直按各自字体的单行位移修正。</summary>
    private static void BambuAlignShape(List<LetterShapes> shapes, List<(long X, long Y)> offsetXy, List<float> textScales, float standardScale,
        List<FontFileWithCache?> realFonts, int[] text, FontProp prop, FontFile font)
    {
        uint countLines = GetCountLines(text);
        int mainYOffset = (int)BambuAlignYOffset(prop.AlignVertical, countLines, font, prop);
        float mainSingleLineYOffset = BambuAlignYOffset(prop.AlignVertical, 1, font, prop);
        int GlyphYOffset(int index)
        {
            if (realFonts[index] is not { HasValue: true } fallback || textScales[index] <= 0f)
            {
                return mainYOffset;
            }

            float fallbackScale = textScales[index] / standardScale;
            float fallbackSingleLineYOffset = BambuAlignYOffset(prop.AlignVertical, 1, fallback.FontFile!, prop) * fallbackScale;
            return (int)RoundHalfAway(mainYOffset + fallbackSingleLineYOffset - mainSingleLineYOffset);
        }

        // Speed up for left aligned text
        if (prop.AlignHorizontal == HorizontalAlign.Left)
        {
            for (int index = 0; index < shapes.Count; ++index)
            {
                int tempYOffset = GlyphYOffset(index);
                offsetXy.Add((0, tempYOffset));
                shapes[index].ExPoly = Translate(shapes[index].ExPoly, 0, tempYOffset);
            }

            return;
        }

        BBox shapeBb = default;
        foreach (LetterShapes shape in shapes)
        {
            shapeBb.Merge(GetExtents(shape.ExPoly));
        }

        BBox GetLineBb(int j)
        {
            BBox lineBb = default;
            for (; j < text.Length && text[j] != '\n'; ++j)
            {
                lineBb.Merge(GetExtents(shapes[j].ExPoly));
            }

            return lineBb;
        }

        // Align x line by line
        long mainX = GetAlignXOffset(prop.AlignHorizontal, shapeBb, GetLineBb(0));
        long mainY = mainYOffset;
        for (int i = 0; i < shapes.Count; ++i)
        {
            if (text[i] == '\n')
            {
                offsetXy.Add((mainX, mainY)); // keep offsets aligned with shapes
                mainX = GetAlignXOffset(prop.AlignHorizontal, shapeBb, GetLineBb(i + 1));
                continue;
            }

            long tx = mainX, ty = mainY;
            if (realFonts[i] is { HasValue: true })
            {
                ty = GlyphYOffset(i);
            }

            offsetXy.Add((tx, ty));
            shapes[i].ExPoly = Translate(shapes[i].ExPoly, tx, ty);
        }
    }

    /// <summary>Bambu <c>get_line_ranges</c>〔Bambu Emboss.cpp:1565–1577〕：按换行分行，[first, last)。</summary>
    internal static List<(int First, int Last)> BambuLineRanges(List<LetterShapes> shapes)
    {
        var result = new List<(int, int)>();
        int first = 0;
        for (int i = 0; i < shapes.Count; ++i)
        {
            if (shapes[i].Id != EnterUnicode)
            {
                continue;
            }

            result.Add((first, i));
            first = i + 1;
        }

        result.Add((first, shapes.Count));
        return result;
    }
}
