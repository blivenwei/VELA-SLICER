using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using SlicerNet.Core.GCode;

namespace SlicerNet.Core.Estimate;

/// <summary>
/// 尾部统计段的耗材部分。
/// 数值全部由账本派生：每个配置耗材（含未使用的）的 L_i 经精确十进制转 binary64 后，从左到右求 V、m、c；合计按耗材升序对未取整值求和。
/// </summary>
internal static class FilamentTail
{
    /// <summary>尾部统计的未取整合计（文件名模板的 <c>used_filament</c> 等）：总长 mm、总体积 mm³、总重 g、总价，与 <see cref="Render"/> 同一算法，不取两位小数〔官方 2.4.1 Print.cpp
    /// <c>PrintStatistics::config</c>〕。</summary>
    public static (double LengthMm, double VolumeMm3, double WeightG, double Cost) Totals(FilamentLedger ledger, IReadOnlyList<FilamentStatsInfo> filaments)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(filaments);
        Int128[] usedNano = ledger.FilamentNano();
        double length = 0, volume = 0, weight = 0, cost = 0;
        for (int i = 0; i < Math.Min(filaments.Count, usedNano.Length); i++)
        {
            FilamentStatsInfo f = filaments[i];
            double l = EstimateFormat.ToDouble(usedNano[i]);
            double r = f.DiameterMm / 2;
            double cm3 = l * Math.PI * (r * r) / 1000;
            double g = cm3 * f.Density;
            length += l;
            volume += cm3 * 1000;
            weight += g;
            cost += g / 1000 * f.Cost;
        }

        return (length, volume, weight, cost);
    }

    /// <summary>写出尾部统计段的各行（含两行预计时间与末尾两个空行）。</summary>
    public static string Render(FilamentLedger ledger, IReadOnlyList<FilamentStatsInfo> filaments, int totalLayers, string printingTime, string firstLayerTime, bool omitToolchangeTotal = false)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(filaments);
        int n = filaments.Count;
        if (n != ledger.FilamentCount)
        {
            throw new InvalidOperationException("ledger and statistics parameters disagree on the filament count");
        }

        Int128[] usedNano = ledger.FilamentNano();
        var mm = new string[n];
        var cm3 = new double[n];
        var g = new double[n];
        var cost = new double[n];
        double totalG = 0, totalCost = 0;
        int usedCount = 0;
        for (int i = 0; i < n; i++)
        {
            FilamentStatsInfo f = filaments[i];
            mm[i] = EstimateFormat.F2(usedNano[i]);
            double l = EstimateFormat.ToDouble(usedNano[i]);
            double r = f.DiameterMm / 2;
            cm3[i] = l * Math.PI * (r * r) / 1000;
            g[i] = cm3[i] * f.Density;
            cost[i] = g[i] / 1000 * f.Cost;
            totalG += g[i];
            totalCost += cost[i];
            if (usedNano[i] > 0)
            {
                usedCount++;
            }
        }

        var sb = new StringBuilder();
        sb.Append("; filament used [mm] = ").Append(string.Join(", ", mm)).Append('\n');
        sb.Append("; filament used [cm3] = ").Append(Vector(cm3)).Append('\n');
        sb.Append("; filament used [g] = ").Append(Vector(g)).Append('\n');
        sb.Append("; filament cost = ").Append(Vector(cost)).Append('\n');
        sb.Append("; total filament used [g] = ").Append(EstimateFormat.F2(totalG)).Append('\n');
        sb.Append("; total filament cost = ").Append(EstimateFormat.F2(totalCost)).Append('\n');
        if (usedCount >= 2 && !omitToolchangeTotal)
        {
            sb.Append("; total filament change = ").Append(ledger.ToolchangeCount.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        sb.Append("; total layers count = ").Append(totalLayers.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("; estimated printing time (normal mode) = ").Append(printingTime).Append('\n');
        sb.Append("; estimated first layer printing time (normal mode) = ").Append(firstLayerTime).Append('\n');
        sb.Append("\n\n");
        return sb.ToString();
    }

    private static string Vector(double[] v)
    {
        var parts = new string[v.Length];
        for (int i = 0; i < v.Length; i++)
        {
            parts[i] = EstimateFormat.F2(v[i]);
        }

        return string.Join(", ", parts);
    }
}
