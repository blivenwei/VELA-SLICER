using System;
using System.Collections.Generic;
using SlicerNet.Core.Config;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.ToolChange.Report;

internal sealed record JobTower(double X, double Y, double WidthMm, double DepthMm, double BrimMm, IReadOnlyList<(double Z, double Depth)> DepthProfile);

/// <summary>作业报告的配置侧输入：P8 在任一开关打开时从配置文本、开关行与换刀计划取得，P9 对最终文件计时扫描后成文。数组按原版取值：<c>get_at</c> 越界取第 0 个，<c>at</c> 越界取给定缺省。</summary>
internal sealed record JobReportContext(
    IReadOnlyList<double> FilamentDiameterMm,
    IReadOnlyList<double> FilamentDensity,
    IReadOnlyList<double> NozzleTemperature,
    IReadOnlyList<double> NozzleDiameterMm,
    IReadOnlyList<bool> FilamentSoluble,
    IReadOnlyList<KeyValuePair<string, string>> Features,
    bool AdaptiveMesh,
    bool NoSparseLayers,
    bool S4Requested,
    TowerS4Report? S4,
    JobTower? Tower,
    ObjectTable Objects)
{
    /// <summary>PRINT_SUMMARY 的 <c>materials_applied</c>（JSON 原文；没有 materials 块为 <c>null</c>）。</summary>
    internal string MaterialsReceipt { get; init; } = "null";

    internal static JobReportContext Of(Func<string, string?> text, ToolchangePlan? plan, IReadOnlyList<KeyValuePair<string, string>> switches, ObjectTable objects)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(switches);
        ArgumentNullException.ThrowIfNull(objects);
        string[] Elements(string key) => text(key) is { } t ? Pipeline.Stages.SupportRuleEval.Elements(t) : [];
        static List<double> Numbers(string[] e)
        {
            var list = new List<double>(e.Length);
            foreach (string s in e)
            {
                list.Add(ConfigNumber.TryParseDouble(s.Trim(), out double v) ? v : 0);
            }

            return list;
        }

        static bool True(string s) => s.Trim() is "1" or "true";
        bool Flag(string key) => text(key) is { } t && True(t);
        var soluble = new List<bool>();
        foreach (string s in Elements("filament_soluble"))
        {
            soluble.Add(True(s));
        }

        // 塔位取配置首元素（原版按盘号取，单盘即第 0 个）。
        double First(string key) => Elements(key) is { Length: > 0 } e && ConfigNumber.TryParseDouble(e[0].Trim(), out double v) ? v : 0;
        JobTower? tower = null;
        TowerS4Report? s4 = null;
        if (plan?.Lane is { } lane)
        {
            tower = new JobTower(First("wipe_tower_x"), First("wipe_tower_y"), lane.SideMm, lane.SideMm, lane.BrimMm, [(0, lane.SideMm), (lane.HeightMm, lane.SideMm)]);
        }
        else if (plan is not null && plan.Towers.Length == 1)
        {
            TowerPlan t = plan.Towers[0];
            TowerLayer? l0 = t.LayerFor(0);
            long brim = l0 is null ? 0 : l0.BrimLoops * TowerFootprint.BrimPitch(l0.ClosureWidthNm, l0.ThicknessNm); // 同 TCO 头的 brim_width
            double depth = t.Outer.Depth / 1e6;
            var profile = new List<(double, double)> { (0, depth) };
            if (t.Report is { } r)
            {
                // 〔Lix WipeTower2.cpp〕：首对为 (0, 全塔深)，此后某层规划深比上一对小 WT_EPSILON 以上时加一对，末对低于塔高时补 (塔高, 0)。
                // 层规划深即内区深 D_j；全塔深 = max D + 周长线宽（原版 m_wipe_tower_depth），即外框深。
                const double WtEpsilon = 1e-3;
                foreach ((long zNm, long dNm) in r.PlanDepths)
                {
                    if (dNm / 1e6 < profile[^1].Item2 - WtEpsilon)
                    {
                        profile.Add((zNm / 1e6, dNm / 1e6));
                    }
                }

                double height = r.PlanDepths.Count > 0 ? r.PlanDepths[^1].ZNm / 1e6 : 0;
                if (profile[^1].Item1 < height - WtEpsilon)
                {
                    profile.Add((height, 0));
                }

                s4 = r.S4;
            }

            tower = new JobTower(First("wipe_tower_x"), First("wipe_tower_y"), t.Outer.Width / 1e6, depth, brim / 1e6, profile);
        }

        if (s4 is null && plan?.S4Prepared is { } prepared)
        {
            s4 = new TowerS4Report(prepared.Active, prepared.OffReason, 0, -1);
        }

        return new JobReportContext(
            Numbers(Elements("filament_diameter")),
            Numbers(Elements("filament_density")),
            Numbers(Elements("nozzle_temperature")),
            Numbers(Elements("nozzle_diameter")),
            soluble,
            switches,
            AdaptiveMesh: Flag(GCode.AdaptiveMesh.SwitchKey),
            NoSparseLayers: Flag("wipe_tower_no_sparse_layers") && !(plan?.CompactedFallback ?? false),   // 改打整塔时按整塔报
            S4Requested: plan?.S4Requested ?? false,
            S4: s4,
            Tower: tower,
            Objects: objects);
    }

    /// <summary>〔ConfigOptionVector::get_at〕：越界取第 0 个；空表取 <paramref name="empty"/>。</summary>
    internal static double GetAt(IReadOnlyList<double> v, int i, double empty) => v.Count == 0 ? empty : v[i >= 0 && i < v.Count ? i : 0];

    internal static double At(IReadOnlyList<double> v, int i, double fallback) => i >= 0 && i < v.Count ? v[i] : fallback;
}
