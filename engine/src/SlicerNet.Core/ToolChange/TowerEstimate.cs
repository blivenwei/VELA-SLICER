using System;
using System.Collections.Generic;

namespace SlicerNet.Core.ToolChange;

/// <summary>塔墙类型（原版 <c>WipeTowerWallType</c> 的取值次序：矩形 0、锥形 1、肋 2）。</summary>
internal enum TowerWallKind
{
    Rectangle = 0,
    Cone = 1,
    Rib = 2,
}

internal readonly record struct TowerFootprintEstimate(double Width, double Depth, double Height, double BrimWidth)
{
    /// <summary>官方 2.4.1 估算的夹取宽：<c>prime_tower_width</c>（官方夹取按配置塔宽，不按估算宽）；Lix 一支为 NaN。</summary>
    public double ClampWidth { get; init; } = double.NaN;
}

/// <summary>估算的输入（口径照原版 <c>estimate_wipe_tower_footprint</c>）。逐耗材 / 逐头数组照原版 <c>get_at</c>：下标越界取第 0 个元素，数组为空取缺省。</summary>
internal sealed record TowerEstimateInputs
{
    /// <summary>本盘耗材（0 起），次序照原版：用到的耗材升序，塔耗材不在其中时补在末尾。</summary>
    public required IReadOnlyList<int> FilamentIds { get; init; }

    /// <summary>本盘对象中最薄的层高（mm，首层另在估算内取小）。</summary>
    public required double LayerHeight { get; init; }

    /// <summary>本盘最高实例的高（mm）。</summary>
    public required double MaxObjectHeight { get; init; }

    public required double PrimeTowerWidth { get; init; }

    public required double PrimeVolume { get; init; }

    /// <summary><c>wipe_tower_extra_spacing</c> 的百分数值（100 表示 100%）。</summary>
    public required double ExtraSpacingPercent { get; init; }

    /// <summary><c>wipe_tower_extra_flow</c> 的百分数值。</summary>
    public required double ExtraFlowPercent { get; init; }

    public required double RibWidth { get; init; }

    public required double ExtraRibLength { get; init; }

    public required IReadOnlyList<double> NozzleDiameters { get; init; }

    public required TowerWallKind WallKind { get; init; }

    public required double ConeAngle { get; init; }

    public required bool SmoothTimelapse { get; init; }

    public required bool WrappingDetection { get; init; }

    public required double FirstLayerHeight { get; init; }

    public required bool SkipPoints { get; init; }

    public required bool WallGap { get; init; }

    public required double RammingLineWidthRatio { get; init; }

    /// <summary><c>prime_tower_brim_width</c>（mm；负值为自动）。</summary>
    public required double PrimeTowerBrimWidth { get; init; }

    /// <summary><c>filament_map</c>（逐耗材，1 起的头号）。</summary>
    public required IReadOnlyList<int> FilamentMap { get; init; }

    /// <summary><c>filament_self_index</c>（逐槽位；为空时槽位即耗材号）。</summary>
    public required IReadOnlyList<int> FilamentSelfIndex { get; init; }

    public required IReadOnlyList<bool> MultitoolRamming { get; init; }

    public required IReadOnlyList<double> MultitoolRammingVolume { get; init; }

    public required IReadOnlyList<double> MultitoolRammingFlow { get; init; }

    public required IReadOnlyList<double> MinimalPurgeOnWipeTower { get; init; }

    /// <summary>配置 <c>layer_height</c>（mm）：官方 2.4.1 估算只读它；未给为 NaN（取 <see cref="LayerHeight"/>）。</summary>
    public double ConfigLayerHeight { get; init; } = double.NaN;

    /// <summary>type1 塔（D-WT1-001 块 D）：以下各项只在为真时读。</summary>
    public bool Type1 { get; init; }

    public TowerWallKind OutlineWall => Type1 && WallKind == TowerWallKind.Cone ? TowerWallKind.Rectangle : WallKind;

    /// <summary><c>prime_tower_infill_gap</c> 的百分数值（type1 的冲刷线距）。</summary>
    public double PrimeTowerInfillGapPercent { get; init; } = 150;

    /// <summary><c>prime_volume_mode</c> = Saving（每耗材擦料量恒 15）。</summary>
    public bool PrimeVolumeSaving { get; init; }

    /// <summary><c>filament_prime_volume</c>（逐耗材；缺键时原版取定义缺省 {45}，调用方照此补）。</summary>
    public IReadOnlyList<double> FilamentPrimeVolume { get; init; } = [45];

    /// <summary><c>filament_adhesiveness_category</c>（逐耗材；缺键取定义缺省 {0}）。</summary>
    public IReadOnlyList<int> AdhesivenessCategory { get; init; } = [];

    /// <summary><c>filament_diameter</c>（逐耗材；缺键取定义缺省 {1.75}）。</summary>
    public IReadOnlyList<double> FilamentDiameter { get; init; } = [];

    /// <summary><c>filament_change_length</c>（逐耗材；缺键取定义缺省 {10}；只在双喷嘴时读）。</summary>
    public IReadOnlyList<double> FilamentChangeLength { get; init; } = [10];

    /// <summary>塔宽线（试验开关 <c>u1tco_tower_wide_fast_purge</c>）：type2 的塔线宽按 Bambu H3C 规则表，卸料线宽仍按 1.25 × 喷嘴 × ρ；type1 不读。</summary>
    public bool WideTowerLine { get; init; }

    public TowerGenerator Generator { get; init; } = TowerGeneratorSwitch.FromEnvironment;
}

internal sealed class Type1PurgeEstimate
{
    public float PrimeVolume { get; set; }

    public int Category { get; set; }

    public float FilamentChangeLength { get; set; }

    public float FilamentDiameter { get; set; } = 1.75f;
}

/// <summary>切片前塔占地估算与塔位夹取。只用于夹取塔位，真实塔几何仍由 <see cref="TowerSizer"/> 给出。实现照原版的数值类型与运算次序（float / double 混算；配置块坐标须与参照引擎逐位一致），只实现 U1 能走到的
/// Type2、非 SEMM、非双喷嘴一支与 type1 一支。</summary>
internal static class TowerEstimate
{
    private const double Margin = 1.0;

    private const double AutoMargin = 15.0;

    /// <summary>原版 <c>EPSILON</c>。</summary>
    private const double Epsilon = 1e-4;

    /// <summary>原版缩放系数 <c>SCALING_FACTOR</c>（1 单位 = 1 nm）。</summary>
    private const double ScalingFactor = 0.000001;

    public static TowerFootprintEstimate Footprint(TowerEstimateInputs s)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (s.Generator == TowerGenerator.Official241 && !s.Type1)
        {
            return Footprint241(s);
        }

        return FootprintLix(s);
    }

    /// <summary>Lix 的估算（不看内部开关）：切片前的塔位夹回一律用它。</summary>
    internal static TowerFootprintEstimate FootprintLix(TowerEstimateInputs s)
    {
        ArgumentNullException.ThrowIfNull(s);

        double maxHeight = s.MaxObjectHeight;
        int count = s.FilamentIds.Count;
        double layerHeight = s.LayerHeight;
        if (count == 0 || layerHeight < Epsilon)
        {
            return new TowerFootprintEstimate(0, 0, maxHeight, 0);
        }

        // 各层都要放得下，首层更薄时按首层。
        double first = s.FirstLayerHeight;
        if (first > Epsilon)
        {
            layerHeight = Math.Min(layerHeight, first);
        }

        double width = s.PrimeTowerWidth;
        bool type1 = s.Type1;
        double extraSpacing = (type1 ? s.PrimeTowerInfillGapPercent : s.ExtraSpacingPercent) / 100.0; // type1 按 prime_tower_infill_gap 排线距
        double nozzle = s.NozzleDiameters.Count > 0 ? s.NozzleDiameters[0] : 0.4;
        bool rib = s.WallKind == TowerWallKind.Rib;
        bool needTower = s.SmoothTimelapse || s.WrappingDetection;
        if (count < 2 && !needTower)
        {
            return new TowerFootprintEstimate(0, 0, maxHeight, 0);
        }

        int purgeCount = count > 1 ? count - 1 : 0;
        double volume = s.PrimeVolume * purgeCount;
        List<Type1PurgeEstimate> purges = type1 && count > 1 ? Type1Purges(s) : [];
        double minDepth = LimitDepthByHeight((float)maxHeight);
        float perimeterWidth = (float)nozzle * 1.25f;
        int plannedChanges = count > 1 ? count - 1 : 0;
        bool planned = !type1 && plannedChanges > 0;
        double maxNozzle = nozzle;
        if (s.NozzleDiameters.Count > 0)
        {
            maxNozzle = s.NozzleDiameters[0];
            for (int i = 1; i < s.NozzleDiameters.Count; i++)
            {
                maxNozzle = Math.Max(maxNozzle, s.NozzleDiameters[i]);
            }
        }

        float widestLine = (float)TowerLineWidth(maxNozzle, s.WideTowerLine && !type1);
        double idleDepth = type1 && s.WrappingDetection && !s.SmoothTimelapse ? WrappingDetectionDepth : minDepth;
        double depth;
        double side;
        if (rib)
        {
            if (purges.Count > 0)
            {
                side = Type1RibTowerBboxSide(purges, (float)width, (float)layerHeight, (float)nozzle, (float)extraSpacing, (float)s.RibWidth, (float)s.ExtraRibLength, (float)maxHeight);
            }
            else if (planned)
            {
                // 肋墙先按 √(深 × 宽) 向上取到最宽线宽的整数倍定方，再按方重算深度。
                double square = Math.Ceiling(Math.Sqrt(Type2Depth(s, width, layerHeight, widestLine, extraSpacing) * width) / widestLine) * widestLine;
                side = RibFootprintSide((float)square, (float)Type2Depth(s, square, layerHeight, widestLine, extraSpacing), (float)s.RibWidth, (float)s.ExtraRibLength, (float)maxHeight);
            }
            else
            {
                bool hasPurge = !type1 && volume > Epsilon;
                double square = hasPurge ? Math.Sqrt(volume / layerHeight * extraSpacing) : idleDepth;
                side = RibFootprintSide((float)square, (float)square, (float)s.RibWidth, (float)s.ExtraRibLength, (float)maxHeight);
            }

            width = side;
            depth = side;
        }
        else
        {
            if (type1)
            {
                // plan_tower_new 把过短的冲刷块拉到稳定最小深度，前面留一条周长线宽。
                depth = purges.Count == 0 ? idleDepth : Math.Max(minDepth + perimeterWidth, Type1BlocksDepth(purges, (float)width, (float)layerHeight, (float)nozzle, (float)extraSpacing));
            }
            else if (planned)
            {
                depth = Math.Max(minDepth, Type2Depth(s, width, layerHeight, widestLine, extraSpacing));
            }
            else
            {
                depth = volume / (layerHeight * width);
                depth *= extraSpacing;
                depth = Math.Max(minDepth, depth);
            }
        }

        double brim = s.PrimeTowerBrimWidth;
        if (brim < 0)
        {
            brim = AutoBrimByHeight((float)maxHeight);
        }

        brim = BrimRealWidth((float)brim, (float)nozzle, (float)(first > Epsilon ? first : layerHeight), !type1,
            s.WideTowerLine && !type1 ? (float)TowerLineWidth(nozzle, wide: true) : 0f);
        return new TowerFootprintEstimate(width, depth, maxHeight, brim);
    }

    /// <summary>塔位夹取〔Lix PartPlate.cpp <c>estimate_wipe_tower_polygon</c>〕：有效区间内不动，超出 5 mm 以上夹到舒适区间，否则夹到有效区间。盘宽深取整数 mm（原版）。</summary>
    public static (float X, float Y) Clamp(float x, float y, TowerFootprintEstimate f, int plateWidth, int plateDepth, TowerWallKind wall, double coneAngle)
    {
        (float cx, float cy, _) = Place(x, y, f, plateWidth, plateDepth, wall, coneAngle);
        return (cx, cy);
    }

    /// <summary>同 <see cref="Clamp"/>，盘宽深为 float（原版桥接层 <c>clamp_wipe_tower</c>；运算与 <see cref="Clamp"/> 逐位相同），另返回边距用的 brim（brim 实际宽 +
    /// 锥底超出量）。</summary>
    internal static (float X, float Y, float Brim) Place(float x, float y, TowerFootprintEstimate f, float plateWidth, float plateDepth, TowerWallKind wall, double coneAngle)
    {
        if (!double.IsNaN(f.ClampWidth))
        {
            return Place241(x, y, f, plateWidth, plateDepth);
        }

        float w = (float)f.Width;
        float depth = (float)f.Depth;
        float brim = (float)f.BrimWidth;

        // 锥墙首层外形超出塔体的最大单边量并入边距（同 brim）。
        double bulge = ConeBulge(w, depth, f.Height, wall, coneAngle);
        brim += (float)bulge;
        float margin = (float)(Margin + brim);
        float xHi = Math.Max(margin, plateWidth - w - margin);
        float yHi = Math.Max(margin, plateDepth - depth - margin);
        float marginC = (float)(AutoMargin + brim);
        float xLoC = marginC, xHiC = plateWidth - w - marginC;
        if (xLoC > xHiC)
        {
            xLoC = margin;
            xHiC = xHi;
        }

        float yLoC = marginC, yHiC = plateDepth - depth - marginC;
        if (yLoC > yHiC)
        {
            yLoC = margin;
            yHiC = yHi;
        }

        const float tol = 5f;
        x = x < margin - tol || x > xHi + tol ? Math.Clamp(x, xLoC, xHiC) : Math.Clamp(x, margin, xHi);
        y = y < margin - tol || y > yHi + tol ? Math.Clamp(y, yLoC, yHiC) : Math.Clamp(y, margin, yHi);
        return (x, y, brim);
    }

    /// <summary>官方 2.4.1 的塔尺寸估算〔2.4.1 PartPlate.cpp <c>estimate_wipe_tower_size</c>，照译〕：层高取配置 <c>layer_height</c>；体积 =
    /// <c>prime_volume</c> × n + max(<c>filament_multitool_ramming_volume</c>，缺省 0.5) × (n − 1)；肋形墙与其余墙分别求宽深；brim 取配置值。</summary>
    private static TowerFootprintEstimate Footprint241(TowerEstimateInputs s)
    {
        double layerHeight = double.IsNaN(s.ConfigLayerHeight) ? s.LayerHeight : s.ConfigLayerHeight;
        double maxHeight = s.MaxObjectHeight;
        int n = s.FilamentIds.Count;
        double wipeVolume = s.PrimeVolume;
        double width = 0, depth = 0;
        if (n == 0)
        {
            return new TowerFootprintEstimate(wipeVolume, 0, maxHeight, s.PrimeTowerBrimWidth) { ClampWidth = s.PrimeTowerWidth };
        }

        double extraSpacing = s.ExtraSpacingPercent / 100.0;
        double changeVolume = 0.5;
        if (s.MultitoolRammingVolume.Count > 0)
        {
            changeVolume = s.MultitoolRammingVolume[0];
            foreach (double v in s.MultitoolRammingVolume)
            {
                changeVolume = Math.Max(changeVolume, v);
            }
        }

        double volume = (wipeVolume * n) + (changeVolume * (n - 1));
        if (s.WallKind == TowerWallKind.Rib)
        {
            width = wipeVolume;   // 原版尺寸初值 (wipe_volume, 0)：单耗材且无平滑延时时不改
            double d = Math.Sqrt(volume / layerHeight * extraSpacing);
            if (s.SmoothTimelapse || n > 1)
            {
                double rib = Math.Min(s.RibWidth, d / 2);
                // 按塔高保底的肋长（D-TCO-041 A，上游 OrcaSlicer 2.5.2 WipeTower2.cpp 2510–2514）：估算深不足按塔高的最小塔深时，肋按最小塔深外伸；
                // 同官方估算的粗算口径（肋宽 + 深 + 额外肋长），深取最小塔深。
                double ribDepth = d + Epsilon < LimitDepthByHeight((float)maxHeight) ? LimitDepthByHeight((float)maxHeight) : d;
                d = rib + Math.Max(ribDepth + s.ExtraRibLength, ribDepth);
                width = d;
                depth = d;
            }
        }
        else
        {
            depth = volume / (layerHeight * wipeVolume) * extraSpacing;
            width = s.PrimeTowerWidth;
        }

        return new TowerFootprintEstimate(width, depth, maxHeight, s.PrimeTowerBrimWidth) { ClampWidth = s.PrimeTowerWidth };
    }

    /// <summary>官方 2.4.1 的塔位夹取〔2.4.1 PartPlate.cpp <c>estimate_wipe_tower_polygon</c>〕：边距 m = 1 + brim，按
    /// std::clamp（低于下限取下限，否则高于上限取上限）。官方只在排版时夹，切片前不夹（开关打开时本库同样不做切片前夹回，见 <see cref="TowerClampPlanner"/>）。</summary>
    private static (float X, float Y, float Brim) Place241(float x, float y, TowerFootprintEstimate f, float plateWidth, float plateDepth)
    {
        float w = (float)f.ClampWidth;
        float depth = (float)f.Depth;
        float brim = (float)f.BrimWidth;
        float margin = (float)(Margin + brim);
        static float StdClamp(float v, float lo, float hi) => v < lo ? lo : hi < v ? hi : v;
        x = StdClamp(x, margin, plateWidth - w - margin - brim);
        y = StdClamp(y, margin, plateDepth - depth - margin - brim);
        return (x, y, brim);
    }

    /// <summary>逐次换料的预留深度之和加最宽线宽〔Lix WipeTowerEstimate.cpp <c>type2_depth</c>〕：冲刷量取 max(<c>prime_volume</c>, 新耗材最小冲刷量)，不读冲刷矩阵；换料按耗材号次序相邻配对。</summary>
    private static double Type2Depth(TowerEstimateInputs s, double towerWidth, double layerHeight, float widestLine, double extraSpacing)
    {
        bool gapWall = s.SkipPoints && s.WallGap && s.WallKind != TowerWallKind.Cone;
        double extraFlow = s.ExtraFlowPercent / 100.0;
        double depth = 0.0;
        IReadOnlyList<int> ids = s.FilamentIds;
        for (int k = 1; k < ids.Count; k++)
        {
            int oldId = ids[k - 1];
            int newId = ids[k];
            int column = VariantColumn(s.FilamentSelfIndex, oldId);
            double rammingVolume = At(s.MultitoolRammingVolume, column, 0.0);
            double rammingFlow = At(s.MultitoolRammingFlow, column, 0.0);
            bool ramming = s.MultitoolRamming.Count > 0 && At(s.MultitoolRamming, column) && rammingVolume > 0.0 && rammingFlow > 0.0;
            int newColumn = VariantColumn(s.FilamentSelfIndex, newId);
            var g = new ChangeGeometry
            {
                TowerWidth = (float)towerWidth,
                WidestLineWidth = widestLine,
                LayerHeight = (float)layerHeight,
                OldLineWidth = LineWidthOf(s, oldId),
                RammingLineWidthMultiplicator = (float)s.RammingLineWidthRatio,
                OldRammingWidth = s.WideTowerLine && !s.Type1   // 塔宽线：卸料线宽照原版
                    ? MathF.Max((float)(NozzleOf(s, oldId) * 1.25) * (float)s.RammingLineWidthRatio, LineWidthOf(s, oldId))
                    : 0f,
                Ramming = ramming,
                RammingVolume = ramming ? (float)rammingVolume : 0f,
                BoundaryWipeStart = ramming && gapWall,
                NewLineWidth = LineWidthOf(s, newId),
                WipeVolume = (float)Math.Max(s.PrimeVolume, At(s.MinimalPurgeOnWipeTower, newColumn, 0.0)),
                ExtraFlow = (float)extraFlow,
                ExtraSpacingWipe = (float)(extraSpacing * extraFlow),
                ExtraSpacingRamming = (float)extraSpacing,
            };
            depth += ChangeDepth(g);
        }

        return depth + widestLine;
    }

    private struct ChangeGeometry
    {
        public float TowerWidth;
        public float WidestLineWidth;
        public float LayerHeight;
        public float OldLineWidth;
        public float RammingLineWidthMultiplicator;
        public float OldRammingWidth;   // > 0 时为卸料线宽（塔宽线），否则 OldLineWidth × 倍数
        public bool Ramming;
        public float RammingVolume;
        public bool BoundaryWipeStart;
        public float NewLineWidth;
        public float WipeVolume;
        public float ExtraFlow;
        public float ExtraSpacingWipe;
        public float ExtraSpacingRamming;
    }

    /// <summary>一次换料预留的深度（卸料带 + 整行冲刷）〔Lix WipeTower2.cpp <c>toolchange_depth</c>，全程 float〕。</summary>
    private static float ChangeDepth(in ChangeGeometry g)
    {
        float rammingLw = g.OldRammingWidth > 0f ? g.OldRammingWidth : g.OldLineWidth * g.RammingLineWidthMultiplicator;
        float width = g.TowerWidth - g.WidestLineWidth - (2f * rammingLw);
        float lengthToExtrude = VolumeToLength(g.RammingVolume, rammingLw, g.LayerHeight);
        float numLines = g.Ramming ? Math.Max(1.0f, MathF.Ceiling(lengthToExtrude / width)) : 0f;
        float rammingDepth = numLines * rammingLw * 1f * g.ExtraSpacingRamming;
        float firstWipeLine = g.Ramming && !g.BoundaryWipeStart
            ? -((width * ((lengthToExtrude / width) - (int)(lengthToExtrude / width))) - width)
            : 0f;
        float firstWipeVolume = LengthToVolume(firstWipeLine, g.NewLineWidth * g.ExtraFlow, g.LayerHeight);
        float wipingDepth = WipeDepth(g.WipeVolume - firstWipeVolume, g.LayerHeight, g.NewLineWidth, g.NewLineWidth, g.ExtraFlow, g.ExtraSpacingWipe, width);
        return rammingDepth + wipingDepth;
    }

    private static float WipeDepth(float volume, float layerHeight, float purgeLineWidth, float rowSpacingWidth, float extraFlow, float extraSpacing, float width)
    {
        float length = VolumeToLength(volume, purgeLineWidth, layerHeight) / extraFlow;
        length = Math.Max(length, 0f);
        return ((int)(length / width) + 1) * rowSpacingWidth * extraSpacing;
    }

    private static readonly float PiOver4Complement = 1f - ((float)Math.PI / 4f);

    private static float VolumeToLength(float volume, float lineWidth, float layerHeight) =>
        Math.Max(0f, volume / (layerHeight * (lineWidth - (layerHeight * PiOver4Complement))));

    private static float LengthToVolume(float length, float lineWidth, float layerHeight) =>
        Math.Max(0f, length * layerHeight * (lineWidth - (layerHeight * PiOver4Complement)));

    private static float LineWidthOf(TowerEstimateInputs s, int id) => (float)TowerLineWidth(NozzleOf(s, id), s.WideTowerLine && !s.Type1);

    private static double NozzleOf(TowerEstimateInputs s, int id)
    {
        int extruder = At(s.FilamentMap, id, id + 1) - 1;
        return At(s.NozzleDiameters, Math.Max(extruder, 0), s.NozzleDiameters.Count > 0 ? s.NozzleDiameters[0] : 0.4);
    }

    internal static double TowerLineWidth(double nozzle, bool wide)
    {
        if (wide)
        {
            foreach ((long d, long lw) in TowerSizer.WideLineTable)
            {
                if (Math.Abs(nozzle - (d / 1e6)) < 1e-3)
                {
                    return lw / 1e6;
                }
            }
        }

        return nozzle * 1.25;
    }

    private static int VariantColumn(IReadOnlyList<int> selfIndex, int id)
    {
        if (selfIndex.Count == 0)
        {
            return id;
        }

        for (int c = 0; c < selfIndex.Count; c++)
        {
            if (selfIndex[c] == id + 1)
            {
                return c;
            }
        }

        return id;
    }

    /// <summary>按最高高度的最小塔深〔Lix WipeTower.cpp <c>get_limit_depth_by_height</c>：表 (5, 5)、(100, 20)、(250, 40)、(350, 60)，段内线性插值，float〕。</summary>
    internal static float LimitDepthByHeight(float maxHeight)
    {
        ReadOnlySpan<float> hs = [5f, 100f, 250f, 350f];
        ReadOnlySpan<float> ds = [5f, 20f, 40f, 60f];
        for (int i = 0; i < hs.Length; i++)
        {
            if (hs[i] >= maxHeight)
            {
                return ds[i];
            }

            if (i + 1 == hs.Length)
            {
                return ds[i];
            }

            if (hs[i + 1] > maxHeight)
            {
                float heightDiff = hs[i + 1] - hs[i];
                float depthDiff = ds[i + 1] - ds[i];
                return ds[i] + ((maxHeight - hs[i]) / heightDiff * depthDiff);
            }
        }

        return 0f;
    }

    internal static float AutoBrimByHeight(float maxHeight) => maxHeight < 100 ? maxHeight / 100f * 8f : 8f;

    /// <summary>brim 实际打印宽度：整圈数 × 间距（Type2 不加半圈）〔Lix <c>estimate_brim_real_width</c>〕。</summary>
    internal static float BrimRealWidth(float brimWidth, float nozzleDiameter, float firstLayerHeight, bool type2 = true, float towerLineWidth = 0f)
    {
        if (brimWidth <= 0f)
        {
            return brimWidth;
        }

        // towerLineWidth > 0：塔宽线的线宽代替喷嘴 × 1.25。
        float spacing = (towerLineWidth > 0f ? towerLineWidth : nozzleDiameter * 1.25f) - (firstLayerHeight * (float)(1.0 - (Math.PI / 4.0)));
        if (spacing <= Epsilon)
        {
            return brimWidth;
        }

        int loops = (int)((brimWidth + (spacing / 2f)) / spacing);
        return (loops * spacing) + (type2 ? 0f : spacing / 2f);
    }

    internal const float WrappingDetectionDepth = 10f;

    internal static float NozzleChangePerimeterWidth(float nozzle) => nozzle switch
    {
        0.2f => 0.5f,
        0.4f => 1.0f,
        0.6f => 1.2f,
        0.8f => 1.4f,
        _ => 2f * nozzle * 1.25f,
    };

    /// <summary>type1 每耗材的冲刷估算项〔Lix WipeTowerEstimate.cpp〕：擦料量（省料档 15）、粘附类别、耗材直径；双喷嘴且用到多于一个喷嘴时，换喷嘴最长的耗材记 <c>filament_change_length</c>
    /// × (喷嘴数 − 1)。</summary>
    private static List<Type1PurgeEstimate> Type1Purges(TowerEstimateInputs s)
    {
        bool dual = s.NozzleDiameters.Count == 2;
        var purges = new List<Type1PurgeEstimate>();
        var nozzles = new SortedSet<int>();
        int longest = 0;
        for (int i = 0; i < s.FilamentIds.Count; i++)
        {
            int id = s.FilamentIds[i];
            purges.Add(new Type1PurgeEstimate
            {
                PrimeVolume = s.PrimeVolumeSaving ? 15f : (float)At(s.FilamentPrimeVolume, id, s.PrimeVolume),
                Category = At(s.AdhesivenessCategory, id, 0),
                FilamentDiameter = (float)At(s.FilamentDiameter, id, 1.75),
            });
            if (dual)
            {
                nozzles.Add(At(s.FilamentMap, id, 1));
                if (At(s.FilamentChangeLength, id, 0) > At(s.FilamentChangeLength, s.FilamentIds[longest], 0))
                {
                    longest = i;
                }
            }
        }

        if (nozzles.Count > 1)
        {
            purges[longest].FilamentChangeLength = (float)(At(s.FilamentChangeLength, s.FilamentIds[longest], 0) * (nozzles.Count - 1));
        }

        return purges;
    }

    /// <summary>type1 冲刷块总深〔Lix WipeTower.cpp <c>estimate_tower_blocks_depth</c>，float〕：每耗材整行冲刷、按粘附类别分块；类别含全部耗材时减去其最小一项。</summary>
    internal static float Type1BlocksDepth(IReadOnlyList<Type1PurgeEstimate> purges, float width, float layerHeight, float nozzle, float extraSpacing)
    {
        if (purges.Count == 0 || layerHeight < Epsilon || nozzle < Epsilon)
        {
            return 0f;
        }

        float pw = nozzle * 1.25f;
        float ncpw = NozzleChangePerimeterWidth(nozzle);
        float lineWidth = width - (2f * pw);
        if (lineWidth <= Epsilon)
        {
            return 0f;
        }

        float LineArea(float w) => layerHeight * (w - (layerHeight * (float)(1.0 - (Math.PI / 4.0))));
        float extraWidth = (extraSpacing - 1f) * pw;
        float gap = pw + extraWidth;
        float ncGap = ncpw + extraWidth;
        var blocks = new SortedDictionary<int, (float Depth, float MinPurge, int Filaments)>();
        foreach (Type1PurgeEstimate p in purges)
        {
            (float depth, float minPurge, int n) = blocks.TryGetValue(p.Category, out var b) ? b : (0f, 0f, 0);
            float purgeDepth = MathF.Ceiling(p.PrimeVolume / LineArea(pw) / lineWidth) * gap;
            minPurge = n == 0 ? purgeDepth : Math.Min(minPurge, purgeDepth);
            depth += purgeDepth;
            n++;
            if (p.FilamentChangeLength > Epsilon)
            {
                float area = (float)Math.PI * p.FilamentDiameter * p.FilamentDiameter / 4f;
                float ncLength = p.FilamentChangeLength * area / LineArea(ncpw);
                depth += MathF.Ceiling(ncLength / (width - ncpw - pw)) * ncGap;
            }

            blocks[p.Category] = (depth, minPurge, n);
        }

        float total = pw;
        foreach ((float depth, float minPurge, int n) in blocks.Values)
        {
            total += n == purges.Count ? depth - minPurge : depth;
        }

        return total;
    }

    internal static float Type1RibTowerBboxSide(
        IReadOnlyList<Type1PurgeEstimate> purges, float width, float layerHeight, float nozzle, float extraSpacing, float ribWidth, float extraRibLength, float maxHeight)
    {
        if (purges.Count == 0 || width < Epsilon || layerHeight < Epsilon || nozzle < Epsilon)
        {
            return 0f;
        }

        float pw = nozzle * 1.25f;
        float square = MathF.Ceiling(MathF.Sqrt(Type1BlocksDepth(purges, width, layerHeight, nozzle, extraSpacing) * width) / pw) * pw;
        float depth = Type1BlocksDepth(purges, square, layerHeight, nozzle, extraSpacing);
        return RibFootprintSide(square, depth, ribWidth, extraRibLength, maxHeight);
    }

    internal static float RibFootprintSide(float width, float depth, float ribWidth, float extraRibLength, float maxHeight)
    {
        if (width < Epsilon || depth < Epsilon)
        {
            return 0f;
        }

        float sqrt2 = (float)Math.Sqrt(2.0);
        float diagonal = MathF.Sqrt((width * width) + (depth * depth));
        float ribLength = diagonal;
        float limit = LimitDepthByHeight(maxHeight);
        if (depth + Epsilon < limit)
        {
            ribLength = Math.Max(ribLength, limit * sqrt2);
        }

        ribLength = Math.Max(diagonal, ribLength + extraRibLength);
        float ribW = Math.Min(ribWidth, Math.Min(width, depth) / 2f);
        float perSide = (((ribLength - diagonal) / 2f) + (ribW / 2f)) / sqrt2;
        return Math.Max(width, depth) + (2f * perSide);
    }

    /// <summary>锥墙首层外形超出塔体的最大单边量〔Lix <c>cone_base_polygon</c>：塔体盒并上椭圆（每 π/20 取一点，坐标按原版换成整数 nm 向零截断）后的包围盒；只有 Type2 锥墙才有〕。非锥墙为 0。</summary>
    internal static double ConeBulge(float width, float depth, double height, TowerWallKind wall, double angleDeg)
    {
        double w = width, d = depth;
        if (wall != TowerWallKind.Cone || angleDeg <= Epsilon || height <= Epsilon || w <= Epsilon || d <= Epsilon)
        {
            return 0.0;
        }

        double r = Math.Tan(Math.PI * (angleDeg / 2.0) / 180.0) * height;
        double fakeWidth = 0.66 * w;
        double diag = Hypot(fakeWidth / 2.0, d / 2.0);
        double xScale = 1.0;
        if (r > diag)
        {
            double sin = 0.5 * d / diag;
            double tan = d / fakeWidth;
            double t = (r - diag) * sin;
            xScale = ((fakeWidth / 2.0) + (t / tan) + (t * tan)) / (fakeWidth / 2.0);
        }

        if (r <= Epsilon)
        {
            return 0.0;
        }

        long minX = 0, minY = 0, maxX = Scale(w), maxY = Scale(d);
        double cx = w / 2.0, cy = d / 2.0;
        for (double alpha = 0.0; alpha < 2.0 * Math.PI; alpha += Math.PI / 20.0)
        {
            long px = Scale(cx + (r * (Math.Cos(alpha) / xScale)));
            long py = Scale(cy + (r * Math.Sin(alpha)));
            minX = Math.Min(minX, px);
            minY = Math.Min(minY, py);
            maxX = Math.Max(maxX, px);
            maxY = Math.Max(maxY, py);
        }

        return Math.Max(Math.Max(0.0, Unscale(maxX) - w), Math.Max(Math.Max(Unscale(maxY) - d, -Unscale(minX)), -Unscale(minY)));
    }

    // 原版 Point::new_scale：coord_t(v / SCALING_FACTOR)，向零截断；unscaled(v) = v · SCALING_FACTOR。
    private static long Scale(double v) => (long)(v / ScalingFactor);

    private static double Unscale(long v) => v * ScalingFactor;

    private static double Hypot(double a, double b) => double.Hypot(a, b);

    private static double At(IReadOnlyList<double> v, int i, double fallback) => v.Count == 0 ? fallback : v[i < v.Count ? i : 0];

    private static int At(IReadOnlyList<int> v, int i, int fallback) => v.Count == 0 ? fallback : v[i < v.Count ? i : 0];

    private static bool At(IReadOnlyList<bool> v, int i) => v.Count != 0 && v[i < v.Count ? i : 0];
}
