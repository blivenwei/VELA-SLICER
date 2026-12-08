using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Serialization;

namespace SlicerNet.Core.Estimate;

/// <summary>
/// <c>estimate.json</c>：单行、键按字节序、LF 结尾（<see cref="CanonicalJsonWriter"/>）；时间 3 位，长度、体积、质量、费用 5 位。长度由账本的精确整数写出，其余从未取整值换算。
/// 目前只在内部测试中生成。已知限制：<c>tools.*.macro_filament_mm</c> 暂不写。
/// </summary>
internal static class EstimateJson
{
    public const string Schema = "slicernet.estimate/1";

    public static byte[] Build(EstimateAssembly a)
    {
        ArgumentNullException.ThrowIfNull(a);
        FilamentLedger l = a.Ledger.Ledger;
        TimeResult t = a.Time;
        EstimateConfig c = a.Config;
        Int128[] mm = l.FilamentNano(), tower = l.TowerNano();
        int n = c.FilamentCount;
        var volume = new double[n];
        var weight = new double[n];
        var cost = new double[n];
        var towerVolume = new double[n];
        var towerWeight = new double[n];
        for (int i = 0; i < n; i++)
        {
            (volume[i], weight[i], cost[i]) = Convert(mm[i], c, i);
            (towerVolume[i], towerWeight[i], _) = Convert(tower[i], c, i);
        }

        var root = new CanonicalJsonObject()
            .Add("schema", Schema)
            .Add("total_time_s", S(a.Firmware?.Total ?? t.Total))   // S7 打开时取固件口径，其余分项不变
            .Add("time", new CanonicalJsonObject()
                .Add("start_sequence_s", S(t.StartSequence))
                .Add("motion_s", S(t.Motion))
                .Add("restart_s", S(t.Restart))
                .Add("dwell_s", S(t.Dwell))
                .Add("toolchange_s", S(t.Toolchange))
                .Add("heat_wait_s", S(t.HeatWait))
                .Add("preextrude_s", S(t.Preextrude))
                .Add("macro_s", S(t.Macro))
                .Add("end_sequence_s", S(t.EndSequence))
                .Add("wipe_tower_motion_s", S(t.TowerMotion))
                .Add("first_layer_s", S(a.Firmware is TimeResult f ? EstimateAssembler.FirstLayerSeconds(f) : t.Layers.Count > 0 ? t.Layers[0].Duration : 0))
                .Add("pre_first_layer_motion_s", S(t.PreFirstLayerMotion))
                .Add("plain_comparable_s", S(t.PlainComparable))
                .Add("restart_count", t.RestartCount));

        var layers = new CanonicalJsonArray();
        for (int k = 0; k < t.Layers.Count; k++)
        {
            layers.Add(new CanonicalJsonObject().Add("index", k + 1).Add("start_s", S(t.Layers[k].Start)).Add("duration_s", S(t.Layers[k].Duration)));
        }

        root.Add("layers", layers);

        var tools = new CanonicalJsonObject();
        var used = new CanonicalJsonArray();
        double totalVolume = 0, totalWeight = 0, totalCost = 0, totalTowerWeight = 0;
        Int128 totalMm = 0, totalTowerMm = 0;
        foreach (int i in l.UsedFilaments())
        {
            tools.Add(i.ToString(CultureInfo.InvariantCulture), new CanonicalJsonObject()
                .Add("filament_mm", Mm(mm[i]))
                .Add("volume_mm3", Q(volume[i]))
                .Add("weight_g", Q(weight[i]))
                .Add("cost", Q(cost[i]))
                .Add("wipe_tower_filament_mm", Mm(tower[i]))
                .Add("wipe_tower_volume_mm3", Q(towerVolume[i]))
                .Add("wipe_tower_weight_g", Q(towerWeight[i])));
            used.Add(CanonicalJsonValue.Of(i));
        }

        for (int i = 0; i < n; i++)
        {
            totalMm += mm[i];
            totalTowerMm += tower[i];
            totalVolume += volume[i];
            totalWeight += weight[i];
            totalCost += cost[i];
            totalTowerWeight += towerWeight[i];
        }

        root.Add("tools", tools)
            .Add("tools_used", used)
            .Add("totals", new CanonicalJsonObject()
                .Add("filament_mm", Mm(totalMm))
                .Add("volume_mm3", Q(totalVolume))
                .Add("weight_g", Q(totalWeight))
                .Add("cost", Q(totalCost))
                .Add("wipe_tower_filament_mm", Mm(totalTowerMm))
                .Add("wipe_tower_weight_g", Q(totalTowerWeight)));

        // usage：每个非零 (耗材, 角色) 一行（每行单独换算）
        var usage = new CanonicalJsonArray();
        foreach (KeyValuePair<LedgerKey, Int128> e in l.Entries())
        {
            int i = e.Key.Filament;
            (double v, double w, double co) = Convert(e.Value, c, i);
            usage.Add(new CanonicalJsonObject()
                .Add("filament", i)
                .Add("role", FilamentLedger.RoleName(e.Key.Role))
                .Add("head", l.HeadOf(i) is int h ? CanonicalJsonValue.Of(h) : CanonicalJsonValue.Null)
                .Add("filament_mm", Mm(e.Value))
                .Add("volume_mm3", Q(v))
                .Add("weight_g", Q(w))
                .Add("cost", Q(co)));
        }

        root.Add("usage", usage);

        // heads：只列 L_h > 0；有实际使用的耗材头号未知时整个省略
        if (l.HeadNano() is Int128[] headMm)
        {
            var heads = new CanonicalJsonObject();
            for (int h = 0; h < headMm.Length; h++)
            {
                if (headMm[h] <= 0)
                {
                    continue;
                }

                double hv = 0, hw = 0, hc = 0;
                var filaments = new CanonicalJsonArray();
                for (int i = 0; i < n; i++)
                {
                    if (l.HeadOf(i) == h && mm[i] > 0)
                    {
                        hv += volume[i];
                        hw += weight[i];
                        hc += cost[i];
                        filaments.Add(CanonicalJsonValue.Of(i));
                    }
                }

                heads.Add(h.ToString(CultureInfo.InvariantCulture), new CanonicalJsonObject()
                    .Add("filament_mm", Mm(headMm[h])).Add("volume_mm3", Q(hv)).Add("weight_g", Q(hw)).Add("cost", Q(hc)).Add("filaments", filaments));
            }

            root.Add("heads", heads);
        }

        var sequence = new CanonicalJsonArray();
        foreach (ToolchangeTiming tc in t.Toolchanges)
        {
            sequence.Add(new CanonicalJsonObject().Add("index", tc.Index).Add("layer", tc.Layer).Add("from", tc.From).Add("to", tc.To)
                .Add("time_s", S(tc.TimeS)).Add("heat_wait_s", S(tc.HeatWaitS)));
        }

        root.Add("toolchanges", new CanonicalJsonObject().Add("count", l.ToolchangeCount).Add("sequence", sequence));

        if (a.Ledger.TowerLayers > 0)
        {
            double tv = 0, tw = 0;
            for (int i = 0; i < n; i++)
            {
                tv += towerVolume[i];
                tw += towerWeight[i];
            }

            root.Add("wipe_tower", new CanonicalJsonObject().Add("present", true).Add("layers", a.Ledger.TowerLayers).Add("volume_mm3", Q(tv)).Add("weight_g", Q(tw)));
        }

        root.Add("m73", new CanonicalJsonObject()
            .Add("count", a.Record.M73Lines.Count)
            .Add("first_r_min", (long)Math.Floor(Math.Floor(t.Total + 0.5) / 60)));

        var values = new CanonicalJsonArray();
        foreach ((string name, CanonicalJsonValue value, string origin) in Calibration(t.Model, t.Basis, t.ConfigScv, t.ConfigToolchangeS))
        {
            values.Add(new CanonicalJsonObject().Add("name", name).Add("value", value).Add("origin", origin));
        }

        root.Add("calibration", new CanonicalJsonObject()
            .Add("source", "builtin")
            .Add("firmware_model", "official")
            .Add("cooling_model", HeaterModel.CoolingModel)
            .Add("values_used", values));

        var unknown = new CanonicalJsonObject();
        foreach ((string cmd, int count) in t.UnknownCommands)
        {
            unknown.Add(cmd, count);
        }

        root.Add("unknown_commands", unknown);
        return CanonicalJsonWriter.ToBytes(root);
    }

    /// <summary>V（mm³）、m（g）、c（从未取整的 L 换算；V 以 mm³ 计 = cm³ × 1000）。</summary>
    private static (double VolumeMm3, double Weight, double Cost) Convert(Int128 nano, EstimateConfig c, int i)
    {
        double l = EstimateFormat.ToDouble(nano);
        double r = c.Diameter[i] / 2;
        double cm3 = l * Math.PI * (r * r) / 1000;
        double g = cm3 * c.Density[i];
        return (cm3 * 1000, g, g / 1000 * c.Cost[i]);
    }

    /// <summary>用到的内置值与来源（按 name 字节序）。</summary>
    internal static List<(string Name, CanonicalJsonValue Value, string Origin)> Calibration(
        MotionModel model, TimeBasis basis = TimeBasis.Firmware, double configScv = 0, double configToolchangeS = 0)
    {
        var list = basis == TimeBasis.Benchmark ? BenchmarkCalibration(model, configScv, configToolchangeS) : new List<(string, CanonicalJsonValue, string)>
        {
            ("arc_resolution_mm", Q(MachineDefaults.ArcResolutionMm), "firmware_doc"),
            ("cruise_ratio_model", CanonicalJsonValue.Of(model == MotionModel.Lookahead ? "smoothed" : "zero_start"), "estimate"),
            ("extrude_only_velocity", Q(MachineDefaults.ExtrudeOnlyVelocity), "firmware_doc"),
            ("heater_lag_s", Q(HeaterParams.Builtin.LagS), "measured"),
            ("heater_max_simultaneous", CanonicalJsonValue.Of(HeaterParams.Builtin.MaxSimultaneous), "measured"),
            ("heater_rate_c_per_s", Q(HeaterParams.Builtin.RateCPerS), "measured"),
            ("max_velocity", Q(MachineDefaults.MaxVelocity), "firmware_doc"),
            ("max_z_velocity", Q(MachineDefaults.MaxZVelocity), "firmware_doc"),
            ("motion_model", CanonicalJsonValue.Of(model == MotionModel.Lookahead ? "lookahead" : "simplified"), "estimate"),   // 估算器自选的档位，不是回落值
            ("preextrude_first_length_mm", Q(20), "measured"),
            ("preextrude_fixed_s", Q(9), "firmware_doc"),
            ("preextrude_rate_mm_per_s", Q(6), "firmware_doc"),
            ("queue_restart_s", Q(0.25), "measured"),
            ("start_sequence_fixed_s", Q(351.74), "estimate"),
            ("start_sequence_per_probe_point_s", Q(1.06), "estimate"),
            ("toolchange_base_s", Q(3.6), "measured"),
            ("toolchange_per_mm_s", Q(0.0024), "estimate"),
        };
        for (int i = 1; i < list.Count; i++)
        {
            if (string.CompareOrdinal(list[i - 1].Item1, list[i].Item1) >= 0)
            {
                throw new InvalidOperationException("calibration names must be listed in byte order");   // 按 name 字节序（表按字节序手写，这里核对）
            }
        }

        return list;
    }

    /// <summary>标杆口径实际用到的量：运动模型的固件值，拐角速度与换刀时长取自配置块。</summary>
    private static List<(string, CanonicalJsonValue, string)> BenchmarkCalibration(MotionModel model, double scv, double toolchangeS) =>
    [
        ("arc_resolution_mm", Q(MachineDefaults.ArcResolutionMm), "firmware_doc"),
        ("cruise_ratio_model", CanonicalJsonValue.Of(model == MotionModel.Lookahead ? "smoothed" : "zero_start"), "estimate"),
        ("extrude_only_velocity", Q(MachineDefaults.ExtrudeOnlyVelocity), "firmware_doc"),
        ("instantaneous_corner_velocity", Q(MachineDefaults.InstantaneousCornerVelocity), "firmware_doc"),
        ("max_velocity", Q(MachineDefaults.MaxVelocity), "firmware_doc"),
        ("max_z_velocity", Q(MachineDefaults.MaxZVelocity), "firmware_doc"),
        ("motion_model", CanonicalJsonValue.Of(model == MotionModel.Lookahead ? "lookahead" : "simplified"), "estimate"),
        ("square_corner_velocity", Q(scv), "config"),
        ("time_basis", CanonicalJsonValue.Of("csharp_benchmark"), "estimate"),
        ("toolchange_fixed_s", Q(toolchangeS), "config"),
    ];

    private static CanonicalJsonValue S(double seconds) => CanonicalJsonValue.Real(seconds, 3);

    private static CanonicalJsonValue Q(double value) => CanonicalJsonValue.Real(value, 5);

    private static CanonicalJsonValue Mm(Int128 nano) => CanonicalJsonValue.Fixed((long)Rounding.HalfUp(nano, 10_000), 5);
}
