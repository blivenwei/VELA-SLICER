using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Text;

/// <summary>
/// stb_truetype（公有领域）的逐行翻译子集，只含 Emboss 文字工具用到的部分〔Lix：deps_src/imgui/imstb_truetype.h〕：
/// 字体表定位与 cmap 选择、TTC 偏移、字形索引查找（cmap 格式 0/6/4/12/13）、glyf 轮廓（含组合字形）、CFF Type2 字符串解释器、
/// 曲线展平、水平度量与纵向度量、单位换算。
/// 整数与浮点运算按 C 原样（short / int 截断、float 与 double 区分）；乘加不融合，照 Windows 构建（x64 没有 FMA 指令；
/// 原照 macOS arm64 clang 在组合字形变换、二次 / 三次细分的平方和处生成的融合乘加），
/// 平方根按 C++ 的 float 重载用 <see cref="MathF.Sqrt"/>。
/// 读越界：C 原版读到文件外为未定义行为，本译文读到数组外的字节一律按 0。
/// </summary>
internal static class StbTrueType
{
    internal const byte VMove = 1;
    internal const byte VLine = 2;
    internal const byte VCurve = 3;
    internal const byte VCubic = 4;

    private const int PlatformIdUnicode = 0;
    private const int PlatformIdMicrosoft = 3;
    private const int MsEidUnicodeBmp = 1;
    private const int MsEidUnicodeFull = 10;

    /// <summary>stbtt__buf：数据指针（数组 + 起点）、游标、长度。</summary>
    internal struct Buf
    {
        public byte[]? Data;
        public int Offset;
        public int Cursor;
        public int Size;
    }

    /// <summary>stbtt_vertex（stbtt_vertex_type = short）。</summary>
    internal struct Vertex
    {
        public short X;
        public short Y;
        public short Cx;
        public short Cy;
        public short Cx1;
        public short Cy1;
        public byte Type;
    }

    /// <summary>stbtt__point。</summary>
    internal struct Point
    {
        public float X;
        public float Y;
    }

    /// <summary>stbtt_fontinfo（userdata 不用）。</summary>
    internal sealed class FontInfo
    {
        public byte[] Data = [];
        public int FontStart;
        public int NumGlyphs;
        public int Loca;
        public int Head;
        public int Glyf;
        public int Hhea;
        public int Hmtx;
        public int Kern;
        public int Gpos;
        public int IndexMap;
        public int IndexToLocFormat;
        public Buf Cff;
        public Buf Charstrings;
        public Buf Gsubrs;
        public Buf Subrs;
        public Buf Fontdicts;
        public Buf Fdselect;
    }

    // ---- stbtt__buf helpers ----

    private static byte BufAt(in Buf b, int i)
    {
        long idx = (long)b.Offset + i;
        return b.Data is not null && idx >= 0 && idx < b.Data.Length ? b.Data[idx] : (byte)0;
    }

    private static byte BufGet8(ref Buf b)
    {
        if (b.Cursor >= b.Size)
        {
            return 0;
        }

        return BufAt(b, b.Cursor++);
    }

    private static byte BufPeek8(ref Buf b)
    {
        if (b.Cursor >= b.Size)
        {
            return 0;
        }

        return BufAt(b, b.Cursor);
    }

    private static void BufSeek(ref Buf b, int o) => b.Cursor = (o > b.Size || o < 0) ? b.Size : o;

    private static void BufSkip(ref Buf b, int o) => BufSeek(ref b, b.Cursor + o);

    private static uint BufGet(ref Buf b, int n)
    {
        uint v = 0;
        for (int i = 0; i < n; i++)
        {
            v = (v << 8) | BufGet8(ref b);
        }

        return v;
    }

    private static Buf NewBuf(byte[]? data, int offset, int size) => new() { Data = data, Offset = offset, Size = size, Cursor = 0 };

    private static Buf BufRange(in Buf b, int o, int s)
    {
        if (o < 0 || s < 0 || o > b.Size || s > b.Size - o)
        {
            return NewBuf(null, 0, 0);
        }

        return NewBuf(b.Data, b.Offset + o, s);
    }

    private static Buf CffGetIndex(ref Buf b)
    {
        int start = b.Cursor;
        int count = (int)BufGet(ref b, 2);
        if (count != 0)
        {
            int offsize = BufGet8(ref b);
            BufSkip(ref b, offsize * count);
            BufSkip(ref b, unchecked((int)(BufGet(ref b, offsize) - 1)));
        }

        return BufRange(b, start, b.Cursor - start);
    }

    private static uint CffInt(ref Buf b)
    {
        int b0 = BufGet8(ref b);
        if (b0 >= 32 && b0 <= 246)
        {
            return unchecked((uint)(b0 - 139));
        }
        else if (b0 >= 247 && b0 <= 250)
        {
            return unchecked((uint)(((b0 - 247) * 256) + BufGet8(ref b) + 108));
        }
        else if (b0 >= 251 && b0 <= 254)
        {
            return unchecked((uint)((-(b0 - 251) * 256) - BufGet8(ref b) - 108));
        }
        else if (b0 == 28)
        {
            return BufGet(ref b, 2);
        }
        else if (b0 == 29)
        {
            return BufGet(ref b, 4);
        }

        return 0;
    }

    private static void CffSkipOperand(ref Buf b)
    {
        int b0 = BufPeek8(ref b);
        if (b0 == 30)
        {
            BufSkip(ref b, 1);
            while (b.Cursor < b.Size)
            {
                int v = BufGet8(ref b);
                if ((v & 0xF) == 0xF || (v >> 4) == 0xF)
                {
                    break;
                }
            }
        }
        else
        {
            CffInt(ref b);
        }
    }

    private static Buf DictGet(ref Buf b, int key)
    {
        BufSeek(ref b, 0);
        while (b.Cursor < b.Size)
        {
            int start = b.Cursor;
            while (BufPeek8(ref b) >= 28)
            {
                CffSkipOperand(ref b);
            }

            int end = b.Cursor;
            int op = BufGet8(ref b);
            if (op == 12)
            {
                op = BufGet8(ref b) | 0x100;
            }

            if (op == key)
            {
                return BufRange(b, start, end - start);
            }
        }

        return BufRange(b, 0, 0);
    }

    private static void DictGetInts(ref Buf b, int key, int outcount, Span<uint> output)
    {
        Buf operands = DictGet(ref b, key);
        for (int i = 0; i < outcount && operands.Cursor < operands.Size; i++)
        {
            output[i] = CffInt(ref operands);
        }
    }

    private static int CffIndexCount(ref Buf b)
    {
        BufSeek(ref b, 0);
        return (int)BufGet(ref b, 2);
    }

    private static Buf CffIndexGet(Buf b, int i)
    {
        BufSeek(ref b, 0);
        int count = (int)BufGet(ref b, 2);
        int offsize = BufGet8(ref b);
        BufSkip(ref b, i * offsize);
        int start = unchecked((int)BufGet(ref b, offsize));
        int end = unchecked((int)BufGet(ref b, offsize));
        return BufRange(b, 2 + ((count + 1) * offsize) + start, end - start);
    }

    // ---- accessors ----

    private static byte TtByte(byte[] d, int p) => (uint)p < (uint)d.Length ? d[p] : (byte)0;

    private static sbyte TtChar(byte[] d, int p) => unchecked((sbyte)TtByte(d, p));

    private static ushort TtUShort(byte[] d, int p) => unchecked((ushort)((TtByte(d, p) * 256) + TtByte(d, p + 1)));

    private static short TtShort(byte[] d, int p) => unchecked((short)((TtByte(d, p) * 256) + TtByte(d, p + 1)));

    private static uint TtULong(byte[] d, int p) => unchecked((uint)((TtByte(d, p) << 24) + (TtByte(d, p + 1) << 16) + (TtByte(d, p + 2) << 8) + TtByte(d, p + 3)));

    private static int TtLong(byte[] d, int p) => unchecked((TtByte(d, p) << 24) + (TtByte(d, p + 1) << 16) + (TtByte(d, p + 2) << 8) + TtByte(d, p + 3));

    private static bool Tag4(byte[] d, int p, int c0, int c1, int c2, int c3) =>
        TtByte(d, p) == c0 && TtByte(d, p + 1) == c1 && TtByte(d, p + 2) == c2 && TtByte(d, p + 3) == c3;

    private static bool Tag(byte[] d, int p, string tag) => Tag4(d, p, tag[0], tag[1], tag[2], tag[3]);

    private static bool IsFont(byte[] font)
    {
        if (Tag4(font, 0, '1', 0, 0, 0))
        {
            return true; // TrueType 1
        }

        if (Tag(font, 0, "typ1"))
        {
            return true; // TrueType with type 1 font -- we don't support this!
        }

        if (Tag(font, 0, "OTTO"))
        {
            return true; // OpenType with CFF
        }

        if (Tag4(font, 0, 0, 1, 0, 0))
        {
            return true; // OpenType 1.0
        }

        return Tag(font, 0, "true"); // Apple specification for TrueType fonts
    }

    private static uint FindTable(byte[] data, int fontstart, string tag)
    {
        int numTables = TtUShort(data, fontstart + 4);
        int tabledir = fontstart + 12;
        for (int i = 0; i < numTables; ++i)
        {
            int loc = tabledir + (16 * i);
            if (Tag(data, loc, tag))
            {
                return TtULong(data, loc + 8);
            }
        }

        return 0;
    }

    /// <summary>单字体只有索引 0；TTC 取第 index 个字体的偏移；失败为负。</summary>
    internal static int GetFontOffsetForIndex(byte[] fontCollection, int index)
    {
        if (IsFont(fontCollection))
        {
            return index == 0 ? 0 : -1;
        }

        if (Tag(fontCollection, 0, "ttcf"))
        {
            if (TtULong(fontCollection, 4) == 0x00010000 || TtULong(fontCollection, 4) == 0x00020000)
            {
                int n = TtLong(fontCollection, 8);
                if (index >= n)
                {
                    return -2;
                }

                return unchecked((int)TtULong(fontCollection, 12 + (index * 4)));
            }
        }

        return -3;
    }

    internal static int GetNumberOfFonts(byte[] fontCollection)
    {
        if (IsFont(fontCollection))
        {
            return 1;
        }

        if (Tag(fontCollection, 0, "ttcf"))
        {
            if (TtULong(fontCollection, 4) == 0x00010000 || TtULong(fontCollection, 4) == 0x00020000)
            {
                return TtLong(fontCollection, 8);
            }
        }

        return 0;
    }

    private static Buf GetSubrs(Buf cff, Buf fontdict)
    {
        Span<uint> subrsoff = [0];
        Span<uint> privateLoc = [0, 0];
        DictGetInts(ref fontdict, 18, 2, privateLoc);
        if (privateLoc[1] == 0 || privateLoc[0] == 0)
        {
            return NewBuf(null, 0, 0);
        }

        Buf pdict = BufRange(cff, unchecked((int)privateLoc[1]), unchecked((int)privateLoc[0]));
        DictGetInts(ref pdict, 19, 1, subrsoff);
        if (subrsoff[0] == 0)
        {
            return NewBuf(null, 0, 0);
        }

        BufSeek(ref cff, unchecked((int)(privateLoc[1] + subrsoff[0])));
        return CffGetIndex(ref cff);
    }

    /// <summary>定位各表；glyf 缺失时按 CFF（Type2）初始化；选 cmap 子表（微软 Unicode BMP / 全集或 Unicode 平台，后出现者优先）。成功为 true。</summary>
    internal static bool InitFont(FontInfo info, byte[] data, int fontstart)
    {
        info.Data = data;
        info.FontStart = fontstart;
        info.Cff = NewBuf(null, 0, 0);

        uint cmap = FindTable(data, fontstart, "cmap"); // required
        info.Loca = unchecked((int)FindTable(data, fontstart, "loca")); // required
        info.Head = unchecked((int)FindTable(data, fontstart, "head")); // required
        info.Glyf = unchecked((int)FindTable(data, fontstart, "glyf")); // required
        info.Hhea = unchecked((int)FindTable(data, fontstart, "hhea")); // required
        info.Hmtx = unchecked((int)FindTable(data, fontstart, "hmtx")); // required
        info.Kern = unchecked((int)FindTable(data, fontstart, "kern")); // not required
        info.Gpos = unchecked((int)FindTable(data, fontstart, "GPOS")); // not required

        if (cmap == 0 || info.Head == 0 || info.Hhea == 0 || info.Hmtx == 0)
        {
            return false;
        }

        if (info.Glyf != 0)
        {
            // required for truetype
            if (info.Loca == 0)
            {
                return false;
            }
        }
        else
        {
            // initialization for CFF / Type2 fonts (OTF)
            Span<uint> cstype = [2];
            Span<uint> charstrings = [0];
            Span<uint> fdarrayoff = [0];
            Span<uint> fdselectoff = [0];

            uint cff = FindTable(data, fontstart, "CFF ");
            if (cff == 0)
            {
                return false;
            }

            info.Fontdicts = NewBuf(null, 0, 0);
            info.Fdselect = NewBuf(null, 0, 0);

            // @TODO this should use size from table (not 512MB)
            info.Cff = NewBuf(data, unchecked((int)cff), 512 * 1024 * 1024);
            Buf b = info.Cff;

            // read the header
            BufSkip(ref b, 2);
            BufSeek(ref b, BufGet8(ref b)); // hdrsize

            CffGetIndex(ref b); // name INDEX
            Buf topdictidx = CffGetIndex(ref b);
            Buf topdict = CffIndexGet(topdictidx, 0);
            CffGetIndex(ref b); // string INDEX
            info.Gsubrs = CffGetIndex(ref b);

            DictGetInts(ref topdict, 17, 1, charstrings);
            DictGetInts(ref topdict, 0x100 | 6, 1, cstype);
            DictGetInts(ref topdict, 0x100 | 36, 1, fdarrayoff);
            DictGetInts(ref topdict, 0x100 | 37, 1, fdselectoff);
            info.Subrs = GetSubrs(b, topdict);

            // we only support Type 2 charstrings
            if (cstype[0] != 2)
            {
                return false;
            }

            if (charstrings[0] == 0)
            {
                return false;
            }

            if (fdarrayoff[0] != 0)
            {
                // looks like a CID font
                if (fdselectoff[0] == 0)
                {
                    return false;
                }

                BufSeek(ref b, unchecked((int)fdarrayoff[0]));
                info.Fontdicts = CffGetIndex(ref b);
                info.Fdselect = BufRange(b, unchecked((int)fdselectoff[0]), b.Size - unchecked((int)fdselectoff[0]));
            }

            BufSeek(ref b, unchecked((int)charstrings[0]));
            info.Charstrings = CffGetIndex(ref b);
        }

        uint t = FindTable(data, fontstart, "maxp");
        info.NumGlyphs = t != 0 ? TtUShort(data, unchecked((int)t + 4)) : 0xffff;

        int icmap = unchecked((int)cmap);
        int numTables = TtUShort(data, icmap + 2);
        info.IndexMap = 0;
        for (int i = 0; i < numTables; ++i)
        {
            int encodingRecord = icmap + 4 + (8 * i);
            // find an encoding we understand:
            switch (TtUShort(data, encodingRecord))
            {
                case PlatformIdMicrosoft:
                    switch (TtUShort(data, encodingRecord + 2))
                    {
                        case MsEidUnicodeBmp:
                        case MsEidUnicodeFull:
                            // MS/Unicode
                            info.IndexMap = unchecked((int)(cmap + TtULong(data, encodingRecord + 4)));
                            break;
                    }

                    break;
                case PlatformIdUnicode:
                    // Mac/iOS has these
                    // all the encodingIDs are unicode, so we don't bother to check it
                    info.IndexMap = unchecked((int)(cmap + TtULong(data, encodingRecord + 4)));
                    break;
            }
        }

        if (info.IndexMap == 0)
        {
            return false;
        }

        info.IndexToLocFormat = TtUShort(data, info.Head + 50);
        return true;
    }

    /// <summary>码位 → 字形索引；0 为字体中没有。</summary>
    internal static int FindGlyphIndex(FontInfo info, int unicodeCodepoint)
    {
        byte[] data = info.Data;
        int indexMap = info.IndexMap;

        ushort format = TtUShort(data, indexMap + 0);
        if (format == 0)
        {
            // apple byte encoding
            int bytes = TtUShort(data, indexMap + 2);
            if (unicodeCodepoint < bytes - 6)
            {
                return TtByte(data, indexMap + 6 + unicodeCodepoint);
            }

            return 0;
        }
        else if (format == 6)
        {
            uint first = TtUShort(data, indexMap + 6);
            uint count = TtUShort(data, indexMap + 8);
            if (unchecked((uint)unicodeCodepoint) >= first && unchecked((uint)unicodeCodepoint) < first + count)
            {
                return TtUShort(data, unchecked(indexMap + 10 + (int)((uint)unicodeCodepoint - first) * 2));
            }

            return 0;
        }
        else if (format == 2)
        {
            // @TODO: high-byte mapping for japanese/chinese/korean
            return 0;
        }
        else if (format == 4)
        {
            ushort segcount = (ushort)(TtUShort(data, indexMap + 6) >> 1);
            ushort searchRange = (ushort)(TtUShort(data, indexMap + 8) >> 1);
            ushort entrySelector = TtUShort(data, indexMap + 10);
            ushort rangeShift = (ushort)(TtUShort(data, indexMap + 12) >> 1);

            // do a binary search of the segments
            uint endCount = unchecked((uint)(indexMap + 14));
            uint search = endCount;

            if (unicodeCodepoint > 0xffff)
            {
                return 0;
            }

            if (unicodeCodepoint >= TtUShort(data, unchecked((int)(search + (uint)(rangeShift * 2)))))
            {
                search += (uint)(rangeShift * 2);
            }

            // now decrement to bias correctly to find smallest
            search = unchecked(search - 2);
            while (entrySelector != 0)
            {
                searchRange >>= 1;
                ushort end = TtUShort(data, unchecked((int)(search + (uint)(searchRange * 2))));
                if (unicodeCodepoint > end)
                {
                    search += (uint)(searchRange * 2);
                }

                --entrySelector;
            }

            search = unchecked(search + 2);

            {
                ushort item = unchecked((ushort)((search - endCount) >> 1));

                ushort start = TtUShort(data, indexMap + 14 + (segcount * 2) + 2 + (2 * item));
                if (unicodeCodepoint < start)
                {
                    return 0;
                }

                ushort offset = TtUShort(data, indexMap + 14 + (segcount * 6) + 2 + (2 * item));
                if (offset == 0)
                {
                    return unchecked((ushort)(unicodeCodepoint + TtShort(data, indexMap + 14 + (segcount * 4) + 2 + (2 * item))));
                }

                return TtUShort(data, offset + ((unicodeCodepoint - start) * 2) + indexMap + 14 + (segcount * 6) + 2 + (2 * item));
            }
        }
        else if (format == 12 || format == 13)
        {
            uint ngroups = TtULong(data, indexMap + 12);
            int low = 0;
            int high = unchecked((int)ngroups);
            // Binary search the right group.
            while (low < high)
            {
                int mid = low + ((high - low) >> 1); // rounds down, so low <= mid < high
                uint startChar = TtULong(data, indexMap + 16 + (mid * 12));
                uint endChar = TtULong(data, indexMap + 16 + (mid * 12) + 4);
                if (unchecked((uint)unicodeCodepoint) < startChar)
                {
                    high = mid;
                }
                else if (unchecked((uint)unicodeCodepoint) > endChar)
                {
                    low = mid + 1;
                }
                else
                {
                    uint startGlyph = TtULong(data, indexMap + 16 + (mid * 12) + 8);
                    if (format == 12)
                    {
                        return unchecked((int)(startGlyph + (uint)unicodeCodepoint - startChar));
                    }
                    else
                    {
                        // format == 13
                        return unchecked((int)startGlyph);
                    }
                }
            }

            return 0; // not found
        }

        // @TODO
        return 0;
    }

    private static void SetVertex(ref Vertex v, byte type, int x, int y, int cx, int cy)
    {
        v.Type = type;
        v.X = unchecked((short)x);
        v.Y = unchecked((short)y);
        v.Cx = unchecked((short)cx);
        v.Cy = unchecked((short)cy);
    }

    private static int GetGlyfOffset(FontInfo info, int glyphIndex)
    {
        int g1;
        int g2;

        if (glyphIndex >= info.NumGlyphs)
        {
            return -1; // glyph index out of range
        }

        if (info.IndexToLocFormat >= 2)
        {
            return -1; // unknown index->glyph map format
        }

        if (info.IndexToLocFormat == 0)
        {
            g1 = info.Glyf + (TtUShort(info.Data, info.Loca + (glyphIndex * 2)) * 2);
            g2 = info.Glyf + (TtUShort(info.Data, info.Loca + (glyphIndex * 2) + 2) * 2);
        }
        else
        {
            g1 = unchecked((int)((uint)info.Glyf + TtULong(info.Data, info.Loca + (glyphIndex * 4))));
            g2 = unchecked((int)((uint)info.Glyf + TtULong(info.Data, info.Loca + (glyphIndex * 4) + 4)));
        }

        return g1 == g2 ? -1 : g1; // if length is 0, return -1
    }

    private static int CloseShape(Vertex[] vertices, int numVertices, bool wasOff, bool startOff, int sx, int sy, int scx, int scy, int cx, int cy)
    {
        if (startOff)
        {
            if (wasOff)
            {
                SetVertex(ref vertices[numVertices++], VCurve, (cx + scx) >> 1, (cy + scy) >> 1, cx, cy);
            }

            SetVertex(ref vertices[numVertices++], VCurve, sx, sy, scx, scy);
        }
        else
        {
            if (wasOff)
            {
                SetVertex(ref vertices[numVertices++], VCurve, sx, sy, cx, cy);
            }
            else
            {
                SetVertex(ref vertices[numVertices++], VLine, sx, sy, 0, 0);
            }
        }

        return numVertices;
    }

    private static Vertex VertexAt(Vertex[] v, int i) => (uint)i < (uint)v.Length ? v[i] : default;

    private static int GetGlyphShapeTT(FontInfo info, int glyphIndex, out Vertex[]? pvertices) => GetGlyphShapeTT(info, glyphIndex, out pvertices, []);

    /// <summary>
    /// 组合字形引用自身或成环时原版无界递归（栈溢出）。这里递归路径上已在展开的字形、或嵌套超过 <see cref="MaxCompositeDepth"/> 层，
    /// 都当作无轮廓（实际字体嵌套只有几层，不受影响）。
    /// </summary>
    private const int MaxCompositeDepth = 16;

    private static int GetGlyphShapeTT(FontInfo info, int glyphIndex, out Vertex[]? pvertices, List<int> active)
    {
        if (active.Count > MaxCompositeDepth || active.Contains(glyphIndex))
        {
            pvertices = null;
            return 0;
        }

        byte[] data = info.Data;
        Vertex[]? vertices = null;
        int numVertices = 0;
        int g = GetGlyfOffset(info, glyphIndex);

        pvertices = null;

        if (g < 0)
        {
            return 0;
        }

        short numberOfContours = TtShort(data, g);

        if (numberOfContours > 0)
        {
            byte flags = 0;
            byte flagcount;
            int j = 0;
            bool wasOff = false;
            bool startOff = false;
            int x;
            int y;
            int cx;
            int cy;
            int sx;
            int sy;
            int scx;
            int scy;
            int endPtsOfContours = g + 10;
            int ins = TtUShort(data, g + 10 + (numberOfContours * 2));
            int points = g + 10 + (numberOfContours * 2) + 2 + ins;

            int n = 1 + TtUShort(data, endPtsOfContours + (numberOfContours * 2) - 2);

            int m = n + (2 * numberOfContours); // a loose bound on how many vertices we might need
            vertices = new Vertex[m];

            int nextMove = 0;
            flagcount = 0;

            // in first pass, we load uninterpreted data into the allocated array above, shifted to the end of the array
            // so we won't overwrite it when we create our final data starting from the front

            int off = m - n;

            // first load flags

            for (int i = 0; i < n; ++i)
            {
                if (flagcount == 0)
                {
                    flags = TtByte(data, points++);
                    if ((flags & 8) != 0)
                    {
                        flagcount = TtByte(data, points++);
                    }
                }
                else
                {
                    --flagcount;
                }

                vertices[off + i].Type = flags;
            }

            // now load x coordinates
            x = 0;
            for (int i = 0; i < n; ++i)
            {
                flags = vertices[off + i].Type;
                if ((flags & 2) != 0)
                {
                    short dx = TtByte(data, points++);
                    x += (flags & 16) != 0 ? dx : -dx; // ???
                }
                else
                {
                    if ((flags & 16) == 0)
                    {
                        x += unchecked((short)((TtByte(data, points) * 256) + TtByte(data, points + 1)));
                        points += 2;
                    }
                }

                vertices[off + i].X = unchecked((short)x);
            }

            // now load y coordinates
            y = 0;
            for (int i = 0; i < n; ++i)
            {
                flags = vertices[off + i].Type;
                if ((flags & 4) != 0)
                {
                    short dy = TtByte(data, points++);
                    y += (flags & 32) != 0 ? dy : -dy; // ???
                }
                else
                {
                    if ((flags & 32) == 0)
                    {
                        y += unchecked((short)((TtByte(data, points) * 256) + TtByte(data, points + 1)));
                        points += 2;
                    }
                }

                vertices[off + i].Y = unchecked((short)y);
            }

            // now convert them to our format
            numVertices = 0;
            sx = sy = cx = cy = scx = scy = 0;
            for (int i = 0; i < n; ++i)
            {
                flags = vertices[off + i].Type;
                x = vertices[off + i].X;
                y = vertices[off + i].Y;

                if (nextMove == i)
                {
                    if (i != 0)
                    {
                        numVertices = CloseShape(vertices, numVertices, wasOff, startOff, sx, sy, scx, scy, cx, cy);
                    }

                    // now start the new one
                    startOff = (flags & 1) == 0;
                    if (startOff)
                    {
                        // if we start off with an off-curve point, we need to find a point on the curve where we can start, and save
                        // some state for the wraparound.
                        scx = x;
                        scy = y;
                        Vertex next = VertexAt(vertices, off + i + 1);
                        if ((next.Type & 1) == 0)
                        {
                            // next point is also a curve point, so interpolate an on-point curve
                            sx = (x + next.X) >> 1;
                            sy = (y + next.Y) >> 1;
                        }
                        else
                        {
                            // otherwise just use the next point as our start point
                            sx = next.X;
                            sy = next.Y;
                            ++i; // we're using point i+1 as the starting point, so skip it
                        }
                    }
                    else
                    {
                        sx = x;
                        sy = y;
                    }

                    SetVertex(ref vertices[numVertices++], VMove, sx, sy, 0, 0);
                    wasOff = false;
                    nextMove = 1 + TtUShort(data, endPtsOfContours + (j * 2));
                    ++j;
                }
                else
                {
                    if ((flags & 1) == 0)
                    {
                        // if it's a curve
                        if (wasOff)
                        {
                            // two off-curve control points in a row means interpolate an on-curve midpoint
                            SetVertex(ref vertices[numVertices++], VCurve, (cx + x) >> 1, (cy + y) >> 1, cx, cy);
                        }

                        cx = x;
                        cy = y;
                        wasOff = true;
                    }
                    else
                    {
                        if (wasOff)
                        {
                            SetVertex(ref vertices[numVertices++], VCurve, x, y, cx, cy);
                        }
                        else
                        {
                            SetVertex(ref vertices[numVertices++], VLine, x, y, 0, 0);
                        }

                        wasOff = false;
                    }
                }
            }

            numVertices = CloseShape(vertices, numVertices, wasOff, startOff, sx, sy, scx, scy, cx, cy);
        }
        else if (numberOfContours == -1)
        {
            // Compound shapes.
            bool more = true;
            int comp = g + 10;
            numVertices = 0;
            vertices = null;
            Span<float> mtx = stackalloc float[6];
            while (more)
            {
                mtx[0] = 1;
                mtx[1] = 0;
                mtx[2] = 0;
                mtx[3] = 1;
                mtx[4] = 0;
                mtx[5] = 0;

                ushort flags = unchecked((ushort)TtShort(data, comp));
                comp += 2;
                ushort gidx = unchecked((ushort)TtShort(data, comp));
                comp += 2;

                if ((flags & 2) != 0)
                {
                    // XY values
                    if ((flags & 1) != 0)
                    {
                        // shorts
                        mtx[4] = TtShort(data, comp);
                        comp += 2;
                        mtx[5] = TtShort(data, comp);
                        comp += 2;
                    }
                    else
                    {
                        mtx[4] = TtChar(data, comp);
                        comp += 1;
                        mtx[5] = TtChar(data, comp);
                        comp += 1;
                    }
                }

                // else: @TODO handle matching point
                if ((flags & (1 << 3)) != 0)
                {
                    // WE_HAVE_A_SCALE
                    mtx[0] = mtx[3] = TtShort(data, comp) / 16384.0f;
                    comp += 2;
                    mtx[1] = mtx[2] = 0;
                }
                else if ((flags & (1 << 6)) != 0)
                {
                    // WE_HAVE_AN_X_AND_YSCALE
                    mtx[0] = TtShort(data, comp) / 16384.0f;
                    comp += 2;
                    mtx[1] = mtx[2] = 0;
                    mtx[3] = TtShort(data, comp) / 16384.0f;
                    comp += 2;
                }
                else if ((flags & (1 << 7)) != 0)
                {
                    // WE_HAVE_A_TWO_BY_TWO
                    mtx[0] = TtShort(data, comp) / 16384.0f;
                    comp += 2;
                    mtx[1] = TtShort(data, comp) / 16384.0f;
                    comp += 2;
                    mtx[2] = TtShort(data, comp) / 16384.0f;
                    comp += 2;
                    mtx[3] = TtShort(data, comp) / 16384.0f;
                    comp += 2;
                }

                // Find transformation scales.（原版此处为 fma(mtx0, mtx0, mtx1²) 与 fma(mtx2, mtx2, mtx3²)，float 开方）
                float mScale = MathF.Sqrt((mtx[0] * mtx[0]) + (mtx[1] * mtx[1]));
                float nScale = MathF.Sqrt((mtx[2] * mtx[2]) + (mtx[3] * mtx[3]));

                // Get indexed glyph.
                active.Add(glyphIndex);
                int compNumVerts = GetGlyphShapeTT(info, gidx, out Vertex[]? compVerts, active);
                active.RemoveAt(active.Count - 1); // 组合字形只在 glyf 字体中，原版 GetGlyphShape 此时即 TT 路径
                if (compNumVerts > 0 && compVerts is not null)
                {
                    // Transform vertices.（原版：m × (fma(mtx0, x, mtx2·y) + mtx4)，n × (fma(mtx1, x, mtx3·y) + mtx5)，再经 int32 截断存 short）
                    for (int i = 0; i < compNumVerts; ++i)
                    {
                        ref Vertex v = ref compVerts[i];
                        float xf = v.X;
                        float yf = v.Y;
                        v.X = unchecked((short)(int)(mScale * ((mtx[0] * xf) + (mtx[2] * yf) + mtx[4])));
                        v.Y = unchecked((short)(int)(nScale * ((mtx[1] * xf) + (mtx[3] * yf) + mtx[5])));
                        xf = v.Cx;
                        yf = v.Cy;
                        v.Cx = unchecked((short)(int)(mScale * ((mtx[0] * xf) + (mtx[2] * yf) + mtx[4])));
                        v.Cy = unchecked((short)(int)(nScale * ((mtx[1] * xf) + (mtx[3] * yf) + mtx[5])));
                    }

                    // Append vertices.
                    var tmp = new Vertex[numVertices + compNumVerts];
                    if (numVertices > 0 && vertices is not null)
                    {
                        Array.Copy(vertices, tmp, numVertices);
                    }

                    Array.Copy(compVerts, 0, tmp, numVertices, compNumVerts);
                    vertices = tmp;
                    numVertices += compNumVerts;
                }

                // More components ?
                more = (flags & (1 << 5)) != 0;
            }
        }

        // numberOfContours < -1: @TODO other compound variations?；== 0: do nothing
        pvertices = vertices;
        return numVertices;
    }

    /// <summary>stbtt__csctx：Type2 字符串解释器的输出上下文（bounds 为计数趟）。</summary>
    private sealed class Csctx
    {
        public bool Bounds;
        public bool Started;
        public float FirstX;
        public float FirstY;
        public float X;
        public float Y;
        public int MinX;
        public int MaxX;
        public int MinY;
        public int MaxY;
        public Vertex[]? PVertices;
        public int NumVertices;
    }

    private static void TrackVertex(Csctx c, int x, int y)
    {
        if (x > c.MaxX || !c.Started)
        {
            c.MaxX = x;
        }

        if (y > c.MaxY || !c.Started)
        {
            c.MaxY = y;
        }

        if (x < c.MinX || !c.Started)
        {
            c.MinX = x;
        }

        if (y < c.MinY || !c.Started)
        {
            c.MinY = y;
        }

        c.Started = true;
    }

    private static void CsctxV(Csctx c, byte type, int x, int y, int cx, int cy, int cx1, int cy1)
    {
        if (c.Bounds)
        {
            TrackVertex(c, x, y);
            if (type == VCubic)
            {
                TrackVertex(c, cx, cy);
                TrackVertex(c, cx1, cy1);
            }
        }
        else
        {
            ref Vertex v = ref c.PVertices![c.NumVertices];
            SetVertex(ref v, type, x, y, cx, cy);
            v.Cx1 = unchecked((short)cx1);
            v.Cy1 = unchecked((short)cy1);
        }

        c.NumVertices++;
    }

    private static void CsctxCloseShape(Csctx ctx)
    {
        if (ctx.FirstX != ctx.X || ctx.FirstY != ctx.Y)
        {
            CsctxV(ctx, VLine, (int)ctx.FirstX, (int)ctx.FirstY, 0, 0, 0, 0);
        }
    }

    private static void CsctxRMoveTo(Csctx ctx, float dx, float dy)
    {
        CsctxCloseShape(ctx);
        ctx.FirstX = ctx.X = ctx.X + dx;
        ctx.FirstY = ctx.Y = ctx.Y + dy;
        CsctxV(ctx, VMove, (int)ctx.X, (int)ctx.Y, 0, 0, 0, 0);
    }

    private static void CsctxRLineTo(Csctx ctx, float dx, float dy)
    {
        ctx.X += dx;
        ctx.Y += dy;
        CsctxV(ctx, VLine, (int)ctx.X, (int)ctx.Y, 0, 0, 0, 0);
    }

    private static void CsctxRCCurveTo(Csctx ctx, float dx1, float dy1, float dx2, float dy2, float dx3, float dy3)
    {
        float cx1 = ctx.X + dx1;
        float cy1 = ctx.Y + dy1;
        float cx2 = cx1 + dx2;
        float cy2 = cy1 + dy2;
        ctx.X = cx2 + dx3;
        ctx.Y = cy2 + dy3;
        CsctxV(ctx, VCubic, (int)ctx.X, (int)ctx.Y, (int)cx1, (int)cy1, (int)cx2, (int)cy2);
    }

    private static Buf GetSubr(Buf idx, int n)
    {
        int count = CffIndexCount(ref idx);
        int bias = 107;
        if (count >= 33900)
        {
            bias = 32768;
        }
        else if (count >= 1240)
        {
            bias = 1131;
        }

        n += bias;
        if (n < 0 || n >= count)
        {
            return NewBuf(null, 0, 0);
        }

        return CffIndexGet(idx, n);
    }

    private static Buf CidGetGlyphSubrs(FontInfo info, int glyphIndex)
    {
        Buf fdselect = info.Fdselect;
        int fdselector = -1;

        BufSeek(ref fdselect, 0);
        int fmt = BufGet8(ref fdselect);
        if (fmt == 0)
        {
            // untested
            BufSkip(ref fdselect, glyphIndex);
            fdselector = BufGet8(ref fdselect);
        }
        else if (fmt == 3)
        {
            int nranges = (int)BufGet(ref fdselect, 2);
            int start = (int)BufGet(ref fdselect, 2);
            for (int i = 0; i < nranges; i++)
            {
                int v = BufGet8(ref fdselect);
                int end = (int)BufGet(ref fdselect, 2);
                if (glyphIndex >= start && glyphIndex < end)
                {
                    fdselector = v;
                    break;
                }

                start = end;
            }
        }

        // 原版此处 "if (fdselector == -1) stbtt__new_buf(NULL, 0);" 没有 return，照原样继续。
        return GetSubrs(info.Cff, CffIndexGet(info.Fontdicts, fdselector));
    }

    /// <summary>Type2 字符串解释器（忽略提示与宽度，flex 一律按贝塞尔）。成功为 true。</summary>
    private static bool RunCharstring(FontInfo info, int glyphIndex, Csctx c)
    {
        bool inHeader = true;
        int maskbits = 0;
        int subrStackHeight = 0;
        int sp = 0;
        bool hasSubrs = false;
        Span<float> s = stackalloc float[48];
        var subrStack = new Buf[10];
        Buf subrs = info.Subrs;
        float f;

        // this currently ignores the initial width value, which isn't needed if we have hmtx
        Buf b = CffIndexGet(info.Charstrings, glyphIndex);
        while (b.Cursor < b.Size)
        {
            int i = 0;
            bool clearStack = true;
            int b0 = BufGet8(ref b);
            switch (b0)
            {
                // @TODO implement hinting
                case 0x13: // hintmask
                case 0x14: // cntrmask
                    if (inHeader)
                    {
                        maskbits += sp / 2; // implicit "vstem"
                    }

                    inHeader = false;
                    BufSkip(ref b, (maskbits + 7) / 8);
                    break;

                case 0x01: // hstem
                case 0x03: // vstem
                case 0x12: // hstemhm
                case 0x17: // vstemhm
                    maskbits += sp / 2;
                    break;

                case 0x15: // rmoveto
                    inHeader = false;
                    if (sp < 2)
                    {
                        return false;
                    }

                    CsctxRMoveTo(c, s[sp - 2], s[sp - 1]);
                    break;
                case 0x04: // vmoveto
                    inHeader = false;
                    if (sp < 1)
                    {
                        return false;
                    }

                    CsctxRMoveTo(c, 0, s[sp - 1]);
                    break;
                case 0x16: // hmoveto
                    inHeader = false;
                    if (sp < 1)
                    {
                        return false;
                    }

                    CsctxRMoveTo(c, s[sp - 1], 0);
                    break;

                case 0x05: // rlineto
                    if (sp < 2)
                    {
                        return false;
                    }

                    for (; i + 1 < sp; i += 2)
                    {
                        CsctxRLineTo(c, s[i], s[i + 1]);
                    }

                    break;

                // hlineto/vlineto and vhcurveto/hvcurveto alternate horizontal and vertical
                // starting from a different place.（原版用 goto 跳进循环中段，此处以交替相位等价表达）

                case 0x07: // vlineto
                case 0x06: // hlineto
                    {
                        if (sp < 1)
                        {
                            return false;
                        }

                        bool vertical = b0 == 0x07;
                        for (; ;)
                        {
                            if (i >= sp)
                            {
                                break;
                            }

                            if (vertical)
                            {
                                CsctxRLineTo(c, 0, s[i]);
                            }
                            else
                            {
                                CsctxRLineTo(c, s[i], 0);
                            }

                            i++;
                            vertical = !vertical;
                        }

                        break;
                    }

                case 0x1F: // hvcurveto
                case 0x1E: // vhcurveto
                    {
                        if (sp < 4)
                        {
                            return false;
                        }

                        bool horizontalFirst = b0 == 0x1F;
                        for (; ;)
                        {
                            if (i + 3 >= sp)
                            {
                                break;
                            }

                            if (horizontalFirst)
                            {
                                CsctxRCCurveTo(c, s[i], 0, s[i + 1], s[i + 2], (sp - i == 5) ? s[i + 4] : 0.0f, s[i + 3]);
                            }
                            else
                            {
                                CsctxRCCurveTo(c, 0, s[i], s[i + 1], s[i + 2], s[i + 3], (sp - i == 5) ? s[i + 4] : 0.0f);
                            }

                            i += 4;
                            horizontalFirst = !horizontalFirst;
                        }

                        break;
                    }

                case 0x08: // rrcurveto
                    if (sp < 6)
                    {
                        return false;
                    }

                    for (; i + 5 < sp; i += 6)
                    {
                        CsctxRCCurveTo(c, s[i], s[i + 1], s[i + 2], s[i + 3], s[i + 4], s[i + 5]);
                    }

                    break;

                case 0x18: // rcurveline
                    if (sp < 8)
                    {
                        return false;
                    }

                    for (; i + 5 < sp - 2; i += 6)
                    {
                        CsctxRCCurveTo(c, s[i], s[i + 1], s[i + 2], s[i + 3], s[i + 4], s[i + 5]);
                    }

                    if (i + 1 >= sp)
                    {
                        return false;
                    }

                    CsctxRLineTo(c, s[i], s[i + 1]);
                    break;

                case 0x19: // rlinecurve
                    if (sp < 8)
                    {
                        return false;
                    }

                    for (; i + 1 < sp - 6; i += 2)
                    {
                        CsctxRLineTo(c, s[i], s[i + 1]);
                    }

                    if (i + 5 >= sp)
                    {
                        return false;
                    }

                    CsctxRCCurveTo(c, s[i], s[i + 1], s[i + 2], s[i + 3], s[i + 4], s[i + 5]);
                    break;

                case 0x1A: // vvcurveto
                case 0x1B: // hhcurveto
                    if (sp < 4)
                    {
                        return false;
                    }

                    f = 0.0f;
                    if ((sp & 1) != 0)
                    {
                        f = s[i];
                        i++;
                    }

                    for (; i + 3 < sp; i += 4)
                    {
                        if (b0 == 0x1B)
                        {
                            CsctxRCCurveTo(c, s[i], f, s[i + 1], s[i + 2], s[i + 3], 0.0f);
                        }
                        else
                        {
                            CsctxRCCurveTo(c, f, s[i], s[i + 1], s[i + 2], 0.0f, s[i + 3]);
                        }

                        f = 0.0f;
                    }

                    break;

                case 0x0A: // callsubr
                case 0x1D: // callgsubr
                    {
                        if (b0 == 0x0A && !hasSubrs)
                        {
                            if (info.Fdselect.Size != 0)
                            {
                                subrs = CidGetGlyphSubrs(info, glyphIndex);
                            }

                            hasSubrs = true;
                        }

                        // fallthrough
                        if (sp < 1)
                        {
                            return false;
                        }

                        int v = (int)s[--sp];
                        if (subrStackHeight >= 10)
                        {
                            return false;
                        }

                        subrStack[subrStackHeight++] = b;
                        b = GetSubr(b0 == 0x0A ? subrs : info.Gsubrs, v);
                        if (b.Size == 0)
                        {
                            return false;
                        }

                        b.Cursor = 0;
                        clearStack = false;
                        break;
                    }

                case 0x0B: // return
                    if (subrStackHeight <= 0)
                    {
                        return false;
                    }

                    b = subrStack[--subrStackHeight];
                    clearStack = false;
                    break;

                case 0x0E: // endchar
                    CsctxCloseShape(c);
                    return true;

                case 0x0C:
                    {
                        // two-byte escape
                        float dx1;
                        float dx2;
                        float dx3;
                        float dx4;
                        float dx5;
                        float dx6;
                        float dy1;
                        float dy2;
                        float dy3;
                        float dy4;
                        float dy5;
                        float dy6;
                        int b1 = BufGet8(ref b);
                        switch (b1)
                        {
                            // @TODO These "flex" implementations ignore the flex-depth and resolution,
                            // and always draw beziers.
                            case 0x22: // hflex
                                if (sp < 7)
                                {
                                    return false;
                                }

                                dx1 = s[0];
                                dx2 = s[1];
                                dy2 = s[2];
                                dx3 = s[3];
                                dx4 = s[4];
                                dx5 = s[5];
                                dx6 = s[6];
                                CsctxRCCurveTo(c, dx1, 0, dx2, dy2, dx3, 0);
                                CsctxRCCurveTo(c, dx4, 0, dx5, -dy2, dx6, 0);
                                break;

                            case 0x23: // flex
                                if (sp < 13)
                                {
                                    return false;
                                }

                                dx1 = s[0];
                                dy1 = s[1];
                                dx2 = s[2];
                                dy2 = s[3];
                                dx3 = s[4];
                                dy3 = s[5];
                                dx4 = s[6];
                                dy4 = s[7];
                                dx5 = s[8];
                                dy5 = s[9];
                                dx6 = s[10];
                                dy6 = s[11];
                                // fd is s[12]
                                CsctxRCCurveTo(c, dx1, dy1, dx2, dy2, dx3, dy3);
                                CsctxRCCurveTo(c, dx4, dy4, dx5, dy5, dx6, dy6);
                                break;

                            case 0x24: // hflex1
                                if (sp < 9)
                                {
                                    return false;
                                }

                                dx1 = s[0];
                                dy1 = s[1];
                                dx2 = s[2];
                                dy2 = s[3];
                                dx3 = s[4];
                                dx4 = s[5];
                                dx5 = s[6];
                                dy5 = s[7];
                                dx6 = s[8];
                                CsctxRCCurveTo(c, dx1, dy1, dx2, dy2, dx3, 0);
                                CsctxRCCurveTo(c, dx4, 0, dx5, dy5, dx6, -(dy1 + dy2 + dy5));
                                break;

                            case 0x25: // flex1
                                if (sp < 11)
                                {
                                    return false;
                                }

                                dx1 = s[0];
                                dy1 = s[1];
                                dx2 = s[2];
                                dy2 = s[3];
                                dx3 = s[4];
                                dy3 = s[5];
                                dx4 = s[6];
                                dy4 = s[7];
                                dx5 = s[8];
                                dy5 = s[9];
                                dx6 = dy6 = s[10];
                                float dx = dx1 + dx2 + dx3 + dx4 + dx5;
                                float dy = dy1 + dy2 + dy3 + dy4 + dy5;
                                if (MathF.Abs(dx) > MathF.Abs(dy))
                                {
                                    dy6 = -dy;
                                }
                                else
                                {
                                    dx6 = -dx;
                                }

                                CsctxRCCurveTo(c, dx1, dy1, dx2, dy2, dx3, dy3);
                                CsctxRCCurveTo(c, dx4, dy4, dx5, dy5, dx6, dy6);
                                break;

                            default:
                                return false; // unimplemented
                        }

                        break;
                    }

                default:
                    if (b0 != 255 && b0 != 28 && (b0 < 32 || b0 > 254))
                    {
                        return false; // reserved operator
                    }

                    // push immediate
                    if (b0 == 255)
                    {
                        f = unchecked((int)BufGet(ref b, 4)) / (float)0x10000;
                    }
                    else
                    {
                        BufSkip(ref b, -1);
                        f = unchecked((short)CffInt(ref b));
                    }

                    if (sp >= 48)
                    {
                        return false; // push stack overflow
                    }

                    s[sp++] = f;
                    clearStack = false;
                    break;
            }

            if (clearStack)
            {
                sp = 0;
            }
        }

        return false; // no endchar
    }

    private static int GetGlyphShapeT2(FontInfo info, int glyphIndex, out Vertex[]? pvertices)
    {
        // runs the charstring twice, once to count and once to output (to avoid realloc)
        var countCtx = new Csctx { Bounds = true };
        var outputCtx = new Csctx { Bounds = false };
        if (RunCharstring(info, glyphIndex, countCtx))
        {
            pvertices = new Vertex[countCtx.NumVertices];
            outputCtx.PVertices = pvertices;
            if (RunCharstring(info, glyphIndex, outputCtx))
            {
                return outputCtx.NumVertices;
            }
        }

        pvertices = null;
        return 0;
    }

    /// <summary>无 CFF 走 glyf，否则走 Type2。返回顶点数（数组可能更长）。</summary>
    internal static int GetGlyphShape(FontInfo info, int glyphIndex, out Vertex[]? pvertices) =>
        info.Cff.Size == 0 ? GetGlyphShapeTT(info, glyphIndex, out pvertices) : GetGlyphShapeT2(info, glyphIndex, out pvertices);

    internal static void GetGlyphHMetrics(FontInfo info, int glyphIndex, out int advanceWidth, out int leftSideBearing)
    {
        ushort numOfLongHorMetrics = TtUShort(info.Data, info.Hhea + 34);
        if (glyphIndex < numOfLongHorMetrics)
        {
            advanceWidth = TtShort(info.Data, info.Hmtx + (4 * glyphIndex));
            leftSideBearing = TtShort(info.Data, info.Hmtx + (4 * glyphIndex) + 2);
        }
        else
        {
            advanceWidth = TtShort(info.Data, info.Hmtx + (4 * (numOfLongHorMetrics - 1)));
            leftSideBearing = TtShort(info.Data, info.Hmtx + (4 * numOfLongHorMetrics) + (2 * (glyphIndex - numOfLongHorMetrics)));
        }
    }

    internal static void GetFontVMetrics(FontInfo info, out int ascent, out int descent, out int lineGap)
    {
        ascent = TtShort(info.Data, info.Hhea + 4);
        descent = TtShort(info.Data, info.Hhea + 6);
        lineGap = TtShort(info.Data, info.Hhea + 8);
    }

    internal static float ScaleForMappingEmToPixels(FontInfo info, float pixels)
    {
        int unitsPerEm = TtUShort(info.Data, info.Head + 18);
        return pixels / unitsPerEm;
    }

    private static void AddPoint(Point[]? points, int n, float x, float y)
    {
        if (points is null)
        {
            return; // during first pass, it's unallocated
        }

        points[n].X = x;
        points[n].Y = y;
    }

    /// <summary>平方和按原版构建为 fma(dx, dx, dy²)。</summary>
    private static void TesselateCurve(Point[]? points, ref int numPoints, float x0, float y0, float x1, float y1, float x2, float y2, float objspaceFlatnessSquared, int n)
    {
        // midpoint
        float mx = (x0 + (2 * x1) + x2) / 4;
        float my = (y0 + (2 * y1) + y2) / 4;
        // versus directly drawn line
        float dx = ((x0 + x2) / 2) - mx;
        float dy = ((y0 + y2) / 2) - my;
        if (n > 16)
        {
            return; // 65536 segments on one curve better be enough!
        }

        if ((dx * dx) + (dy * dy) > objspaceFlatnessSquared)
        {
            // half-pixel error allowed... need to be smaller if AA
            TesselateCurve(points, ref numPoints, x0, y0, (x0 + x1) / 2.0f, (y0 + y1) / 2.0f, mx, my, objspaceFlatnessSquared, n + 1);
            TesselateCurve(points, ref numPoints, mx, my, (x1 + x2) / 2.0f, (y1 + y2) / 2.0f, x2, y2, objspaceFlatnessSquared, n + 1);
        }
        else
        {
            AddPoint(points, numPoints, x2, y2);
            numPoints++;
        }
    }

    /// <summary>各平方和按原版构建为 fma，float 开方。</summary>
    private static void TesselateCubic(Point[]? points, ref int numPoints, float x0, float y0, float x1, float y1, float x2, float y2, float x3, float y3, float objspaceFlatnessSquared, int n)
    {
        // @TODO this "flatness" calculation is just made-up nonsense that seems to work well enough
        float dx0 = x1 - x0;
        float dy0 = y1 - y0;
        float dx1 = x2 - x1;
        float dy1 = y2 - y1;
        float dx2 = x3 - x2;
        float dy2 = y3 - y2;
        float dx = x3 - x0;
        float dy = y3 - y0;
        float longlen = MathF.Sqrt((dx0 * dx0) + (dy0 * dy0)) + MathF.Sqrt((dx1 * dx1) + (dy1 * dy1)) + MathF.Sqrt((dx2 * dx2) + (dy2 * dy2));
        float shortlen = MathF.Sqrt((dx * dx) + (dy * dy));
        float flatnessSquared = (longlen * longlen) - (shortlen * shortlen);

        if (n > 16)
        {
            return; // 65536 segments on one curve better be enough!
        }

        if (flatnessSquared > objspaceFlatnessSquared)
        {
            float x01 = (x0 + x1) / 2;
            float y01 = (y0 + y1) / 2;
            float x12 = (x1 + x2) / 2;
            float y12 = (y1 + y2) / 2;
            float x23 = (x2 + x3) / 2;
            float y23 = (y2 + y3) / 2;

            float xa = (x01 + x12) / 2;
            float ya = (y01 + y12) / 2;
            float xb = (x12 + x23) / 2;
            float yb = (y12 + y23) / 2;

            float mx = (xa + xb) / 2;
            float my = (ya + yb) / 2;

            TesselateCubic(points, ref numPoints, x0, y0, x01, y01, xa, ya, mx, my, objspaceFlatnessSquared, n + 1);
            TesselateCubic(points, ref numPoints, mx, my, xb, yb, x23, y23, x3, y3, objspaceFlatnessSquared, n + 1);
        }
        else
        {
            AddPoint(points, numPoints, x3, y3);
            numPoints++;
        }
    }

    /// <summary>
    /// 把顶点序列展平为折线点，两趟（先计数后输出）。返回点数组（无轮廓时为 null），
    /// <paramref name="contourLengths"/> 为各轮廓点数，<paramref name="numContours"/> 为轮廓数。
    /// </summary>
    internal static Point[]? FlattenCurves(Vertex[] vertices, int numVerts, float objspaceFlatness, out int[]? contourLengths, out int numContours)
    {
        Point[]? points = null;
        int numPoints = 0;

        float objspaceFlatnessSquared = objspaceFlatness * objspaceFlatness;
        int n = 0;
        int start = 0;

        // count how many "moves" there are to get the contour count
        for (int i = 0; i < numVerts; ++i)
        {
            if (vertices[i].Type == VMove)
            {
                ++n;
            }
        }

        numContours = n;
        contourLengths = null;
        if (n == 0)
        {
            return null;
        }

        contourLengths = new int[n];

        // make two passes through the points so we don't need to realloc
        for (int pass = 0; pass < 2; ++pass)
        {
            float x = 0;
            float y = 0;
            if (pass == 1)
            {
                points = new Point[numPoints];
            }

            numPoints = 0;
            n = -1;
            for (int i = 0; i < numVerts; ++i)
            {
                ref Vertex v = ref vertices[i];
                switch (v.Type)
                {
                    case VMove:
                        // start the next contour
                        if (n >= 0)
                        {
                            contourLengths[n] = numPoints - start;
                        }

                        ++n;
                        start = numPoints;

                        x = v.X;
                        y = v.Y;
                        AddPoint(points, numPoints++, x, y);
                        break;
                    case VLine:
                        x = v.X;
                        y = v.Y;
                        AddPoint(points, numPoints++, x, y);
                        break;
                    case VCurve:
                        TesselateCurve(points, ref numPoints, x, y, v.Cx, v.Cy, v.X, v.Y, objspaceFlatnessSquared, 0);
                        x = v.X;
                        y = v.Y;
                        break;
                    case VCubic:
                        TesselateCubic(points, ref numPoints, x, y, v.Cx, v.Cy, v.Cx1, v.Cy1, v.X, v.Y, objspaceFlatnessSquared, 0);
                        x = v.X;
                        y = v.Y;
                        break;
                }
            }

            contourLengths[n] = numPoints - start;
        }

        return points;
    }
}
