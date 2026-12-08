using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Slicing.MultiHead;

/// <summary>
/// 按头首选层高的规划结果〔Lix Slicing.hpp <c>ExtruderLayerHeightPlan</c>〕：网格（物体层高，0 = 无可推导）、
/// 调整后的各头层高（0 = 缺省）、被取整的头与被钉住的缺省头（从 0 起）。
/// </summary>
internal sealed record ExtruderLayerHeightPlan(double Grid, double[] Heights, IReadOnlyList<int> Rounded, IReadOnlyList<int> Pinned);

/// <summary>
/// 配置层的按头层高规划（原版切片前对整份配置所做的一步，直译自 Lix Slicing.cpp；全部 double 运算，5 µm 量子、1e-6 取整、EPSILON 比较）。
/// 预设与工程保留用户输入的值，只有切片用的配置经此规划；切片阶段的网格规划（<see cref="GridLayerPlanner"/>）对规划后的配置是直通。
/// </summary>
internal static class ExtruderLayerHeightPlanning
{
    internal const double Epsilon = 1e-4;

    /// <summary>规划标记（临时键）〔Lix extruder_layer_height_planned_key〕：有显式首选层高时由 <see cref="Apply"/> 置位，此后物体层高按规划后的各头层高调匀。不进预设、工程与配置块。</summary>
    internal const string PlannedKey = "extruder_layer_height_planned";

    /// <summary>量子 0.005 mm。</summary>
    private const double Quantum = 0.005;

    /// <summary>各显式层高都是其整数倍的最粗物体层高；<paramref name="includeBase"/> 时 <paramref name="baseHeight"/> 一并参与，
    /// <paramref name="maxHeight"/> &gt; 0 时取不超过它的最大约数；无约束为 0。</summary>
    internal static double ConformingObjectLayerHeight(IReadOnlyList<double> heights, double baseHeight, bool includeBase, double maxHeight)
    {
        long common = 0;
        foreach (double height in heights)
        {
            if (height > Epsilon)
            {
                common = Gcd(common, LRound(height / Quantum));
            }
        }

        if ((includeBase || common == 0) && baseHeight > Epsilon)
        {
            common = Gcd(common, LRound(baseHeight / Quantum));
        }

        for (long k = 1; common > 0 && k <= common; ++k)
        {
            if (common % k == 0 && (maxHeight <= Epsilon || (common / k) * Quantum <= maxHeight + Epsilon))
            {
                return Round6((common / k) * Quantum);
            }
        }

        return 0;
    }

    /// <summary>一组首选层高的物体层高（网格）与调成其整数倍的层高〔Lix plan_extruder_layer_heights〕。</summary>
    internal static ExtruderLayerHeightPlan Plan(IReadOnlyList<double> input, double baseHeight, IReadOnlyList<double> nozzles, double minNozzle, bool exact, double minGrid = 0, double tolerance = 0.01)
    {
        double[] heights = [.. input];
        double finest = 0;
        bool hasDefault = false;
        foreach (double h in heights)
        {
            if (h > Epsilon)
            {
                if (finest <= 0 || h < finest)
                {
                    finest = h;
                }
            }
            else
            {
                hasDefault = true;
            }
        }

        if (finest <= 0)
        {
            return new ExtruderLayerHeightPlan(0, heights, [], []);
        }

        // h 是否落在网格 g 的某个整数倍的容差内，且该倍数不超过喷嘴孔径。
        static bool Lands(double h, double g, double bore, double tol)
        {
            long n = Math.Max(1L, LRound(h / g));
            double snapped = Round6(n * g);
            return Math.Abs(snapped - h) <= tol + Epsilon && snapped <= bore + Epsilon;
        }

        double grid = 0;
        if (exact)
        {
            // 每个输入值都照原样打印：网格为它们共同的整数约数。
            grid = ConformingObjectLayerHeight(heights, baseHeight, false, minNozzle);
        }
        else
        {
            // 每个输入值都落在某整数倍容差内的最粗网格；候选从最细值（或更细的最小喷嘴）按 5 µm 降到下限。有缺省头时 base 也须落上，
            // 容差取 max(tol, 0.1 × base)。都不行时容差逐级加大；网格不低于下限。
            double top = minNozzle > Epsilon ? Math.Min(finest, minNozzle) : finest;
            double floor = Math.Min(top, Math.Max(0.02, minGrid));
            bool withBase = hasDefault && baseHeight > Epsilon;
            double step = Math.Max(tolerance, Quantum);
            long qTop = LRound(top / Quantum);
            long qFloor = Math.Max(1L, LRound(floor / Quantum));
            for (double tol = step; grid <= 0 && tol <= top + Epsilon; tol += step)
            {
                double baseTol = Math.Max(tol, 0.1 * baseHeight);
                for (long q = qTop; q >= qFloor && grid <= 0; --q)
                {
                    double g = Round6(q * Quantum);
                    bool ok = !withBase || Lands(baseHeight, g, double.MaxValue, baseTol);
                    for (int j = 0; j < heights.Length && ok; ++j)
                    {
                        if (heights[j] > Epsilon)
                        {
                            ok = Lands(heights[j], g, j < nozzles.Count ? nozzles[j] : double.MaxValue, tol);
                        }
                    }

                    if (ok)
                    {
                        grid = g;
                    }
                }
            }

            if (grid <= Epsilon)
            {
                // 只有超过自身喷嘴的值永远落不上（原版 Print::validate 拒绝）；取最粗候选，下面的就位把各值压到孔径以内。
                grid = top;
            }
        }

        if (grid <= Epsilon)
        {
            return new ExtruderLayerHeightPlan(0, heights, [], []);
        }

        double MultipleOfGrid(double h, double bore)
        {
            long n = Math.Max(1L, LRound(h / grid));
            // 原版逐个减到孔径以内；先按孔径直接定上界（结果相同），超大输入时不至于减上万亿次。
            double cap = Math.Floor((bore + Epsilon) / grid);
            if (cap < n)
            {
                n = Math.Max(1L, (long)cap + 1);
            }

            while (n > 1 && n * grid > bore + Epsilon)
            {
                --n;
            }

            return Round6(n * grid);
        }

        var rounded = new List<int>();
        var pinned = new List<int>();
        for (int j = 0; j < heights.Length; ++j)
        {
            double bore = j < nozzles.Count ? nozzles[j] : double.MaxValue;
            if (heights[j] > Epsilon)
            {
                double snapped = MultipleOfGrid(heights[j], bore);
                if (Math.Abs(snapped - heights[j]) > 1e-6)
                {
                    rounded.Add(j);
                }

                heights[j] = snapped;
            }
            else if (baseHeight > Epsilon && grid < baseHeight - Epsilon && bore >= grid - Epsilon)
            {
                heights[j] = MultipleOfGrid(baseHeight, bore);
                pinned.Add(j);
            }
        }

        return new ExtruderLayerHeightPlan(grid, heights, rounded, pinned);
    }

    /// <summary>各层高在 <paramref name="baseHeight"/> 上是否照输入打印：base 在 5 µm 量子上，每个显式值是它的整数倍且不超过喷嘴，且没有喷嘴小于 base 的缺省头。</summary>
    internal static bool Conform(IReadOnlyList<double> heights, double baseHeight, IReadOnlyList<double> nozzles)
    {
        if (baseHeight <= Epsilon || !OnQuantumGrid(baseHeight))
        {
            return false;
        }

        for (int j = 0; j < heights.Count; ++j)
        {
            double bore = j < nozzles.Count && nozzles[j] > Epsilon ? nozzles[j] : double.MaxValue;
            if (heights[j] > Epsilon)
            {
                if (!WholeMultipleOf(heights[j], baseHeight) || heights[j] > bore + Epsilon)
                {
                    return false;
                }
            }
            else if (bore < baseHeight - Epsilon)
            {
                // 缺省头会以物体层高经更小的喷嘴打印。
                return false;
            }
        }

        return true;
    }

    /// <summary>一份配置打印所用的网格与各头层高（每喷嘴一项；0 = 缺省，打网格）；输入为该配置的 extruder_layer_height、nozzle_diameter、layer_height（没有时 0）
    /// 、extruder_layer_height_exact、min_layer_height。</summary>
    internal static ExtruderLayerHeightPlan Effective(IReadOnlyList<double> stored, IReadOnlyList<double> nozzles, double baseHeight, bool exact, IReadOnlyList<double> minLayerHeights)
    {
        var heights = new List<double>(stored);
        if (nozzles.Count > 0)
        {
            // std::vector::resize：截短或补 0。
            if (heights.Count > nozzles.Count)
            {
                heights.RemoveRange(nozzles.Count, heights.Count - nozzles.Count);
            }

            while (heights.Count < nozzles.Count)
            {
                heights.Add(0);
            }
        }

        // 超过喷嘴的层高打印不了：按喷嘴直径（取到 5 µm 量子以下）规划。
        for (int j = 0; j < heights.Count; ++j)
        {
            double height = heights[j];
            if (height <= Epsilon)
            {
                heights[j] = 0;
            }
            else if (j < nozzles.Count && nozzles[j] > Epsilon && height > nozzles[j] + Epsilon)
            {
                heights[j] = Round6(Math.Floor((nozzles[j] / Quantum) + Epsilon) * Quantum);
            }
        }

        var effective = new ExtruderLayerHeightPlan(baseHeight, [.. heights], [], []);
        if (baseHeight <= Epsilon || !HasExplicitHeight(effective.Heights) || Conform(effective.Heights, baseHeight, nozzles))
        {
            return effective;
        }

        ExtruderLayerHeightPlan plan = Plan(effective.Heights, baseHeight, nozzles, SmallestPositive(nozzles), exact, SmallestPositive(minLayerHeights) / 2.0);
        return plan.Grid > Epsilon ? plan : effective;
    }

    /// <summary>
    /// 把生效网格与各头层高写回配置并置规划标记：没有显式首选层高时返回 null（不置标记、不改）；
    /// 否则 <see cref="PlanApplication.LayerHeight"/> / <see cref="PlanApplication.Heights"/> 不为 null 表示该键要改写。
    /// <paramref name="baseHeight"/> 为 null 表示配置没有 layer_height（原版此时不写该键，网格按 0 求）。幂等。
    /// </summary>
    internal static PlanApplication? Apply(IReadOnlyList<double> stored, IReadOnlyList<double> nozzles, double? baseHeight, bool exact, IReadOnlyList<double> minLayerHeights)
    {
        if (!HasExplicitHeight(stored))
        {
            return null;
        }

        ExtruderLayerHeightPlan effective = Effective(stored, nozzles, baseHeight ?? 0, exact, minLayerHeights);
        double? layer = baseHeight is double b && effective.Grid > Epsilon && Math.Abs(b - effective.Grid) > 1e-9 ? effective.Grid : null;
        bool same = effective.Heights.Length == stored.Count;
        for (int j = 0; same && j < stored.Count; j++)
        {
            same = effective.Heights[j] == stored[j];
        }

        return new PlanApplication(layer, same ? null : effective.Heights);
    }

    /// <summary>物体自己的层高按生效各头层高调匀：各显式层高都是它的整数倍时不变，否则取它们共同的最粗约数（不超过最小喷嘴）。</summary>
    internal static double EffectiveObjectLayerHeight(IReadOnlyList<double> heights, IReadOnlyList<double> nozzles, double objectHeight)
    {
        if (objectHeight <= Epsilon)
        {
            return objectHeight;
        }

        bool conforms = true;
        foreach (double height in heights)
        {
            conforms = conforms && (height <= Epsilon || WholeMultipleOf(height, objectHeight));
        }

        if (conforms)
        {
            return objectHeight;
        }

        double grid = ConformingObjectLayerHeight(heights, objectHeight, false, SmallestPositive(nozzles));
        return grid > Epsilon ? grid : objectHeight;
    }

    internal static bool HasExplicitHeight(IReadOnlyList<double> heights)
    {
        foreach (double h in heights)
        {
            if (h > Epsilon)
            {
                return true;
            }
        }

        return false;
    }

    private static double SmallestPositive(IReadOnlyList<double> values)
    {
        double smallest = 0;
        foreach (double value in values)
        {
            if (value > Epsilon && (smallest <= 0 || value < smallest))
            {
                smallest = value;
            }
        }

        return smallest;
    }

    /// <summary>至少一倍的整数倍（原版 Print::validate 的判法）。</summary>
    private static bool WholeMultipleOf(double height, double baseHeight)
    {
        double n = StdRound(height / baseHeight);
        return n >= 1.0 && Math.Abs(height - (n * baseHeight)) <= Epsilon;
    }

    private static bool OnQuantumGrid(double height) =>
        Math.Abs((height / Quantum) - StdRound(height / Quantum)) <= 1e-6;

    /// <summary>std::lround：四舍五入，半数远离零。</summary>
    private static long LRound(double v) => (long)StdRound(v);

    /// <summary>std::round(v · 1e6) / 1e6。</summary>
    private static double Round6(double v) => StdRound(v * 1e6) / 1e6;

    /// <summary>std::round：取最近的整数，正中间远离零（截去小数部分后按余数判，余数的求法是精确的）。</summary>
    private static double StdRound(double v)
    {
        double t = Math.Truncate(v);
        return Math.Abs(v - t) >= 0.5 ? t + Math.Sign(v) : t;
    }

    private static long Gcd(long a, long b)
    {
        a = Math.Abs(a);
        b = Math.Abs(b);
        while (b != 0)
        {
            (a, b) = (b, a % b);
        }

        return a;
    }
}

/// <summary><see cref="ExtruderLayerHeightPlanning.Apply"/> 的结果：规划标记已置；非 null 的项为要改写的值。</summary>
internal sealed record PlanApplication(double? LayerHeight, double[]? Heights);
