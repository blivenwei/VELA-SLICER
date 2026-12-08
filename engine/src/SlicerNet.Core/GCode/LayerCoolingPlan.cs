using System;
using System.Collections.Generic;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.GCode;

/// <summary>一个输出层的冷却计划。写该层层头之前构造一次，层头风扇行与换刀第 13 步都只读它。计算次序固定：T_layer → θ 与 v_cap → 降速后的 T → 风扇值。
/// 风扇值按（层，耗材）第一次取用时求值并缓存（数组按逻辑耗材号，不用字典）。</summary>
internal sealed class LayerCoolingPlan
{
    private readonly WriterSettings _s;
    private readonly int[] _part;
    private readonly int[] _aux;

    private readonly CoolingFeed?[] _feedCap;

    private LayerCoolingPlan(WriterSettings s, int layer, double tLayer, double tAfter, CoolingFeed?[] feedCap, bool[] extruding)
    {
        _s = s;
        Layer = layer;
        TLayerS = tLayer;
        TAfterS = tAfter;
        _feedCap = feedCap;
        Extruding = extruding;
        _part = new int[s.Filaments.Count];
        _aux = new int[s.Filaments.Count];
        Array.Fill(_part, -1);
    }

    /// <summary>输出层号（0 起）。</summary>
    public int Layer { get; }

    /// <summary>降速前的整层估计时间 T_layer（s）。</summary>
    public double TLayerS { get; }

    /// <summary>降速后的 T（s）：风扇插值用（Q120-2）。</summary>
    public double TAfterS { get; }

    /// <summary>本层是否有任一耗材降速。</summary>
    public bool SlowedDown => Array.Exists(_feedCap, c => c is not null);

    /// <summary>耗材 f 的降速（封顶 F 或按比例，<see cref="CoolingFeed"/>）；不降速为 null。只作用于该耗材（开关为 1）的对象挤出。</summary>
    public CoolingFeed? FeedCapMmPerMin(FilamentId f) => _feedCap[f.Value];

    /// <summary>按逻辑耗材号：本层是否有挤出（含只在塔段挤出的）。</summary>
    public IReadOnlyList<bool> Extruding { get; }

    public static LayerCoolingPlan Build(int layer, LayerTimeTerms terms, WriterSettings s)
    {
        ArgumentNullException.ThrowIfNull(terms);
        ArgumentNullException.ThrowIfNull(s);
        double tLayer = 0.0;
        foreach (LayerTimeTerm t in terms.Terms)
        {
            tLayer += t.LengthMm / t.SpeedMmS;
        }

        // F⁺ = 本层有挤出且开关为 1 的耗材（按耗材号升序收集；处理次序由 LayerSlowDown 按 θ 排定）。
        var on = new List<SpeedPlanner.SlowDownFilament>();
        bool[] extruding = new bool[s.Filaments.Count];
        for (int f = 0; f < extruding.Length; f++)
        {
            extruding[f] = terms.Extruding[f];
            if (!extruding[f])
            {
                continue;
            }

            FilamentCooling c = s.Filament(new FilamentId(f)).CoolingOrThrow();
            if (c.SlowDownForLayerCooling)
            {
                on.Add(new SpeedPlanner.SlowDownFilament(f, c.SlowDownLayerTimeS, c.SlowDownMinSpeed));
            }
        }

        var feedCap = new CoolingFeed?[s.Filaments.Count];
        if (on.Count == 0)
        {
            return new LayerCoolingPlan(s, layer, tLayer, tLayer, feedCap, extruding);
        }

        bool any = false;
        double tAfter;
        if (on.TrueForAll(f => f.VMin > 0))
        {
            (double?[] caps, tAfter) = SpeedPlanner.LayerSlowDown(terms.Terms, on, s.Filaments.Count);
            foreach (SpeedPlanner.SlowDownFilament f in on)
            {
                if (caps[f.Filament] is double v)
                {
                    feedCap[f.Filament] = new CoolingFeed(SpeedPlanner.FeedCap(v, f.VMin, layer), v, f.VMin, 1.0);
                    any = true;
                }
            }
        }
        else
        {
            // 有 slow_down_min_speed = 0 的耗材：照原版按比例拉伸。
            (double?[] caps, double[] rates, tAfter) = SpeedPlanner.LayerSlowDownWithZeroMin(terms.Terms, on, s.Filaments.Count);
            foreach (SpeedPlanner.SlowDownFilament f in on)
            {
                double r = rates[f.Filament];
                if (caps[f.Filament] is double v)
                {
                    double capF = f.VMin > 0 ? SpeedPlanner.FeedCap(v, f.VMin, layer) : Math.Floor((60.0 * v) + 0.5);
                    feedCap[f.Filament] = new CoolingFeed(capF, v, f.VMin, r);
                    any = true;
                }
                else if (r != 1.0)
                {
                    feedCap[f.Filament] = new CoolingFeed(double.PositiveInfinity, double.PositiveInfinity, f.VMin, r);
                    any = true;
                }
            }
        }

        return new LayerCoolingPlan(s, layer, tLayer, any ? tAfter : tLayer, feedCap, extruding);
    }

    /// <summary>耗材 <paramref name="f"/> 在本层的（部件风扇 s，第二路风扇 s）。f 必须是已用耗材（<see cref="FilamentSettings.CoolingOrThrow"/>）。</summary>
    public (int Part, int Aux) Fan(FilamentId f)
    {
        int i = f.Value;
        if (_part[i] < 0)
        {
            FilamentCooling c = _s.Filament(f).CoolingOrThrow();
            _part[i] = SpeedPlanner.PartFanCount(SpeedPlanner.PartFanPercent(c, Layer, TAfterS));
            _aux[i] = SpeedPlanner.AuxFanCount(c, Layer);
        }

        return (_part[i], _aux[i]);
    }

    /// <summary>同一计划，风扇改按给定的层时间插值（开压力均衡时层时间取压力均衡与冷却之后的值；封顶此时由压力均衡之后的冷却求，写出器不用）。</summary>
    public LayerCoolingPlan WithFanTime(double tAfterS) => new(_s, Layer, TLayerS, tAfterS, _feedCap, (bool[])Extruding);

    /// <summary>耗材 f 的对象挤出是否受本层封顶。</summary>
    public bool Caps(FilamentId f) => _feedCap[f.Value] is not null;
}
