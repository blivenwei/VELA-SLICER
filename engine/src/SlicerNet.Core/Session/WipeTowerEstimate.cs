using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text.Json;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region.Clipper;
using SlicerNet.Core.Geo.Triangulation;
using SlicerNet.Core.ToolChange;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Session;

/// <summary>擦料塔占位的估算结果。<see cref="Visible"/> 为 false 时只有 <see cref="Reason"/>。</summary>
public sealed record WipeTowerPlacement
{
    public required bool Visible { get; init; }

    public string? Reason { get; init; }

    public float X { get; init; }

    public float Y { get; init; }

    public double ConfigX { get; init; }

    public double ConfigY { get; init; }

    public double Width { get; init; }

    public double Depth { get; init; }

    public double Height { get; init; }

    public double BrimWidth { get; init; }

    public float Margin { get; init; }

    public double Rotation { get; init; }

    public IReadOnlyList<int> Filaments { get; init; } = [];

    public float PlateWidth { get; init; }

    public float PlateDepth { get; init; }

    /// <summary>塔位向量 <c>wipe_tower_x/y</c> 里本盘那一项的下标（拖动写回用）：模型模式为盘号，工程为该盘的文件序号。</summary>
    public int Plate { get; init; }

    /// <summary>brim 占位板：顶点（x, y, z 平铺，塔局部 mm）与三角形下标；brim 宽 ≤ 0 时为 null（应答 <c>{}</c>）。</summary>
    public (float[] Vertices, int[] Indices)? Brim { get; init; }

    /// <summary>自动摆塔的位置（D-TWC-011），请求带了 <c>optimalSpacing</c> 且算得出时才有。</summary>
    public WipeTowerOptimalCorner? Optimal { get; init; }
}

/// <summary>
/// Prepare 视图的擦料塔占位估算（照 RC2 的 <c>estimate_wipe_tower</c> / <c>clamp_wipe_tower</c>，只读参考）。
/// 只读：配置覆盖只叠在副本上，不改会话。按盘求（D-TWC-010，照官方 2.4.1 <c>GLCanvas3D::reload_scene</c> 逐盘画塔）：床盒为盘原点处的床，
/// 只算该盘实例，盘配置叠在副本上，塔位取 <c>wipe_tower_x/y[plate]</c>（越界取第 0 项，同切片）；应答坐标为盘内坐标。占地估算与夹取复用管线的 <see cref="TowerEstimate"/>（Type2、非 SEMM 一支）。
/// 已知差异：<c>printer_model</c> 以 "Bambu Lab" 开头的 Type1 塔仍按 Type2 估算；混色虚拟耗材不展开为物理耗材；
/// 按头首选层高（<c>extruder_layer_height</c>）不参与层高；支撑耗材为 0 而按材料挑选的不计；盘自定义 G-code 换料不计（会话不存）。
/// </summary>
public static class WipeTowerEstimate
{
    private const double ScalingFactor = 0.000001;

    private const double Epsilon = 1e-4;

    /// <summary>把请求的 <c>configuration</c> 叠到 <paramref name="current"/> 的副本上（逐键规则同 configure，<c>inherits</c> / <c>includes</c>
    /// 略过，同原版）。没有可叠的键时返回原配置。</summary>
    public static ConfigPatchResult Overlay(SessionConfig current, JsonElement configuration)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (configuration.ValueKind != JsonValueKind.Object)
        {
            return new(null, "InvalidArgument", "configuration must be a JSON object");
        }

        var buffer = new ArrayBufferWriter<byte>();
        int kept = 0;
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            foreach (JsonProperty p in configuration.EnumerateObject())
            {
                if (p.Name is "inherits" or "includes")
                {
                    if (p.Value.ValueKind != JsonValueKind.String)
                    {
                        return new(null, "ConfigurationInvalid", "Option values must be native serialized strings");
                    }

                    continue;
                }

                p.WriteTo(w);
                kept++;
            }

            w.WriteEndObject();
        }

        if (kept == 0)
        {
            return new(current, "Success", null);
        }

        using JsonDocument doc = JsonDocument.Parse(buffer.WrittenMemory);
        return SessionConfig.ApplyPatch(current, doc.RootElement);
    }

    /// <summary>请求字段 <c>optimalSpacing</c> 合法：0–1000 的有限数（mm）。</summary>
    public static bool IsOptimalSpacing(JsonElement e) => e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out double v) && v is >= 0 and <= 1000;

    /// <summary>
    /// 估算。<paramref name="cfg"/> 为已叠好请求覆盖的配置；<paramref name="x"/>、<paramref name="y"/> 为提议的塔体角点（盘内坐标，缺省取 <c>wipe_tower_x/y[plate]</c>）。
    /// <paramref name="plate"/> 为模型模式的盘号（盘布局同场景摘要 <c>plates</c>）；工程的派生状态（无盘记录、已平移到原点 0、塔位向量已收窄）用 0，
    /// 另以 <paramref name="vectorIndex"/> 报告写回下标。盘号不小于盘数时抛 <see cref="ArgumentOutOfRangeException"/>。
    /// 不可见原因按次序：noFilaments、disabled、singleFilament、noPlate、byObject、emptyPlate、noTower、noPosition。
    /// <paramref name="optimalSpacing"/>（零件间距，mm）给出时另求自动摆塔的位置 <see cref="WipeTowerPlacement.Optimal"/>（D-TWC-011）。
    /// </summary>
    public static WipeTowerPlacement Estimate(DocumentState s, SessionConfig cfg, double? x, double? y, int plate = 0, int? vectorIndex = null, double? optimalSpacing = null)
    {
        ArgumentNullException.ThrowIfNull(s);
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentOutOfRangeException.ThrowIfNegative(plate);
        double ox = 0, oy = 0;
        if (plate > 0)
        {
            if (PlateLayout.TryCreate(cfg, s.Plates.Length) is not { } layout || plate >= layout.PlateCount)
            {
                throw new ArgumentOutOfRangeException(nameof(plate), "Unknown plate.");
            }

            (ox, oy, _) = layout.Origin(plate);
        }

        // 盘配置（print_sequence 等）叠在副本上；盘为"缺省"的逐对象设置取全局〔2.4.1 GLCanvas3D.cpp 3881–3882〕。
        if (plate < s.Plates.Length && !s.Plates[plate].Config.IsEmpty)
        {
            var pairs = new List<KeyValuePair<string, string>>();
            foreach (KeyValuePair<string, string> kv in s.Plates[plate].Config)
            {
                if (kv.Key == "print_sequence" && NativeOptionCodec.TrimC(kv.Value) == "by default")
                {
                    continue;
                }

                pairs.Add(kv);
            }

            cfg = cfg.Overlay(pairs);
        }
        if (!cfg.TryGet("filament_colour", out _))
        {
            return Hidden("noFilaments");
        }

        bool smooth = SessionLookup.Text(cfg, "timelapse_type") is string tl && NativeOptionCodec.TrimC(tl) is "1" or "smooth";
        bool wrapping = SessionLookup.Bool(cfg, "enable_wrapping_detection");
        if (!SessionLookup.Bool(cfg, "enable_prime_tower"))
        {
            return Hidden("disabled");
        }

        if (!(smooth || wrapping) && SessionLookup.Count(cfg, "filament_colour") <= 1)
        {
            return Hidden("singleFilament");
        }

        if (!cfg.TryGetPoints("printable_area", out (double X, double Y)[] area) || area.Length < 3)
        {
            return Hidden("noPlate");
        }

        double bx0 = double.PositiveInfinity, by0 = double.PositiveInfinity, bx1 = double.NegativeInfinity, by1 = double.NegativeInfinity;
        foreach ((double px, double py) in area)
        {
            bx0 = Math.Min(bx0, px);
            by0 = Math.Min(by0, py);
            bx1 = Math.Max(bx1, px);
            by1 = Math.Max(by1, py);
        }

        // 盘 plate 的床盒（盘原点平移；只算这块盘上的实例）。
        bx0 += ox;
        bx1 += ox;
        by0 += oy;
        by1 += oy;

        // 实例的凸包包围盒（只计模型部件；凸包与顶点集的包围盒相同）："在盘上"为与盘 XY 相交（含边界），"在盘内"为落在盘内（容差 1e-3 mm）。
        var boxes = new List<(double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ)[]>(s.Objects.Length);
        foreach (DocumentObject o in s.Objects)
        {
            var row = new (double, double, double, double, double, double)[o.Instances.Length];
            for (int i = 0; i < row.Length; i++)
            {
                row[i] = PlateLayout.WorldBounds(o, o.Instances[i]) ?? (0, 0, 0, 0, 0, 0);
            }

            boxes.Add(row);
        }

        bool OnPlate(int o, int i)
        {
            var b = boxes[o][i];
            return b.MinX <= bx1 && b.MaxX >= bx0 && b.MinY <= by1 && b.MaxY >= by0;
        }

        bool Inside(int o, int i)
        {
            const double e = 1e-3;
            var b = boxes[o][i];
            return b.MinX >= bx0 - e && b.MaxX <= bx1 + e && b.MinY >= by0 - e && b.MaxY <= by1 + e;
        }

        if (SessionLookup.Text(cfg, "print_sequence") is string ps && NativeOptionCodec.TrimC(ps) == "by object")
        {
            int printable = 0;
            for (int o = 0; o < s.Objects.Length; o++)
            {
                for (int i = 0; i < s.Objects[o].Instances.Length; i++)
                {
                    printable += s.Objects[o].Instances[i].Printable && Inside(o, i) ? 1 : 0;
                }
            }

            if (printable != 1)
            {
                return Hidden("byObject");
            }
        }

        bool any = false;
        for (int o = 0; o < s.Objects.Length && !any; o++)
        {
            for (int i = 0; i < s.Objects[o].Instances.Length && !any; i++)
            {
                any = OnPlate(o, i);
            }
        }

        if (!any)
        {
            return Hidden("emptyPlate");
        }

        // 盘上耗材：有实例完全在盘内的对象的耗材，升序去重；塔耗材不在其中且多于一个耗材时补在末尾（补后不再排序）。
        var set = new SortedSet<int>();
        double height = 0;
        double globalLayer = SessionLookup.Number(cfg, "layer_height", 0.08);
        double layer = double.MaxValue;
        for (int o = 0; o < s.Objects.Length; o++)
        {
            DocumentObject obj = s.Objects[o];
            bool counted = false;
            for (int i = 0; i < obj.Instances.Length; i++)
            {
                if (Inside(o, i))
                {
                    counted = true;
                    height = Math.Max(height, boxes[o][i].MaxZ - boxes[o][i].MinZ);
                }
            }

            if (!counted)
            {
                continue;
            }

            SessionLookup.AddObjectFilaments(obj, cfg, set, roles: true);
            double own = obj.ExactConfig.TryGetValue("layer_height", out string? lt) && NativeOptionCodec.TryNumber(NativeOptionCodec.TrimC(lt), false, out double lv, out _) ? lv : globalLayer;
            layer = Math.Min(layer, own);
        }

        var filaments = new List<int>(set);
        int towerFilament = (int)SessionLookup.Number(cfg, "wipe_tower_filament", 0);
        if (towerFilament > 0 && filaments.Count > 1 && !set.Contains(towerFilament))
        {
            filaments.Add(towerFilament);
        }

        if (filaments.Count == 0)
        {
            return Hidden("noTower");
        }

        if (layer == double.MaxValue)
        {
            layer = globalLayer;
        }

        var ids = new List<int>(filaments.Count);
        foreach (int id in filaments)
        {
            if (id > 0)
            {
                ids.Add(id - 1);
            }
        }

        TowerEstimateInputs inputs = Inputs(cfg, ids, layer, height, smooth, wrapping);
        TowerWallKind wall = inputs.OutlineWall;
        double coneAngle = inputs.ConeAngle;
        TowerFootprintEstimate f = TowerEstimate.Footprint(inputs);
        if (f.Depth <= 0)
        {
            return Hidden("noTower");
        }

        List<double> xs = SessionLookup.Numbers(cfg, "wipe_tower_x");
        List<double> ys = SessionLookup.Numbers(cfg, "wipe_tower_y");
        if (xs.Count == 0 || ys.Count == 0)
        {
            return Hidden("noPosition");
        }

        // 本盘那一项，越界取第 0 项（同切片 ConfigView.GetPlateElement，S-TC-001；原版 get_at）。
        double configX = xs[plate < xs.Count ? plate : 0], configY = ys[plate < ys.Count ? plate : 0];
        float plateWidth = (float)(bx1 - bx0), plateDepth = (float)(by1 - by0);
        (float cx, float cy, float margin) = TowerEstimate.Place((float)(x ?? configX), (float)(y ?? configY), f, plateWidth, plateDepth, wall, coneAngle);
        WipeTowerOptimalCorner? optimal = null;
        if (optimalSpacing is double spacing && !WipeTowerOptimal.LoweredTower(cfg, smooth, wrapping))
        {
            var parts = new List<(DocumentObject, DocumentInstance)>();
            for (int o = 0; o < s.Objects.Length; o++)
            {
                for (int i = 0; i < s.Objects[o].Instances.Length; i++)
                {
                    if (OnPlate(o, i))
                    {
                        parts.Add((s.Objects[o], s.Objects[o].Instances[i]));
                    }
                }
            }

            if (WipeTowerOptimal.Corner(cfg, parts, ox, oy, plateWidth, plateDepth, f, margin, spacing) is (double rawX, double rawY))
            {
                (float px, float py, _) = TowerEstimate.Place((float)rawX, (float)rawY, f, plateWidth, plateDepth, wall, coneAngle);
                bool usable = Math.Abs(px - rawX) <= 1e-3 && Math.Abs(py - rawY) <= 1e-3 && !WipeTowerOptimal.HitsForbidden(cfg, px, py, f, margin, wrapping);
                optimal = new WipeTowerOptimalCorner(px, py, usable);
            }
        }

        return new WipeTowerPlacement
        {
            Visible = true,
            X = cx,
            Y = cy,
            ConfigX = configX,
            ConfigY = configY,
            Width = f.Width,
            Depth = f.Depth,
            Height = Math.Max(0.1, f.Height),
            BrimWidth = f.BrimWidth,
            Margin = margin,
            Rotation = SessionLookup.Number(cfg, "wipe_tower_rotation_angle", 0),
            Filaments = filaments,
            PlateWidth = plateWidth,
            PlateDepth = plateDepth,
            Plate = vectorIndex ?? plate,
            Brim = f.BrimWidth > 0 ? BrimSlab(f, wall, coneAngle) : null,
            Optimal = optimal,
        };
    }

    /// <summary>占地估算的输入（本估算与 append 的擦料塔障碍区共用）：耗材下标（0 起）、最薄层高、最高对象高度，其余取自配置。</summary>
    internal static TowerEstimateInputs Inputs(SessionConfig cfg, List<int> ids, double layer, double height, bool smooth, bool wrapping)
    {
        TowerWallKind wall = SessionLookup.Text(cfg, "wipe_tower_wall_type") is string wt ? NativeOptionCodec.TrimC(wt) switch
        {
            "cone" => TowerWallKind.Cone,
            "rib" => TowerWallKind.Rib,
            _ => TowerWallKind.Rectangle,
        } : TowerWallKind.Rectangle;
        double coneAngle = SessionLookup.Number(cfg, "wipe_tower_cone_angle", 0);
        return new TowerEstimateInputs
        {
            FilamentIds = ids,
            LayerHeight = layer,
            MaxObjectHeight = height,
            PrimeTowerWidth = SessionLookup.Number(cfg, "prime_tower_width", 35),
            PrimeVolume = SessionLookup.Number(cfg, "prime_volume", 45),
            ExtraSpacingPercent = SessionLookup.Number(cfg, "wipe_tower_extra_spacing", 100),
            ExtraFlowPercent = SessionLookup.Number(cfg, "wipe_tower_extra_flow", 100),
            RibWidth = SessionLookup.Number(cfg, "wipe_tower_rib_width", 8),
            ExtraRibLength = SessionLookup.Number(cfg, "wipe_tower_extra_rib_length", 0),
            NozzleDiameters = SessionLookup.Numbers(cfg, "nozzle_diameter"),
            WallKind = wall,
            ConeAngle = coneAngle,
            SmoothTimelapse = smooth,
            WrappingDetection = wrapping,
            FirstLayerHeight = SessionLookup.Number(cfg, "initial_layer_print_height", 0),
            SkipPoints = SessionLookup.Bool(cfg, "prime_tower_skip_points"),
            WallGap = SessionLookup.Bool(cfg, "wipe_tower_wall_gap"),
            RammingLineWidthRatio = SessionLookup.Number(cfg, "ramming_line_width_ratio", 1),
            WideTowerLine = ToolChange.TowerWideFastPurge.On,
            PrimeTowerBrimWidth = SessionLookup.Number(cfg, "prime_tower_brim_width", 3),
            FilamentMap = SessionLookup.Numbers(cfg, "filament_map").ConvertAll(v => (int)v),
            FilamentSelfIndex = SessionLookup.Numbers(cfg, "filament_self_index").ConvertAll(v => (int)v),
            MultitoolRamming = SessionLookup.Numbers(cfg, "filament_multitool_ramming").ConvertAll(v => v != 0),
            MultitoolRammingVolume = SessionLookup.Numbers(cfg, "filament_multitool_ramming_volume"),
            MultitoolRammingFlow = SessionLookup.Numbers(cfg, "filament_multitool_ramming_flow"),
            MinimalPurgeOnWipeTower = SessionLookup.Numbers(cfg, "filament_minimal_purge_on_wipe_tower"),
            // type1（照 Lix resolve_wipe_tower_type）。
            Type1 = (SessionLookup.Text(cfg, "printer_model") is string pm && NativeOptionCodec.TrimC(pm).StartsWith("Bambu Lab", StringComparison.Ordinal))
                || (SessionLookup.Text(cfg, "wipe_tower_type") is string wtt && NativeOptionCodec.TrimC(wtt) == "type1"),
            PrimeTowerInfillGapPercent = SessionLookup.Number(cfg, "prime_tower_infill_gap", 150),
            PrimeVolumeSaving = SessionLookup.Text(cfg, "prime_volume_mode") is string pvm && NativeOptionCodec.TrimC(pvm) == "Saving",
            FilamentPrimeVolume = ToolChange.TowerClampPlanner.OrDefault(SessionLookup.Numbers(cfg, "filament_prime_volume"), 45),
            AdhesivenessCategory = SessionLookup.Numbers(cfg, "filament_adhesiveness_category").ConvertAll(v => (int)v),
            FilamentDiameter = ToolChange.TowerClampPlanner.OrDefault(SessionLookup.Numbers(cfg, "filament_diameter"), 1.75),
            FilamentChangeLength = ToolChange.TowerClampPlanner.OrDefault(SessionLookup.Numbers(cfg, "filament_change_length"), 10),
        };
    }

    /// <summary>写出应答 data；键按字节序（原版 nlohmann::json 的 std::map）。数值照原版类型（float 字段转 double 输出）。</summary>
    public static void Write(Utf8JsonWriter w, WipeTowerPlacement p)
    {
        ArgumentNullException.ThrowIfNull(w);
        ArgumentNullException.ThrowIfNull(p);
        w.WriteStartObject();
        if (!p.Visible)
        {
            w.WriteString("reason", p.Reason);
            w.WriteBoolean("visible", false);
            w.WriteEndObject();
            return;
        }

        w.WriteStartObject("brim");
        if (p.Brim is { } brim)
        {
            w.WriteStartArray("indices");
            foreach (int i in brim.Indices)
            {
                w.WriteNumberValue(i);
            }

            w.WriteEndArray();
            w.WriteStartArray("vertices");
            foreach (float v in brim.Vertices)
            {
                w.WriteNumberValue((double)v);
            }

            w.WriteEndArray();
        }

        w.WriteEndObject();
        w.WriteNumber("brimWidth", p.BrimWidth);
        w.WriteNumber("configX", p.ConfigX);
        w.WriteNumber("configY", p.ConfigY);
        w.WriteNumber("depth", p.Depth);
        w.WriteStartArray("filaments");
        foreach (int id in p.Filaments)
        {
            w.WriteNumberValue(id);
        }

        w.WriteEndArray();
        w.WriteNumber("height", p.Height);
        w.WriteNumber("margin", (double)p.Margin);
        if (p.Optimal is { } optimal)
        {
            w.WriteStartObject("optimal");
            w.WriteBoolean("usable", optimal.Usable);
            w.WriteNumber("x", (double)optimal.X);
            w.WriteNumber("y", (double)optimal.Y);
            w.WriteEndObject();
        }

        w.WriteNumber("plate", p.Plate);
        w.WriteNumber("plateDepth", (double)p.PlateDepth);
        w.WriteNumber("plateWidth", (double)p.PlateWidth);
        w.WriteNumber("rotation", p.Rotation);
        w.WriteBoolean("visible", true);
        w.WriteNumber("width", p.Width);
        w.WriteNumber("x", (double)p.X);
        w.WriteNumber("y", (double)p.Y);
        w.WriteEndObject();
    }

    private static WipeTowerPlacement Hidden(string reason) => new() { Visible = false, Reason = reason };

    /// <summary>
    /// brim 占位板（照 RC2 model_edit；Lix 的 <c>cone_base_polygon</c>、<c>its_make_rib_brim</c> 读码后自写）：
    /// 首层外形（塔体盒；Type2 锥墙另并上锥底椭圆）外扩 brim 宽（斜接，斜接限 3），取第一个多边形（为空则用原外形），
    /// 做成 z 0 → 0.2 的平板：前 n 个顶点为底圈、后 n 个为顶圈；三角形为底面（翻转绕序）、顶面、每边两个侧面。
    /// </summary>
    private static (float[] Vertices, int[] Indices) BrimSlab(TowerFootprintEstimate f, TowerWallKind wall, double coneAngle)
    {
        List<C1.IntPoint> outline = FirstLayerOutline((float)f.Width, (float)f.Depth, f.Height, wall, coneAngle);
        List<List<C1.IntPoint>> grown = Clipper1Ops.Offset([outline], (float)(f.BrimWidth / ScalingFactor), C1.JoinType.jtMiter, Clipper1Ops.DefaultMiterLimit);
        List<C1.IntPoint> ring = grown.Count > 0 ? grown[0] : outline;
        int n = ring.Count;
        if (n < 3 || Area(ring) < Epsilon / ScalingFactor)
        {
            return ([], []);
        }

        var pts = new Point2[n];
        for (int i = 0; i < n; i++)
        {
            pts[i] = new Point2(ring[i].X, ring[i].Y);
        }

        var tris = new Triangle[PolygonTriangulation.MaxTriangleCount([n])];
        TriangulationResult r = PolygonTriangulation.Triangulate(pts, [n], tris);
        int faces = r.IsOk ? r.TriangleCount : 0;
        var indices = new List<int>((2 * faces * 3) + (6 * n));
        for (int t = 0; t < faces; t++)
        {
            indices.Add(tris[t].B.Ref.Vertex);
            indices.Add(tris[t].A.Ref.Vertex);
            indices.Add(tris[t].C.Ref.Vertex);
        }

        for (int t = 0; t < faces; t++)
        {
            indices.Add(tris[t].A.Ref.Vertex + n);
            indices.Add(tris[t].B.Ref.Vertex + n);
            indices.Add(tris[t].C.Ref.Vertex + n);
        }

        var vertices = new float[6 * n];
        for (int i = 0; i < n; i++)
        {
            float vx = (float)(ring[i].X * ScalingFactor), vy = (float)(ring[i].Y * ScalingFactor);
            vertices[3 * i] = vx;
            vertices[(3 * i) + 1] = vy;
            vertices[(3 * (i + n)) + 0] = vx;
            vertices[(3 * (i + n)) + 1] = vy;
            vertices[(3 * (i + n)) + 2] = 0.2f;
        }

        for (int i = 0; i < n; i++)
        {
            int a = i, b = (i + 1) % n, c = i + n, d = b + n;
            indices.AddRange([a, b, c, d, c, b]);
        }

        return (vertices, [.. indices]);
    }

    /// <summary>首层外形（整数 nm，按原版 <c>Point::new_scale</c> 向零截断）：塔体盒；锥墙且角度、高、宽、深都为正时并上锥底椭圆（每 π/20 一点）。</summary>
    internal static List<C1.IntPoint> FirstLayerOutline(float width, float depth, double height, TowerWallKind wall, double angleDeg)
    {
        double w = width, d = depth;
        List<C1.IntPoint> box = [P(0, 0), P(w, 0), P(w, d), P(0, d)];
        if (wall != TowerWallKind.Cone || angleDeg <= Epsilon || height <= Epsilon || w <= Epsilon || d <= Epsilon)
        {
            return box;
        }

        (double radius, double xScale) = TowerOutline.ConeBase(w, height, d, angleDeg);
        if (radius <= Epsilon)
        {
            return box;
        }

        var ellipse = new List<C1.IntPoint>();
        for (double alpha = 0.0; alpha < 2.0 * Math.PI; alpha += Math.PI / 20.0)
        {
            ellipse.Add(P((w / 2.0) + (radius * Math.Cos(alpha) / xScale), (d / 2.0) + (radius * Math.Sin(alpha))));
        }

        List<List<C1.IntPoint>> u = Clipper1Ops.Union([box, ellipse]);
        return u.Count > 0 ? u[0] : box;

        static C1.IntPoint P(double x, double y) => new((long)(x / ScalingFactor), (long)(y / ScalingFactor));
    }

    private static double Area(List<C1.IntPoint> ring)
    {
        double a = 0;
        for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
        {
            a += ((double)ring[j].X * ring[i].Y) - ((double)ring[i].X * ring[j].Y);
        }

        return a / 2;
    }
}
