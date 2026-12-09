using System;
using System.Collections.Generic;
using System.Text;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Support;

namespace SlicerNet.Core.Text;

/// <summary>
/// 文字工具的字体侧（原版 <c>Slic3r::Emboss</c> 的字体载入、字形轮廓、排版与对齐〔Lix：Emboss.cpp、Emboss.hpp〕）的逐行翻译。
/// 字形坐标按 SHAPE_SCALE = 0.001 放大为整数（字体单位 × 1000），乘 <see cref="GetTextShapeScale"/> 得 mm。
/// 文本按 Unicode 码位逐个处理（合并代理对；孤立代理按 U+FFFD，同 nowide），与 macOS / Linux 版原版一致（wchar_t 32 位）；
/// Windows 版原版 16 位拆代理的行为不复现。字形修复（heal_polygons）经 <see cref="HealPolygons"/> 挂接。
/// </summary>
internal static partial class Emboss
{
    /// <summary>字形点坐标除以它得整数（提高定点精度，以便用折线表示曲线）。</summary>
    internal const double ShapeScale = 0.001;

    /// <summary>经验值：字体上升高的 1/3 约为普通文字行的中心。</summary>
    private const double AscentCenter = 1 / 3.0;

    internal const uint EnterUnicode = '\n';

    /// <summary>每处理这么多个字符检查一次取消。</summary>
    private const int CancelCheck = 10;

    /// <summary>字形修复实现（原版 Emboss::heal_polygons）。未挂接时字形路径抛 <see cref="InvalidOperationException"/>，不提供近似替代。</summary>
    internal static HealPolygonsHandler? HealPolygons { get; set; }

    /// <summary>从字体文件字节创建字体（原版 create_font_file）；不是字体或某个集合成员无法初始化时为 null。</summary>
    internal static FontFile? CreateFontFile(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        int collectionSize = StbTrueType.GetNumberOfFonts(bytes);
        // at least one font must be inside collection
        if (collectionSize < 1)
        {
            // There is no font collection inside font data
            return null;
        }

        uint cSize = unchecked((uint)collectionSize);
        // 原版按声明数 reserve；坏 TTC 可声明极大数目，这里预分配不超过偏移表容量（每项 4 字节），结果不变。
        var infos = new List<FontFile.Info>(Math.Min(collectionSize, Math.Max(1, bytes.Length / 4)));
        for (uint i = 0; i < cSize; ++i)
        {
            StbTrueType.FontInfo? info = LoadFontInfo(bytes, i);
            if (info is null)
            {
                return null;
            }

            // load information about line gap
            StbTrueType.GetFontVMetrics(info, out int ascent, out int descent, out int linegap);

            float pixels = 1000f; // value is irelevant
            float emPixels = StbTrueType.ScaleForMappingEmToPixels(info, pixels);
            int unitsPerEm = (int)RoundHalfAway(pixels / emPixels);

            infos.Add(new FontFile.Info(ascent, descent, linegap, unitsPerEm));
        }

        return new FontFile(bytes, infos);
    }

    internal static bool IsValid(FontFile font, uint index)
    {
        ArgumentNullException.ThrowIfNull(font);
        if (font.Data.Length == 0)
        {
            return false;
        }

        return index < font.Infos.Count;
    }

    private static StbTrueType.FontInfo? LoadFontInfo(byte[] data, uint index)
    {
        int fontOffset = StbTrueType.GetFontOffsetForIndex(data, unchecked((int)index));
        if (fontOffset < 0)
        {
            // "Font index(" << index << ") doesn't exist.";
            return null;
        }

        var fontInfo = new StbTrueType.FontInfo();
        if (!StbTrueType.InitFont(fontInfo, data, fontOffset))
        {
            // Can't initialize font.
            return null;
        }

        return fontInfo;
    }

    /// <summary>std::round：恰为一半时远离零（先截断再看小数部分，v − trunc(v) 精确）。</summary>
    internal static double RoundHalfAway(double v)
    {
        double t = Math.Truncate(v);
        double frac = v - t;
        if (frac >= 0.5)
        {
            return t + 1.0;
        }

        if (frac <= -0.5)
        {
            return t - 1.0;
        }

        return t;
    }

    /// <summary>to_point：float 点 → 除以 SHAPE_SCALE（double）→ std::round → int。</summary>
    private static Point2 ToPoint(StbTrueType.Point point) =>
        new((int)RoundHalfAway(point.X / ShapeScale), (int)RoundHalfAway(point.Y / ShapeScale));

    private static PolygonSet Heal(List<Point2[]> polygons, bool isNonZero, uint maxIteration)
    {
        HealPolygonsHandler heal = HealPolygons ?? throw new InvalidOperationException("Emboss.HealPolygons is not connected (port of Emboss::heal_polygons).");
        return heal(polygons, isNonZero, maxIteration);
    }

    /// <summary>
    /// 展平前的字形轮廓（原版 get_glyph 在 heal_polygons 之前的部分）：每个轮廓去掉与首点重合的末点、少于 4 点的轮廓跳过，
    /// 再反向（外轮廓顺时针 → 逆时针，内轮廓相反）。找不到字形时为 null；无轮廓时为空表。
    /// </summary>
    internal static List<Point2[]>? GetGlyphPolygons(StbTrueType.FontInfo fontInfo, int glyphIndex, float flatness)
    {
        ArgumentNullException.ThrowIfNull(fontInfo);
        var glyphPolygons = new List<Point2[]>();
        int numVerts = StbTrueType.GetGlyphShape(fontInfo, glyphIndex, out StbTrueType.Vertex[]? vertices);
        if (numVerts <= 0 || vertices is null)
        {
            return glyphPolygons; // no shape
        }

        StbTrueType.Point[]? points = StbTrueType.FlattenCurves(vertices, numVerts, flatness, out int[]? contourLengths, out int numContourInt);
        if (points is null || contourLengths is null)
        {
            return glyphPolygons; // no valid flattening
        }

        int numContour = numContourInt;
        glyphPolygons.Capacity = numContour;
        int pi = 0; // point index
        for (int ci = 0; ci < numContour; ++ci)
        {
            int length = contourLengths[ci];
            // check minimal length for triangle
            if (length < 4)
            {
                // weird font
                pi += length;
                continue;
            }

            // last point is first point
            --length;
            var pts = new Point2[length];
            for (int i = 0; i < length; ++i)
            {
                pts[i] = ToPoint(points[pi++]);
            }

            // last point is first point --> closed contour
            ++pi;

            // change outer cw to ccw and inner ccw to cw order
            Array.Reverse(pts);
            glyphPolygons.Add(pts);
        }

        return glyphPolygons;
    }

    private static Glyph? GetGlyph(StbTrueType.FontInfo fontInfo, int unicodeLetter, float flatness)
    {
        int glyphIndex = StbTrueType.FindGlyphIndex(fontInfo, unicodeLetter);
        if (glyphIndex == 0)
        {
            return null;
        }

        var glyph = new Glyph();
        StbTrueType.GetGlyphHMetrics(fontInfo, glyphIndex, out int advanceWidth, out int leftSideBearing);
        glyph.AdvanceWidth = advanceWidth;
        glyph.LeftSideBearing = leftSideBearing;

        List<Point2[]> glyphPolygons = GetGlyphPolygons(fontInfo, glyphIndex, flatness)!;
        if (glyphPolygons.Count > 0)
        {
            const uint MaxIteration = 10;
            // TrueTypeFonts use non zero winding number
            const bool IsNonZero = true;
            glyph.Shape = Heal(glyphPolygons, IsNonZero, MaxIteration);
        }

        return glyph;
    }

    /// <summary>展平精度：ascent × 0.0125 / 字号（float），不小于 0.0125。</summary>
    internal static float GetFlatness(FontFile font, FontProp fontProp)
    {
        ArgumentNullException.ThrowIfNull(font);
        ArgumentNullException.ThrowIfNull(fontProp);
        const float Resolution = 0.0125f; // [in mm]
        uint fontIndex = fontProp.CollectionNumber ?? 0;
        float flatness = font.Infos[(int)fontIndex].Ascent * Resolution / fontProp.SizeInMm;

        // Fix for very small flatness because it create huge amount of points from curve
        if (flatness < Resolution)
        {
            flatness = Resolution;
        }

        return flatness;
    }

    /// <summary>先查缓存；生成后加字距、按 SHAPE_SCALE 放大度量、加粗（offset_ex 斜接后 union_ex）、倾斜（x += round(y × skew)），存入缓存。字体中没有该字符时为 null（不缓存）。</summary>
    private static Glyph? GetGlyph(int unicode, FontFile font, FontProp fontProp, Dictionary<int, Glyph> cache, ref StbTrueType.FontInfo? fontInfoOpt)
    {
        if (cache.TryGetValue(unicode, out Glyph? cached))
        {
            return cached;
        }

        uint fontIndex = fontProp.CollectionNumber ?? 0;
        if (!IsValid(font, fontIndex))
        {
            return null;
        }

        if (fontInfoOpt is null)
        {
            fontInfoOpt = LoadFontInfo(font.Data, fontIndex);
            // can load font info?
            if (fontInfoOpt is null)
            {
                return null;
            }
        }

        float flatness = GetFlatness(font, fontProp);

        Glyph? glyph = GetGlyph(fontInfoOpt, unicode, flatness);

        if (glyph is null)
        {
            return null;
        }

        if (fontProp.CharGap is int charGap)
        {
            glyph.AdvanceWidth += charGap;
        }

        // scale glyph size
        glyph.AdvanceWidth = (int)(glyph.AdvanceWidth / ShapeScale);
        glyph.LeftSideBearing = (int)(glyph.LeftSideBearing / ShapeScale);

        if (glyph.Shape.Count > 0)
        {
            if (fontProp.Boldness is float boldness)
            {
                float delta = (float)(boldness / ShapeScale / fontProp.SizeInMm);
                glyph.Shape = ClassicGeo.UnionEx(ClassicGeo.OffsetEx(glyph.Shape, delta));
            }

            if (fontProp.Skew is float skew)
            {
                double ratio = skew;
                glyph.Shape = MapPoints(glyph.Shape, p => new Point2(p.X + (long)RoundHalfAway(p.Y * ratio), p.Y));
            }
        }

        cache.Add(unicode, glyph);
        return glyph;
    }

    /// <summary>单个字符的字形（不缓存、不加属性）。</summary>
    internal static Glyph? LetterToGlyph(FontFile font, uint fontIndex, int letter, float flatness)
    {
        if (!IsValid(font, fontIndex))
        {
            return null;
        }

        StbTrueType.FontInfo? fontInfo = LoadFontInfo(font.Data, fontIndex);
        if (fontInfo is null)
        {
            return null;
        }

        return GetGlyph(fontInfo, letter, flatness);
    }

    internal static FontFile.Info GetFontInfo(FontFile font, FontProp prop)
    {
        ArgumentNullException.ThrowIfNull(font);
        ArgumentNullException.ThrowIfNull(prop);
        uint fontIndex = prop.CollectionNumber ?? 0;
        return font.Infos[(int)fontIndex];
    }

    /// <summary>(ascent − descent + linegap + 行距增量) / SHAPE_SCALE，截断为 int。</summary>
    internal static int GetLineHeight(FontFile font, FontProp prop)
    {
        FontFile.Info info = GetFontInfo(font, prop);
        int lineHeight = info.Ascent - info.Descent + info.Linegap;
        lineHeight += prop.LineGap ?? 0;
        return (int)(lineHeight / ShapeScale);
    }

    /// <summary>一个字符放到光标处，光标前进；换行、制表（4 个空格宽）、回车只动光标。</summary>
    private static PolygonSet LetterToShapes(int letter, ref long cursorX, ref long cursorY, FontFileWithCache fontWithCache, FontProp fontProp, ref StbTrueType.FontInfo? fontInfoCache)
    {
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

        // Create glyph from font file and cache it
        Glyph? glyphPtr = cache.TryGetValue(unicode, out Glyph? found) ? found : GetGlyph(unicode, font, fontProp, cache, ref fontInfoCache);
        if (glyphPtr is null)
        {
            return PolygonSet.Empty;
        }

        // move glyph to cursor position
        PolygonSet expolygons = Translate(glyphPtr.Shape, cursorX, cursorY);

        cursorX += glyphPtr.AdvanceWidth;
        return expolygons;
    }

    /// <summary>字符串 → 码位序列（原版 nowide::widen 后的 32 位 wchar_t）：代理对合并，孤立代理按 U+FFFD。</summary>
    internal static int[] ToCodePoints(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var result = new List<int>(text.Length);
        foreach (Rune r in text.EnumerateRunes())
        {
            result.Add(r.Value);
        }

        return [.. result];
    }

    /// <summary>
    /// 逐字符生成轮廓（各自带码位 id），再按属性对齐。字体集序号无效或被取消时为空表；
    /// 返回表与文字的码位一一对应（换行、空格等也有一项，轮廓为空）。
    /// </summary>
    internal static List<LetterShapes> Text2VShapes(FontFileWithCache fontWithCache, string text, FontProp fontProp, Func<bool>? wasCanceled = null)
    {
        ArgumentNullException.ThrowIfNull(fontWithCache);
        ArgumentNullException.ThrowIfNull(fontProp);
        int[] codePoints = ToCodePoints(text);
        if (fontWithCache.FontFile is not { } font)
        {
            return [];
        }

        uint fontIndex = fontProp.CollectionNumber ?? 0;
        if (!IsValid(font, fontIndex))
        {
            return [];
        }

        int counter = 0;
        long cursorX = 0;
        long cursorY = 0;

        StbTrueType.FontInfo? fontInfoCache = null;
        var result = new List<LetterShapes>(codePoints.Length);
        foreach (int letter in codePoints)
        {
            if (++counter == CancelCheck)
            {
                counter = 0;
                if (wasCanceled is not null && wasCanceled())
                {
                    return [];
                }
            }

            uint id = unchecked((uint)letter);
            result.Add(new LetterShapes(id, LetterToShapes(letter, ref cursorX, ref cursorY, fontWithCache, fontProp, ref fontInfoCache)));
        }

        AlignShape(result, codePoints, fontProp, font);
        return result;
    }

    internal static uint GetCountLines(string text) => GetCountLines(ToCodePoints(text));

    private static uint GetCountLines(int[] ws)
    {
        if (ws.Length == 0)
        {
            return 0;
        }

        uint count = 1;
        foreach (int wc in ws)
        {
            if (wc == '\n')
            {
                ++count;
            }
        }

        return count;
    }

    /// <summary>无字形为 0，否则 1 + id 为换行的项数。</summary>
    internal static uint GetCountLines(List<LetterShapes> shapes)
    {
        ArgumentNullException.ThrowIfNull(shapes);
        if (shapes.Count == 0)
        {
            return 0; // no glyphs
        }

        uint result = 1; // one line is minimum
        foreach (LetterShapes shapeId in shapes)
        {
            if (shapeId.Id == EnterUnicode)
            {
                ++result;
            }
        }

        return result;
    }

    /// <summary>
    /// 文字中字体含有的字符去重排序后的串；<paramref name="existUnknown"/> 为是否有字体中没有的字符（换行、回车、制表不计）。
    /// 原版查字形用的是集合中第 0 个字体，<paramref name="fontIndex"/> 只用于有效性检查。
    /// 字体集序号无效或字体无法初始化时返回空串，<paramref name="existUnknown"/> 为 false（原版此时不写出参）。
    /// </summary>
    internal static string CreateRangeText(string text, FontFile font, uint fontIndex, out bool existUnknown)
    {
        existUnknown = false;
        if (!IsValid(font, fontIndex))
        {
            return string.Empty;
        }

        int[] ws = ToCodePoints(text);

        // need remove symbols not contained in font
        StableSort.Sort(ws.AsSpan());

        StbTrueType.FontInfo? fontInfo = LoadFontInfo(font.Data, 0);
        if (fontInfo is null)
        {
            return string.Empty;
        }

        int prevUnicode = -1;
        var kept = new StringBuilder(text.Length);
        foreach (int wc in ws)
        {
            int unicode = wc;

            // skip white spaces
            if (unicode == '\n' || unicode == '\r' || unicode == '\t')
            {
                continue;
            }

            // is duplicit?
            if (prevUnicode == unicode)
            {
                continue;
            }

            prevUnicode = unicode;

            // can find in font?
            bool isUnknown = StbTrueType.FindGlyphIndex(fontInfo, unicode) == 0;
            if (isUnknown)
            {
                existUnknown = true;
                continue;
            }

            kept.Append(Rune.IsValid(unicode) ? new Rune(unicode).ToString() : "�");
        }

        return kept.ToString();
    }

    /// <summary>文字中是否含字体中没有的字符（原版 create_range_text 的 unknown 出参）。</summary>
    internal static bool CreateRangeTextHasUnknown(string text, FontFile font, int fontIndex)
    {
        CreateRangeText(text, font, unchecked((uint)fontIndex), out bool unknown);
        return unknown;
    }

    /// <summary>字形整数坐标 → mm 的倍数 = 字号 / unit_per_em × SHAPE_SCALE。</summary>
    internal static double GetTextShapeScale(FontProp fp, FontFile ff)
    {
        FontFile.Info info = GetFontInfo(ff, fp);
        double scale = fp.SizeInMm / (double)info.UnitPerEm;
        // Shape is scaled for store point coordinate as integer
        return scale * ShapeScale;
    }

    private static float GetAlignYOffset(VerticalAlign align, uint countLines, FontFile ff, FontProp fp)
    {
        int lineHeight = GetLineHeight(ff, fp);
        int ascent = (int)(GetFontInfo(ff, fp).Ascent / ShapeScale);
        float lineCenter = (float)RoundHalfAway(ascent * AscentCenter);

        // direction of Y in 2d is from top to bottom, zero is on base line of first line
        // （原版 int × unsigned 按 unsigned 计算）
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

    internal static double GetAlignYOffsetInMm(VerticalAlign align, uint countLines, FontFile ff, FontProp fp)
    {
        float offsetInFontPoint = GetAlignYOffset(align, countLines, ff, fp);
        double scale = GetTextShapeScale(fp, ff);
        return scale * offsetInFontPoint;
    }

    /// <summary>int64 运算后截断为 int32。</summary>
    private static int GetAlignXOffset(HorizontalAlign align, BBox shapeBb, BBox lineBb)
    {
        switch (align)
        {
            case HorizontalAlign.Right:
                return unchecked((int)(-shapeBb.MaxX + (shapeBb.SizeX - lineBb.SizeX)));
            case HorizontalAlign.Center:
                return unchecked((int)(-shapeBb.CenterX + ((shapeBb.SizeX - lineBb.SizeX) / 2)));
            case HorizontalAlign.Left: // no change
            default:
                break;
        }

        return 0;
    }

    /// <summary>
    /// 竖直按行数整体平移；水平非左对齐时逐行按该行包围盒与全体包围盒的差平移。前置：形状已左上对齐，且与码位一一对应。
    /// </summary>
    private static void AlignShape(List<LetterShapes> shapes, int[] text, FontProp prop, FontFile font)
    {
        uint countLines = GetCountLines(text);
        int yOffset = (int)GetAlignYOffset(prop.AlignVertical, countLines, font, prop);

        // Speed up for left aligned text
        if (prop.AlignHorizontal == HorizontalAlign.Left)
        {
            // already horizontaly aligned
            foreach (LetterShapes shape in shapes)
            {
                shape.ExPoly = Translate(shape.ExPoly, 0, yOffset);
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
        long offsetX = GetAlignXOffset(prop.AlignHorizontal, shapeBb, GetLineBb(0));
        long offsetY = yOffset;
        for (int i = 0; i < shapes.Count; ++i)
        {
            int letter = text[i];
            if (letter == '\n')
            {
                offsetX = GetAlignXOffset(prop.AlignHorizontal, shapeBb, GetLineBb(i + 1));
                continue;
            }

            shapes[i].ExPoly = Translate(shapes[i].ExPoly, offsetX, offsetY);
        }
    }

    internal static void Translate(List<LetterShapes> expolygonsWithIds, long dx, long dy)
    {
        ArgumentNullException.ThrowIfNull(expolygonsWithIds);
        foreach (LetterShapes e in expolygonsWithIds)
        {
            e.ExPoly = Translate(e.ExPoly, dx, dy);
        }
    }

    /// <summary>各外轮廓包围盒之并（面积为 0 的不计，同原版 BoundingBox 的 defined 规则）。无定义时为 null。</summary>
    internal static (Point2 Min, Point2 Max)? GetExtents(List<LetterShapes> expolygonsWithIds)
    {
        ArgumentNullException.ThrowIfNull(expolygonsWithIds);
        BBox bb = default;
        foreach (LetterShapes e in expolygonsWithIds)
        {
            bb.Merge(GetExtents(e.ExPoly));
        }

        return bb.Defined ? (new Point2(bb.MinX, bb.MinY), new Point2(bb.MaxX, bb.MaxY)) : null;
    }

    /// <summary>按包围盒中心（整除）平移到原点。</summary>
    internal static void Center(List<LetterShapes> e)
    {
        ArgumentNullException.ThrowIfNull(e);
        BBox bb = default;
        foreach (LetterShapes x in e)
        {
            bb.Merge(GetExtents(x.ExPoly));
        }

        Translate(e, -bb.CenterX, -bb.CenterY);
    }

    private static BBox GetExtents(PolygonSet expolygons)
    {
        BBox bbox = default;
        for (int i = 0; i < expolygons.Count; i++)
        {
            ReadOnlySpan<Point2> contour = expolygons[i].Outer;
            if (contour.Length != 0)
            {
                bbox.Merge(BBox.Of(contour));
            }
        }

        return bbox;
    }

    private static PolygonSet Translate(PolygonSet set, long dx, long dy) =>
        dx == 0 && dy == 0 ? set : MapPoints(set, p => new Point2(p.X + dx, p.Y + dy));

    private static PolygonSet MapPoints(PolygonSet set, Func<Point2, Point2> map)
    {
        if (set.Count == 0)
        {
            return set;
        }

        var polygons = new Polygon[set.Count];
        for (int i = 0; i < polygons.Length; i++)
        {
            Polygon p = set[i];
            var holes = new Point2[p.HoleCount][];
            for (int h = 0; h < holes.Length; h++)
            {
                holes[h] = MapRing(p.Hole(h), map);
            }

            polygons[i] = Polygon.CreateTrusted(MapRing(p.Outer, map), holes);
        }

        return PolygonSet.CreateRaw(polygons);
    }

    private static Point2[] MapRing(ReadOnlySpan<Point2> ring, Func<Point2, Point2> map)
    {
        var r = new Point2[ring.Length];
        for (int i = 0; i < r.Length; i++)
        {
            r[i] = map(ring[i]);
        }

        return r;
    }

    /// <summary>原版 BoundingBox（Point，int64）：由点集构造时只有面积为正才算有定义；合并忽略无定义者。</summary>
    private struct BBox
    {
        public long MinX;
        public long MinY;
        public long MaxX;
        public long MaxY;
        public bool Defined;

        public readonly long SizeX => MaxX - MinX;

        public readonly long CenterX => (MinX + MaxX) / 2;

        public readonly long CenterY => (MinY + MaxY) / 2;

        public static BBox Of(ReadOnlySpan<Point2> points)
        {
            var b = new BBox { MinX = points[0].X, MinY = points[0].Y, MaxX = points[0].X, MaxY = points[0].Y };
            for (int i = 1; i < points.Length; i++)
            {
                b.MinX = Math.Min(b.MinX, points[i].X);
                b.MinY = Math.Min(b.MinY, points[i].Y);
                b.MaxX = Math.Max(b.MaxX, points[i].X);
                b.MaxY = Math.Max(b.MaxY, points[i].Y);
            }

            b.Defined = b.MinX < b.MaxX && b.MinY < b.MaxY;
            return b;
        }

        public void Merge(BBox bb)
        {
            if (!bb.Defined)
            {
                return;
            }

            if (Defined)
            {
                MinX = Math.Min(MinX, bb.MinX);
                MinY = Math.Min(MinY, bb.MinY);
                MaxX = Math.Max(MaxX, bb.MaxX);
                MaxY = Math.Max(MaxY, bb.MaxY);
            }
            else
            {
                MinX = bb.MinX;
                MinY = bb.MinY;
                MaxX = bb.MaxX;
                MaxY = bb.MaxY;
                Defined = true;
            }
        }
    }
}
