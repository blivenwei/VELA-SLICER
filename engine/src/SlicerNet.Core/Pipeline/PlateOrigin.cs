using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Config;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Pipeline;

/// <summary>
/// 盘原点。原版 3MF 工程把各盘物体存在盘阵的世界坐标里，写出 G-code 时减去所选盘原点〔Lix GCodeWriter.cpp、Print::set_plate_origin〕；
/// 本引擎在放置量化之后把所选盘的实例整数平移 −原点（nm）。原点 = (col × 1.2W, −row × 1.2D)，i = <c>plater_id</c> − 1，row = i / cols、col = i % cols，
/// cols 按盘数〔Lix PartPlate.cpp〕；W、D 为 <c>printable_area</c> 包围盒尺寸取整。
/// </summary>
internal static class PlateOrigin
{
    /// <summary>原版盘间隙比例〔Lix PartPlate.cpp LOGICAL_PART_PLATE_GAP〕。</summary>
    private const double Gap = 1.0 / 5.0;

    /// <summary>原版旧工程（3MF 版本 &lt; 1.5.9）盘宽加的轴尖半径 1.25f，经 int 形参截去小数〔Lix Snapmaker_Orca.cpp〕。</summary>
    private const int OldFileExtra = 1;

    /// <summary>原版缺键时 <c>option(key, true)</c> 建的缺省值〔Lix PrintConfig.cpp〕。</summary>
    private static readonly double[] DefaultPrintableArea = [0, 0, 200, 0, 200, 200, 0, 200];

    private static readonly double[] DefaultExcludeArea = [0, 0];

    /// <summary>所选盘的平移（nm，加到放置后的顶点上）与回退说明（null = 不回退）。<see cref="Bed"/> 非 null 时床变了：原版按 <c>shrink_to_new_bed</c> 再平移盘内容，由 P1 求。</summary>
    internal readonly record struct Result(long ShiftXNm, long ShiftYNm, string? FallbackDetail, BedChange? Bed = null)
    {
        public bool IsZero => ShiftXNm == 0 && ShiftYNm == 0;
    }

    /// <summary>
    /// 床变了时原版的取值与尺寸〔Lix Snapmaker_Orca.cpp〕：<paramref name="Shrink"/> 为 1（居中）或 2（按内容收拢居中）；宽深为包围盒取整（mm）；
    /// <paramref name="CurrentExclude"/> 为生效 <c>bed_exclude_area</c> 的坐标（x0, y0, x1, y1, …，mm）。
    /// </summary>
    internal sealed record BedChange(int Shrink, int OldW, int OldD, int CurW, int CurD, double[] CurrentExclude);

    /// <summary>
    /// <paramref name="plateNumbers"/>：工程中全部盘号；<paramref name="project"/>：3MF 工程配置（没有为 null）；<paramref name="current"/>：生效配置。
    /// 非本家工程（Application / OrcaSlicer 元数据不认）不平移、不回退（原版另行自动摆放，已知差异）。
    /// </summary>
    internal static Result Compute(int plate, IReadOnlyCollection<int> plateNumbers, string? application, string? orcaSlicer, ConfigDocument? project, EffectiveConfig current)
    {
        ArgumentNullException.ThrowIfNull(plateNumbers);
        ArgumentNullException.ThrowIfNull(current);
        if (!IsHomeProject(application, orcaSlicer, out Version? version))
        {
            return new Result(0, 0, null);
        }

        // 原版读入要求盘号恰为 1..N，否则整份工程读入失败〔Lix bbs_3mf.cpp〕。
        int count = plateNumbers.Count;
        foreach (int n in plateNumbers)
        {
            if (n < 1 || n > count)
            {
                return new Result(0, 0, "plater_id values are not 1.." + count.ToString(CultureInfo.InvariantCulture) + " (the original rejects the project)");
            }
        }

        bool hasConfig = project is not null && project.Count > 0;
        double[] oldArea = Points(project?.Get("printable_area")?.Elements) ?? DefaultPrintableArea;
        double[] oldExclude = Points(project?.Get("bed_exclude_area")?.Elements) ?? DefaultExcludeArea;
        int oldW = 0, oldD = 0, oldH = 0;
        if (oldArea.Length >= 8)
        {
            (oldW, oldD) = SizeOf(oldArea);
        }

        if (project?.Get("printable_height") is { } ph && ConfigNumber.TryParseDouble(ph.Text, out double phv))
        {
            oldH = (int)phv;
        }

        double[]? curArea = Points(current.Get("printable_area")?.Texts);
        double[]? curExclude = Points(current.Get("bed_exclude_area")?.Texts);
        if (curArea is null || curExclude is null || current.Get("printable_height") is not { } ch || ch.Texts.Count != 1 || !ConfigNumber.TryParseDouble(ch.Texts[0], out double chv))
        {
            return new Result(0, 0, "printable_area, bed_exclude_area or printable_height not readable for the plate origin");
        }

        (int curW, int curD) = SizeOf(curArea);
        int curH = (int)chv;
        oldW = oldW == 0 ? curW : oldW;
        oldD = oldD == 0 ? curD : oldD;
        oldH = oldH == 0 ? curH : oldH;

        // 床变了，原版把各盘内容挪到新床（shrink_to_new_bed 1 居中 / 2 收拢居中，按含塔包围盒）〔Lix Snapmaker_Orca.cpp〕：平移量由 P1 按盘内容求。
        BedChange? bed = null;
        if (oldW > 0 && oldD > 0 && oldH > 0)
        {
            int shrink = oldW > curW || oldD > curD || oldH > curH ? 2
                : oldW < curW || oldD < curD ? 1
                : curExclude.Length > 0 && !curExclude.AsSpan().SequenceEqual(oldExclude) ? 2
                : 0;
            bed = shrink == 0 ? null : new BedChange(shrink, oldW, oldD, curW, curD, curExclude);
        }

        int index = plate - 1;
        if (index == 0)
        {
            return new Result(0, 0, null, bed);
        }

        // 旧工程按盘宽 W+1 存放第 2 盘起的物体（translate_old；只有带配置的工程）〔Lix Snapmaker_Orca.cpp〕。
        // 版本读不出时原版 file_version 保持 Semver() = 0.0.0，按旧工程处理。
        int extra = hasConfig && (version is null || version.IsBefore159) ? OldFileExtra : 0;
        int cols = ColumnCount(count);
        int row = index / cols;
        int col = index % cols;
        double x = col * ((oldW + extra) * (1.0 + Gap));
        double y = -row * ((oldD + extra) * (1.0 + Gap));
        return new Result(-ToNm(x), -ToNm(y), null, bed);
    }

    /// <summary>原版盘阵列数〔Lix PartPlate.hpp compute_colum_count〕：即 ⌈√count⌉（完全平方数时 float 开方精确）；按整数求，不经浮点。</summary>
    internal static int ColumnCount(int count)
    {
        int c = 1;
        while (c * c < count)
        {
            c++;
        }

        return c;
    }

    internal static long ToNm(double mm)
    {
        ConversionResult r = LengthConversion.FromMm(mm);
        return r.IsOk ? r.Value : throw new ArgumentOutOfRangeException(nameof(mm), "plate origin out of range");
    }

    private static (int W, int D) SizeOf(double[] xy)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        for (int i = 0; i < xy.Length; i += 2)
        {
            minX = Math.Min(minX, xy[i]);
            maxX = Math.Max(maxX, xy[i]);
            minY = Math.Min(minY, xy[i + 1]);
            maxY = Math.Max(maxY, xy[i + 1]);
        }

        return ((int)(maxX - minX), (int)(maxY - minY));
    }

    internal static double[]? Points(IReadOnlyList<string>? elements)
    {
        if (elements is null)
        {
            return null;
        }

        var xy = new double[elements.Count * 2];
        for (int i = 0; i < elements.Count; i++)
        {
            if (!ConfigTypes.TryParsePoint(elements[i].Trim(), out xy[2 * i], out xy[(2 * i) + 1]))
            {
                return null;
            }
        }

        return xy;
    }

    /// <summary>
    /// 本家工程判定与文件版本：<c>OrcaSlicer</c> 标签读得出则以它为版本；否则 <c>Application</c> 以 <c>BambuStudio-</c> / <c>Snapmaker_Orca-</c>
    /// 开头时取其后缀。本家工程但版本读不出时 <paramref name="version"/> 为 null。前缀照官方 Snapmaker Orca 2.4.1〔bbs_3mf.cpp 3827–3837〕，
    /// <c>OrcaSlicer</c> 标签照上游 OrcaSlicer 2.5.2〔bbs_3mf.cpp 4183–4188〕（官方 2.4.1 不读此标签）。已知差异：上游 2.5.2 还认 <c>OrcaSlicer-</c> 前缀
    /// 〔bbs_3mf.cpp 4179–4182〕，本判定不认（OrcaSlicer 2.3.2 起的文件都带 OrcaSlicer 标签，不受影响）；Bambu Studio 2.9.2.62 只认 <c>BambuStudio-</c>〔bbs_3mf.cpp 4625–4632〕。
    /// 本软件 2026-12-16 前写的 Application 为 <c>Snapmaker Orca-…</c>（带空格，哪一家都不认），但从来同时写 <c>OrcaSlicer</c> 标签，所以旧工程照旧按本家读。
    /// </summary>
    internal static bool IsHomeProject(string? application, string? orcaSlicer, out Version? version)
    {
        version = orcaSlicer is null ? null : Version.Parse(orcaSlicer);
        bool home = version is not null;
        string? suffix = application is null ? null
            : application.StartsWith("BambuStudio-", StringComparison.Ordinal) ? application[12..]
            : application.StartsWith("Snapmaker_Orca-", StringComparison.Ordinal) ? application[15..]
            : null;
        if (suffix is not null)
        {
            home = true;
            version ??= Version.Parse(suffix);
        }

        return home;
    }

    /// <summary>原版 semver 读法〔Snapmaker Orca 2.4.1 deps_src/semver/semver.c semver_parse〕：全串 ≤ 255 字符且只含字母、数字、'.'、'-'、'+'；先切掉首个 '+' 与首个 '-' 之后的部分，余下 2–4 段，每段 ≤ 50 字符、为空或全为十进制数字，第 4
    /// 段并入 patch（patch × 100 + 第 4 段，int 回绕）。读不出返回 null（与原版 parse 失败同）。</summary>
    internal sealed record Version(int Major, int Minor, int Patch, bool HasPrerelease)
    {
        /// <summary>原版 <c>file_version &lt; Semver(1, 5, 9)</c>：先比三段，相等时带预发布段者为小。</summary>
        public bool IsBefore159 => (Major, Minor, Patch) is var t && (t.CompareTo((1, 5, 9)) < 0 || (t == (1, 5, 9) && HasPrerelease));

        public static Version? Parse(string text)
        {
            if (text.Length == 0 || text.Length > 255)
            {
                return null;
            }

            foreach (char c in text)
            {
                if (!char.IsAsciiLetterOrDigit(c) && c is not ('.' or '+' or '-'))
                {
                    return null;
                }
            }

            int plus = text.IndexOf('+', StringComparison.Ordinal);
            string core = plus >= 0 ? text[..plus] : text;
            int minus = core.IndexOf('-', StringComparison.Ordinal);
            bool prerelease = minus >= 0;
            core = prerelease ? core[..minus] : core;
            string[] slices = core.Split('.');
            if (slices.Length is < 2 or > 4)
            {
                return null;
            }

            var v = new int[4];
            for (int i = 0; i < slices.Length; i++)
            {
                string s = slices[i];
                if (s.Length > 50)
                {
                    return null;
                }

                long value = 0;
                foreach (char c in s)
                {
                    if (!char.IsAsciiDigit(c))
                    {
                        return null;
                    }

                    int d = c - '0';
                    value = value > (long.MaxValue - d) / 10 ? long.MaxValue : (value * 10) + d;
                }

                v[i] = unchecked((int)value);
            }

            int patch = slices.Length == 4 ? unchecked((v[2] * 100) + v[3]) : v[2];
            return new Version(v[0], v[1], patch, prerelease);
        }
    }
}
