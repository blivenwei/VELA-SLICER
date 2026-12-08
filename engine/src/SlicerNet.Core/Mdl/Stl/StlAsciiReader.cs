using System;
using System.Collections.Generic;
using SlicerNet.Core.Mdl.Zip;

namespace SlicerNet.Core.Mdl.Stl;

internal enum StlAsciiStop
{
    None = 0,

    /// <summary>文件长度超过 ASCII STL 长度上限（未扫描）。</summary>
    SizeLimit = 1,

    /// <summary>遇到长于单行长度上限的行，立即停止。</summary>
    LineLimit = 2,

    /// <summary>关键字结构不符（首个不符之处的行列号）。</summary>
    Syntax = 3,
}

/// <summary>ASCII STL 的数值错误（只在结构合格之后报告；文件中第一个）。</summary>
internal readonly record struct StlNumberError(StlNumberStatus Status, long Line, long Column, long Offset, long Triangle, int Corner);

/// <summary>ASCII STL 的流式记号扫描与读数：识别与读数同一遍，数值错误先记下、结构合格后才报。内存只随三角形数增长。</summary>
internal sealed class StlAsciiReader
{
    private const int BufferSize = 64 * 1024;

    private readonly IPackageSource source;
    private readonly int maxLine;
    private readonly long maxTriangles;
    private readonly byte[] buffer = new byte[BufferSize];
    private readonly byte[] token;
    private int tokenLength;
    private long bufferStart;
    private int bufferLength;
    private long offset;
    private long line = 1;
    private long lineLength;
    private bool previousCr;
    private long tokenLine;
    private long tokenColumn;
    private long tokenOffset;

    private StlAsciiReader(IPackageSource source, int maxLine, long maxTriangles)
    {
        this.source = source;
        this.maxLine = maxLine;
        this.maxTriangles = maxTriangles;
        token = new byte[maxLine + 2];
    }

    public StlAsciiStop Stop { get; private set; }

    /// <summary>停止处（行号、列号从 1 起，按 LF 计行、按字节计列）与字节偏移。</summary>
    public long StopLine { get; private set; }

    public long StopColumn { get; private set; }

    public long StopOffset { get; private set; }

    public long Facets { get; private set; }

    private float[] coordinates = new float[9 * 1024];

    /// <summary>
    /// 每个 facet 三个角点的 binary32 坐标（9 个一组），有效长度为 <see cref="CoordinateCount"/>；三角形数超过上限后不再保存。
    /// 按 1.5 倍扩容、读完不再复制（峰值约为最终数组的 2.5 倍以内，而不是 List 扩容加 ToArray 的 3 倍）。
    /// </summary>
    public float[] Coordinates => coordinates;

    public long CoordinateCount { get; private set; }

    public bool TriangleLimitExceeded => Facets > maxTriangles;

    public StlNumberError? FirstNumberError { get; private set; }

    /// <summary>法向记号不合法或非有限的 facet 数（各计一次 <c>W-STL-NORMAL</c>）。</summary>
    public long BadNormals { get; private set; }

    public bool MissingFinalEndsolid { get; private set; }

    public static StlAsciiReader Scan(IPackageSource source, int maxLine, long maxTriangles)
    {
        var r = new StlAsciiReader(source, maxLine, maxTriangles);
        try
        {
            r.ScanFile();
            r.Stop = StlAsciiStop.None;
        }
        catch (StopException e)
        {
            r.Stop = e.Kind;
            r.StopLine = e.Line;
            r.StopColumn = e.Column;
            r.StopOffset = e.Offset;
        }

        return r;
    }

    internal static bool IsSpace(int b) => b is 0x20 or 0x09 or 0x0A or 0x0B or 0x0C or 0x0D;

    private void ScanFile()
    {
        Expect("solid");
        SkipRestOfLine();
        while (true)
        {
            bool afterEndfacet = false;
            while (true)
            {
                ReadToken();
                if (tokenLength == 0)
                {
                    // 缺末尾 endsolid：只有紧接在 endfacet 之后的文件末尾可以接受。
                    if (!afterEndfacet)
                    {
                        throw Syntax();
                    }

                    MissingFinalEndsolid = true;
                    return;
                }

                if (Is("facet"))
                {
                    ReadFacet();
                    afterEndfacet = true;
                    continue;
                }

                if (Is("endsolid"))
                {
                    SkipRestOfLine();
                    break;
                }

                throw Syntax();
            }

            // endsolid 之后：文件结束，或另一个 solid 块（第 2、7 项）。
            ReadToken();
            if (tokenLength == 0)
            {
                return;
            }

            if (!Is("solid"))
            {
                throw Syntax();
            }

            SkipRestOfLine();
        }
    }

    private void ReadFacet()
    {
        long facet = Facets;
        Expect("normal");
        bool badNormal = false;
        for (int k = 0; k < 3; k++)
        {
            RequireToken();
            badNormal |= StlNumber.Parse(token.AsSpan(0, tokenLength), out _) != StlNumberStatus.Ok;
        }

        Expect("outer");
        Expect("loop");
        bool store = facet < maxTriangles;
        for (int corner = 0; corner < 3; corner++)
        {
            Expect("vertex");
            for (int axis = 0; axis < 3; axis++)
            {
                RequireToken();
                StlNumberStatus st = StlNumber.Parse(token.AsSpan(0, tokenLength), out float v);
                if (st != StlNumberStatus.Ok && FirstNumberError is null)
                {
                    FirstNumberError = new StlNumberError(st, tokenLine, tokenColumn, tokenOffset, facet, corner);
                }

                if (store)
                {
                    Store(v);
                }
            }
        }

        Expect("endloop");
        SkipRestOfLine();
        Expect("endfacet");
        SkipRestOfLine();
        Facets = facet + 1;
        if (badNormal)
        {
            BadNormals++;
        }
    }

    private void Store(float v)
    {
        if (CoordinateCount == coordinates.Length)
        {
            long grown = Math.Min(Math.Max(coordinates.Length + (coordinates.Length / 2), 9 * 1024), 9 * Math.Max(maxTriangles, 1));
            Array.Resize(ref coordinates, (int)Math.Min(grown, Array.MaxLength));
        }

        coordinates[CoordinateCount++] = v;
    }

    private void Expect(string keyword)
    {
        ReadToken();
        if (!Is(keyword))
        {
            throw Syntax();
        }
    }

    private void RequireToken()
    {
        ReadToken();
        if (tokenLength == 0)
        {
            throw Syntax();
        }
    }

    private bool Is(string keyword)
    {
        if (tokenLength != keyword.Length)
        {
            return false;
        }

        for (int i = 0; i < tokenLength; i++)
        {
            int b = token[i];
            if (b is >= 'A' and <= 'Z')
            {
                b += 'a' - 'A';
            }

            if (b != keyword[i])
            {
                return false;
            }
        }

        return true;
    }

    private StopException Syntax() => new(StlAsciiStop.Syntax, tokenLine, tokenColumn, tokenOffset);

    /// <summary>跳过空白后读一个记号；文件末尾时长度为 0，位置为文件末尾处。</summary>
    private void ReadToken()
    {
        int b;
        while ((b = Peek()) >= 0 && IsSpace(b))
        {
            Advance();
        }

        tokenLine = line;
        tokenColumn = lineLength + 1;
        tokenOffset = offset;
        tokenLength = 0;
        while ((b = Peek()) >= 0 && !IsSpace(b))
        {
            Advance();
            token[tokenLength++] = (byte)b; // 行长检查在 Advance 内，记号不会超过 maxLine + 1 字节
        }
    }

    // solid / endsolid / endloop / endfacet 之后到行末的内容忽略（第 2、4 项）。
    private void SkipRestOfLine()
    {
        int b;
        while ((b = Peek()) >= 0)
        {
            Advance();
            if (b == 0x0A)
            {
                return;
            }
        }
    }

    private int Peek()
    {
        if (offset >= bufferStart + bufferLength)
        {
            if (offset >= source.Length)
            {
                // 文件末尾：最后一行（无 LF）同样受单行长度上限约束。
                if (lineLength > maxLine)
                {
                    throw new StopException(StlAsciiStop.LineLimit, line, lineLength + 1, offset);
                }

                return -1;
            }

            bufferStart = offset;
            bufferLength = (int)Math.Min(BufferSize, source.Length - offset);
            source.ReadExactly(bufferStart, buffer.AsSpan(0, bufferLength));
        }

        return buffer[offset - bufferStart];
    }

    private void Advance()
    {
        int b = buffer[offset - bufferStart];
        offset++;
        if (b == 0x0A)
        {
            long effective = lineLength - (previousCr ? 1 : 0);
            if (effective > maxLine)
            {
                throw new StopException(StlAsciiStop.LineLimit, line, lineLength + 1, offset - 1);
            }

            line++;
            lineLength = 0;
            previousCr = false;
            return;
        }

        lineLength++;
        previousCr = b == 0x0D;
        if (lineLength > (long)maxLine + 1)
        {
            throw new StopException(StlAsciiStop.LineLimit, line, lineLength, offset - 1);
        }
    }

    private sealed class StopException(StlAsciiStop kind, long line, long column, long offset) : Exception
    {
        public StlAsciiStop Kind { get; } = kind;

        public long Line { get; } = line;

        public long Column { get; } = column;

        public long Offset { get; } = offset;
    }
}
