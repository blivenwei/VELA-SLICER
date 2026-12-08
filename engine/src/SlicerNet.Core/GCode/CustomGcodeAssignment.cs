using System;
using System.Collections.Generic;
using SlicerNet.Core.Mdl;

namespace SlicerNet.Core.GCode;

/// <summary>逐层自定义 G-code 分到层（照 Lix ToolOrdering::assign_custom_gcodes）。纯函数：从顶层往下走，每层至多一条；换料条目一律跳过。</summary>
internal static class CustomGcodeAssignment
{
    /// <summary>
    /// 原版的层（<c>m_layer_tools</c>）：切片 print_z（mm，含筏、不含 <c>z_offset</c>），升序；该层打印的逻辑耗材（0 起）。
    /// </summary>
    internal readonly record struct Layer(double PrintZ, IReadOnlyCollection<int> Filaments);

    /// <summary>
    /// 各层的条目（与 <paramref name="layers"/> 一一对应，没有为 null）。
    /// </summary>
    /// <param name="info">盘的模式与条目（文件次序，不排序：原版自末条往前走）。</param>
    /// <param name="layers">原版的层，升序。</param>
    /// <param name="filamentCount">工程耗材数（<c>filament_diameter</c> 的元素数）。</param>
    /// <param name="objectFilamentCount">物体所用耗材数（原版 <c>Print::object_extruders().size()</c>）。</param>
    public static CustomGcodeItem?[] Assign(CustomGcodeInfo info, IReadOnlyList<Layer> layers, int filamentCount, int objectFilamentCount)
    {
        ArgumentNullException.ThrowIfNull(info);
        ArgumentNullException.ThrowIfNull(layers);
        var result = new CustomGcodeItem?[layers.Count];
        IReadOnlyList<CustomGcodeItem> items = info.Items;
        if (items.Count == 0)
        {
            return result;
        }

        CustomGcodeMode mode = filamentCount == 1 ? CustomGcodeMode.SingleExtruder
            : objectFilamentCount == 1 ? CustomGcodeMode.MultiAsSingle : CustomGcodeMode.MultiExtruder;
        var printingAbove = new bool[Math.Max(filamentCount, 0)];
        bool ignoreToolAndColorChanges = (mode == CustomGcodeMode.MultiExtruder) != (info.Mode == CustomGcodeMode.MultiExtruder);
        int it = items.Count - 1;
        double printZAbove = double.MinValue; // 原版 numeric_limits<coordf_t>::lowest()
        for (int l = layers.Count - 1; l >= 0; l--)
        {
            Layer lt = layers[l];
            foreach (int f in lt.Filaments)
            {
                if (f >= 0 && f < printingAbove.Length)
                {
                    printingAbove[f] = true;
                }
            }

            // 跳过高于本层与上层中点的条目与全部换料条目（顶层时上层为最小值，不跳过高处的条目：它们归顶层）。
            while (it >= 0 && ((printZAbove > lt.PrintZ && items[it].PrintZ > 0.5 * (lt.PrintZ + printZAbove)) || items[it].Type == CustomGcodeItem.ToolChange))
            {
                it--;
            }

            printZAbove = lt.PrintZ;
            if (it < 0)
            {
                break;
            }

            CustomGcodeItem item = items[it];
            double printZBelow = l > 0 ? layers[l - 1].PrintZ : 0;
            if (item.PrintZ > 0.5 * (printZBelow + lt.PrintZ))
            {
                bool colorChange = item.Type == CustomGcodeItem.ColorChange;
                // 换料条目已在上面跳过，原版的"换料当作换色"在此不会成立。
                bool apply = !ignoreToolAndColorChanges && colorChange
                    && (mode == CustomGcodeMode.SingleExtruder || (item.Extruder <= filamentCount && PrintingAbove(printingAbove, item.Extruder)));
                if (!colorChange || apply)
                {
                    result[l] = item;
                }

                it--; // 消耗该条目
            }
        }

        return result;
    }

    // 原版 extruder_printing_above[unsigned(extruder - 1)]：耗材号 ≤ 0 时下标越界（未定义行为），按"不打印"。
    private static bool PrintingAbove(bool[] printingAbove, int extruder) => extruder >= 1 && extruder <= printingAbove.Length && printingAbove[extruder - 1];
}
