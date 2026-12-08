using System;
using System.Collections.Generic;
using System.Numerics;
using SlicerNet.Core.Config;
using SlicerNet.Core.Paths;
using SlicerNet.Core.ToolChange.Type1;

namespace SlicerNet.Core.ToolChange;

/// <summary>
/// type1 塔的组装（<see cref="Type1TowerInputs"/>、<see cref="IType1Ordering"/>、<see cref="Type1WriteInput"/>）。
/// 照原版 <c>Print::_make_wipe_tower</c> type1 一支〔Lix 3bd21e04 Print.cpp〕：用 P7t 已排好的逐层工具表（type1 次序由
/// <see cref="ToolOrderSettings.Type1SortMatrix"/> 求得）喂 <see cref="Type1Planning.Build"/>，塔体由 <see cref="Type1Tower.Generate"/> 生成，
/// 写出所需的量照 <c>WipeTowerIntegration</c> 构造参数取〔GCode.hpp〕。
/// </summary>
public sealed partial class ToolchangePlanStage
{
    /// <summary>type1 组装另读的键（文本读取）：加速度四键、首层流量、z 偏移、耗材类型（TPU）〔Print.cpp；GCode.hpp〕。</summary>
    internal static readonly IReadOnlyList<string> Type1AssemblyKeys =
    [
        "default_acceleration", "initial_layer_acceleration", "travel_acceleration", "initial_layer_travel_acceleration",
        "first_layer_flow_ratio", "set_other_flow_ratios", "z_offset", "extruder_offset", "filament_map", "single_extruder_multi_material",
    ];

    /// <summary><c>wipe_tower_type</c> = type1（文本，去引号与空白）。</summary>
    internal static bool IsType1(ConfigView view) =>
        view.GetText("wipe_tower_type") is { IsOk: true } r && r.Value.Trim().Trim('"') == "type1";

    /// <summary>组装并生成 type1 塔：<paramref name="planned"/> 没有塔层时为 null（原版 <c>has_wipe_tower()</c> 为假即不出塔）。</summary>
    internal Type1WriteInput? BuildType1Tower(ToolchangePlan planned, ToolChangeSettings settings, int usedFilamentCount)
    {
        ArgumentNullException.ThrowIfNull(planned);
        ArgumentNullException.ThrowIfNull(settings);
        Type1Ordering ordering = Type1Ordering.Of(planned);
        if (!ordering.AnyTower)
        {
            return null;
        }

        Type1Flush flush = Type1Flush(_view) ?? throw new InvalidOperationException("type1 tower without the type1 flush table");
        Dictionary<int, int> heads = HeadsOf(planned);
        int HeadOf(int filament) => heads.TryGetValue(filament, out int h) ? h
            : _view.GetFilamentInt("filament_map", filament, 0) is { IsOk: true } m && m.Value >= 1 ? m.Value - 1 : 0;

        // 原版 get_nozzle_for_filament：U1 每头一个喷嘴，喷嘴组号 = 头号；按耗材固定（同一作业内不随层变）。
        (int NozzleGroup, int Extruder)? Nozzle(int filament, int layer) => filament < 0 ? null : (HeadOf(filament), HeadOf(filament));

        bool smooth = Text("timelapse_type") is "1" or "smooth";
        Type1PlanSequence seq = Type1Planning.Build(
            ordering.Layers, ordering.FirstFilament, flush, Nozzle,
            // 冲进物体的扣减（原版 mark_wiping_extrusions）：type1 另算的部分暂按不扣（冲刷全量进塔，偏多不偏少）。
            static (_, _, _, volume) => volume,
            WrappingOn(_view) || smooth);

        int filamentCount = Elements("filament_colour").Length;
        var categories = new int[filamentCount];
        for (int f = 0; f < filamentCount; f++)
        {
            categories[f] = (int)NumberAt("filament_adhesiveness_category", f, 0);
        }

        bool hasTpu = false;
        foreach (int f in ordering.AllFilaments)
        {
            hasTpu |= string.Equals(TextAt("filament_type", f).Trim('"'), "TPU", StringComparison.OrdinalIgnoreCase); // 原版 has_tpu_filament
        }

        int extruders = Math.Max(1, Elements("nozzle_diameter").Length);
        WipeTowerPosition.Reading position = WipeTowerPosition.Read(_view);
        var inputs = new Type1TowerInputs
        {
            PlateIndex = position.X.Element.Index,
            FirstFilament = ordering.FirstFilament,
            MaxPrintZ = ordering.Layers.Count == 0 ? 0f : ordering.Layers[^1].PrintZ,
            AllFilaments = ordering.AllFilaments,
            UsedFilamentIds = seq.UsedFilamentIds,
            Categories = categories,
            NozzleForFilament = Nozzle,
            DefaultAcceleration = Numbers("default_acceleration"),
            FirstLayerAcceleration = Numbers("initial_layer_acceleration"),
            TravelAcceleration = Numbers("travel_acceleration"),
            FirstLayerTravelAcceleration = FirstLayerTravelAccelerations(),
            // 原版 set_other_flow_ratios ? first_layer_flow_ratio : 1。
            FirstLayerFlowRatio = Bool("set_other_flow_ratios") ? (float)NumberAt("first_layer_flow_ratio", 0, 1) : 1f,
            HasTpu = hasTpu,
            // 原版 get_extruder_shared_printable_polygon()：只在 has_filament_switcher 时用到（PETG 预挤偏移夹取），U1 无此键、恒为假，不求。
            SharedBed = [],
            ExtruderCount = extruders,
            SupportDynamicNozzleMap = false, // U1 每头一个喷嘴，没有动态喷嘴映射
            LastLayerNoFill = seq.LastLayerNoFill,
        };

        Type1TowerOutput tower = Type1Tower.Generate(_view, inputs, seq.Calls);
        var offsets = new Vector2[filamentCount];
        for (int f = 0; f < filamentCount; f++)
        {
            offsets[f] = ExtruderOffset(HeadOf(f));
        }

        return new Type1WriteInput
        {
            Tower = tower,
            Ordering = ordering,
            Position = new Vector2((float)(settings.WipeTowerXMm ?? position.X.Mm ?? 0), (float)(settings.WipeTowerYMm ?? position.Y.Mm ?? 0)),
            RotationDeg = (float)RotationDeg(_view),
            SingleExtruderMultiMaterial = Bool("single_extruder_multi_material"),
            EnableTimelapsePrint = smooth,
            // 原版：缠绕检测开、禁区多于 2 点、且只用不多于 1 种耗材〔GCode.hpp〕。
            EnableWrappingDetection = WrappingForcesTowerOf(_view) && usedFilamentCount <= 1,
            SparseLayersSkipped = SparseLayersSkippedOf(_view),
            SparseLayersCombined = SparseLayersCombinedOf(_view),
            ZOffset = (float)NumberAt("z_offset", 0, 0),
            ExtruderOffsets = offsets,
            ExtruderCount = extruders,
            PrimeTowerSkipPoints = PrimeSwitchOn(_view, "prime_tower_skip_points"),
            EnableTowerInterfaceFeatures = PrimeSwitchOn(_view, "enable_tower_interface_features"),
        };

        string Text(string key) => _view.GetText(key) is { IsOk: true } r ? r.Value.Trim() : string.Empty;
        string[] Elements(string key) => Text(key) is { Length: > 0 } t ? Pipeline.Stages.SupportRuleEval.Elements(t) : [];
        string TextAt(string key, int i) => Elements(key) is { Length: > 0 } e ? e[i < e.Length ? i : 0] : string.Empty;
        double NumberAt(string key, int i, double fallback) =>
            ConfigNumber.TryParseDouble(TextAt(key, i).TrimEnd('%'), out double v) ? v : fallback;
        bool Bool(string key) => Text(key) is "1" or "true";
        double[] Numbers(string key)
        {
            string[] e = Elements(key);
            var v = new double[e.Length];
            for (int i = 0; i < e.Length; i++)
            {
                v[i] = ConfigNumber.TryParseDouble(e[i], out double d) ? d : 0;
            }

            return v;
        }

        // initial_layer_travel_acceleration 为 FloatOrPercent，百分比按同列 travel_acceleration 求绝对值〔Print.cpp get_abs_value_at〕。
        double[] FirstLayerTravelAccelerations()
        {
            string[] e = Elements("initial_layer_travel_acceleration");
            double[] travel = Numbers("travel_acceleration");
            var v = new double[e.Length];
            for (int i = 0; i < e.Length; i++)
            {
                bool percent = e[i].EndsWith('%');
                double d = ConfigNumber.TryParseDouble(percent ? e[i].AsSpan(0, e[i].Length - 1) : e[i], out double x) ? x : 0;
                v[i] = percent ? d / 100 * (travel.Length == 0 ? 0 : travel[i < travel.Length ? i : 0]) : d;
            }

            return v;
        }

        Vector2 ExtruderOffset(int head)
        {
            string t = TextAt("extruder_offset", head);
            int x = t.IndexOf('x', StringComparison.OrdinalIgnoreCase);
            return x > 0 && ConfigNumber.TryParseDouble(t.AsSpan(0, x), out double ox) && ConfigNumber.TryParseDouble(t.AsSpan(x + 1), out double oy)
                ? new Vector2((float)ox, (float)oy) : Vector2.Zero;
        }
    }

    /// <summary>各耗材所在头：取路径块上的头号（首次出现）。</summary>
    private static Dictionary<int, int> HeadsOf(ToolchangePlan planned)
    {
        var heads = new Dictionary<int, int>();
        foreach (PlannedLayer pl in planned.Layers)
        {
            foreach (ToolBlock b in pl.Layer.Blocks)
            {
                heads.TryAdd(b.Filament.Value, b.Tool.Value);
            }
        }

        foreach (ToolchangeEvent e in planned.Events)
        {
            if (e.ToTool is { } t)
            {
                heads.TryAdd(e.To.Value, t.Value);
            }
        }

        return heads;
    }

    /// <summary>
    /// type1 塔首层占地点〔Lix 3bd21e04 Print.cpp first_layer_wipe_tower_corners〕：外框（<c>bbx</c>，含 brim）平移肋偏移后的四角（前 4 点，依次），
    /// 加锥包络 40 点（半径 = 锥底半径 + 塔 brim 宽）；按 <c>wipe_tower_rotation_angle</c> 绕原点旋转后加塔位，换任务坐标。
    /// </summary>
    internal static List<Geo.Point2> Type1TowerHullPoints(Type1.Type1WriteInput t1, long primeTowerWidthNm, double coneAngleDeg, Slicing.TaskTranslation tr)
    {
        (float bx0, float by0, float bx1, float by1) = t1.Tower.Bbx;
        double width = bx1 - bx0, depth = by1 - by0;
        double x0 = bx0 + t1.Tower.RibOffset.X, y0 = by0 + t1.Tower.RibOffset.Y;
        var pts = new List<(double X, double Y)> { (x0, y0), (x0 + width, y0), (x0 + width, y0 + depth), (x0, y0 + depth) };
        double cx = (x0 + x0 + width) / 2, cy = (y0 + y0 + depth) / 2;
        double height = 0;
        foreach (IReadOnlyList<Type1.Type1ToolChangeResult> layer in t1.Tower.Layers)
        {
            foreach (Type1.Type1ToolChangeResult tcr in layer)
            {
                height = Math.Max(height, tcr.PrintZ);
            }
        }

        (double coneR, double kx) = SkirtPlanner.ConeBase(primeTowerWidthNm, height, t1.Tower.Depth, coneAngleDeg);
        double r = coneR + t1.Tower.BrimWidthReal;
        for (double a = 0; a < 2 * Math.PI; a += Math.PI / 20)
        {
            pts.Add((cx + (r * Math.Cos(a) / kx), cy + (r * Math.Sin(a))));
        }

        double rad = t1.RotationDeg * Math.PI / 180.0, cos = Math.Cos(rad), sin = Math.Sin(rad);
        var result = new List<Geo.Point2>(pts.Count);
        foreach ((double px, double py) in pts)
        {
            double qx = (px * cos) - (py * sin) + t1.Position.X, qy = (px * sin) + (py * cos) + t1.Position.Y;
            result.Add(tr.ToInternal(new Geo.Point2(T1Nm(qx), T1Nm(qy))));
        }

        return result;

        static long T1Nm(double mm)
        {
            Numerics.ConversionResult c = Numerics.LengthConversion.FromMm(mm);
            return c.IsOk ? c.Value : throw new InvalidOperationException("type1 tower hull point out of range");
        }
    }

    /// <summary>
    /// type1 塔占地外缘：塔外框（原版 <c>get_bbx()</c>，含 brim）四角经写出同一变换（塔位、旋转、肋偏移，<see cref="GCode.Type1TowerText.TransformWtPt"/>）后的
    /// 轴对齐包围盒，换任务坐标；小端向下、大端向上取整到 nm（保守）。
    /// </summary>
    internal static RectNm Type1FootprintEdge(Type1.Type1WriteInput t1, Slicing.TaskTranslation tr)
    {
        float alpha = t1.RotationDeg / 180f * MathF.PI;
        (float minX, float minY, float maxX, float maxY) = t1.Tower.Bbx;
        System.Numerics.Vector2[] corners = [new(minX, minY), new(maxX, minY), new(maxX, maxY), new(minX, maxY)];
        long x0 = long.MaxValue, y0 = long.MaxValue, x1 = long.MinValue, y1 = long.MinValue;
        foreach (System.Numerics.Vector2 c in corners)
        {
            System.Numerics.Vector2 p = GCode.Type1TowerText.TransformWtPt(c, alpha, t1.Position, t1.Tower.RibOffset);
            Geo.Point2 lo = tr.ToInternal(new Geo.Point2((long)Math.Floor(p.X * 1e6), (long)Math.Floor(p.Y * 1e6)));
            Geo.Point2 hi = tr.ToInternal(new Geo.Point2((long)Math.Ceiling(p.X * 1e6), (long)Math.Ceiling(p.Y * 1e6)));
            x0 = Math.Min(x0, lo.X);
            y0 = Math.Min(y0, lo.Y);
            x1 = Math.Max(x1, hi.X);
            y1 = Math.Max(y1, hi.Y);
        }

        return new RectNm(x0, y0, x1, y1);
    }

    /// <summary>
    /// 原版 <c>ToolOrdering</c> 中塔用到的字段，取自 P7t 已排好的逐层块次序〔ToolOrdering.cpp 的 fill_wipe_tower_partitions、wipe_tower_layer_height、
    /// collect_extruder_statistics（prime_multi_material = false）〕。层号即输出层号（OrderingLayerIdx）。
    /// </summary>
    internal sealed class Type1Ordering : IType1Ordering
    {
        private Type1Ordering(IReadOnlyList<Type1LayerTools> layers, int first, IReadOnlyList<int> all, bool anyTower)
        {
            Layers = layers;
            FirstFilament = first;
            AllFilaments = all;
            AnyTower = anyTower;
        }

        public IReadOnlyList<Type1LayerTools> Layers { get; }

        public int FirstFilament { get; }

        public IReadOnlyList<int> AllFilaments { get; }

        /// <summary>原版 <c>has_wipe_tower()</c>：有塔层。</summary>
        public bool AnyTower { get; }

        public static Type1Ordering Of(ToolchangePlan planned)
        {
            ArgumentNullException.ThrowIfNull(planned);
            int n = planned.Layers.Length;
            var filaments = new List<int>[n];
            var tower = new bool[n];
            var all = new SortedSet<int>();
            int first = -1;
            for (int j = 0; j < n; j++)
            {
                PlannedLayer pl = planned.Layers[j];
                var fs = new List<int>();
                foreach (ToolBlock b in pl.Layer.Blocks)
                {
                    if (!fs.Contains(b.Filament.Value))
                    {
                        fs.Add(b.Filament.Value);
                    }

                    all.Add(b.Filament.Value);
                }

                if (first < 0 && fs.Count > 0)
                {
                    first = fs[0]; // first_extruder()：首个非空层的首位（prime_multi_material = false）
                }

                foreach (LayerStep s in pl.Steps)
                {
                    tower[j] |= s.Kind == LayerStepKind.TowerClosure
                        || (s.Kind == LayerStepKind.Toolchange && planned.Events[s.Index].Dest == PurgeDest.Tower);
                }

                filaments[j] = fs;
            }

            // 每层最少换刀数（按旋转后的链），再自上而下传播〔ToolOrdering.cpp〕。
            var partitions = new int[n];
            int last = -1;
            for (int j = 0; j < n; j++)
            {
                partitions[j] = filaments[j].Count;
                if (filaments[j].Count > 0)
                {
                    int[] chain = Type1Planning.Rotate(filaments[j], last);
                    if (last < 0 || last == chain[0])
                    {
                        partitions[j]--;
                    }

                    last = chain[^1];
                }
            }

            for (int j = n - 2; j >= 0; j--)
            {
                partitions[j] = Math.Max(partitions[j + 1], partitions[j]);
            }

            var layers = new Type1LayerTools[n];
            double lastTowerZ = 0;   // coordf_t：层高按双精度相减，到塔调用处才转 float〔ToolOrdering.cpp；Print.cpp〕
            bool any = false;
            for (int j = 0; j < n; j++)
            {
                double z = planned.Layers[j].Layer.ZNm / 1e6;
                double h = 0;
                if (tower[j])
                {
                    h = z - lastTowerZ;
                    lastTowerZ = z;
                    any = true;
                }

                layers[j] = new Type1LayerTools((float)z, (float)h, filaments[j], tower[j], partitions[j]);
            }

            return new Type1Ordering(layers, Math.Max(first, 0), [.. all], any);
        }
    }
}
