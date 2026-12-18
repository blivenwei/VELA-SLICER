using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Xml;
using System.Xml.Linq;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Region.Clipper;
using SlicerNet.Core.Mdl.ThreeMf.Write;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.ToolChange;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.Session;

/// <summary>
/// 逐层打印的间隙检查（场景校验；照 Lix <c>layered_print_cleareance_valid</c>，非逐件打印时调用）：各实例的每个模型部件取世界 XY
/// 凸包，按物体次序逐个比较——与禁打区或（开缠料检测时）缠料检测区相交为错误，与此前实例的凸包相交记"too close to others"警告；
/// 有擦料塔时塔体（validate 时未生成，取配置位置与占地估算的矩形，按旋转角转）与实例凸包相交在警告后接"Prime Tower …"，塔体与禁打区、缠料检测区相交或出可打印区为错误。盘原点按模型模式的第 0 块盘（0, 0）；可打印区为 <c>printable_area</c>。
/// </summary>
internal static class SceneClearance
{
    private const double ScalingFactor = 0.000001;

    /// <summary>返回（错误，警告）：错误时原版立即返回，此前的警告不带出（validate 收到错误不再加 layer_warning）。
    /// <paramref name="towerBedFit"/> 为 false 时不判塔出可打印区（错误与估算轮廓警告都不出）：切片前预检用，塔是否出界由切片按实际塔判、
    /// 能放下时自动移塔（D-TWC-002 0.4）。</summary>
    internal static (SceneCheckItem? Error, SceneCheckItem? Warning) Layered(DocumentState s, IReadOnlyList<int> objects, bool towerBedFit = true)
    {
        SessionConfig cfg = s.Config;
        List<List<C1.IntPoint>> exclude = Ring(cfg, "bed_exclude_area", 1);
        bool wrapping = SessionLookup.Bool(cfg, "enable_wrapping_detection");
        List<List<C1.IntPoint>> wrap = wrapping ? Ring(cfg, "wrapping_exclude_area", 1) : [];

        string? warning = null;
        string? warnedObject = null;
        var others = new List<List<C1.IntPoint>>();
        PrepareHulls(s, objects);
        foreach (int o in objects)
        {
            DocumentObject obj = s.Objects[o];
            foreach (DocumentInstance inst in obj.Instances)
            {
                if (!inst.Printable)
                {
                    continue;
                }

                var current = new List<List<C1.IntPoint>>();
                foreach (DocumentVolume v in obj.Volumes)
                {
                    if (v.Type != DocumentVolumeType.ModelPart)
                    {
                        continue;
                    }

                    List<C1.IntPoint> hull = Hull(inst, v);
                    if (hull.Count == 0)
                    {
                        continue;
                    }

                    if (Clipper1Ops.Boolean(C1.ClipType.ctIntersection, exclude, [hull]).Count > 0)
                    {
                        return (new(obj.Name + " is too close to exclusion area, there may be collisions when printing.\n", null, obj.Name), null);
                    }

                    if (wrapping && Clipper1Ops.Boolean(C1.ClipType.ctIntersection, wrap, [hull]).Count > 0)
                    {
                        return (new(obj.Name + " is too close to clumping detection area, there may be collisions when printing.\n", null, obj.Name), null);
                    }

                    current.Add(hull);
                }

                if (Clipper1Ops.Boolean(C1.ClipType.ctIntersection, others, current).Count > 0)
                {
                    string line = obj.Name + " is too close to others, and collisions may be caused.";
                    warning = warning is null ? line : warning + "\n" + line;
                    warnedObject ??= obj.Name;
                }

                others.AddRange(current);
            }
        }

        // 擦料塔：validate 时塔未生成，取配置位置（未夹取）与占地估算（照原版 Print::wipe_tower_data）。
        if (HasWipeTower(cfg) && Footprint(s, cfg, objects) is (TowerFootprintEstimate f, TowerEstimateInputs inputs, double maxHeight))
        {
            List<double> xs = SessionLookup.Numbers(cfg, "wipe_tower_x"), ys = SessionLookup.Numbers(cfg, "wipe_tower_y");
            float x = xs.Count > 0 ? (float)xs[0] : 0f, y = ys.Count > 0 ? (float)ys[0] : 0f;
            double a = (float)SessionLookup.Number(cfg, "wipe_tower_rotation_angle", 0) * Math.PI / 180.0;
            float w = (float)f.Width, d = (float)f.Depth, brim = (float)f.BrimWidth;
            List<C1.IntPoint> body = Rotated([(x, y), (x + w, y), (x + w, y + d), (x, y + d)], a, x, y);
            List<List<C1.IntPoint>> checkedPolys = SessionLookup.Number(cfg, "prime_tower_brim_width", 0) >= 0
                ? Clipper1Ops.Offset([body], (float)(brim / ScalingFactor), C1.JoinType.jtMiter, Clipper1Ops.DefaultMiterLimit)
                : [body];
            List<C1.IntPoint> outline = WipeTowerEstimate.FirstLayerOutline(w, d, maxHeight, inputs.OutlineWall, inputs.ConeAngle);
            var estimatedRing = new List<C1.IntPoint>(outline.Count);
            foreach (C1.IntPoint p in outline)
            {
                estimatedRing.Add(Rotate(p, a, x, y));
            }

            List<List<C1.IntPoint>> estimated = Clipper1Ops.Offset([estimatedRing], (float)(brim / ScalingFactor), C1.JoinType.jtMiter, Clipper1Ops.DefaultMiterLimit);
            if (Clipper1Ops.Boolean(C1.ClipType.ctIntersection, others, [body]).Count > 0)
            {
                warning = (warning ?? string.Empty) + "Prime Tower is too close to others, and collisions may be caused.\n";
            }

            if (Clipper1Ops.Boolean(C1.ClipType.ctIntersection, exclude, checkedPolys).Count > 0)
            {
                return (new("Prime Tower is too close to an exclusion area, and collisions will be caused.\n", null, null), null);
            }

            if (wrapping && Clipper1Ops.Boolean(C1.ClipType.ctIntersection, wrap, checkedPolys).Count > 0)
            {
                return (new("Prime Tower is too close to clumping detection area, and collisions will be caused.\n", null, null), null);
            }

            if (Clipper1Ops.Boolean(C1.ClipType.ctIntersection, exclude, estimated).Count > 0)
            {
                warning = (warning ?? string.Empty) + "Prime Tower is too close to exclusion area, there may be collisions when printing.\n";
            }

            if (wrapping && Clipper1Ops.Boolean(C1.ClipType.ctIntersection, wrap, estimated).Count > 0)
            {
                warning = (warning ?? string.Empty) + "Prime Tower is too close to clumping detection area, there may be collisions when printing.\n";
            }

            List<List<C1.IntPoint>> printable = towerBedFit ? SharedPrintable(cfg) : [];
            if (towerBedFit && Clipper1Ops.Boolean(C1.ClipType.ctDifference, checkedPolys, printable).Count > 0)
            {
                return (new("Prime Tower is partially outside the printable area, and it cannot be printed.\n", null, null), null);
            }

            if (towerBedFit && Clipper1Ops.Boolean(C1.ClipType.ctDifference, estimated, printable).Count > 0)
            {
                warning = (warning ?? string.Empty) + "Prime Tower is partially outside the printable area, and it cannot be printed.\n";
            }
        }

        return (null, warning is null ? null : new SceneCheckItem(warning, null, warnedObject));
    }

    /// <summary>模型部件在实例变换下（含部件自身变换）的世界 XY 凸包（原版 <c>get_convex_hull_2d</c> 后平移到实例位置）。</summary>
    /// <summary>
    /// 凸包按（网格对象, 世界矩阵）记忆：会话网格不可变，同一网格同一矩阵的凸包相同；移动一个物体时只有它的凸包重算（性能：77 万面的模型每次校验 0.7 s）。
    /// 每个网格记最近 <see cref="HullsPerMesh"/> 个矩阵（克隆的物体共用网格，每份一个矩阵）；返回副本，调用方可随意改。
    /// </summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DocumentMesh, List<(Affine34 Matrix, List<C1.IntPoint> Hull)>> Hulls = new();

    private const int HullsPerMesh = 64;

    /// <summary>检查要用的（网格, 矩阵）凸包先并行算好放进记忆（逐个比较仍按次序；结果与逐个现算相同）。</summary>
    private static void PrepareHulls(DocumentState s, IReadOnlyList<int> objects)
    {
        var todo = new List<(DocumentMesh Mesh, Affine34 Matrix)>();
        var seen = new HashSet<(DocumentMesh, Affine34)>();
        foreach (int o in objects)
        {
            DocumentObject obj = s.Objects[o];
            foreach (DocumentInstance inst in obj.Instances)
            {
                if (!inst.Printable)
                {
                    continue;
                }

                foreach (DocumentVolume v in obj.Volumes)
                {
                    Affine34 m = inst.Transform.Then(v.Transform);
                    if (v.Type == DocumentVolumeType.ModelPart && Cached(v.Mesh, m) is null && seen.Add((v.Mesh, m)))
                    {
                        todo.Add((v.Mesh, m));
                    }
                }
            }
        }

        if (todo.Count < 2)
        {
            return;
        }

        var fresh = new List<C1.IntPoint>[todo.Count];
        System.Threading.Tasks.Parallel.For(0, todo.Count, k => fresh[k] = ComputeHull(todo[k].Mesh, todo[k].Matrix));
        for (int k = 0; k < todo.Count; k++)
        {
            Remember(todo[k].Mesh, todo[k].Matrix, fresh[k]);
        }
    }

    private static List<C1.IntPoint>? Cached(DocumentMesh mesh, Affine34 m)
    {
        List<(Affine34 Matrix, List<C1.IntPoint> Hull)> memo = Hulls.GetValue(mesh, static _ => []);
        lock (memo)
        {
            foreach ((Affine34 matrix, List<C1.IntPoint> hull) in memo)
            {
                if (matrix.Equals(m))
                {
                    return hull;
                }
            }
        }

        return null;
    }

    private static void Remember(DocumentMesh mesh, Affine34 m, List<C1.IntPoint> hull)
    {
        List<(Affine34 Matrix, List<C1.IntPoint> Hull)> memo = Hulls.GetValue(mesh, static _ => []);
        lock (memo)
        {
            memo.Insert(0, (m, hull));
            if (memo.Count > HullsPerMesh)
            {
                memo.RemoveAt(memo.Count - 1);
            }
        }
    }

    private static List<C1.IntPoint> Hull(DocumentInstance inst, DocumentVolume v)
    {
        Affine34 m = inst.Transform.Then(v.Transform);
        if (Cached(v.Mesh, m) is { } hit)
        {
            return [.. hit];
        }

        List<C1.IntPoint> fresh = ComputeHull(v.Mesh, m);
        Remember(v.Mesh, m, fresh);
        return [.. fresh];
    }

    private static List<C1.IntPoint> ComputeHull(DocumentMesh mesh, Affine34 m)
    {
        // 投影与预筛并行；先去掉严格在极点八边形内的点（不可能是凸包顶点，结果不变；同排布轮廓 ModelArrangeEdit.HullCandidates）。
        List<Point2> pts = ProjectedHull.Project(mesh.CoordinatesMm, (px, py, pz) =>
        {
            (double x, double y, _) = m.Apply(px, py, pz);
            return new Point2((long)(x / ScalingFactor), (long)(y / ScalingFactor));
        });
        return pts.Count == 0 ? [] : Clipper1Ops.ToPath(SlicePreparation.ConvexHull(pts));
    }

    /// <summary>配置的点表围成的多边形（原版 <c>get_bed_excluded_area</c> 等：全部点一个环，逆时针）；点数不足 <paramref name="min"/> 时为空。</summary>
    private static List<List<C1.IntPoint>> Ring(SessionConfig cfg, string key, int min)
    {
        if (!cfg.TryGetPoints(key, out (double X, double Y)[] pts) || pts.Length < min)
        {
            return [];
        }

        var ring = new List<C1.IntPoint>(pts.Length);
        foreach ((double px, double py) in pts)
        {
            ring.Add(new C1.IntPoint((long)(px / ScalingFactor), (long)(py / ScalingFactor))); // scale_ 后转 coord_t，向零截断
        }

        double area = 0;
        for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
        {
            area += ((double)ring[j].X * ring[i].Y) - ((double)ring[i].X * ring[j].Y);
        }

        if (area < 0)
        {
            ring.Reverse(); // make_counter_clockwise
        }

        return [ring];
    }

    // 各头都够得着的区域（照原版 Print::get_extruder_shared_printable_polygon）：单头、没配各头区域或任一组少于 3 点时为整个 printable_area，否则各组求交。
    // 原版 Polygon::new_scale 截断、不改方向；Clipper 按非零规则填充，方向不影响结果。
    private static List<List<C1.IntPoint>> SharedPrintable(SessionConfig cfg)
    {
        List<List<C1.IntPoint>> bed = Ring(cfg, "printable_area", 0);
        // 读规范写法（读入时已照原版 deserialize 按 '#' 分组、逐点读数），只按 '#' 分组。
        if (SessionLookup.Count(cfg, "nozzle_diameter") < 2 || !cfg.TryGet("extruder_printable_area", out string text) || text.Length == 0)
        {
            return bed;
        }

        string[] groups = text.Split('#');
        int count = groups[^1].Length == 0 ? groups.Length - 1 : groups.Length; // 末尾空段不成组（原版 getline）
        List<List<C1.IntPoint>>? shared = null;
        for (int g = 0; g < count; g++)
        {
            string group = groups[g];
            string[] parts = group.Length == 0 ? [] : group.Split(',');
            if (parts.Length < 3)
            {
                return bed;
            }

            var ring = new List<C1.IntPoint>(parts.Length);
            foreach (string part in parts)
            {
                string[] xy = part.Trim().Split('x');
                if (xy.Length != 2 || !NativeOptionCodec.TryNumber(xy[0].Trim(), false, out double x, out _) || !NativeOptionCodec.TryNumber(xy[1].Trim(), false, out double y, out _))
                {
                    return bed;
                }

                ring.Add(new C1.IntPoint((long)(x / ScalingFactor), (long)(y / ScalingFactor)));
            }

            shared = shared is null ? [ring] : Clipper1Ops.Boolean(C1.ClipType.ctIntersection, shared, [ring]);
        }

        return shared ?? bed;
    }

    private static List<C1.IntPoint> Rotated(ReadOnlySpan<(double X, double Y)> pts, double angle, double cx, double cy)
    {
        var ring = new List<C1.IntPoint>(pts.Length);
        foreach ((double px, double py) in pts)
        {
            ring.Add(Rotate(px, py, angle, cx, cy));
        }

        return ring;
    }

    // 首层外形（塔局部、已按 nm 截断）先转（绕原点）再平移到 (scale_(x), scale_(y))（原版 base.rotate(a); base.translate(...)）。
    private static C1.IntPoint Rotate(C1.IntPoint p, double angle, float x, float y)
    {
        long ox = (long)(x / ScalingFactor), oy = (long)(y / ScalingFactor);
        if (angle == 0)
        {
            return new C1.IntPoint(p.X + ox, p.Y + oy);
        }

        double s = Math.Sin(angle), co = Math.Cos(angle);
        return new C1.IntPoint(Round((co * p.X) - (s * p.Y)) + ox, Round((co * p.Y) + (s * p.X)) + oy);
    }

    /// <summary>照原版 Print::has_wipe_tower。</summary>
    private static bool HasWipeTower(SessionConfig cfg)
    {
        if (!SessionLookup.Bool(cfg, "enable_prime_tower"))
        {
            return false;
        }

        if (SessionLookup.Bool(cfg, "enable_wrapping_detection") && cfg.TryGetPoints("wrapping_exclude_area", out (double X, double Y)[] wrap) && wrap.Length > 2)
        {
            return true;
        }

        if (SessionLookup.Text(cfg, "timelapse_type") is string tl && NativeOptionCodec.TrimC(tl) is "1" or "smooth")
        {
            return true;
        }

        return !SessionLookup.Bool(cfg, "spiral_mode") && SessionLookup.Count(cfg, "filament_diameter") > 1;
    }

    /// <summary>塔的占地估算（照原版 Print::wipe_tower_data）：用到的物理耗材（升序去重，0 起）、各物体最薄层高与最高物体高度；没有耗材或高度为 0 时原版塔为零尺寸（各项检查都过），这里为
    /// null。已知差异：混色虚拟耗材不展开为物理耗材。</summary>
    internal static (TowerFootprintEstimate, TowerEstimateInputs, double)? Footprint(DocumentState s, SessionConfig cfg, IReadOnlyList<int> objects)
    {
        var used = new SortedSet<int>();
        var ranges = new RangeSource();
        double height = 0, layer = double.MaxValue;
        foreach (int o in objects)
        {
            DocumentObject obj = s.Objects[o];
            SessionLookup.AddObjectFilaments(obj, cfg, used, roles: true);
            AddRangeFilaments(s, obj, used, ranges);
            layer = Math.Min(layer, SessionLookup.Number(cfg, "layer_height", 0, obj.ExactConfig));
            foreach (DocumentInstance inst in obj.Instances)
            {
                if (inst.Printable && PlateLayout.WorldBounds(obj, inst) is { } b)
                {
                    height = Math.Max(height, b.MaxZ - b.MinZ);
                }
            }
        }

        // 有塔且用到多于一个耗材时补上塔专用耗材（照原版 Print::extruders；调用方已判 has_wipe_tower）。
        int towerFilament = (int)SessionLookup.Number(cfg, "wipe_tower_filament", 0);
        if (towerFilament > 0 && used.Count > 1)
        {
            used.Add(towerFilament);
        }

        int physical = SessionLookup.Count(cfg, "filament_colour");
        var ids = new List<int>();
        foreach (int id in used)
        {
            if (id >= 1 && (physical == 0 || id <= physical))
            {
                ids.Add(id - 1);
            }
        }

        if (ids.Count == 0 || height < 1e-4)
        {
            return null;
        }

        bool smooth = SessionLookup.Text(cfg, "timelapse_type") is string tl && NativeOptionCodec.TrimC(tl) is "1" or "smooth";
        TowerEstimateInputs inputs = WipeTowerEstimate.Inputs(cfg, ids, layer, height, smooth, SessionLookup.Bool(cfg, "enable_wrapping_detection"));
        return (TowerEstimate.Footprint(inputs), inputs, height);
    }

    // 高度范围里的耗材（原版 extruders(true) 含高度范围的区域耗材）：会话的高度范围；未解析的对象照旧按源序号从源 3MF 取本对象一段（同切割前提）。
    private static void AddRangeFilaments(DocumentState s, DocumentObject o, SortedSet<int> used, RangeSource ranges)
    {
        if (o.LayerRanges is { } session)
        {
            LayerRangesEdit.AddExtruders(session, used);
            return;
        }

        if (o.SourceObject <= 0 || s.Source is not { } src)
        {
            return;
        }

        try
        {
            var map = new SortedDictionary<int, int> { [o.SourceObject] = 1 };
            if (ranges.Read(src) is not { } bytes || ProjectArtefactParts.RemapXml(bytes, map) is not { } xml)
            {
                return;
            }

            foreach (XElement opt in XDocument.Parse(xml).Descendants("option"))
            {
                if ((string?)opt.Attribute("opt_key") == "extruder" && int.TryParse(opt.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int e) && e > 0)
                {
                    used.Add(e);
                }
            }
        }
        catch (Exception e) when (e is ThreeMfWriteException or IOException or UnauthorizedAccessException or XmlException)
        {
        }
    }

    /// <summary>
    /// 一次校验内的源包 <c>Metadata/layer_config_ranges.xml</c>：打开源包要整读并核对 SHA，每个物体各开一次太慢（65 个物体约 0.7 s）；
    /// 现在每次校验只打开、核对一次，同一次校验的各物体共用。读失败照旧抛出，由调用方忽略；下一次校验重新核对（源文件被改或删了不会用到旧内容）。
    /// </summary>
    private sealed class RangeSource
    {
        private DocumentSource? read;
        private byte[]? bytes;

        public byte[]? Read(DocumentSource src)
        {
            if (!ReferenceEquals(read, src) && !Equals(read, src))
            {
                bytes = SourcePackage.Open(src).TryRead("Metadata/layer_config_ranges.xml", out byte[] b) ? b : null;
                read = src;
            }

            return bytes;
        }
    }

    // 原版先按 scale_ 取整到点再绕 (scale_(x), scale_(y)) 转（Polygon::rotate，双精度后取整）。
    private static C1.IntPoint Rotate(double px, double py, double angle, double cx, double cy)
    {
        long ix = (long)(px / ScalingFactor), iy = (long)(py / ScalingFactor), ox = (long)(cx / ScalingFactor), oy = (long)(cy / ScalingFactor);
        if (angle == 0)
        {
            return new C1.IntPoint(ix, iy);
        }

        double s = Math.Sin(angle), co = Math.Cos(angle), dx = ix - ox, dy = iy - oy;
        return new C1.IntPoint(Round(ox + (co * dx) - (s * dy)), Round(oy + (co * dy) + (s * dx)));
    }

    // C round()：半数远离零。
    private static long Round(double v) => v >= 0 ? (long)Math.Floor(v + 0.5) : -(long)Math.Floor(-v + 0.5);
}
