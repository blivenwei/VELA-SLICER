using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Session;

namespace SlicerNet.Core.Config;

/// <summary>
/// 冲刷三键按耗材数、头数对齐：照原版 <c>update_multi_material_filament_presets</c> 的冲刷部分〔Lix 3bd21e04 <c>PresetBundle.cpp</c> 8435–8482〕。
/// 冲刷倍数按头数补长（补 1）；矩阵不是 耗材数² × 头数 时由冲刷向量重建，保留能对上的旧格（旧头数取冲刷倍数原有的项数）。
/// 打开工程（<see cref="PresetSelection"/>）与命令行读 Snapmaker Orca 2.4 工程（<see cref="Snapmaker24Project"/>）共用。
/// </summary>
internal static class ProjectFlushArrays
{
    /// <summary>就地对齐 <paramref name="project"/> 的 <c>flush_multiplier</c>、<c>flush_volumes_matrix</c>、<c>flush_volumes_vector</c>。</summary>
    public static void Align(Dictionary<string, ConfigValue> project, int n, int heads)
    {
        ArgumentNullException.ThrowIfNull(project);
        // 2.4 工程的冲刷倍数是标量（coFloat），原版按向量读成 1 项。
        List<string> multiplier = project.TryGetValue("flush_multiplier", out ConfigValue? mv) ? Items(mv) : [];
        int oldHeads = Math.Max(1, multiplier.Count);
        if (multiplier.Count != heads)
        {
            multiplier = Resized(multiplier, heads, "1");
        }

        project["flush_multiplier"] = ConfigValue.Vector(multiplier);
        List<string> matrix = project.TryGetValue("flush_volumes_matrix", out ConfigValue? mx) ? Items(mx) : [];
        if (matrix.Count == n * n * heads)
        {
            return;
        }

        List<string> vector = project.TryGetValue("flush_volumes_vector", out ConfigValue? vv) ? Items(vv) : [];
        while (vector.Count < 2 * n)
        {
            vector.Add(vector.Count > 1 ? vector[vector.Count % 2] : "140");
        }

        vector = Resized(vector, 2 * n, "140");
        project["flush_volumes_vector"] = ConfigValue.Vector(vector);
        int oldFilaments = (int)(Math.Sqrt(matrix.Count / oldHeads) + 1e-6);
        int oldBlock = oldFilaments * oldFilaments;
        int block = n * n;
        var resized = new string[block * heads];
        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j < n; j++)
            {
                for (int h = 0; h < heads; h++)
                {
                    int at = (oldBlock * h) + (i * oldFilaments) + j;
                    bool kept = i < oldFilaments && j < oldFilaments && h < oldHeads && at < matrix.Count;
                    resized[(block * h) + (i * n) + j] = kept ? matrix[at] : i == j ? "0" : Num(D(vector[2 * i]) + D(vector[(2 * j) + 1]));
                }
            }
        }

        project["flush_volumes_matrix"] = ConfigValue.Vector(resized);
    }

    private static List<string> Items(ConfigValue v) => v.Shape == ValueShape.Vector ? [.. v.Elements] : v.Text.Length == 0 ? [] : [v.Text];

    private static List<string> Resized(List<string> items, int n, string fill)
    {
        var list = new List<string>(n);
        for (int i = 0; i < n; i++)
        {
            list.Add(i < items.Count ? items[i] : fill);
        }

        return list;
    }

    private static double D(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0;

    private static string Num(double v) => NativeOptionCodec.FormatG(v);
}
