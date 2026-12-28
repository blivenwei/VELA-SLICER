using System;
using System.Collections.Generic;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Slicing;

/// <summary>
/// 逐层换料，照原版〔Lix：CustomGCode.cpp <c>custom_tool_changes</c>；ToolOrdering.cpp 只在物理耗材数 &gt; 1、物体所用耗材只有 1 个、盘的 mode 为 MultiAsSingle 时取，
/// 从条目层起 <c>extruder_override</c>，墙与各填充用途取它〕。
/// 条目按文件次序（原版不排序，按升序假设逐层前进）；耗材号大于总耗材数（含混色虚拟号）的取 1，0 为"不覆盖"（原版 <c>extruder_override</c> = 0）。
/// </summary>
public sealed class LayerToolChanges
{
    private const double EpsilonMm = 1e-4;

    private readonly (double PrintZ, int Extruder)[] _items;

    private LayerToolChanges((double PrintZ, int Extruder)[] items) => _items = items;

    /// <summary>
    /// 由所选盘的条目建表；没有换料条目时 null。<paramref name="totalFilaments"/> 为物理耗材数加混色虚拟号数（原版 <c>total_filaments</c>）。
    /// 起作用的条件（耗材数、物体所用耗材、mode、逐件无塔）由调用方判。
    /// </summary>
    public static LayerToolChanges? Of(CustomGcodeInfo? info, int totalFilaments)
    {
        if (info is null)
        {
            return null;
        }

        var items = new List<(double, int)>();
        foreach (CustomGcodeItem item in info.Items)
        {
            if (item.Type == CustomGcodeItem.ToolChange)
            {
                items.Add((item.PrintZ, item.Extruder > totalFilaments ? 1 : item.Extruder));
            }
        }

        return items.Count == 0 ? null : new LayerToolChanges([.. items]);
    }

    internal bool SameAs(LayerToolChanges other) => _items.AsSpan().SequenceEqual(other._items);

    public FilamentId? At(long topNm)
    {
        double z = topNm / 1e6;
        int extruder = 0;
        for (int i = 0; i < _items.Length && _items[i].PrintZ < z + EpsilonMm; i++)
        {
            extruder = _items[i].Extruder;
        }

        return extruder > 0 ? new FilamentId(extruder - 1) : null;
    }
}
