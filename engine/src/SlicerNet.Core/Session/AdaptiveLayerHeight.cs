using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Session;

/// <summary>
/// 可变层高工具的切片参数（只取自适应层高用到的部分）〔Lix Slicing.cpp <c>SlicingParameters::create_from_config</c>；
/// PrintObject.cpp <c>PrintObject::slicing_parameters</c>〕。
/// </summary>
internal readonly record struct AdaptiveSlicingParams(
    double LayerHeight,
    double FirstObjectLayerHeight,
    bool FirstObjectLayerHeightFixed,
    double ObjectHeight,
    double MinLayerHeight,
    double MaxLayerHeight);

/// <summary>
/// 自适应层高与层高平滑：由 Lix 原样翻译〔Lix SlicingAdaptive.cpp（@platsch 算法，Vojtech 的误差三角形面积公式）；Slicing.cpp
/// <c>layer_height_profile_adaptive</c>、<c>smooth_height_profile</c>〕。
/// 原版以 float 存顶点、法向与逐层高度，这里逐处照用 float，结果与原版逐值一致。
/// </summary>
internal static class AdaptiveLayerHeight
{
    /// <summary>原版 <c>EPSILON</c>（libslic3r.h）。</summary>
    private const double Epsilon = 1e-4;

    /// <summary>原版 <c>LAYER_HEIGHT_CHANGE_STEP</c>：相邻两层层高之差的上限。</summary>
    private const double LayerHeightChangeStep = 0.04;

    /// <summary>原版 <c>MIN_LAYER_HEIGHT</c> 与 <c>MIN_LAYER_HEIGHT_DEFAULT</c>。</summary>
    private const double MinLayerHeightFloor = 0.01;
    private const double MinLayerHeightDefault = 0.07;

    /// <summary>曲线值个数的上限（RC2 model_layer_tools.inc 的预算）。</summary>
    internal const int MaxProfileValues = 2_000_000;

    private readonly record struct FaceZ(float ZMin, float ZMax, float NCos, float NSin);

    // ---------------------------------------------------------------- 参数

    /// <summary>
    /// 对象的切片参数〔Lix Slicing.cpp〕。<paramref name="objectHeight"/> 为对象（首实例、模型部件）变换后的最高点；
    /// 对象层高读对象设置覆盖全局；带支撑 / 筏 / 强制支撑层时把支撑耗材的层高上下限并入；再并入对象各打印耗材的上下限；
    /// 最后下限不大于层高、上限不小于层高。筏只影响首层是否固定（筏不改对象高度，曲线以 z = 0 为基准）。
    /// </summary>
    public static AdaptiveSlicingParams Parameters(SessionConfig cfg, DocumentObject obj, double objectHeight)
    {
        ArgumentNullException.ThrowIfNull(obj);
        var o = obj.ExactConfig;
        double layer = SessionLookup.Number(cfg, "layer_height", 0, o);
        double initial = SessionLookup.Number(cfg, "initial_layer_print_height", 0);
        double first = initial <= 0 ? layer : initial;
        int raftLayers = (int)SessionLookup.Number(cfg, "raft_layers", 0, o);
        List<double> nozzles = SessionLookup.Numbers(cfg, "nozzle_diameter");
        List<double> mins = SessionLookup.Numbers(cfg, "min_layer_height");
        List<double> maxs = SessionLookup.Numbers(cfg, "max_layer_height");
        int filamentCount = Math.Max(1, cfg.FilamentCount);

        // get_at：越界取首元素（原版 ConfigOptionVector::get_at）。
        static double At(List<double> v, int i) => v.Count == 0 ? 0 : (i >= 0 && i < v.Count ? v[i] : v[0]);
        double MinFrom(int filament)
        {
            double m = At(mins, filament - 1);
            return m == 0 ? MinLayerHeightDefault : Math.Max(MinLayerHeightFloor, m);
        }

        double MaxFrom(int filament)
        {
            double m = At(maxs, filament - 1);
            return Math.Max(MinFrom(filament), m == 0 ? 0.75 * At(nozzles, filament - 1) : m);
        }

        List<int> extruders = ObjectExtruders(cfg, obj, filamentCount);
        double min = MinLayerHeightFloor;
        double max = double.MaxValue;
        bool support = SessionLookup.Bool(cfg, "enable_support", o) || raftLayers > 0 || SessionLookup.Number(cfg, "enforce_support_layers", 0, o) > 0;
        if (support)
        {
            double supportNozzle = SessionLookup.Number(cfg, "support_nozzle_diameter", 0, o);
            bool Restricted(int configured) => configured == 0 && supportNozzle > 0;
            double Limit(int configured, bool minLimit)
            {
                double From(int f) => minLimit ? MinFrom(f) : MaxFrom(f);
                if (Restricted(configured))
                {
                    double limit = minLimit ? 0 : double.MaxValue;
                    bool found = false;
                    for (int i = 0; i < nozzles.Count; i++)
                    {
                        if (Math.Abs(nozzles[i] - supportNozzle) < Epsilon)
                        {
                            double l = From(i + 1);
                            limit = minLimit ? Math.Max(limit, l) : Math.Min(limit, l);
                            found = true;
                        }
                    }

                    if (found)
                    {
                        return limit;
                    }
                }

                if (configured == 0 && extruders.Count > 0)
                {
                    double limit = minLimit ? 0 : double.MaxValue;
                    foreach (int e in extruders)
                    {
                        double l = From(e + 1);
                        limit = minLimit ? Math.Max(limit, l) : Math.Min(limit, l);
                    }

                    return limit;
                }

                return From(configured);
            }

            int sf = (int)SessionLookup.Number(cfg, "support_filament", 0, o);
            int sif = (int)SessionLookup.Number(cfg, "support_interface_filament", 0, o);
            min = Math.Max(Limit(sf, true), Limit(sif, true));
            max = Math.Min(Limit(sf, false), Limit(sif, false));
        }

        if (extruders.Count == 0)
        {
            min = Math.Max(min, MinFrom(0));
            max = Math.Min(max, MaxFrom(0));
        }
        else
        {
            foreach (int e in extruders)
            {
                min = Math.Max(min, MinFrom(e + 1));
                max = Math.Min(max, MaxFrom(e + 1));
            }
        }

        min = Math.Min(min, layer);
        max = Math.Max(max, layer);

        // 原版：有筏时首个对象层取层高且不搭桥，首层不固定（first_object_layer_height_fixed = !has_raft || bridging）。
        bool raft = raftLayers > 0;
        return new AdaptiveSlicingParams(layer, raft ? layer : first, !raft, (float)objectHeight, min, max);
    }

    /// <summary>
    /// 对象的打印耗材（从 0 起，升序去重）〔Lix PrintRegion.cpp <c>collect_object_printing_extruders</c>，只取模型部件；原版注明不计涂色耗材〕。
    /// 按用途耗材为 0 时取部件耗材，越界取 1。
    /// </summary>
    private static List<int> ObjectExtruders(SessionConfig cfg, DocumentObject obj, int filamentCount)
    {
        var set = new SortedSet<int>();
        bool brim = SessionLookup.Text(cfg, "brim_type", obj.ExactConfig) is string bt && NativeOptionCodec.TrimC(bt) != "no_brim"
            && SessionLookup.Number(cfg, "brim_width", 0, obj.ExactConfig) > 0;
        foreach (DocumentVolume v in obj.Volumes)
        {
            if (v.Type != DocumentVolumeType.ModelPart)
            {
                continue;
            }

            var region = v.ExactConfig;
            int baseExtruder = SessionLookup.VolumeExtruder(obj, v);
            double Get(string key) => SessionLookup.Number(cfg, key, 0, region, obj.ExactConfig);
            void Add(string key)
            {
                int id = (int)Get(key);
                if (id <= 0)
                {
                    id = baseExtruder;
                }

                set.Add(id <= 0 || id > filamentCount ? 0 : id - 1);
            }

            double walls = Get("wall_loops");
            double top = Get("top_shell_layers");
            double bottom = Get("bottom_shell_layers");
            double density = Get("sparse_infill_density");
            bool sparse = density >= 0.00011;
            if (walls > 0 || brim)
            {
                Add("outer_wall_filament_id");
                if (walls > 1)
                {
                    Add("inner_wall_filament_id");
                }
            }

            if (sparse)
            {
                Add("sparse_infill_filament_id");
            }

            if (sparse || top > 0 || bottom > 0)
            {
                Add("internal_solid_filament_id");
            }

            if (top > 0)
            {
                Add("top_surface_filament_id");
            }

            if (bottom > 0)
            {
                Add("bottom_surface_filament_id");
            }
        }

        return [.. set];
    }

    /// <summary>
    /// 对象首实例下模型部件的最高点（mm）〔Lix：Model.cpp <c>ModelObject::max_z</c>，单实例时即首实例的包围盒顶〕；没有模型部件为 null。
    /// </summary>
    public static double? MaxZ(DocumentObject obj)
    {
        ArgumentNullException.ThrowIfNull(obj);
        Affine34 inst = obj.Instances[0].Transform;
        double top = double.NegativeInfinity;
        foreach (DocumentVolume v in obj.Volumes)
        {
            if (v.Type != DocumentVolumeType.ModelPart)
            {
                continue;
            }

            Affine34 m = v.Transform.Then(inst);
            double[] c = v.Mesh.CoordinatesMm;
            for (int p = 0; p + 2 < c.Length; p += 3)
            {
                top = Math.Max(top, m.Apply(c[p], c[p + 1], c[p + 2]).Z);
            }
        }

        return double.IsNegativeInfinity(top) ? null : top;
    }

    // ---- 自适应 ----

    /// <summary>
    /// 自适应层高曲线〔Lix Slicing.cpp〕：(0, 首层)，首层固定时再加 (首层, 首层)；之后逐层取尖点高度与上限的较小者，
    /// 相邻层差不超过 0.04 mm；最后补到对象顶。原版此处还按高度范围覆盖层高：会话不承载高度范围，略去（已登记差异）。
    /// </summary>
    public static List<double> Adaptive(AdaptiveSlicingParams sp, DocumentObject obj, float quality)
    {
        FaceZ[] faces = Prepare(obj);
        var profile = new List<double> { 0.0, sp.FirstObjectLayerHeight };
        if (sp.FirstObjectLayerHeightFixed)
        {
            profile.Add(sp.FirstObjectLayerHeight);
            profile.Add(sp.FirstObjectLayerHeight);
        }

        double printZ = sp.FirstObjectLayerHeight;
        int currentFacet = 0;
        while (printZ + Epsilon < sp.ObjectHeight)
        {
            if (profile.Count > MaxProfileValues)
            {
                return profile; // 已超原版的曲线预算：调用方拒绝，不再往下生成（超高对象会耗尽内存）
            }

            float height = (float)sp.MaxLayerHeight;
            float cusp = NextLayerHeight(sp, faces, (float)printZ, quality, ref currentFacet);
            height = Math.Min(cusp, height);
            double back = profile[^1];
            if (back < height && height - back > LayerHeightChangeStep)
            {
                height = (float)(back + LayerHeightChangeStep);
            }
            else if (back > height && back - height > LayerHeightChangeStep)
            {
                height = (float)(back - LayerHeightChangeStep);
            }

            profile.Add(printZ);
            profile.Add(height);
            printZ += height;
        }

        double gap = sp.ObjectHeight - profile[^2];
        if (gap > 0.0)
        {
            profile.Add(sp.ObjectHeight);
            profile.Add(Math.Clamp(gap, sp.MinLayerHeight, sp.MaxLayerHeight));
        }

        return profile;
    }

    /// <summary>
    /// 收集面：模型部件网格依次乘部件、首实例矩阵（每次结果存 float，同原版 its_transform），法向按 float 归一，
    /// 按 (z 下, z 上) 字典序排序〔SlicingAdaptive.cpp <c>prepare</c>〕。
    /// </summary>
    private static FaceZ[] Prepare(DocumentObject obj)
    {
        Affine34 inst = obj.Instances[0].Transform;
        var faces = new List<FaceZ>();
        foreach (DocumentVolume v in obj.Volumes)
        {
            if (v.Type != DocumentVolumeType.ModelPart)
            {
                continue;
            }

            double[] c = v.Mesh.CoordinatesMm;
            var pts = new float[c.Length];
            for (int p = 0; p + 2 < c.Length; p += 3)
            {
                (double x, double y, double z) = v.Transform.Apply((float)c[p], (float)c[p + 1], (float)c[p + 2]);
                (x, y, z) = inst.Apply((float)x, (float)y, (float)z);
                pts[p] = (float)x;
                pts[p + 1] = (float)y;
                pts[p + 2] = (float)z;
            }

            int[] t = v.Mesh.Triangles;
            for (int k = 0; k + 2 < t.Length; k += 3)
            {
                int a = t[k] * 3, b = t[k + 1] * 3, d = t[k + 2] * 3;
                float ax = pts[a], ay = pts[a + 1], az = pts[a + 2];
                float ux = pts[b] - ax, uy = pts[b + 1] - ay, uz = pts[b + 2] - az;
                float vx = pts[d] - ax, vy = pts[d + 1] - ay, vz = pts[d + 2] - az;
                float nx = (uy * vz) - (uz * vy);
                float ny = (uz * vx) - (ux * vz);
                float nz = (ux * vy) - (uy * vx);
                float sq = (nx * nx) + (ny * ny) + (nz * nz);
                if (sq > 0)
                {
                    float len = MathF.Sqrt(sq);
                    nx /= len;
                    ny /= len;
                    nz /= len;
                }

                float zMin = Math.Min(Math.Min(az, pts[b + 2]), pts[d + 2]);
                float zMax = Math.Max(Math.Max(az, pts[b + 2]), pts[d + 2]);
                faces.Add(new FaceZ(zMin, zMax, Math.Abs(nz), MathF.Sqrt((nx * nx) + (ny * ny))));
            }
        }

        FaceZ[] sorted = [.. faces];
        StableSort.Sort<FaceZ>(sorted, Comparer<FaceZ>.Create(static (f1, f2) => f1.ZMin != f2.ZMin ? f1.ZMin.CompareTo(f2.ZMin) : f1.ZMax.CompareTo(f2.ZMax)));
        return sorted;
    }

    /// <summary>面在允许的表面偏差下的最大层高：误差三角形面积公式，90° 时按粗糙度封顶〔SlicingAdaptive.cpp〕。</summary>
    private static float LayerHeightFromSlope(FaceZ face, float maxSurfaceDeviation) =>
        Math.Min(maxSurfaceDeviation / 0.184f, face.NCos > 1e-5 ? (float)(1.44 * maxSurfaceDeviation * MathF.Sqrt(face.NSin / face.NCos)) : float.MaxValue);

    /// <summary>从上一层顶 <paramref name="printZ"/> 起的下一层层高〔SlicingAdaptive.cpp <c>next_layer_height</c>〕。</summary>
    private static float NextLayerHeight(AdaptiveSlicingParams sp, FaceZ[] faces, float printZ, float quality, ref int currentFacet)
    {
        float height = (float)sp.MaxLayerHeight;
        float maxSurfaceDeviation = quality < 0.5f
            ? (float)Lerp(sp.MinLayerHeight, sp.LayerHeight, 2.0 * quality)
            : (float)Lerp(sp.MaxLayerHeight, sp.LayerHeight, 2.0 * (1.0 - quality));

        int id = currentFacet;
        bool firstHit = false;
        for (; id < faces.Length; id++)
        {
            FaceZ f = faces[id];
            if (f.ZMin >= printZ)
            {
                break;
            }

            if (f.ZMax > printZ)
            {
                if (!firstHit)
                {
                    firstHit = true;
                    currentFacet = id;
                }

                if (f.ZMax < printZ + Epsilon)
                {
                    continue;
                }

                height = Math.Min(height, LayerHeightFromSlope(f, maxSurfaceDeviation));
            }
        }

        height = Math.Max(height, (float)sp.MinLayerHeight);
        if (height > (float)sp.MinLayerHeight)
        {
            for (; id < faces.Length; id++)
            {
                FaceZ f = faces[id];
                if (f.ZMin >= printZ + height)
                {
                    break;
                }

                if (f.ZMax < printZ + Epsilon)
                {
                    continue;
                }

                float reduced = LayerHeightFromSlope(f, maxSurfaceDeviation);
                float zDiff = f.ZMin - printZ;
                if (reduced < zDiff)
                {
                    height = zDiff;
                }
                else if (reduced < height)
                {
                    height = reduced;
                }
            }

            height = Math.Max(height, (float)sp.MinLayerHeight);
        }

        return height;
    }

    /// <summary>原版 <c>lerp</c>（libslic3r.h）：(1 − t)·a + t·b。</summary>
    private static double Lerp(double a, double b, double t) => ((1.0 - t) * a) + (t * b);

    // ---------------------------------------------------------------- 平滑

    /// <summary>
    /// 层高平滑〔Lix Slicing.cpp〕：带偏置的高斯模糊连做 6 遍；首层固定时前 4 个值不动；数据不足 6 个值时原样返回。
    /// <paramref name="keepMin"/> 时每层不高于原值（工具传 false，同原版 bridge）。
    /// </summary>
    public static List<double> Smooth(List<double> profile, AdaptiveSlicingParams sp, uint radius, bool keepMin)
    {
        List<double> ret = profile;
        for (int count = 0; count < 6; count++)
        {
            ret = GaussBlur(ret, sp, radius, keepMin);
        }

        return ret;
    }

    private static List<double> GaussBlur(List<double> profile, AdaptiveSlicingParams sp, uint smoothingRadius, bool keepMin)
    {
        int skip = sp.FirstObjectLayerHeightFixed ? 4 : 0;
        if (profile.Count - skip < 6)
        {
            return profile;
        }

        uint radius = Math.Max(smoothingRadius, 1u);
        double[] kernel = GaussKernel(radius);
        int twoRadius = 2 * (int)radius;
        int size = profile.Count;
        var ret = new List<double>(size);
        for (int i = 0; i < skip; i++)
        {
            ret.Add(profile[i]);
        }

        double deltaH = sp.MaxLayerHeight - sp.MinLayerHeight;
        double invDeltaH = deltaH != 0.0 ? 1.0 / deltaH : 1.0;
        double maxDzBand = radius * sp.LayerHeight;
        for (int i = skip; i < size; i += 2)
        {
            double zi = profile[i];
            double hi = profile[i + 1];
            ret.Add(zi);
            double height = 0.0;
            int begin = Math.Max(i - twoRadius, skip);
            int end = Math.Min(i + twoRadius, size - 2);
            double weightTotal = 0.0;
            for (int j = begin; j <= end; j += 2)
            {
                int kernelId = (int)radius + ((j - i) / 2);
                double dz = Math.Abs(zi - profile[j]);
                if (dz * sp.LayerHeight <= maxDzBand)
                {
                    double dh = Math.Abs(sp.MaxLayerHeight - profile[j + 1]);
                    double weight = kernel[kernelId] * Math.Sqrt(dh * invDeltaH);
                    height += weight * profile[j + 1];
                    weightTotal += weight;
                }
            }

            height = Math.Clamp(weightTotal == 0 ? hi : height / weightTotal, sp.MinLayerHeight, sp.MaxLayerHeight);
            if (keepMin)
            {
                height = Math.Min(height, hi);
            }

            ret.Add(height);
        }

        return ret;
    }

    /// <summary>高斯核〔Slicing.cpp，取自 OpenCV AKAZE 的 getGaussianKernelSize〕：σ = 0.3·(r − 1) + 0.8。</summary>
    private static double[] GaussKernel(uint radius)
    {
        int size = (2 * (int)radius) + 1;
        var ret = new double[size];
        double sigma = (0.3 * ((double)radius - 1)) + 0.8;
        double twoSqSigma = 2.0 * sigma * sigma;
        double inv = 1.0 / Math.Sqrt(Math.PI * twoSqSigma);
        for (int i = 0; i < size; i++)
        {
            double x = i - (double)radius;
            ret[i] = inv * Math.Exp(-x * x / twoSqSigma);
        }

        return ret;
    }
}
