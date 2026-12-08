using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region.Clipper;
using SlicerNet.Core.Geo.SegmentVoronoi;
using SlicerNet.Core.Slicing;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Pipeline.Stages;

/// <summary>
/// 逐件打印（<c>print_sequence</c> = by object）的门槛与净空检查。门槛照原版〔Lix <c>Print.cpp</c>〕：物体多于一个或首个物体实例多于一个才走逐件路径，即可打印实例多于一个；
/// 只有一个可打印实例时按逐层处理，三处支持判定都不拒。
/// </summary>
internal static class SequentialPrint
{
    /// <summary>键名。</summary>
    public const string Key = "print_sequence";

    public const string ClearanceCode = "SEQ_PRINT_CLEARANCE";

    /// <summary>原版 <c>MAX_OUTER_NOZZLE_DIAMETER</c>〔Lix <c>Print.hpp</c> 53〕，mm。</summary>
    private const float MaxOuterNozzleDiameter = 4;

    /// <summary>原版 <c>scale_(0.1)</c>：偏置弧容差。</summary>
    private const double ArcToleranceNm = 100_000;

    /// <summary>键读得出、且本盘只有一个可打印实例：照原版按逐层处理，<c>print_sequence</c> 不进支持判定。读不出时仍由各判定照旧处理。</summary>
    public static bool ActsAsByLayer(ConfigView view, SupportInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(inputs);
        return inputs.PrintableInstanceCount <= 1 && view.GetText(Key).IsOk;
    }

    /// <summary>走逐件路径：值为 by object 且可打印实例多于一个。</summary>
    public static bool Applies(ConfigView view, SupportInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(inputs);
        return inputs.PrintableInstanceCount > 1 && view.GetText(Key) is { IsOk: true } t && t.Value.Trim().Trim('"') is "by object" or "1";
    }

    /// <summary>
    /// 走逐件路径但照原版按层写出：开塔（读入时已照原版 <c>normalize_fdm_2</c> 归一，物体多于一个时已关塔）且所用耗材多于一个。原版 G-code 导出见到塔即走逐层分支〔Lix GCode.cpp〕，
    /// 总层数按逐层计；净空检查与 validate 错误照旧，模板读到的 <c>print_sequence</c> 仍为 by object。
    /// </summary>
    public static bool TowerByLayer(ConfigView view, SupportInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(inputs);
        return Applies(view, inputs) && inputs.UsedFilamentsAll.Count > 1
            && view.GetText("enable_prime_tower") is { IsOk: true } t && t.Value.Trim() == "1";
    }

    /// <summary>
    /// 逐件写出的范围：走逐件路径时只剩原版 validate 拒切的两项判 <c>PRINT_SEQUENCE_BY_OBJECT.slc</c>（回退）：平滑延时摄影或开缠绕检测，键读不出时同样判。
    /// 多耗材、筏、<c>printing_by_object_gcode</c>、<c>time_lapse_gcode</c> 不再判。
    /// </summary>
    public static void JudgeScope(ConfigView view, SupportInputs inputs, List<SupportReason> reasons)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(reasons);
        const string code = "PRINT_SEQUENCE_BY_OBJECT.slc";
        if (view.GetText("timelapse_type") is not { IsOk: true } lapse || lapse.Value.Trim() is not ("0" or "traditional"))
        {
            reasons.Add(SupportRuleEval.Config(Key, "by object (smooth timelapse)", code));
        }

        if (view.GetText("enable_wrapping_detection") is not { IsOk: true } wrap || wrap.Value.Trim() != "0")
        {
            reasons.Add(SupportRuleEval.Config(Key, "by object (wrapping detection)", code));
        }
    }

    /// <summary>
    /// 净空检查 <c>sequential_print_clearance_valid</c>〔Lix Print.cpp〕，命中时向 <paramref name="reasons"/> 加一条 R2 原因，值为原版消息原文（多条以换行相连）。
    /// <paramref name="view"/> 为 P7t 同一声明的视图，<paramref name="objectViews"/> 为各物体所在表项的视图（裙边线宽取第一个物体的 <c>line_width</c> 与 <c>support_filament</c>）。
    /// 键读不出时不判，返回 false，由调用方判 <c>PRINT_SEQUENCE_BY_OBJECT.slc</c>；判过时返回 true。
    /// 只看 <paramref name="printable"/> 标为可打印的实例（原版不可打印实例不建 PrintInstance；全不可打印的物体也不建 PrintObject）。
    /// </summary>
    public static bool CheckClearance(ConfigView view, IReadOnlyDictionary<int, ConfigView>? objectViews, ObjectTable objects, IReadOnlyList<IReadOnlyList<bool>> printable, List<SupportReason> reasons)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(printable);
        ArgumentNullException.ThrowIfNull(reasons);
        if (Mm(view, "extruder_clearance_radius") is not double radius
            || Mm(view, "extruder_clearance_height_to_lid") is not double lid
            || Mm(view, "extruder_clearance_height_to_rod") is not double rod
            || Mm(view, "printable_height") is not double printableHeight
            || Mm(view, "nozzle_height") is not double nozzleHeight
            || ObjectSkirtOffset(view, objectViews, objects, printable, radius, nozzleHeight) is not float skirtOffset)
        {
            return false;
        }

        // 原版 is_all_objects_are_short：每个物体 height() < scale_(nozzle_height)（height 取第一个实例的包围盒高）。
        bool allShort = AllShort(objects, printable, nozzleHeight);

        float distance = allShort
            ? (float)((Math.Max(0.5f * MaxOuterNozzleDiameter, skirtOffset) - 0.1) * 1e6)
            : (float)((0.5 * radius + skirtOffset - 0.1) * 1e6);

        List<List<C1.IntPoint>> exclude = ExcludeArea(view);
        var messages = new List<string>();
        var others = new List<List<C1.IntPoint>>();
        var placed = new List<(ObjectInfo Object, List<C1.IntPoint> Hull)>();

        // 水平：物体次序、实例次序；偏置凸包与此前全部偏置凸包相交即"太近"，每个实例命中一次即停。
        foreach (ObjectInfo obj in objects.Objects)
        {
            foreach (ObjectInstanceInfo inst in obj.Instances)
            {
                if (!IsPrintable(printable, obj, inst.Instance.Value))
                {
                    continue;
                }

                List<C1.IntPoint> raw = BedPath(inst.ConvexHull, objects.Translation);
                List<List<C1.IntPoint>> grown = Clipper1Ops.RawOffset([raw], distance, C1.JoinType.jtRound, ArcToleranceNm);
                List<C1.IntPoint> hull = grown.Count > 0 ? grown[0] : [];
                if (exclude.Count > 0 && Clipper1Ops.Boolean(C1.ClipType.ctIntersection, exclude, [raw]).Count > 0)
                {
                    messages.Add(obj.Name + " is too close to exclusion area. There may be collisions when printing.");
                }

                foreach (List<C1.IntPoint> other in others)
                {
                    if (hull.Count > 0 && other.Count > 0 && Clipper1Ops.Boolean(C1.ClipType.ctIntersection, [other], [hull]).Count > 0)
                    {
                        messages.Add(obj.Name + " is too close to others, and collisions may be caused.");
                        break;
                    }
                }

                placed.Add((obj, hull));
                others.Add(hull);
            }
        }

        // 竖直：按物体序号排（本表已按物体序号，同一物体按实例次序）。最后一个实例可到 printable_height，其余到 height_to_lid；
        // 其包围盒（偏置凸包包围盒向内缩 0.5·radius + skirt_off）的 Y 区间与任一后打实例的偏置凸包包围盒 Y 区间严格重叠时降到 height_to_rod。
        // 原版高度按 scale_ 后比较，物体高取第一个实例（max_z）。
        long shrink = MedialAxisGeometry.RoundHalfAway((0.5 * radius + skirtOffset) * 1e6);
        for (int k = 0; k < placed.Count; k++)
        {
            (long y1, long y2) = YRange(placed[k].Hull);
            y1 += shrink;
            y2 -= shrink;
            double allowed = k == placed.Count - 1 ? printableHeight * 1e6 : lid * 1e6;
            for (int i = k + 1; i < placed.Count; i++)
            {
                (long p1, long p2) = YRange(placed[i].Hull);
                if (Math.Min(y2, p2) - Math.Max(y1, p1) > 0)
                {
                    allowed = rod * 1e6;
                    break;
                }
            }

            if (allowed < ObjectHeightNm(placed[k].Object))
            {
                messages.Add(placed[k].Object.Name + " is too tall, and collisions will be caused.");
            }
        }

        if (messages.Count > 0)
        {
            reasons.Add(SupportReason.Of("model", ClearanceCode, string.Join("\n", messages), ClearanceCode) with
            {
                Hint = SafetyHints.Build(SafetyHints.SeqPrintClearance, new Dictionary<string, string>()),
            });
        }

        return true;
    }

    /// <summary>
    /// <c>Print::object_skirt_offset</c>〔Lix <c>Print.cpp</c>；<c>skirt_flow</c>〕，与摆放的同名移植（<c>ModelArrangeEdit</c>）同一算法：
    /// 逐物体裙边（圈数 &gt; 0）时裙边对物体避让的额外偏移，否则 0；单精度。读不出返回 null。
    /// </summary>
    private static float? ObjectSkirtOffset(ConfigView view, IReadOnlyDictionary<int, ConfigView>? objectViews, ObjectTable objects, IReadOnlyList<IReadOnlyList<bool>> printable, double radius, double nozzleHeight)
    {
        if (view.GetInt("skirt_loops") is not { IsOk: true } loopsRead || view.GetText("skirt_type") is not { IsOk: true } type)
        {
            return null;
        }

        int loops = loopsRead.Value;
        if (loops == 0 || type.Value.Trim().Trim('"') != "perobject" || objects.Objects.Length == 0)
        {
            return 0;
        }

        if (Elements(view, "max_layer_height") is not double[] maxLayer || Elements(view, "nozzle_diameter") is not double[] nozzles
            || view.GetText("initial_layer_line_width") is not { IsOk: true } firstWidthText
            || Mm(view, "skirt_distance") is not double distanceMm || Mm(view, "skirt_height") is not double skirtHeight
            || Mm(view, "initial_layer_print_height") is not double firstLayer || view.GetText("draft_shield") is not { IsOk: true } shieldText)
        {
            return null;
        }

        float maxLayerHeight = 0;
        for (int k = 0; k < maxLayer.Length; k++)
        {
            maxLayerHeight = k == 0 ? (float)maxLayer[k] : Math.Max(maxLayerHeight, (float)maxLayer[k]);
        }

        string[] firstWidths = SupportRuleEval.Elements(firstWidthText.Value);
        float lineWidth = 0;
        for (int head = 0; head < nozzles.Length; head++)
        {
            if (WidthAt(firstWidths, head) is not (double value, bool percent))
            {
                return null;
            }

            lineWidth = Math.Max(lineWidth, (float)(percent ? value * nozzles[head] / 100 : value));
        }

        // skirt_flow：列取第一个物体的支撑耗材（0 按第 0 列）；首层线宽 ≤ 0 时取第一个物体的 line_width，仍 ≤ 0 时自动 1.125 × 喷嘴。
        // 第一个物体指第一个 PrintObject，即第一个有可打印实例的物体。
        ConfigView first = view;
        foreach (ObjectInfo obj in objects.Objects)
        {
            if (HasPrintable(printable, obj))
            {
                first = objectViews is not null && objectViews.TryGetValue(obj.Index.Value, out ConfigView? v) ? v : view;
                break;
            }
        }
        int supportFilament = first.GetInt("support_filament") is { IsOk: true } sf ? sf.Value : 0;
        int column = supportFilament >= 1 && supportFilament - 1 < nozzles.Length ? supportFilament - 1 : 0;
        if (WidthAt(firstWidths, column) is not (double wv, bool wp))
        {
            return null;
        }

        if (!wp && wv <= 0)
        {
            if (first.GetText("line_width") is not { IsOk: true } lw || WidthAt(SupportRuleEval.Elements(lw.Value), column) is not (double lv, bool lp))
            {
                return null;
            }

            (wv, wp) = (lv, lp);
        }

        float nozzle = nozzles.Length == 0 ? 0.4f : (float)(supportFilament - 1 >= 0 && supportFilament - 1 < nozzles.Length ? nozzles[supportFilament - 1] : nozzles[0]);
        float width = !wp && wv <= 0 ? 1.125f * nozzle : (float)(wp ? wv * nozzle / 100 : wv);
        float height = (float)firstLayer;
        float spacing = width - (height * (float)(1.0 - (0.25 * Math.PI)));
        float skirtWidth = width + ((loops - 1) * spacing);
        float distance = (float)distanceMm;
        bool shield = shieldText.Value.Trim().Trim('"') == "enabled";
        bool allShort = AllShort(objects, printable, nozzleHeight);

        if (allShort)
        {
            return distance + skirtWidth;
        }

        if (shield || (float)skirtHeight * maxLayerHeight > nozzleHeight)
        {
            return distance + lineWidth;
        }

        if (distance + skirtWidth > (float)radius / 2)
        {
            return distance + skirtWidth - ((float)radius / 2);
        }

        return 0;
    }

    /// <summary>物体高（原版 <c>PrintObject::max_z</c> / <c>height()</c>：第一个实例；ObjectHeightNm 为 max_z，ObjectFullHeightNm 为 height()）；没有高度时按 0。</summary>
    // 原版 is_all_objects_are_short：每个 PrintObject（至少一个可打印实例的物体）height() < scale_(nozzle_height)。
    private static bool AllShort(ObjectTable objects, IReadOnlyList<IReadOnlyList<bool>> printable, double nozzleHeight)
    {
        bool allShort = true;
        foreach (ObjectInfo obj in objects.Objects)
        {
            allShort &= !HasPrintable(printable, obj) || ObjectFullHeightNm(obj) < nozzleHeight * 1e6;
        }

        return allShort;
    }

    private static bool HasPrintable(IReadOnlyList<IReadOnlyList<bool>> printable, ObjectInfo obj)
    {
        for (int i = 0; i < obj.Instances.Length; i++)
        {
            if (IsPrintable(printable, obj, i))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPrintable(IReadOnlyList<IReadOnlyList<bool>> printable, ObjectInfo obj, int instance)
    {
        int o = obj.Index.Value;
        return o >= printable.Count || instance >= printable[o].Count || printable[o][instance];
    }

    private static long ObjectHeightNm(ObjectInfo obj) => obj.Instances.Length > 0 && obj.Instances[0].PlanHeightNm is long h ? h : 0;

    // 原版 height() = m_size.z()，物体全高，含沉入床面以下的部分（Print.hpp）。
    private static long ObjectFullHeightNm(ObjectInfo obj) => obj.Instances.Length > 0 && obj.Instances[0].HeightNm is long h ? h + obj.Instances[0].BelowBedNm : 0;

    /// <summary>实例凸包换到热床坐标，作 Clipper1 路径（原版凸包平移到盘上的位置，与床排除区同一坐标）。</summary>
    private static List<C1.IntPoint> BedPath(ReadOnlySpan<Point2> hull, TaskTranslation translation)
    {
        var path = new List<C1.IntPoint>(hull.Length);
        foreach (Point2 p in hull)
        {
            Point2 b = translation.ToBed(p);
            path.Add(new C1.IntPoint(b.X, b.Y));
        }

        return path;
    }

    /// <summary>路径的 Y 区间；空路径为 (0, 0)。</summary>
    private static (long Min, long Max) YRange(List<C1.IntPoint> path)
    {
        if (path.Count == 0)
        {
            return (0, 0);
        }

        long min = long.MaxValue, max = long.MinValue;
        foreach (C1.IntPoint p in path)
        {
            min = Math.Min(min, p.Y);
            max = Math.Max(max, p.Y);
        }

        return (min, max);
    }

    /// <summary>原版 <c>get_bed_excluded_area</c>〔Lix <c>PrintConfig.cpp</c>〕：全部点（mm × 10⁶ 取整）成一个多边形，转为逆时针。读不出或少于 3 点时为空。</summary>
    internal static List<List<C1.IntPoint>> ExcludeArea(ConfigView view)
    {
        if (view.GetText("bed_exclude_area") is not { IsOk: true } t)
        {
            return [];
        }

        var path = new List<C1.IntPoint>();
        foreach (string e in t.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] xy = e.Trim('"').Split('x');
            if (xy.Length != 2
                || !double.TryParse(xy[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double x)
                || !double.TryParse(xy[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double y))
            {
                return [];
            }

            path.Add(new C1.IntPoint(MedialAxisGeometry.RoundHalfAway(x * 1e6), MedialAxisGeometry.RoundHalfAway(y * 1e6)));
        }

        if (path.Count < 3)
        {
            return [];
        }

        if (!C1.Clipper.Orientation(path))
        {
            path.Reverse();
        }

        return [path];
    }

    /// <summary>键的首个元素按 mm 读（原版 double）；读不出或不是有限数为 null。</summary>
    private static double? Mm(ConfigView view, string key) =>
        Elements(view, key) is [double v, ..] ? v : null;

    /// <summary>键的全部元素按数读；任一元素不是有限数为 null。</summary>
    private static double[]? Elements(ConfigView view, string key)
    {
        if (view.GetText(key) is not { IsOk: true } t)
        {
            return null;
        }

        string[] el = SupportRuleEval.Elements(t.Value);
        var values = new double[el.Length];
        for (int i = 0; i < el.Length; i++)
        {
            if (!double.TryParse(el[i].Trim().Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]) || !double.IsFinite(values[i]))
            {
                return null;
            }
        }

        return values.Length == 0 ? null : values;
    }

    /// <summary>浮点或百分比的逐头列（原版 <c>Flow::width_at</c>：越出元素个数取第 0 个）。</summary>
    private static (double Value, bool Percent)? WidthAt(string[] elements, int head)
    {
        if (elements.Length == 0)
        {
            return null;
        }

        string e = elements[head < elements.Length ? head : 0].Trim().Trim('"');
        bool percent = e.EndsWith('%');
        return double.TryParse(percent ? e[..^1] : e, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v) ? (v, percent) : null;
    }
}
