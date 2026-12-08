using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.GCode;

/// <summary>S9 开打调平范围：把开打模板展开文本中唯一一行 <c>BED_MESH_CALIBRATE</c> 改写为只覆盖本次打印挤出区域的范围与点数。照原版逐行翻译〔源码 U1-TCO Core RC1
/// <c>U1TCO/AdaptiveMesh.cpp</c>〕。</summary>
internal static class AdaptiveMesh
{
    /// <summary>S9 开关键。</summary>
    internal const string SwitchKey = "u1tco_adaptive_mesh";

    // 〔AdaptiveMesh.hpp〕U1 调平坐标范围、外扩、每方向最少点数与缺省点数。
    private const double MeshLimitMin = 3;
    private const double MeshLimitMax = 267;
    private const double MeshMargin = 10;
    private const int MeshMinPoints = 4;
    private const int MeshDefaultCount = 11;

    /// <summary>XY 外包（mm，G-code 坐标）；<see cref="Defined"/> 为 false 时为空。</summary>
    internal struct Box
    {
        public bool Defined;
        public double MinX, MinY, MaxX, MaxY;

        public void Merge(double x, double y)
        {
            if (!Defined)
            {
                (MinX, MinY, MaxX, MaxY, Defined) = (x, y, x, y, true);
                return;
            }

            MinX = Math.Min(MinX, x);
            MinY = Math.Min(MinY, y);
            MaxX = Math.Max(MaxX, x);
            MaxY = Math.Max(MaxY, y);
        }
    }

    /// <summary>调平行的改写结果：<see cref="Text"/> 为改写后（或原样）的文本；<see cref="MeshLines"/> 为调平行数；<see cref="Limited"/> 为是否改写。</summary>
    internal readonly record struct Outcome(string Text, int MeshLines, bool Limited, int ProbePoints);

    /// <summary>
    /// 改写开打模板展开文本〔AdaptiveMesh.cpp apply_adaptive_mesh〕。<paramref name="printPoints"/> 为首层凸包的点与各实例包围盒的两角（nm，G-code 坐标）。
    /// 调平行不是恰好一行、或区域落在调平范围外时原样返回（原版只记日志）。
    /// </summary>
    internal static Outcome Apply(string startGcode, IEnumerable<Point2> printPoints)
    {
        ArgumentNullException.ThrowIfNull(startGcode);
        ArgumentNullException.ThrowIfNull(printPoints);
        List<string> lines = SplitLines(startGcode);
        int meshLine = 0, meshLines = 0;
        for (int i = 0; i < lines.Count; i++)
        {
            List<string> w = Words(lines[i]);
            if (w.Count > 0 && Upper(w[0]) == "BED_MESH_CALIBRATE")
            {
                meshLine = i;
                meshLines++;
            }
        }

        if (meshLines != 1)
        {
            return new Outcome(startGcode, meshLines, false, 0);
        }

        // 本次打印的全部挤出，G-code 坐标。
        Box extrusions = StartGcodeExtrusions(startGcode);
        foreach (Point2 p in printPoints)
        {
            extrusions.Merge(p.X * 1e-6, p.Y * 1e-6);   // unscaled()：乘 SCALING_FACTOR
        }

        int fullX = MeshDefaultCount, fullY = MeshDefaultCount;
        var kept = new List<string>();
        List<string> words = Words(lines[meshLine]);
        for (int i = 1; i < words.Count; i++)
        {
            int eq = words[i].IndexOf('=', StringComparison.Ordinal);
            string key = Upper(eq < 0 ? words[i] : words[i][..eq]);
            if (key == "PROBE_COUNT")
            {
                ParsePair(eq < 0 ? words[i] : words[i][(eq + 1)..], ref fullX, ref fullY);
            }
            else if (key is not "MESH_MIN" and not "MESH_MAX")
            {
                kept.Add(words[i]);
            }
        }

        if (PlanMesh(extrusions, fullX, fullY) is not { } mesh)
        {
            return new Outcome(startGcode, meshLines, false, 0);
        }

        var line = new StringBuilder("BED_MESH_CALIBRATE MESH_MIN=");
        line.Append(Fixed2(mesh.Box.MinX)).Append(',').Append(Fixed2(mesh.Box.MinY))
            .Append(" MESH_MAX=").Append(Fixed2(mesh.Box.MaxX)).Append(',').Append(Fixed2(mesh.Box.MaxY))
            .Append(" PROBE_COUNT=").Append(mesh.CountX.ToString(CultureInfo.InvariantCulture)).Append(',').Append(mesh.CountY.ToString(CultureInfo.InvariantCulture));
        foreach (string w in kept)
        {
            line.Append(' ').Append(w);
        }

        lines[meshLine] = line.Append(" ; U1-TCO S9").ToString();
        var o = new StringBuilder(startGcode.Length + 64);
        foreach (string l in lines)
        {
            o.Append(l).Append('\n');
        }

        if (startGcode.Length > 0 && startGcode[^1] != '\n')
        {
            o.Length--;
        }

        return new Outcome(o.ToString(), meshLines, true, mesh.CountX * mesh.CountY);
    }

    /// <summary>开打文本中挤出移动的外包〔AdaptiveMesh.cpp start_gcode_extrusions〕：跟踪 G90/G91、M82/M83；G28、G92 与固件宏使位置未知；只取相对 E 下 E &gt; 0 且起止点都已知的
    /// G0/G1。</summary>
    internal static Box StartGcodeExtrusions(string startGcode)
    {
        var box = default(Box);
        double px = 0, py = 0;
        bool kx = false, ky = false;
        bool relative = false, relativeE = false;
        foreach (string line in SplitLines(startGcode))
        {
            List<string> w = Words(line);
            if (w.Count == 0)
            {
                continue;
            }

            string cmd = Upper(w[0]);
            switch (cmd)
            {
                case "G90":
                    relative = false;
                    break;
                case "G91":
                    relative = true;
                    break;
                case "M82":
                    relativeE = false;
                    break;
                case "M83":
                    relativeE = true;
                    break;
                case "G28":
                case "G92":
                    kx = ky = false;   // 归零或平移原点：下一次绝对移动之前位置未知
                    break;
                case "G0":
                case "G1":
                {
                    double fx = px, fy = py;
                    bool wx = kx, wy = ky;
                    double e = 0;
                    for (int i = 1; i < w.Count; i++)
                    {
                        char axis = char.ToUpperInvariant(w[i][0]);
                        double v = Atof(w[i].AsSpan(1));
                        if (axis == 'X')
                        {
                            px = relative ? px + v : v;
                            kx = relative ? kx : true;
                        }
                        else if (axis == 'Y')
                        {
                            py = relative ? py + v : v;
                            ky = relative ? ky : true;
                        }
                        else if (axis == 'E')
                        {
                            e = v;
                        }
                    }

                    // 不跟踪绝对 E：U1 开打模板在相对模式（M83）下起挤。
                    bool extrudes = (relativeE || relative) && e > 0;
                    if (extrudes && wx && wy && kx && ky)
                    {
                        box.Merge(fx, fy);
                        box.Merge(px, py);
                    }

                    break;
                }

                default:
                    if (!IsCode(cmd))
                    {
                        kx = ky = false;   // 固件宏会移动工具头
                    }

                    break;
            }
        }

        return box;
    }

    /// <summary>调平范围与点数〔AdaptiveMesh.cpp plan_mesh〕：外扩 10 mm，夹到 [3, 267]；点距 = 264 ÷ (原点数 − 1)，每方向 max(4, ⌈L ÷ 点距 − 1e-9⌉ +
    /// 1)。区域为空或夹取后退化时为 null。</summary>
    internal static (Box Box, int CountX, int CountY)? PlanMesh(Box extrusions, int fullX, int fullY)
    {
        if (!extrusions.Defined || fullX < 2 || fullY < 2)
        {
            return null;
        }

        var box = new Box
        {
            Defined = true,
            MinX = Math.Max(extrusions.MinX - MeshMargin, MeshLimitMin),
            MinY = Math.Max(extrusions.MinY - MeshMargin, MeshLimitMin),
            MaxX = Math.Min(extrusions.MaxX + MeshMargin, MeshLimitMax),
            MaxY = Math.Min(extrusions.MaxY + MeshMargin, MeshLimitMax),
        };
        if (box.MaxX <= box.MinX || box.MaxY <= box.MinY)
        {
            return null;
        }

        const double span = MeshLimitMax - MeshLimitMin;
        static int Count(double size, int full) => Math.Max(MeshMinPoints, (int)Math.Ceiling((size / (span / (full - 1))) - 1e-9) + 1);
        return (box, Count(box.MaxX - box.MinX, fullX), Count(box.MaxY - box.MinY, fullY));
    }

    /// <summary><c>printf("%.2f")</c>：按二进制值的精确十进制展开舍入到 0.01，恰在一半时取偶（glibc / MSVC）。</summary>
    internal static string Fixed2(double v)
    {
        bool neg = v < 0;
        long bits = BitConverter.DoubleToInt64Bits(Math.Abs(v));
        int exp = (int)((bits >> 52) & 0x7FF);
        long man = bits & 0xFFFFFFFFFFFFFL;
        if (exp == 0)
        {
            exp = 1;
        }
        else
        {
            man |= 1L << 52;
        }

        int shift = exp - 1075;   // |v| = man · 2^shift
        BigInteger num = new BigInteger(man) * 100;
        BigInteger q;
        if (shift >= 0)
        {
            q = num << shift;
        }
        else
        {
            BigInteger den = BigInteger.One << -shift;
            q = BigInteger.DivRem(num, den, out BigInteger rem);
            int c = (rem * 2).CompareTo(den);
            if (c > 0 || (c == 0 && !q.IsEven))
            {
                q += 1;
            }
        }

        string digits = q.ToString(CultureInfo.InvariantCulture).PadLeft(3, '0');
        string s = digits[..^2] + "." + digits[^2..];
        return neg && !q.IsZero ? "-" + s : s;
    }

    private static List<string> SplitLines(string s)
    {
        // std::getline：最后一个 '\n' 之后的空串不成行；每行去掉末尾的 '\r'。
        var o = new List<string>();
        int start = 0;
        while (start < s.Length)
        {
            int nl = s.IndexOf('\n', start);
            int end = nl < 0 ? s.Length : nl;
            string line = s[start..end];
            if (line.Length > 0 && line[^1] == '\r')
            {
                line = line[..^1];
            }

            o.Add(line);
            start = end + 1;
        }

        return o;
    }

    /// <summary>去掉 <c>;</c> 之后的注释，按空白切词（std::istringstream &gt;&gt;）。</summary>
    private static List<string> Words(string line)
    {
        int c = line.IndexOf(';', StringComparison.Ordinal);
        string body = c < 0 ? line : line[..c];
        var o = new List<string>();
        int i = 0;
        while (i < body.Length)
        {
            while (i < body.Length && IsSpace(body[i]))
            {
                i++;
            }

            int start = i;
            while (i < body.Length && !IsSpace(body[i]))
            {
                i++;
            }

            if (i > start)
            {
                o.Add(body[start..i]);
            }
        }

        return o;
    }

    private static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\v' or '\f' or '\r';

    private static string Upper(string s)
    {
        // std::toupper（C 区域）：只改 ASCII 小写字母。
        var b = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            b.Append(c is >= 'a' and <= 'z' ? (char)(c - 32) : c);
        }

        return b.ToString();
    }

    /// <summary>G0、M83、T1 等为 G-code，其余为固件宏。</summary>
    private static bool IsCode(string cmd)
    {
        if (cmd.Length < 2 || cmd[0] is not ('G' or 'M' or 'T'))
        {
            return false;
        }

        for (int i = 1; i < cmd.Length; i++)
        {
            if (!(char.IsAsciiDigit(cmd[i]) || cmd[i] == '.'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary><c>sscanf("%d,%d")</c>：两个都读到才改写。</summary>
    private static void ParsePair(string value, ref int a, ref int b)
    {
        int i = 0;
        if (ScanInt(value, ref i) is int x && i < value.Length && value[i] == ',')
        {
            i++;
            if (ScanInt(value, ref i) is int y)
            {
                (a, b) = (x, y);
            }
        }
    }

    private static int? ScanInt(string s, ref int i)
    {
        while (i < s.Length && IsSpace(s[i]))
        {
            i++;
        }

        int start = i;
        if (i < s.Length && s[i] is '+' or '-')
        {
            i++;
        }

        int digits = i;
        while (i < s.Length && char.IsAsciiDigit(s[i]))
        {
            i++;
        }

        if (i == digits)
        {
            i = start;
            return null;
        }

        return long.TryParse(s.AsSpan(start, i - start), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long v)
            ? (int)Math.Clamp(v, int.MinValue, int.MaxValue)
            : s[start] == '-' ? int.MinValue : int.MaxValue;
    }

    /// <summary><c>std::atof</c>：取最长的合法十进制浮点前缀，没有时为 0。</summary>
    private static double Atof(ReadOnlySpan<char> s)
    {
        int i = 0;
        while (i < s.Length && IsSpace(s[i]))
        {
            i++;
        }

        int start = i;
        if (i < s.Length && s[i] is '+' or '-')
        {
            i++;
        }

        int mant = i;
        while (i < s.Length && char.IsAsciiDigit(s[i]))
        {
            i++;
        }

        if (i < s.Length && s[i] == '.')
        {
            i++;
            while (i < s.Length && char.IsAsciiDigit(s[i]))
            {
                i++;
            }
        }

        if (i == mant || (i == mant + 1 && s[mant] == '.'))
        {
            return 0;
        }

        int end = i;
        if (i < s.Length && s[i] is 'e' or 'E')
        {
            int j = i + 1;
            if (j < s.Length && s[j] is '+' or '-')
            {
                j++;
            }

            int ed = j;
            while (j < s.Length && char.IsAsciiDigit(s[j]))
            {
                j++;
            }

            if (j > ed)
            {
                end = j;
            }
        }

        return double.Parse(s[start..end], NumberStyles.Float, CultureInfo.InvariantCulture);
    }
}
