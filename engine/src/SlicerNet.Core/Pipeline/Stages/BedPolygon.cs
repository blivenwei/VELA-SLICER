using System;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.Pipeline.Stages;

internal static class BedPolygon
{
    public const string Key = "printable_area";

    /// <summary>
    /// 读不出（文本或任一点）时返回该次读取的状态（IsOk 为假）；读出但不合格时 Value 为 null；否则为多边形顶点。<paramref name="text"/> 为原文（读不出时为空串）。
    /// 合格照原版床型（<see cref="BuildVolume.Create"/>）：少于 3 点、原版会崩溃的退化床不合格。
    /// 简单多边形返回原多边形；自交而凸包面积非 0（如蝶形）返回凸包——原版按凸包判（Custom）。
    /// </summary>
    public static ConfigRead<Point2[]?> Read(ConfigView view, out string text)
    {
        ConfigRead<Point2[]?> raw = ReadRaw(view, out text);
        if (!raw.IsOk || raw.Value is not { } pts)
        {
            return raw;
        }

        if (Array.Exists(pts, static p => !BedGeometry.InDomain(p)) || BuildVolume.Create(pts, 0) is null)
        {
            return new ConfigRead<Point2[]?>(ReadStatus.Ok, null);
        }

        return new ConfigRead<Point2[]?>(ReadStatus.Ok, BedGeometry.IsValidBed(pts) ? pts : SlicerNet.Core.Slicing.SlicePreparation.ConvexHull([.. pts]));
    }

    /// <summary>原文全部点（nm，不判合格）；读不出时返回该次读取的状态。</summary>
    public static ConfigRead<Point2[]?> ReadRaw(ConfigView view, out string text)
    {
        text = string.Empty;
        ConfigRead<string> t = view.GetText(Key);
        if (!t.IsOk)
        {
            return ConfigRead<Point2[]?>.Of(t.Status);
        }

        text = t.Value;
        int count = 1;
        foreach (char c in text)
        {
            count += c == ',' ? 1 : 0;
        }

        var pts = new Point2[count];
        for (int i = 0; i < count; i++)
        {
            ConfigRead<(long X, long Y)> p = view.GetPointNm(Key, i);
            if (!p.IsOk)
            {
                return ConfigRead<Point2[]?>.Of(p.Status);
            }

            pts[i] = new Point2(p.Value.X, p.Value.Y);
        }

        return new ConfigRead<Point2[]?>(ReadStatus.Ok, pts);
    }
}
