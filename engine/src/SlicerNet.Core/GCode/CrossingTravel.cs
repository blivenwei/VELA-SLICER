using System;
using System.Collections.Generic;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Paths;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 避免跨墙空驶的写出状态（照 Lix AvoidCrossingPerimeters.cpp travel_to 与 GCode::travel_to）：一次性标志（禁用一次、外部一次）与
/// 逐访问的边界缓存（原版 m_internal / m_external：建于第一次用到时，起止点越出其外包盒时按当时的层重建，访问开始时清空）。
/// 写出器与层时间模型各持一份（层时间模型从写出器的快照复制），调用次序相同，结果相同。
/// </summary>
internal sealed class CrossingTravel
{
    private Cache? _internal;
    private Cache? _external;

    /// <summary>原版 m_disabled_once，初值为真（全件第一次空驶不规划）。</summary>
    public bool DisabledOnce { get; private set; } = true;

    public bool ExternalOnce { get; private set; }

    /// <summary>缓存的边界与其外包盒（原版 init_boundary：边界外包盒并起止点，再外扩其半对角线长）。</summary>
    private sealed record Cache(CrossingBoundary Boundary, long MinX, long MinY, long MaxX, long MaxY)
    {
        public bool Contains(Point2 p) => p.X >= MinX && p.X <= MaxX && p.Y >= MinY && p.Y <= MaxY;
    }

    /// <summary>复制一份（层时间模型从写出器的状态起算）。</summary>
    public CrossingTravel Clone() => new() { DisabledOnce = DisabledOnce, ExternalOnce = ExternalOnce, _internal = _internal, _external = _external };

    public void DisableOnce() => DisabledOnce = true;

    public void UseExternalOnce() => ExternalOnce = true;

    public void BeginVisit()
    {
        _internal = null;
        _external = null;
    }

    /// <summary>
    /// 原版 GCode::travel_to 的规划部分：开关打开、未禁用一次、位置已知时规划，然后清一次性标志（reset_once_modifiers）。
    /// 返回规划的折线（首末为起止点），不规划时为 null（直线）。<paramref name="external"/> 为原版 m_use_external_mp（裙边、brim 期间）。
    /// </summary>
    public List<Point2>? Travel(bool enabled, bool positionKnown, Point2 start, Point2 end, CrossingGeometry? layer, bool external, bool supportDest, in CrossingDetour detour, out bool usedExternalOnce)
    {
        usedExternalOnce = ExternalOnce;
        List<Point2>? result = null;
        if (enabled && !DisabledOnce && positionKnown)
        {
            result = Plan(start, end, layer, external || ExternalOnce, supportDest, detour);
        }

        DisabledOnce = false;
        ExternalOnce = false;
        return result;
    }

    /// <summary>
    /// 进塔空驶（照 Lix append_tcr2、travel_to_tower_gap）：先置"外部一次"，进塔绕行点与块起点各是一次 GCode::travel_to
    /// （第一段用外部规划，其后各段按当前层规划；零长的一段只清标志）。返回展开后的绕行点（不含块起点），交给原有的抬升写法。
    /// </summary>
    public Point2[] TowerRoute(bool positionKnown, Point2 from, Point2[] waypoints, Point2 target, CrossingGeometry? layer, bool supportLayer, in CrossingDetour detour)
    {
        ArgumentNullException.ThrowIfNull(waypoints);
        UseExternalOnce();
        var route = new List<Point2>(waypoints.Length);
        Point2 prev = from;
        for (int i = 0; i <= waypoints.Length; i++)
        {
            Point2 end = i < waypoints.Length ? waypoints[i] : target;
            List<Point2>? path = Travel(prev != end, positionKnown, prev, end, layer, false, supportLayer, detour, out _);
            for (int j = 1; path is not null && j < path.Count - 1; j++)
            {
                route.Add(path[j]);
            }

            if (i < waypoints.Length)
            {
                route.Add(end);
            }

            prev = end;
        }

        return [.. route];
    }

    /// <summary>回抽（含擦嘴）移动了位置之后的重算（原版 GCode::travel_to）：不看禁用一次与位置是否已知；上一次用了外部一次时照样按外部算。</summary>
    public List<Point2>? Replan(Point2 start, Point2 end, CrossingGeometry? layer, bool external, bool supportDest, bool usedExternalOnce, in CrossingDetour detour) =>
        Plan(start, end, layer, external || usedExternalOnce, supportDest, detour);

    private List<Point2>? Plan(Point2 start, Point2 end, CrossingGeometry? layer, bool useExternal, bool supportDest, in CrossingDetour detour)
    {
        if (layer is null)
        {
            return null;
        }

        float spacing = supportDest || !layer.HasObjectLayer ? layer.DefaultSpacing : layer.Spacing; // avoid_perimeters_inner 按当前层取周长间距
        List<Point2>? path = null;
        if (!useExternal && (supportDest || (!layer.OffsetEmpty && !layer.InsideOffset(start, end))))
        {
            CrossingBoundary current = supportDest ? layer.Support : layer.Object;
            path = Avoid(ref _internal, current, start, end, spacing);
        }
        else if (useExternal)
        {
            path = Avoid(ref _external, layer.External(supportDest || !layer.HasObjectLayer), start, end, spacing); // 去支撑路径时原版 m_layer 为支撑层
        }

        if (path is null || path.Count == 0)
        {
            return null;
        }

        // max_travel_detour_distance：绕行增加的长度超过上限时改回直线。
        if (detour.Enabled)
        {
            double direct = Length(start, end);
            double limit = detour.Percent ? direct * 0.01 * detour.Value : detour.Value * 1_000_000.0;
            if (PolylineLength(path) - direct > limit)
            {
                return null;
            }
        }

        // 相邻重合点去掉（保护点可能与起点重合）：写出时零长的第一段没有抬升可挂。
        int n = 1;
        for (int i = 1; i < path.Count; i++)
        {
            if (path[i] != path[n - 1])
            {
                path[n++] = path[i];
            }
        }

        path.RemoveRange(n, path.Count - n);
        return path.Count <= 2 ? null : path;
    }

    // 原版：缓存为空时按当前层建；起止点有一个不在缓存外包盒内时按当前层重建；建出的边界为空则结果为空（直线）。
    private static List<Point2>? Avoid(ref Cache? cache, CrossingBoundary current, Point2 start, Point2 end, float spacing)
    {
        if (cache is null || !(cache.Contains(start) && cache.Contains(end)))
        {
            cache = current.IsEmpty ? null : Build(current, start, end);
        }

        if (cache is null)
        {
            return null;
        }

        (List<Point2> path, int _) = cache.Boundary.AvoidInner(start, end, spacing);
        if (path.Count == 0)
        {
            return null;
        }

        path[0] = start;
        path[^1] = end;
        return path;
    }

    private static Cache Build(CrossingBoundary b, Point2 start, Point2 end)
    {
        (long minX, long minY, long maxX, long maxY) = b.Bounds;
        minX = Math.Min(minX, Math.Min(start.X, end.X));
        minY = Math.Min(minY, Math.Min(start.Y, end.Y));
        maxX = Math.Max(maxX, Math.Max(start.X, end.X));
        maxY = Math.Max(maxY, Math.Max(start.Y, end.Y));
        double dx = maxX - (double)minX, dy = maxY - (double)minY;
        long r = (long)Math.Floor((0.5 * Math.Sqrt((dx * dx) + (dy * dy))) + 0.5); // BoundingBox::offset(radius())：Point(double) 取整
        return new Cache(b, minX - r, minY - r, maxX + r, maxY + r);
    }

    internal static double Length(Point2 a, Point2 b)
    {
        double dx = b.X - (double)a.X, dy = b.Y - (double)a.Y;
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    internal static double PolylineLength(IReadOnlyList<Point2> path)
    {
        double len = 0;
        for (int i = 1; i < path.Count; i++)
        {
            len += Length(path[i - 1], path[i]);
        }

        return len;
    }
}

/// <summary><c>max_travel_detour_distance</c>（mm 或直线长度的百分比；0 不限）。</summary>
internal readonly record struct CrossingDetour(double Value, bool Percent)
{
    public bool Enabled => Value > 0;

    /// <summary>原版 coFloatOrPercent 的文本：数值，或数值后跟 <c>%</c>；缺键（null）为原版缺省 0。</summary>
    public static bool TryParse(string? text, out CrossingDetour detour)
    {
        detour = default;
        if (text is null)
        {
            return true;
        }

        string t = text.Trim();
        bool percent = t.EndsWith('%');
        if (percent)
        {
            t = t[..^1].TrimEnd();
        }

        if (!double.TryParse(t, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) || !double.IsFinite(v))
        {
            return false;
        }

        detour = new CrossingDetour(v, percent);
        return true;
    }
}
