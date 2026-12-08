using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Mdl.ThreeMf;
using SlicerNet.Core.Mdl.Zip;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Mdl.Wavefront;

/// <summary>
/// OBJ 读取与场景组装。照原版行为〔Lix：objparser.cpp；OBJ.cpp〕自写：
/// 按 CR / LF 分行、记号以空格 / 制表符分隔；只取 <c>v</c> 与 <c>f</c>；三角形照收，四边形拆为 (0,1,2)、(0,2,3)，多于 4 个顶点的面报错；
/// 整体有向体积为负时全部三角形翻转。坏的 <c>v</c> / <c>f</c> 行一律报错，不静默丢弃（偏离原版）。
/// 场景与 STL 同形：1 物体、1 可打印零件（名 = 显示名）、1 单位实例、盘 1；K = 10^6；坐标保存 binary64 原值；不合并顶点。
/// 流式读入：内存只随网格规模增长。不读任何外部文件（<c>mtllib</c> 只计警告）。
/// </summary>
internal static class ObjImporter
{
    private const long NmPerUnit = 1_000_000;
    private const int Chunk = 64 * 1024;

    public static Scene Import(IPackageSource source, string displayName, ImportOptions options)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(displayName);
        ArgumentNullException.ThrowIfNull(options);
        var reader = new Reader(options);
        reader.Run(source);
        (double[] coordinates, int[] triangles) = reader.Finish();
        var report = new ImportReport();
        Warn(report, MdlCodes.WarnObjPolygon, reader.Quads);
        Warn(report, MdlCodes.WarnObjIgnored, reader.Ignored);
        var mesh = new MeshSource(coordinates, triangles, NmPerUnit, string.Empty, "1", SourcePrecision.Binary64);
        var part = new Part("1", displayName, PartKind.Printable, string.Empty, mesh, TriangleSubset.All, null, []);
        var instance = new Instance(0, AffineRaw.Identity, true);
        var obj = new ModelObject("1", displayName, [part], [instance], []);
        var plateSettings = new Dictionary<int, IReadOnlyList<KeyValuePair<string, string>>> { [1] = [] };
        var features = new ModelFeatures(false, false, false, false, false, false, false, false, false, false, [], meshFileInput: true);
        return new Scene(ProjectStyle.Core, [obj], [new Plate(1, [(0, 0)]) { Synthesized = true }], report, features, plateSettings, sourceFormat: SourceFormat.Obj);
    }

    /// <summary>
    /// 有向体积为负时交换每个三角形的角点 1、2（〔Lix〕OBJ.cpp、AMF.cpp；TriangleMesh.cpp）。
    /// 体积按原版写法 Σ (C · (t0 − p0)) / 6 求（C = (t1 − t0) × (t2 − t0)，p0 为第一个顶点），binary64。
    /// </summary>
    internal static void OrientPositive(double[] c, int[] t)
    {
        if (t.Length == 0 || c.Length == 0)
        {
            return;
        }

        double px = c[0], py = c[1], pz = c[2];
        double volume = 0;
        for (int i = 0; i < t.Length; i += 3)
        {
            int a = 3 * t[i], b = 3 * t[i + 1], d = 3 * t[i + 2];
            double ux = c[b] - c[a], uy = c[b + 1] - c[a + 1], uz = c[b + 2] - c[a + 2];
            double vx = c[d] - c[a], vy = c[d + 1] - c[a + 1], vz = c[d + 2] - c[a + 2];
            double cx = (uy * vz) - (uz * vy), cy = (uz * vx) - (ux * vz), cz = (ux * vy) - (uy * vx);
            volume += ((cx * (c[a] - px)) + (cy * (c[a + 1] - py)) + (cz * (c[a + 2] - pz))) / 6.0;
        }

        if (volume < 0)
        {
            for (int i = 0; i < t.Length; i += 3)
            {
                (t[i + 1], t[i + 2]) = (t[i + 2], t[i + 1]);
            }
        }
    }

    private static void Warn(ImportReport report, string code, long count) => report.Warn(code, string.Empty, checked((int)Math.Min(count, int.MaxValue)));

    private sealed class Reader(ImportOptions options)
    {
        private readonly int maxLine = options.MaxObjLineBytes;
        private readonly long maxTriangles = options.MaxTriangles;

        // 顶点数上限：不超过 3 × 展开三角形上限，且坐标数组在 int 下标内。
        private readonly long maxVertices = Math.Min(int.MaxValue / 3, 3 * options.MaxTriangles);
        private readonly char[] token = new char[options.MaxObjLineBytes + 1];
        private double[] coords = new double[3 * 1024];
        private int coordCount;
        private int[] tris = new int[3 * 1024];
        private int triCount;
        private long lineNo;
        private long lineStart;

        public long Quads { get; private set; }

        public long Ignored { get; private set; }

        public void Run(IPackageSource source)
        {
            var buffer = new byte[Chunk];
            var line = new byte[maxLine];
            int lineLength = 0;
            long length = source.Length;
            lineNo = 1;
            bool prevCr = false; // 行号：CR、LF、CRLF 各算一个行尾（只用于报错位置）
            for (long at = 0; at < length; at += buffer.Length)
            {
                int count = (int)Math.Min(buffer.Length, length - at);
                source.ReadExactly(at, buffer.AsSpan(0, count));
                for (int i = 0; i < count; i++)
                {
                    byte b = buffer[i];
                    if (b == 0x0A || b == 0x0D)
                    {
                        Line(line.AsSpan(0, lineLength));
                        lineLength = 0;
                        lineStart = at + i + 1;
                        if (b == 0x0D || !prevCr)
                        {
                            lineNo++;
                        }

                        prevCr = b == 0x0D;
                        continue;
                    }

                    prevCr = false;
                    if (lineLength == maxLine)
                    {
                        throw new ImportException(MdlCodes.LimitObjLine, string.Create(CultureInfo.InvariantCulture, $"OBJ line length limit {maxLine} bytes exceeded at line {lineNo}"), position: lineStart);
                    }

                    line[lineLength++] = b;
                }
            }

            // 末行没有行尾时照样解析（原版丢弃末行，objparser.cpp；偏离原版）。
            Line(line.AsSpan(0, lineLength));
        }

        public (double[] Coordinates, int[] Triangles) Finish()
        {
            if (triCount == 0)
            {
                throw new ImportException(MdlCodes.FmtEmpty, "OBJ has no face", messageId: MdlCodes.FmtEmptyObjMessage);
            }

            int vertexCount = coordCount / 3;
            for (int i = 0; i < triCount; i++)
            {
                if (tris[i] >= vertexCount)
                {
                    throw new ImportException(MdlCodes.ObjIndex, string.Create(CultureInfo.InvariantCulture, $"OBJ face index {(long)tris[i] + 1} is beyond the {vertexCount} vertices (triangle {i / 3})"));
                }
            }

            double[] c = coords.AsSpan(0, coordCount).ToArray();
            int[] t = tris.AsSpan(0, triCount).ToArray();
            coords = [];
            tris = [];
            OrientPositive(c, t);
            return (c, t);
        }

        private void Line(ReadOnlySpan<byte> line)
        {
            int i = 0;
            while (i < line.Length && IsSep(line[i]))
            {
                i++;
            }

            if (i == line.Length)
            {
                return;
            }

            ReadOnlySpan<byte> rest = line[(i + 1)..];
            switch (line[i])
            {
                case (byte)'#':
                    return;
                case (byte)'v':
                    if (rest.Length > 0 && (rest[0] == 't' || rest[0] == 'n' || rest[0] == 'p'))
                    {
                        Ignored++; // vt、vn、vp：与几何无关
                        return;
                    }

                    if (rest.Length == 0 || !IsSep(rest[0]))
                    {
                        throw Syntax("a v line must be 'v' followed by a space or tab");
                    }

                    Vertex(rest);
                    return;
                case (byte)'f':
                    Face(rest);
                    return;
                case (byte)'m':
                    if (rest.StartsWith("tllib"u8))
                    {
                        Ignored++;
                    }

                    return;
                case (byte)'u':
                    if (rest.StartsWith("semtl"u8))
                    {
                        Ignored++;
                    }

                    return;
                default:
                    return;
            }
        }

        // v x y z [r g b [a]] …：前三个必须是数；第 4～7 个若有也必须是数（顶点色，计 W-OBJ-IGNORED）；第 8 个起忽略〔Lix〕objparser.cpp。
        private void Vertex(ReadOnlySpan<byte> rest)
        {
            Span<double> xyz = stackalloc double[3];
            int n = 0;
            int extra = 0;
            int at = 0;
            while (NextToken(rest, ref at, out ReadOnlySpan<byte> tok))
            {
                if (n < 3)
                {
                    xyz[n++] = Number(tok, coordinate: true);
                }
                else if (extra < 4)
                {
                    Number(tok, coordinate: false);
                    extra++;
                }
                else
                {
                    break;
                }
            }

            if (n < 3)
            {
                throw Syntax("a v line needs three coordinates");
            }

            if (extra > 0)
            {
                Ignored++;
            }

            if ((coordCount / 3) + 1 > maxVertices)
            {
                throw new ImportException(MdlCodes.LimitCount, string.Create(CultureInfo.InvariantCulture, $"OBJ vertex count limit {maxVertices} exceeded at line {lineNo}"), position: lineStart);
            }

            if (coordCount + 3 > coords.Length)
            {
                Array.Resize(ref coords, (int)Math.Min(Math.Max(coords.Length + (coords.Length / 2), coordCount + 3), 3 * maxVertices));
            }

            coords[coordCount++] = xyz[0];
            coords[coordCount++] = xyz[1];
            coords[coordCount++] = xyz[2];
        }

        // f a b c [d]：引用为 v、v/vt、v//vn、v/vt/vn（vt、vn 可空，〔Lix〕objparser.cpp 的 strtol 写法），只取 v。
        private void Face(ReadOnlySpan<byte> rest)
        {
            Span<int> v = stackalloc int[4];
            int n = 0;
            int at = 0;
            while (NextToken(rest, ref at, out ReadOnlySpan<byte> tok))
            {
                int index = Reference(tok);
                if (n == 4)
                {
                    throw new ImportException(MdlCodes.ObjFace, string.Create(CultureInfo.InvariantCulture, $"OBJ face has more than 4 vertices at line {lineNo}"), position: lineStart, messageId: MdlCodes.ObjFaceMoreThan4Message);
                }

                v[n++] = index;
            }

            if (n < 3)
            {
                throw new ImportException(MdlCodes.ObjFace, string.Create(CultureInfo.InvariantCulture, $"OBJ face has fewer than 3 vertices at line {lineNo}"), position: lineStart);
            }

            int add = n == 4 ? 2 : 1;
            if (((long)triCount / 3) + add > maxTriangles)
            {
                throw new ImportException(MdlCodes.LimitExpandTriangles, string.Create(CultureInfo.InvariantCulture, $"triangle count limit {maxTriangles} exceeded at OBJ line {lineNo}"), position: lineStart);
            }

            if (triCount + (3 * add) > tris.Length)
            {
                Array.Resize(ref tris, (int)Math.Min(Math.Max(tris.Length + (tris.Length / 2), triCount + (3 * add)), 3 * maxTriangles));
            }

            tris[triCount++] = v[0];
            tris[triCount++] = v[1];
            tris[triCount++] = v[2];
            if (n == 4)
            {
                tris[triCount++] = v[0];
                tris[triCount++] = v[2];
                tris[triCount++] = v[3];
                Quads++;
            }
        }

        private int Reference(ReadOnlySpan<byte> tok)
        {
            int slash = tok.IndexOf((byte)'/');
            ReadOnlySpan<byte> head = slash < 0 ? tok : tok[..slash];
            if (slash >= 0)
            {
                ReadOnlySpan<byte> tail = tok[(slash + 1)..];
                int second = tail.IndexOf((byte)'/');
                ReadOnlySpan<byte> vt = second < 0 ? tail : tail[..second];
                ReadOnlySpan<byte> vn = second < 0 ? ReadOnlySpan<byte>.Empty : tail[(second + 1)..];
                if (vn.IndexOf((byte)'/') >= 0 || (vt.Length > 0 && !IsInt(vt)) || (vn.Length > 0 && !IsInt(vn)))
                {
                    throw Syntax("a face vertex must be v, v/vt, v//vn or v/vt/vn with integer indices");
                }
            }

            ReadOnlySpan<char> chars = Chars(head);
            if (!DecimalText.TryParseInt(chars, out int value, out bool overflow))
            {
                if (overflow)
                {
                    throw Index("face index is out of range");
                }

                throw Syntax("a face vertex index is not an integer");
            }

            if (value == 0)
            {
                throw Index("face index 0");
            }

            if (value > 0)
            {
                return value - 1;
            }

            long resolved = (long)(coordCount / 3) + value;
            return resolved >= 0 ? (int)resolved : throw Index("negative face index refers before the first vertex");
        }

        /// <summary>vt / vn 引用的整数文法（可选正负号、至少一位数字、只含数字）；只判文法，范围不判（原版不用 vt / vn）。溢出不再掩盖非法尾缀。</summary>
        private static bool IsInt(ReadOnlySpan<byte> s)
        {
            int i = s.Length > 0 && (s[0] == (byte)'+' || s[0] == (byte)'-') ? 1 : 0;
            if (i == s.Length)
            {
                return false;
            }

            for (; i < s.Length; i++)
            {
                if (s[i] < (byte)'0' || s[i] > (byte)'9')
                {
                    return false;
                }
            }

            return true;
        }

        private double Number(ReadOnlySpan<byte> tok, bool coordinate)
        {
            DecimalStatus status = DecimalText.TryParse(Chars(tok), out double value);
            if (status == DecimalStatus.Syntax)
            {
                throw new ImportException(MdlCodes.NumSyntax, string.Create(CultureInfo.InvariantCulture, $"OBJ vertex value is not a number at line {lineNo}"), position: lineStart);
            }

            // 顶点色的上溢不影响几何，只校验文法。
            if (status == DecimalStatus.NonFinite && coordinate)
            {
                throw new ImportException(MdlCodes.NumNonFinite, string.Create(CultureInfo.InvariantCulture, $"OBJ vertex coordinate is not finite at line {lineNo}"), position: lineStart);
            }

            return value;
        }

        // 记号字节按 Latin-1 逐字节转为字符（非 ASCII 字节不可能通过数值文法）；记号不长于一行。
        private ReadOnlySpan<char> Chars(ReadOnlySpan<byte> s)
        {
            for (int i = 0; i < s.Length; i++)
            {
                token[i] = (char)s[i];
            }

            return token.AsSpan(0, s.Length);
        }

        private ImportException Syntax(string what) =>
            new(MdlCodes.ObjSyntax, string.Create(CultureInfo.InvariantCulture, $"OBJ syntax: {what} (line {lineNo})"), position: lineStart);

        private ImportException Index(string what) =>
            new(MdlCodes.ObjIndex, string.Create(CultureInfo.InvariantCulture, $"OBJ {what} at line {lineNo}"), position: lineStart);

        private static bool NextToken(ReadOnlySpan<byte> s, ref int at, out ReadOnlySpan<byte> tok)
        {
            while (at < s.Length && IsSep(s[at]))
            {
                at++;
            }

            int start = at;
            while (at < s.Length && !IsSep(s[at]))
            {
                at++;
            }

            tok = s[start..at];
            return at > start;
        }

        private static bool IsSep(byte b) => b == ' ' || b == '\t';
    }
}
