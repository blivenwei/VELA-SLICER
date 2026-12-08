using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Mixed;

/// <summary>
/// Local-Z 子层高度的拆分〔Lix PrintObjectSlice.cpp〕。
/// 全部照原版按 double（mm）运算；<c>size_t(…)</c> 的取整照原版先 ceil / floor 再截断；<c>std::llround</c> 用 <see cref="CText.RoundHalfAway"/>。
/// </summary>
internal static class LocalZPassHeights
{
    private const double Epsilon = 1e-4; // 原版 EPSILON

    /// <summary>〔<c>fit_pass_heights_to_interval</c>〕把各遍之和凑到层高：先只动最后一遍，放不下时自顶向下逐遍让出余量；凑不齐或越界返回 false。</summary>
    public static bool FitPassHeightsToInterval(List<double> passes, double baseHeight, double lo, double hi)
    {
        if (passes.Count == 0 || baseHeight <= Epsilon)
        {
            return false;
        }

        double sum = 0.0;
        foreach (double h in passes)
        {
            sum += h;
        }

        double delta = baseHeight - sum;
        bool Within(double h) => h >= lo - Epsilon && h <= hi + Epsilon;
        if (Math.Abs(delta) > Epsilon)
        {
            if (Within(passes[^1] + delta))
            {
                passes[^1] += delta;
                delta = 0.0;
            }
            else if (delta > 0.0)
            {
                for (int i = passes.Count; i > 0 && delta > Epsilon; --i)
                {
                    double room = hi - passes[i - 1];
                    if (room <= Epsilon)
                    {
                        continue;
                    }

                    double take = Math.Min(room, delta);
                    passes[i - 1] += take;
                    delta -= take;
                }
            }
            else
            {
                for (int i = passes.Count; i > 0 && delta < -Epsilon; --i)
                {
                    double room = passes[i - 1] - lo;
                    if (room <= Epsilon)
                    {
                        continue;
                    }

                    double take = Math.Min(room, -delta);
                    passes[i - 1] -= take;
                    delta += take;
                }
            }
        }

        if (Math.Abs(delta) > 1e-6)
        {
            return false;
        }

        foreach (double h in passes)
        {
            if (!Within(h))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>〔<c>sanitize_local_z_pass_heights</c>〕非有限值取下界，各遍夹到 [lo, hi] 后凑到层高。</summary>
    public static bool Sanitize(List<double> passes, double baseHeight, double lowerBound, double upperBound)
    {
        if (passes.Count == 0 || baseHeight <= Epsilon)
        {
            return false;
        }

        double lo = Math.Max(0.01, lowerBound);
        double hi = Math.Max(lo, upperBound);
        for (int i = 0; i < passes.Count; i++)
        {
            double h = passes[i];
            if (!double.IsFinite(h))
            {
                h = lo;
            }

            passes[i] = Math.Clamp(h, lo, hi);
        }

        return FitPassHeightsToInterval(passes, baseHeight, lo, hi);
    }

    /// <summary>〔<c>build_uniform_local_z_pass_heights</c>〕等分：遍数取 (lo + hi) / 2 的就近值、夹到可行范围与上限；数值误差留在最上一遍。</summary>
    public static List<double> Uniform(double baseHeight, double lo, double hi, int maxPassesLimit = 0)
    {
        var output = new List<double>();
        if (baseHeight <= Epsilon)
        {
            return output;
        }

        int minPasses = (int)Math.Max(1.0, Math.Ceiling((baseHeight - Epsilon) / hi));
        int maxPasses = (int)Math.Max(1.0, Math.Floor((baseHeight + Epsilon) / lo));
        int passCount = minPasses;
        if (maxPasses >= minPasses)
        {
            double targetStep = 0.5 * (lo + hi);
            int targetPasses = (int)Math.Max(1.0, CText.RoundHalfAway(baseHeight / Math.Max(targetStep, Epsilon)));
            passCount = Math.Clamp(targetPasses, minPasses, maxPasses);
        }

        if (maxPassesLimit > 0)
        {
            int cappedLimit = Math.Max(1, maxPassesLimit);
            if (passCount > cappedLimit)
            {
                passCount = cappedLimit;
            }
        }

        if (passCount == 1 && baseHeight >= 2.0 * lo - Epsilon && maxPasses >= 2)
        {
            passCount = 2;
        }

        if (passCount <= 1)
        {
            output.Add(baseHeight);
            return output;
        }

        double uniformHeight = baseHeight / passCount;
        for (int i = 0; i < passCount; i++)
        {
            output.Add(uniformHeight);
        }

        // 累计误差留在区间最上一遍。
        double accumulated = 0.0;
        for (int i = 0; i + 1 < output.Count; ++i)
        {
            accumulated += output[i];
        }

        output[^1] = Math.Max(Epsilon, baseHeight - accumulated);
        return output;
    }

    /// <summary>〔<c>build_uniform_local_z_pass_heights_exact</c>〕恰好 <paramref name="passCount"/> 遍的等分；不可行返回空表。</summary>
    public static List<double> UniformExact(double baseHeight, double lowerBound, double upperBound, int passCount)
    {
        if (baseHeight <= Epsilon || passCount == 0)
        {
            return [];
        }

        double lo = Math.Max(0.01, lowerBound);
        double hi = Math.Max(lo, upperBound);
        if (passCount == 1)
        {
            return [baseHeight];
        }

        if (passCount * lo > baseHeight + Epsilon || passCount * hi < baseHeight - Epsilon)
        {
            return [];
        }

        var output = new List<double>(passCount);
        for (int i = 0; i < passCount; i++)
        {
            output.Add(baseHeight / passCount);
        }

        return FitPassHeightsToInterval(output, baseHeight, lo, hi) ? output : [];
    }

    /// <summary>〔<c>compute_local_z_gradient_component_heights</c>〕h_a = lo + (1 − b%)(hi − lo)，h_b = lo + b%(hi − lo)（double）。</summary>
    public static (double A, double B) GradientComponentHeights(int mixBPercent, double lowerBound, double upperBound)
    {
        int mixB = Math.Clamp(mixBPercent, 0, 100);
        double pctB = mixB / 100.0;
        double pctA = 1.0 - pctB;
        double lo = Math.Max(0.01, lowerBound);
        double hi = Math.Max(lo, upperBound);
        return (lo + (pctA * (hi - lo)), lo + (pctB * (hi - lo)));
    }

    /// <summary>
    /// 〔<c>choose_local_z_start_with_component_a</c>〕按 A/B/A/B 与 B/A/B/A 两种排法与期望高度的误差选起始分量；两者相等且 h_a = h_b 时按节拍奇偶，
    /// 否则 h_a ≥ h_b 时先 A。
    /// </summary>
    public static bool ChooseStartWithComponentA(List<double> passHeights, double expectedHA, double expectedHB, int cadenceIndex)
    {
        double errAb = 0.0;
        double errBa = 0.0;
        for (int i = 0; i < passHeights.Count; ++i)
        {
            double expectedAb = (i % 2) == 0 ? expectedHA : expectedHB;
            double expectedBa = (i % 2) == 0 ? expectedHB : expectedHA;
            errAb += Math.Abs(passHeights[i] - expectedAb);
            errBa += Math.Abs(passHeights[i] - expectedBa);
        }

        if (errAb + 1e-6 < errBa)
        {
            return true;
        }

        if (errBa + 1e-6 < errAb)
        {
            return false;
        }

        // 两分量期望高度相等（如 50/50）时两种排法数值相同：保持行节拍，相邻层不在 AB|BA 间翻转。原版 cadence_index 为 size_t（非负）。
        if (Math.Abs(expectedHA - expectedHB) <= 1e-6)
        {
            return ((uint)cadenceIndex % 2) == 0;
        }

        return expectedHA >= expectedHB;
    }

    /// <summary>
    /// 〔<c>build_local_z_alternating_pass_heights</c>〕偶数遍 A/B 交替：在 [min, max] 的偶数遍数中按"比例误差 → 与目标遍数之差 → 最大遍高 → 遍数多者"择优；
    /// 层高不足两倍下界时不拆；无可行解时退回 <see cref="Uniform"/>。
    /// </summary>
    public static List<double> Alternating(double baseHeight, double lowerBound, double upperBound, double gradientHA, double gradientHB, int maxPassesLimit = 0)
    {
        if (baseHeight <= Epsilon)
        {
            return [];
        }

        double lo = Math.Max(0.01, lowerBound);
        double hi = Math.Max(lo, upperBound);
        if (baseHeight < 2.0 * lo - Epsilon)
        {
            return [baseHeight];
        }

        double cycleH = Math.Max(Epsilon, gradientHA + gradientHB);
        double ratioA = Math.Clamp(gradientHA / cycleH, 0.0, 1.0);

        int minPasses = (int)Math.Max(2.0, Math.Ceiling((baseHeight - Epsilon) / hi));
        if ((minPasses % 2) != 0)
        {
            ++minPasses;
        }

        int maxPasses = (int)Math.Max(2.0, Math.Floor((baseHeight + Epsilon) / lo));
        if ((maxPasses % 2) != 0)
        {
            --maxPasses;
        }

        if (maxPassesLimit > 0)
        {
            int cappedLimit = Math.Max(2, maxPassesLimit);
            if ((cappedLimit % 2) != 0)
            {
                --cappedLimit;
            }

            if (cappedLimit >= 2)
            {
                maxPasses = Math.Min(maxPasses, cappedLimit);
            }
        }

        if (maxPasses < 2)
        {
            return Uniform(baseHeight, lo, hi, maxPassesLimit);
        }

        if (minPasses > maxPasses)
        {
            minPasses = maxPasses;
        }

        if (minPasses < 2)
        {
            minPasses = 2;
        }

        if ((minPasses % 2) != 0)
        {
            ++minPasses;
        }

        if (minPasses > maxPasses)
        {
            return Uniform(baseHeight, lo, hi, maxPassesLimit);
        }

        double targetStep = 0.5 * (lo + hi);
        int targetPasses = (int)Math.Max(2.0, CText.RoundHalfAway(baseHeight / Math.Max(targetStep, Epsilon)));
        if ((targetPasses % 2) != 0)
        {
            int roundUp = targetPasses < maxPasses ? targetPasses + 1 : maxPasses;
            int roundDown = targetPasses > minPasses ? targetPasses - 1 : minPasses;
            if (roundUp > maxPasses)
            {
                targetPasses = roundDown;
            }
            else if (roundDown < minPasses)
            {
                targetPasses = roundUp;
            }
            else
            {
                int upDist = roundUp - targetPasses;
                int downDist = targetPasses - roundDown;
                targetPasses = upDist <= downDist ? roundUp : roundDown;
            }
        }

        targetPasses = Math.Clamp(targetPasses, minPasses, maxPasses);

        bool hasBest = false;
        List<double> bestPasses = [];
        double bestRatioError = 0.0;
        int bestPassDistance = 0;
        double bestMaxHeight = 0.0;
        int bestPassCount = 0;
        for (int passCount = minPasses; passCount <= maxPasses; passCount += 2)
        {
            int pairCount = passCount / 2;
            if (pairCount == 0)
            {
                continue;
            }

            double pairH = baseHeight / pairCount;
            double hAMin = Math.Max(lo, pairH - hi);
            double hAMax = Math.Min(hi, pairH - lo);
            if (hAMin > hAMax + Epsilon)
            {
                continue;
            }

            // std::clamp(v, lo, hi)：先比下界再比上界（hAMin 可能略大于 hAMax，不能用 Math.Clamp）。
            double hA = StdClamp(pairH * ratioA, hAMin, hAMax);
            double hB = pairH - hA;
            var output = new List<double>(passCount);
            for (int p = 0; p < pairCount; ++p)
            {
                output.Add(hA);
                output.Add(hB);
            }

            if (!FitPassHeightsToInterval(output, baseHeight, lo, hi))
            {
                continue;
            }

            double ratioActual = hA + hB > Epsilon ? hA / (hA + hB) : 0.5;
            double ratioError = Math.Abs(ratioActual - ratioA);
            int passDistance = passCount > targetPasses ? passCount - targetPasses : targetPasses - passCount;
            double maxHeight = Math.Max(hA, hB);

            bool betterRatio = !hasBest || (ratioError + 1e-6 < bestRatioError);
            bool similarRatio = hasBest && Math.Abs(ratioError - bestRatioError) <= 1e-6;
            bool betterDistance = similarRatio && (passDistance < bestPassDistance);
            bool similarDistance = similarRatio && (passDistance == bestPassDistance);
            bool betterMaxHeight = similarDistance && (maxHeight + 1e-6 < bestMaxHeight);
            bool similarMaxHeight = similarDistance && Math.Abs(maxHeight - bestMaxHeight) <= 1e-6;
            bool betterPassCount = similarMaxHeight && (passCount > bestPassCount);
            if (betterRatio || betterDistance || betterMaxHeight || betterPassCount)
            {
                hasBest = true;
                bestPasses = output;
                bestRatioError = ratioError;
                bestPassDistance = passDistance;
                bestMaxHeight = maxHeight;
                bestPassCount = passCount;
            }
        }

        return hasBest ? bestPasses : Uniform(baseHeight, lo, hi, maxPassesLimit);
    }

    /// <summary>〔<c>build_local_z_two_pass_heights</c>〕恰好两遍，按 h_a 比例分；不可行时不拆。</summary>
    public static List<double> TwoPass(double baseHeight, double lowerBound, double upperBound, double gradientHA, double gradientHB)
    {
        if (baseHeight <= Epsilon)
        {
            return [];
        }

        double lo = Math.Max(0.01, lowerBound);
        double hi = Math.Max(lo, upperBound);
        if (baseHeight < 2.0 * lo - Epsilon || baseHeight > 2.0 * hi + Epsilon)
        {
            return [baseHeight];
        }

        double cycleH = Math.Max(Epsilon, gradientHA + gradientHB);
        double ratioA = Math.Clamp(gradientHA / cycleH, 0.0, 1.0);
        double hAMin = Math.Max(lo, baseHeight - hi);
        double hAMax = Math.Min(hi, baseHeight - lo);
        if (hAMin > hAMax + Epsilon)
        {
            return [baseHeight];
        }

        double hA = StdClamp(baseHeight * ratioA, hAMin, hAMax);
        double hB = baseHeight - hA;
        var output = new List<double> { hA, hB };
        return FitPassHeightsToInterval(output, baseHeight, lo, hi) ? output : [baseHeight];
    }

    /// <summary>
    /// 〔<c>build_local_z_pass_heights</c>〕有首选层高 a / b 时按 a、b 循环铺满（余数成最后一遍），凑得上且不超遍数上限即用；
    /// 超上限且 a、b 都有时退回 <see cref="Alternating"/>；否则 <see cref="Uniform"/>。
    /// </summary>
    public static List<double> Preferred(double baseHeight, double lowerBound, double upperBound, double preferredA, double preferredB, int maxPassesLimit = 0)
    {
        if (baseHeight <= Epsilon)
        {
            return [];
        }

        double lo = Math.Max(0.01, lowerBound);
        double hi = Math.Max(lo, upperBound);
        var cadenceUnit = new List<double>(2);
        if (preferredA > Epsilon)
        {
            cadenceUnit.Add(StdClamp(preferredA, lo, hi));
        }

        if (preferredB > Epsilon)
        {
            cadenceUnit.Add(StdClamp(preferredB, lo, hi));
        }

        if (cadenceUnit.Count > 0)
        {
            var output = new List<double>();
            double zUsed = 0.0;
            int idx = 0;
            int guard = 0;
            while (zUsed + cadenceUnit[idx] < baseHeight - Epsilon && guard++ < 100000)
            {
                output.Add(cadenceUnit[idx]);
                zUsed += cadenceUnit[idx];
                idx = (idx + 1) % cadenceUnit.Count;
            }

            double remainder = baseHeight - zUsed;
            if (remainder > Epsilon)
            {
                output.Add(remainder);
            }

            if (FitPassHeightsToInterval(output, baseHeight, lo, hi) && (maxPassesLimit == 0 || output.Count <= maxPassesLimit))
            {
                return output;
            }

            if (maxPassesLimit > 0 && preferredA > Epsilon && preferredB > Epsilon)
            {
                return Alternating(baseHeight, lowerBound, upperBound, preferredA, preferredB, maxPassesLimit);
            }
        }

        return Uniform(baseHeight, lo, hi, maxPassesLimit);
    }

    /// <summary>
    /// 〔<c>build_local_z_direct_multicolor_pass_heights</c>〕三色以上直接多色：各分量按权重分得目标高度，遍数取
    /// max(分量数, Σ⌈目标 / hi⌉) 夹到 [min, 上限]（行字段 <c>z</c> ≥ 2 时为上限），逐次合并最小两份或对半拆最大一份到目标遍数，降序后夹值凑高；
    /// 凑不上时从目标遍数往下试 <see cref="UniformExact"/>，最后 <see cref="Uniform"/>。
    /// </summary>
    public static List<double> DirectMulticolor(MixedFilament mf, IReadOnlyList<int> componentWeights, double baseHeight, double lowerBound, double upperBound, int componentCount)
    {
        if (baseHeight <= Epsilon || componentCount == 0)
        {
            return [];
        }

        double lo = Math.Max(0.01, lowerBound);
        double hi = Math.Max(lo, upperBound);
        int minPasses = (int)Math.Max(1.0, Math.Ceiling((baseHeight - Epsilon) / hi));
        int maxPasses = (int)Math.Max(1.0, Math.Floor((baseHeight + Epsilon) / lo));
        if (maxPasses == 0)
        {
            return [baseHeight];
        }

        var positiveWeights = new List<int>(componentWeights.Count);
        foreach (int weight in componentWeights)
        {
            if (weight > 0)
            {
                positiveWeights.Add(weight);
            }
        }

        if (positiveWeights.Count == 0)
        {
            for (int i = 0; i < componentCount; i++)
            {
                positiveWeights.Add(1);
            }
        }

        int weightSum = 0;
        foreach (int w in positiveWeights)
        {
            weightSum += w;
        }

        int totalWeight = Math.Max(1, weightSum);
        var componentTargets = new List<double>(positiveWeights.Count);
        int idealPasses = 0;
        foreach (int weight in positiveWeights)
        {
            double target = baseHeight * weight / totalWeight;
            componentTargets.Add(target);
            idealPasses += (int)Math.Max(1.0, Math.Ceiling((target - Epsilon) / hi));
        }

        int passLimit = maxPasses;
        if (mf.LocalZMaxSublayers >= 2)
        {
            passLimit = Math.Min(passLimit, Math.Max(2, mf.LocalZMaxSublayers));
        }

        passLimit = Math.Max(passLimit, minPasses);
        int desiredPasses = Math.Clamp(Math.Max(componentTargets.Count, idealPasses), minPasses, passLimit);

        var bins = new List<double>(componentTargets);
        while (bins.Count > desiredPasses)
        {
            StableSort.Sort(bins, Comparer<double>.Default);
            double merged = bins[0] + bins[1];
            bins.RemoveRange(0, 2);
            bins.Add(merged);
        }

        while (bins.Count < desiredPasses)
        {
            if (bins.Count == 0)
            {
                break;
            }

            // std::max_element：第一个最大值。
            int it = 0;
            for (int i = 1; i < bins.Count; i++)
            {
                if (bins[it] < bins[i])
                {
                    it = i;
                }
            }

            double value = bins[it];
            if (value < 2.0 * lo - Epsilon)
            {
                break;
            }

            double first = StdClamp(value * 0.5, lo, value - lo);
            double second = value - first;
            if (first < lo - Epsilon || second < lo - Epsilon)
            {
                break;
            }

            bins[it] = first;
            bins.Add(second);
        }

        if (bins.Count == 0)
        {
            return Uniform(baseHeight, lo, hi, desiredPasses);
        }

        StableSort.Sort(bins, Comparer<double>.Create((a, b) => b.CompareTo(a)));
        for (int i = 0; i < bins.Count; i++)
        {
            bins[i] = StdClamp(bins[i], lo, hi);
        }

        if (FitPassHeightsToInterval(bins, baseHeight, lo, hi))
        {
            return bins;
        }

        for (int passCount = desiredPasses; passCount >= minPasses; --passCount)
        {
            List<double> exact = UniformExact(baseHeight, lowerBound, upperBound, passCount);
            if (exact.Count > 0)
            {
                return exact;
            }

            if (passCount == minPasses)
            {
                break;
            }
        }

        return Uniform(baseHeight, lo, hi, desiredPasses);
    }

    /// <summary><c>std::clamp(v, lo, hi)</c>：v &lt; lo 取 lo，hi &lt; v 取 hi（lo &gt; hi 时不抛，同原版的未定义行为在常见实现中的结果）。</summary>
    private static double StdClamp(double v, double lo, double hi) => v < lo ? lo : (hi < v ? hi : v);
}
