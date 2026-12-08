using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Walls.Arachne;

/// <summary>一处截面的线条分配（原版 BeadingStrategy::Beading）：自外向内各条线宽与中心线到边界的距离。</summary>
internal sealed class Beading
{
    public long TotalThickness;
    public List<long> BeadWidths = [];
    public List<long> ToolpathLocations = [];
    public long LeftOver;

    public Beading Clone() => new() { TotalThickness = TotalThickness, BeadWidths = [.. BeadWidths], ToolpathLocations = [.. ToolpathLocations], LeftOver = LeftOver };
}

/// <summary>线条分配策略〔Lix `Arachne/BeadingStrategy/*`：Distributed → Redistribute → Widening → OuterWallInset → Limited
/// 逐层包装〕。各层只重写原版重写的方法；未重写的方法落到基类实现（例如最外层 Limited 未重写 getNonlinearThicknesses，结果恒空，原版即如此）。</summary>
internal abstract class BeadingStrategy
{
    protected BeadingStrategy(long optimalWidth, double splitMiddleThreshold, double addMiddleThreshold, long defaultTransitionLength, float transitioningAngle)
    {
        OptimalWidth = optimalWidth;
        SplitMiddleThreshold = splitMiddleThreshold;
        AddMiddleThreshold = addMiddleThreshold;
        DefaultTransitionLength = defaultTransitionLength;
        TransitioningAngle = transitioningAngle;
    }

    /// <summary>原版拷贝构造：包装层复制被包装层的公共字段。</summary>
    protected BeadingStrategy(BeadingStrategy other)
        : this(other.OptimalWidth, other.SplitMiddleThreshold, other.AddMiddleThreshold, other.DefaultTransitionLength, (float)other.TransitioningAngle)
    {
    }

    protected long OptimalWidth { get; }

    public double SplitMiddleThreshold { get; }

    protected double AddMiddleThreshold { get; }

    protected long DefaultTransitionLength { get; }

    /// <summary>原版以 float 入参、double 存放。</summary>
    public double TransitioningAngle { get; }

    public abstract Beading Compute(long thickness, long beadCount);

    public abstract long GetOptimalBeadCount(long thickness);

    public virtual long GetOptimalThickness(long beadCount) => OptimalWidth * beadCount;

    public virtual long GetTransitionThickness(long lowerBeadCount)
    {
        long lower = GetOptimalThickness(lowerBeadCount);
        long higher = GetOptimalThickness(lowerBeadCount + 1);
        double threshold = lowerBeadCount % 2 == 1 ? SplitMiddleThreshold : AddMiddleThreshold;
        return (long)(lower + (threshold * (higher - lower)));
    }

    public virtual long GetTransitioningLength(long lowerBeadCount) => lowerBeadCount == 0 ? 10_000 : DefaultTransitionLength;

    public virtual float GetTransitionAnchorPos(long lowerBeadCount)
    {
        long lowerOptimum = GetOptimalThickness(lowerBeadCount);
        long transitionPoint = GetTransitionThickness(lowerBeadCount);
        long upperOptimum = GetOptimalThickness(lowerBeadCount + 1);
        return (float)(1.0 - ((float)(transitionPoint - lowerOptimum) / (float)(upperOptimum - lowerOptimum)));
    }

    public virtual List<long> GetNonlinearThicknesses(long lowerBeadCount) => [];

    /// <summary>原版 BeadingStrategyFactory::makeStrategy（WallToolPaths 传 12 个参数，minimum_variable_line_ratio 取缺省 0.5）。</summary>
    public static BeadingStrategy Make(long beadWidthOuter, long beadWidthInner, long transitionLength, float transitioningAngle, bool printThinWalls, long minBeadWidth,
        long minFeatureSize, double splitMiddleThreshold, double addMiddleThreshold, long maxBeadCount, long outerWallOffset, int distributionCount)
    {
        long optimal = maxBeadCount <= 2 ? beadWidthOuter : beadWidthInner;
        BeadingStrategy s = new DistributedBeading(optimal, transitionLength, transitioningAngle, splitMiddleThreshold, addMiddleThreshold, distributionCount);
        s = new RedistributeBeading(beadWidthOuter, 0.5, s);
        if (printThinWalls)
        {
            s = new WideningBeading(s, minFeatureSize, minBeadWidth);
        }

        if (outerWallOffset != 0)
        {
            s = new OuterWallInsetBeading(outerWallOffset, s);
        }

        return new LimitedBeading(maxBeadCount, s);
    }
}

/// <summary>原版 DistributedBeadingStrategy：多出 / 少出的宽度按离中心的权重（单精度）摊到各条线。</summary>
internal sealed class DistributedBeading : BeadingStrategy
{
    private readonly float oneOverRadiusSquared;

    public DistributedBeading(long optimalWidth, long transitionLength, double transitioningAngle, double split, double add, int distributionRadius)
        : base(optimalWidth, split, add, transitionLength, (float)transitioningAngle)
    {
        oneOverRadiusSquared = distributionRadius >= 2 ? 1.0f / (distributionRadius - 1) * 1.0f / (distributionRadius - 1) : 1.0f;
    }

    public override Beading Compute(long thickness, long beadCount)
    {
        var ret = new Beading { TotalThickness = thickness };
        if (beadCount > 2)
        {
            long toBeDivided = thickness - (beadCount * OptimalWidth);
            float middle = (beadCount - 1) / 2f;
            var weights = new float[beadCount];
            float total = 0f;
            for (long i = 0; i < beadCount; i++)
            {
                float dev = i - middle;
                weights[i] = Math.Max(0.0f, 1.0f - (oneOverRadiusSquared * dev * dev));
            }

            foreach (float w in weights)
            {
                total += w;
            }

            long accumulated = 0;
            for (long i = 0; i < beadCount; i++)
            {
                float fraction = weights[i] / total;
                long split = (long)(toBeDivided * fraction);
                long width = i == beadCount - 1 ? thickness - accumulated : OptimalWidth + split;
                ret.ToolpathLocations.Add(i == 0 ? width / 2 : ret.ToolpathLocations[^1] + ((ret.BeadWidths[^1] + width) / 2));
                ret.BeadWidths.Add(width);
                accumulated += width;
            }

            ret.LeftOver = 0;
        }
        else if (beadCount == 2)
        {
            long outer = thickness / 2;
            ret.BeadWidths.Add(outer);
            ret.BeadWidths.Add(outer);
            ret.ToolpathLocations.Add(outer / 2);
            ret.ToolpathLocations.Add(thickness - (outer / 2));
            ret.LeftOver = 0;
        }
        else if (beadCount == 1)
        {
            ret.BeadWidths.Add(thickness);
            ret.ToolpathLocations.Add(thickness / 2);
            ret.LeftOver = 0;
        }
        else
        {
            ret.LeftOver = thickness;
        }

        return ret;
    }

    public override long GetOptimalBeadCount(long thickness)
    {
        long naive = thickness / OptimalWidth;
        long remainder = thickness - (naive * OptimalWidth);
        long minimum = (long)(OptimalWidth * (naive % 2 == 1 ? SplitMiddleThreshold : AddMiddleThreshold));
        return naive + (remainder >= minimum ? 1 : 0);
    }
}

/// <summary>原版 RedistributeBeadingStrategy：最外两条固定为外墙线宽，其余交给被包装的策略。</summary>
internal sealed class RedistributeBeading : BeadingStrategy
{
    private readonly BeadingStrategy parent;
    private readonly long outerWidth;
    private readonly double minimumLineRatio;

    public RedistributeBeading(long outerWidth, double minimumLineRatio, BeadingStrategy parent)
        : base(parent)
    {
        this.parent = parent;
        this.outerWidth = outerWidth;
        this.minimumLineRatio = minimumLineRatio;
    }

    public override long GetOptimalThickness(long beadCount)
    {
        long inner = Math.Max(0, beadCount - 2);
        return parent.GetOptimalThickness(inner) + (outerWidth * (beadCount - inner));
    }

    public override long GetTransitionThickness(long lowerBeadCount) => lowerBeadCount switch
    {
        0 => (long)(minimumLineRatio * outerWidth),
        1 => (long)((1.0 + parent.SplitMiddleThreshold) * outerWidth),
        _ => parent.GetTransitionThickness(lowerBeadCount - 2) + (2 * outerWidth),
    };

    public override long GetOptimalBeadCount(long thickness)
    {
        if (thickness < minimumLineRatio * outerWidth)
        {
            return 0;
        }

        if (thickness <= 2 * outerWidth)
        {
            return thickness > (1.0 + parent.SplitMiddleThreshold) * outerWidth ? 2 : 1;
        }

        return parent.GetOptimalBeadCount(thickness - (2 * outerWidth)) + 2;
    }

    public override long GetTransitioningLength(long lowerBeadCount) => parent.GetTransitioningLength(lowerBeadCount);

    public override float GetTransitionAnchorPos(long lowerBeadCount) => parent.GetTransitionAnchorPos(lowerBeadCount);

    public override Beading Compute(long thickness, long beadCount)
    {
        var ret = new Beading();
        if (beadCount == 0 || thickness < minimumLineRatio * outerWidth)
        {
            ret.LeftOver = thickness;
            ret.TotalThickness = thickness;
            return ret;
        }

        long innerCount = beadCount - 2;
        long innerThickness = thickness - (2 * outerWidth);
        if (innerCount > 0 && innerThickness > 0)
        {
            ret = parent.Compute(innerThickness, innerCount);
            for (int i = 0; i < ret.ToolpathLocations.Count; i++)
            {
                ret.ToolpathLocations[i] += outerWidth;
            }
        }

        long actualOuter = beadCount > 2 ? Math.Min(thickness / 2, outerWidth) : thickness / beadCount;
        ret.BeadWidths.Insert(0, actualOuter);
        ret.ToolpathLocations.Insert(0, actualOuter / 2);
        if (beadCount > 1)
        {
            ret.BeadWidths.Add(actualOuter);
            ret.ToolpathLocations.Add(thickness - (actualOuter / 2));
        }

        ret.TotalThickness = thickness;
        long sum = 0;
        foreach (long w in ret.BeadWidths)
        {
            sum += w;
        }

        ret.LeftOver = thickness - sum;
        return ret;
    }
}

/// <summary>原版 WideningBeadingStrategy：比一条线还窄（不小于 min_feature_size）的特征出一条加宽到 min_bead_width 的线。</summary>
internal sealed class WideningBeading : BeadingStrategy
{
    private readonly BeadingStrategy parent;
    private readonly long minInput;
    private readonly long minOutput;

    public WideningBeading(BeadingStrategy parent, long minInput, long minOutput)
        : base(parent)
    {
        this.parent = parent;
        this.minInput = minInput;
        this.minOutput = minOutput;
    }

    public override Beading Compute(long thickness, long beadCount)
    {
        if (beadCount <= 1 && thickness < GetTransitionThickness(1))
        {
            var ret = new Beading { TotalThickness = thickness };
            if (thickness >= minInput)
            {
                ret.BeadWidths.Add(Math.Max(thickness, minOutput));
                ret.ToolpathLocations.Add(thickness / 2);
                ret.LeftOver = 0;
            }
            else
            {
                ret.LeftOver = thickness;
            }

            return ret;
        }

        return parent.Compute(thickness, beadCount);
    }

    public override long GetOptimalThickness(long beadCount) => parent.GetOptimalThickness(beadCount);

    public override long GetTransitionThickness(long lowerBeadCount) => lowerBeadCount == 0 ? minInput : parent.GetTransitionThickness(lowerBeadCount);

    public override long GetOptimalBeadCount(long thickness)
    {
        if (thickness < minInput)
        {
            return 0;
        }

        long ret = parent.GetOptimalBeadCount(thickness);
        return ret < 1 ? 1 : ret;
    }

    public override long GetTransitioningLength(long lowerBeadCount) => parent.GetTransitioningLength(lowerBeadCount);

    public override float GetTransitionAnchorPos(long lowerBeadCount) => parent.GetTransitionAnchorPos(lowerBeadCount);

    public override List<long> GetNonlinearThicknesses(long lowerBeadCount) => [minOutput, .. parent.GetNonlinearThicknesses(lowerBeadCount)];
}

/// <summary>原版 OuterWallInsetBeadingStrategy：两条以上时外墙中心线再内移 wall_0_inset（不过中线）。</summary>
internal sealed class OuterWallInsetBeading : BeadingStrategy
{
    private readonly BeadingStrategy parent;
    private readonly long offset;

    public OuterWallInsetBeading(long offset, BeadingStrategy parent)
        : base(parent)
    {
        this.parent = parent;
        this.offset = offset;
    }

    public override long GetOptimalThickness(long beadCount) => parent.GetOptimalThickness(beadCount);

    public override long GetTransitionThickness(long lowerBeadCount) => parent.GetTransitionThickness(lowerBeadCount);

    public override long GetOptimalBeadCount(long thickness) => parent.GetOptimalBeadCount(thickness);

    public override long GetTransitioningLength(long lowerBeadCount) => parent.GetTransitioningLength(lowerBeadCount);

    public override Beading Compute(long thickness, long beadCount)
    {
        Beading ret = parent.Compute(thickness, beadCount);
        int positive = 0;
        foreach (long w in ret.BeadWidths)
        {
            positive += w > 0 ? 1 : 0;
        }

        if (positive < 2)
        {
            return ret;
        }

        ret.ToolpathLocations[0] = Math.Min(ret.ToolpathLocations[0] + offset, thickness / 2);
        return ret;
    }
}

/// <summary>原版 LimitedBeadingStrategy：最多 max_bead_count 条（= 2 × 墙圈数），超出部分留空并在最内圈两侧插入 0 宽的内轮廓标记。</summary>
internal sealed class LimitedBeading : BeadingStrategy
{
    private readonly BeadingStrategy parent;
    private readonly long maxBeadCount;

    public LimitedBeading(long maxBeadCount, BeadingStrategy parent)
        : base(parent)
    {
        this.parent = parent;
        this.maxBeadCount = maxBeadCount;
    }

    public override long GetTransitioningLength(long lowerBeadCount) => parent.GetTransitioningLength(lowerBeadCount);

    public override float GetTransitionAnchorPos(long lowerBeadCount) => parent.GetTransitionAnchorPos(lowerBeadCount);

    public override Beading Compute(long thickness, long beadCount)
    {
        if (beadCount <= maxBeadCount)
        {
            Beading r = parent.Compute(thickness, beadCount);
            int n = r.ToolpathLocations.Count;
            if (n % 2 == 0 && n == maxBeadCount)
            {
                int h = (int)(maxBeadCount / 2);
                long loc = r.ToolpathLocations[h - 1];
                long w = r.BeadWidths[h - 1];
                r.ToolpathLocations.Insert(h, loc + (w / 2));
                r.BeadWidths.Insert(h, 0);
            }

            return r;
        }

        long optimal = parent.GetOptimalThickness(maxBeadCount);
        Beading ret = parent.Compute(optimal, maxBeadCount);
        int count = ret.ToolpathLocations.Count;
        ret.LeftOver += thickness - ret.TotalThickness;
        ret.TotalThickness = thickness;
        if (count % 2 == 1)
        {
            ret.ToolpathLocations[count / 2] = thickness / 2;
            ret.BeadWidths[count / 2] = thickness - optimal;
        }

        for (int i = 0; i < (count + 1) / 2; i++)
        {
            ret.ToolpathLocations[count - 1 - i] = thickness - ret.ToolpathLocations[i];
        }

        int half = (int)(maxBeadCount / 2);
        long innerLoc = ret.ToolpathLocations[half - 1];
        long innerW = ret.BeadWidths[half - 1];
        ret.ToolpathLocations.Insert(half, innerLoc + (innerW / 2));
        ret.BeadWidths.Insert(half, 0);
        int opposite = count - (half - 1);
        innerLoc = ret.ToolpathLocations[opposite];
        innerW = ret.BeadWidths[opposite];
        ret.ToolpathLocations.Insert(opposite, innerLoc - (innerW / 2));
        ret.BeadWidths.Insert(opposite, 0);
        return ret;
    }

    public override long GetOptimalThickness(long beadCount) => beadCount <= maxBeadCount ? parent.GetOptimalThickness(beadCount) : 1_000_000_000;

    public override long GetTransitionThickness(long lowerBeadCount)
    {
        if (lowerBeadCount < maxBeadCount)
        {
            return parent.GetTransitionThickness(lowerBeadCount);
        }

        return lowerBeadCount == maxBeadCount ? parent.GetOptimalThickness(lowerBeadCount + 1) - 10_000 : 900_000_000;
    }

    public override long GetOptimalBeadCount(long thickness)
    {
        long parentCount = parent.GetOptimalBeadCount(thickness);
        if (parentCount <= maxBeadCount)
        {
            return parentCount;
        }

        if (parentCount == maxBeadCount + 1)
        {
            return thickness < parent.GetOptimalThickness(maxBeadCount + 1) - 10_000 ? maxBeadCount : maxBeadCount + 1;
        }

        return maxBeadCount + 1;
    }
}
