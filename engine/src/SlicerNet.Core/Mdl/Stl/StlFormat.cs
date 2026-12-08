using System;
using System.Buffers.Binary;
using System.Globalization;
using SlicerNet.Core.Mdl.ThreeMf;
using SlicerNet.Core.Mdl.Zip;

namespace SlicerNet.Core.Mdl.Stl;

/// <summary>内容识别的结果种类。</summary>
internal enum StlKind
{
    NotStl = 0,
    Binary = 1,
    Ascii = 2,

    Xml = 3,

    Obj = 4,

    /// <summary>DRC：以 ASCII <c>DRACO</c> 开头，交 Draco 读取器。</summary>
    Drc = 5,

    Svg = 6,
}

/// <summary>识别结果：二进制时带 N 与是否有多余字节；ASCII 时带已完成的扫描。</summary>
internal sealed record StlDetection(StlKind Kind, uint TriangleCount, bool Trailing, StlAsciiReader? Ascii);

/// <summary>按内容识别模型格式。扩展名只作提示：识别结果与扩展名不符时给 <c>W-FMT-EXT-MISMATCH</c>；唯一例外 <c>.oltp</c> 按扩展名直接报 <c>E-FMT-UNKNOWN</c>。</summary>
internal static class StlFormat
{
    private const int HeaderLength = 84;
    private const int TriangleRecord = 50;
    private const int ProbeLength = 64 * 1024;

    public static StlDetection Detect(IPackageSource source, string displayName, ImportOptions options)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(displayName);
        ArgumentNullException.ThrowIfNull(options);
        string ext = Extension(displayName);
        if (ext == ".oltp")
        {
            throw new ImportException(MdlCodes.FmtUnknown, ".oltp is not supported in phase 1 (S-MDL-001 3.1.1)");
        }

        long length = source.Length;
        int probe = (int)Math.Min(length, ProbeLength);
        byte[] head = new byte[probe];
        source.ReadExactly(0, head);

        // 1. zip 本地文件头签名。
        if (probe >= 4 && head[0] == 0x50 && head[1] == 0x4B && head[2] == 0x03 && head[3] == 0x04)
        {
            return new StlDetection(StlKind.NotStl, 0, false, null);
        }

        // 跳过可选 BOM 与前导空白后首字符为 '<'：XML；根元素本地名为 svg 的交 SVG 读取器，其余交 AMF 读取器。
        if (StartsWithXml(source, head))
        {
            return new StlDetection(RootIsSvg(source, head) ? StlKind.Svg : StlKind.Xml, 0, false, null);
        }

        bool hasN = length >= HeaderLength;
        long binaryLength = hasN ? HeaderLength + (TriangleRecord * (long)BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(80, 4))) : 0;
        uint n = hasN ? BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(80, 4)) : 0;

        // 3. 长度恰为 84 + 50N：二进制，即使头部以 solid 开头。
        if (hasN && length == binaryLength)
        {
            return new StlDetection(StlKind.Binary, n, false, null);
        }

        // 以 ASCII "DRACO" 开头：Draco 压缩网格（原版按扩展名 .drc）。放在二进制 STL 判定之后，长度合法的二进制 STL 仍按 STL 读。
        if (probe >= 5 && head[0] == 'D' && head[1] == 'R' && head[2] == 'A' && head[3] == 'C' && head[4] == 'O')
        {
            return new StlDetection(StlKind.Drc, 0, false, null);
        }

        // 4. 以 solid 开头且整个文件符合 ASCII 关键字结构。长度超过上限时不扫描，本步不命中。
        bool solid = StartsWithSolid(source, length);
        StlAsciiReader? scan = null;
        if (solid && length <= options.MaxAsciiStlBytes)
        {
            scan = StlAsciiReader.Scan(source, options.MaxStlLineBytes, options.MaxTriangles);
            if (scan.Stop == StlAsciiStop.None)
            {
                return new StlDetection(StlKind.Ascii, 0, false, scan);
            }
        }

        // 5. 长度大于 84 + 50N：二进制，多余字节忽略（W-STL-TRAILING）。
        if (hasN && length > binaryLength)
        {
            return new StlDetection(StlKind.Binary, n, true, null);
        }

        // 至少有一行以关键字 v 加空白开头：OBJ，此后的错误按 OBJ 报告，不再尝试其他格式。
        if (HasObjVertexLine(source, length))
        {
            return new StlDetection(StlKind.Obj, 0, false, null);
        }

        // 7. 都不命中。
        string lengthDiff = hasN
            ? string.Create(CultureInfo.InvariantCulture, $"; as binary STL the length is {length} bytes, {binaryLength - length} bytes short of 84 + 50 x {n}")
            : string.Empty;
        if (solid)
        {
            if (scan is null)
            {
                throw new ImportException(MdlCodes.LimitStlSize, string.Create(CultureInfo.InvariantCulture, $"ASCII STL length limit {options.MaxAsciiStlBytes} bytes exceeded: the file has {length} bytes"));
            }

            if (scan.Stop == StlAsciiStop.LineLimit)
            {
                throw new ImportException(MdlCodes.LimitStlLine, string.Create(CultureInfo.InvariantCulture, $"ASCII STL line length limit {options.MaxStlLineBytes} bytes exceeded at line {scan.StopLine}"), position: scan.StopOffset);
            }

            throw new ImportException(MdlCodes.StlSyntax, string.Create(CultureInfo.InvariantCulture, $"ASCII STL structure does not match at line {scan.StopLine}, column {scan.StopColumn}{lengthDiff}"), position: scan.StopOffset);
        }

        if (hasN && length < binaryLength && ext == ".stl")
        {
            throw new ImportException(MdlCodes.StlTruncated, "binary STL is truncated" + lengthDiff);
        }

        throw new ImportException(MdlCodes.FmtUnknown, "the file is not a recognised model format (S-MDL-001 3.1.1)");
    }

    /// <summary>显示名的扩展名（含点，ASCII 小写）；没有时为空串。</summary>
    internal static string Extension(string displayName)
    {
        int dot = displayName.LastIndexOf('.');
        int sep = Math.Max(displayName.LastIndexOf('/'), displayName.LastIndexOf('\\'));
        if (dot < 0 || dot < sep)
        {
            return string.Empty;
        }

        Span<char> e = stackalloc char[Math.Min(displayName.Length - dot, 16)];
        if (displayName.Length - dot > 16)
        {
            return displayName[dot..]; // 长扩展名不可能是已知扩展名，不折叠
        }

        for (int i = 0; i < e.Length; i++)
        {
            char c = displayName[dot + i];
            e[i] = c is >= 'A' and <= 'Z' ? (char)(c + ('a' - 'A')) : c;
        }

        return new string(e);
    }

    private static bool StartsWithXml(IPackageSource source, byte[] head)
    {
        long i = FirstNonSpace(source, head.Length >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF ? 3 : 0);
        return ByteAt(source, head, i) == '<';
    }

    /// <summary>根元素名扫描的字节上限（超过则不判为 SVG，照旧交 AMF 读取器）。</summary>
    private const int RootScanLimit = 1 << 20;

    /// <summary>
    /// 从首个 '&lt;' 起跳过 XML 声明 / 处理指令（<c>&lt;?…?&gt;</c>）、注释（<c>&lt;!--…--&gt;</c>）与 DOCTYPE（<c>&lt;!…&gt;</c>，内部子集的方括号内不认 '&gt;'），
    /// 首个元素名去掉前缀后为 <c>svg</c>（区分大小写）。只扫描前 1 MiB；SVG 不经 XML 读取器，DOCTYPE 不在此处拒绝（nanosvg 不展开实体）。
    /// </summary>
    private static bool RootIsSvg(IPackageSource source, byte[] probe)
    {
        long limit = Math.Min(source.Length, RootScanLimit);

        // 扫描范围超出探测块时一次读入（至多 1 MiB），避免逐字节读文件。
        byte[] head = probe;
        if (limit > probe.Length)
        {
            head = new byte[limit];
            source.ReadExactly(0, head);
        }

        long i = FirstNonSpace(source, head.Length >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF ? 3 : 0);
        while (i < limit)
        {
            if (ByteAt(source, head, i) != '<')
            {
                i++;
                continue;
            }

            int c1 = ByteAt(source, head, i + 1);
            if (c1 == '?')
            {
                i = Skip(source, head, i + 2, "?>", limit);
                continue;
            }

            if (c1 == '!')
            {
                if (ByteAt(source, head, i + 2) == '-' && ByteAt(source, head, i + 3) == '-')
                {
                    i = Skip(source, head, i + 4, "-->", limit);
                    continue;
                }

                // 引号内（实体值、系统标识等）的括号与 '>' 不算。
                int depth = 0;
                int quote = -1;
                for (i += 2; i < limit; i++)
                {
                    int c = ByteAt(source, head, i);
                    if (quote >= 0)
                    {
                        if (c == quote)
                        {
                            quote = -1;
                        }
                    }
                    else if (c is '"' or '\'')
                    {
                        quote = c;
                    }
                    else if (c == '[')
                    {
                        depth++;
                    }
                    else if (c == ']')
                    {
                        depth--;
                    }
                    else if (c == '>' && depth <= 0)
                    {
                        i++;
                        break;
                    }
                }

                continue;
            }

            var name = new System.Text.StringBuilder();
            for (long k = i + 1; k < limit && name.Length < 256; k++)
            {
                int c = ByteAt(source, head, k);
                if (c is ' ' or '\t' or '\r' or '\n' or '/' or '>' or -1)
                {
                    break;
                }

                name.Append((char)c);
            }

            string local = name.ToString();
            int colon = local.IndexOf(':', StringComparison.Ordinal);
            return (colon >= 0 ? local[(colon + 1)..] : local) == "svg";
        }

        return false;
    }

    // 从 from 起找 end 串，返回其后的偏移；找不到返回 limit。
    private static long Skip(IPackageSource source, byte[] head, long from, string end, long limit)
    {
        for (long i = from; i + end.Length <= limit; i++)
        {
            bool match = true;
            for (int k = 0; k < end.Length && match; k++)
            {
                match = ByteAt(source, head, i + k) == end[k];
            }

            if (match)
            {
                return i + end.Length;
            }
        }

        return limit;
    }

    private static bool StartsWithSolid(IPackageSource source, long length)
    {
        long i = FirstNonSpace(source, 0);
        byte[] none = [];
        const string Solid = "solid";
        for (int k = 0; k < Solid.Length; k++)
        {
            if (i + k >= length)
            {
                return false;
            }

            int c = ByteAt(source, none, i + k);
            if (c is >= 'A' and <= 'Z')
            {
                c += 'a' - 'A';
            }

            if (c != Solid[k])
            {
                return false;
            }
        }

        return true;
    }

    // 某一行（文件开头、CR 或 LF 之后，跳过行首空格 / 制表符）以 'v' 开头，下一字节为空格或制表符〔Lix：objparser.cpp〕。
    private static bool HasObjVertexLine(IPackageSource source, long length)
    {
        var buffer = new byte[ProbeLength];
        bool lineStart = true;
        bool pendingV = false;
        for (long start = 0; start < length; start += buffer.Length)
        {
            int count = (int)Math.Min(buffer.Length, length - start);
            source.ReadExactly(start, buffer.AsSpan(0, count));
            for (int i = 0; i < count; i++)
            {
                byte b = buffer[i];
                if (pendingV && (b == ' ' || b == '\t'))
                {
                    return true;
                }

                pendingV = lineStart && b == 'v';
                lineStart = b == 0x0A || b == 0x0D || (lineStart && (b == ' ' || b == '\t'));
            }
        }

        return false;
    }

    // 从 start 起第一个非空白字节的偏移（成块读取；全为空白时为文件长度）。
    private static long FirstNonSpace(IPackageSource source, long start)
    {
        var buffer = new byte[ProbeLength];
        for (long at = start; at < source.Length; at += buffer.Length)
        {
            int count = (int)Math.Min(buffer.Length, source.Length - at);
            source.ReadExactly(at, buffer.AsSpan(0, count));
            for (int i = 0; i < count; i++)
            {
                if (!StlAsciiReader.IsSpace(buffer[i]))
                {
                    return at + i;
                }
            }
        }

        return source.Length;
    }

    // 逐字节读取（只用于识别前段的少量字节）；head 中已有的直接取。
    private static int ByteAt(IPackageSource source, byte[] head, long i)
    {
        if (i < head.Length)
        {
            return head[i];
        }

        if (i >= source.Length)
        {
            return -1;
        }

        Span<byte> one = stackalloc byte[1];
        source.ReadExactly(i, one);
        return one[0];
    }
}
