using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Paint;

namespace SlicerNet.Core.Session;

/// <summary>
/// 贴花的体积派生（D-DCL-003）：凸起、刻槽、嵌色凸起、底板；直边 / 倒角 / 圆角截面；随表面 / 平顶。投影贴花与第 1 步唯一形式以外的独立贴花都由这里派生
/// （<see cref="NeedsSolid"/>）。流程：二维准备（4.2，全部经 <see cref="RegionOps"/> 原生后端）→ 一张共用覆盖网格（4.3）→ 每顶点高度（4.4）→ 每个零件取子集拉成封闭实体（4.5）
/// → 检查（4.6–4.8）。覆盖网格的细分、叶裁切、捏点与皮壁照 Neotko Clay 移植（X-REF-003 第 11 节登记）。
/// </summary>
internal static partial class DecalSolid
{
    /// <summary>
    /// 派生器版本：进输入哈希，常量或算法变化即升。6：物体输入哈希写来源原文。7：按误差自适应加密。
    /// 8：刻入宿主的深度不再按最小厚度限深（对齐 Bambu Studio）：不建薄壁候选面、不做薄壁加密与底面再加密，不计 <c>thin-wall</c>；旧机制在 <see cref="WallClamp"/> 后面保留，打开时按版本 7 派生。
    /// </summary>
    public const int Version = 8;

    /// <summary>
    /// 旧的薄壁限深（缺省关）：为真时刻槽 / 嵌色按 <c>minWall</c> 做薄壁加密、限深与底面再加密，结果与版本 7 相同。
    /// Worker 启动时按环境变量 <c>SLICECORE_DECAL_WALL_CLAMP=1</c> 设定，测试直接设。进输入哈希与按贴花缓存的键（经 <see cref="EffectiveVersion"/>）。
    /// </summary>
    internal static bool WallClamp { get; set; }

    /// <summary>进输入哈希与缓存键的派生器版本：<see cref="WallClamp"/> 打开时是旧的 7（与改前的工程哈希相同，不重派生），否则 <see cref="Version"/>。</summary>
    internal static int EffectiveVersion => WallClamp ? 7 : Version;

    /// <summary>截面带的弦高误差容限 τ（mm）。</summary>
    internal const double ChordTolerance = 0.02;

    /// <summary>（测试与基准用）改 τ。</summary>
    internal static double? ChordToleranceOverride { get; set; }

    /// <summary>当前生效的 τ。</summary>
    internal static double Tau => ChordToleranceOverride ?? ChordTolerance;

    internal const int LeafSegmentLimit = 8;

    /// <summary>下沉 ς、抬出 λ、k_max（4 节记号）。</summary>
    public const double Sink = 0.05, Lift = 0.4, KMax = 2;

    /// <summary>提示代码。<c>overlap</c> 不再产生，只为读入旧文件保留。</summary>
    public static readonly string[] WarningCodes =
        ["clipped-backfacing", "clipped-outside", "steep", "thin-wall", "thin-detail", "overlap", "column-hits-model", "self-check"];

    internal const string SelfCheckCode = "self-check";

    /// <summary>（测试与 CI）自检不过即派生失败；生产为警告。</summary>
    internal static bool StrictChecks { get; set; }

    /// <summary>
    /// 生产中是否跑自检：自检提示只在应用 debug 打开时显示，关时不跑、省去每次约 0.25 s。
    /// 由 Worker 启动时按环境变量设定（<see cref="DecalDerivation.SelfChecks"/>）；<see cref="StrictChecks"/> 为真（测试与 CI）时总跑。
    /// </summary>
    internal static bool SelfChecks { get; set; }

    /// <summary>
    /// 旧的全宿主扫描：为真时焊合复制整个宿主、遮挡网格与入选面逐面扫全宿主、薄壁候选面新建 <c>TriangleSet</c>；缺省（假）走局部计算（派生零件与全扫描逐面相同）。
    /// Worker 启动时按环境变量 <c>SLICECORE_DECAL_FULL_SCAN=1</c> 设定，测试直接设。两条路径结果相同，所以不进按贴花缓存的键（<see cref="DecalSolidCache"/>），也不升派生器版本。
    /// </summary>
    internal static bool FullScan { get; set; }

    internal static Action<int, int, int>? SelectVisitHook { get; set; }

    internal static Action<Paint.DecalOcclusion>? OcclusionHook { get; set; }

    /// <summary><c>minWall</c> 的范围（3.2，0.19：0 = 关，同 Neotko <c>min_thick</c> 0–3）。</summary>
    internal const double MinWallMin = 0, MinWallMax = 3;

    /// <summary>（测试用）强制串行。</summary>
    internal static bool Serial { get; set; }

    /// <summary>（测试用）改小单零件三角形上限。</summary>
    internal static int? TriangleLimitOverride { get; set; }

    internal static Action<string>? CheckpointHook { get; set; }

    /// <summary>取消检查点：先调测试钩子，再查令牌；取消抛 <see cref="OperationCanceledException"/>，不被 <c>catch (DecalDeriveException)</c> 接住。</summary>
    internal static void Checkpoint(string stage, System.Threading.CancellationToken cancel)
    {
        CheckpointHook?.Invoke(stage);
        cancel.ThrowIfCancellationRequested();
        StageSink.Value?.Invoke(stage);
    }

    /// <summary>本次编辑的阶段回调（<see cref="DecalEdit.Apply(DocumentState, DecalEditRequest, System.Threading.CancellationToken, Action{int}?)"/> 设；随执行上下文流到并行派生的线程）。</summary>
    internal static readonly System.Threading.AsyncLocal<Action<string>?> StageSink = new();

    /// <summary>派生阶段 → 进度（二维准备 10、覆盖网格 10–50、零件构造 50–80）。</summary>
    internal static int StagePercent(string stage) => stage switch
    {
        "start" or "prepare2d" or "partition" or "host" or "host-weld" or "host-bvh" or "context" or "local-occlusion" => 10,
        "cover-select" or "cover-split" or "local-select" => 20,
        "cover-clip" => 40,
        "cover" or "bvh" or "part" => 50,
        "heights" or "column" => 60,
        "normalize" or "selfcheck" => 75,
        "paint-host" or "paint-group" or "deriver" => 80,
        _ => 0,
    };

    public const string FlatLiftMessage = "Flat top rises more than maxLift over this surface; use the follow top instead";
    public const string FoldMessage = "Decal surface folds in this projection; use parallel projection or the follow top";
    public const string NativeMessage = "Decal volumes need the native polygon library";
    public const string EmptyMessage = "Decal has no outline left after offset";
    public const string ClipMessage = "Decal outline could not be cut exactly on this surface";
    public const string InvalidMessage = "Decal produced invalid geometry";
    public const string TooManyMessage = "Decal part has more than 2,000,000 triangles";

    /// <summary>贴花要由本派生器派生（版本判定、输入哈希、派生器选择共用）：有体积组，且不是最小派生器的唯一形式（独立放置、恰好一组 <c>raise</c>、参数只有 <c>height</c>、组身份规范）。</summary>
    public static bool NeedsSolid(DocumentDecal d)
    {
        ArgumentNullException.ThrowIfNull(d);
        if (!DecalGroups.HasVolume(d))
        {
            return false;
        }

        bool stepOne = d.Placement.Kind == DecalPlacementKind.Standalone && d.Groups.Length == 1 && d.Groups[0].Effect == DecalGroups.Raise
            && d.Params.Count == 1 && d.Params.ContainsKey("height") && DecalGroups.CanonicalIdentity(d);
        return !stepOne;
    }

    /// <summary>组身份校验：GroupKey 在 0..1023、贴花内唯一，NextGroupKey 大于全部 GroupKey 且 ≤ 1024。合格为 null。</summary>
    public static string? IdentityError(DocumentDecal d)
    {
        ArgumentNullException.ThrowIfNull(d);
        var seen = new HashSet<int>();
        int max = -1;
        for (int i = 0; i < d.Groups.Length; i++)
        {
            int k = DecalGroups.KeyOf(d, i);
            if (k < 0 || k > DecalGroups.MaxKey || !seen.Add(k))
            {
                return "Decal group keys must be unique and within 0..1023.";
            }

            max = Math.Max(max, k);
        }

        int next = DecalGroups.NextKeyOf(d);
        return next <= max || next > DecalGroups.MaxKey + 1 ? "Decal nextGroupKey must exceed every group key and be at most 1024." : null;
    }

    internal sealed record SolidParams(
        double Height, double Depth, string Profile, double Width, string Top, double Drop, double MaxLift, double MinWall, double Offset,
        string? Plate, double PlateMargin, double PlateHeight, double PlateRadius, double Edge)
    {
        public bool Straight => Profile == "straight";

        public bool Flat => Top == "flat";

        public double E(double delta)
        {
            if (Straight)
            {
                return 1;
            }

            double t = Math.Min(delta / Width, 1);
            if (t <= 0)
            {
                return 0;
            }

            if (Profile == "chamfer")
            {
                return t;
            }

            double u = 1 - t;
            return Math.Sqrt(Math.Max(0, 1 - (u * u)));
        }
    }

    internal static readonly IReadOnlyDictionary<string, (double Min, double Max)> NumberRanges = new Dictionary<string, (double, double)>(StringComparer.Ordinal)
    {
        ["height"] = (DecalDeriver.MinHeight, DecalDeriver.MaxHeight),
        ["depth"] = (0.05, 100),
        ["width"] = (0.05, 10),
        ["minWall"] = (MinWallMin, MinWallMax),
        ["offset"] = (-2, 2),
        ["plateMargin"] = (0, 50),
        ["plateHeight"] = (0.2, 20),
        ["plateRadius"] = (0, 50),
        ["edge"] = (DecalPainter.MinEdge, DecalPainter.MaxEdge),
    };

    /// <summary>
    /// 读工程时的越界夹回（6 节，0.19，照 Neotko 读入 <c>std::clamp</c>）：<see cref="NumberRanges"/> 里的键，文本是有限数且超出范围时改为最近的边界值
    /// （按 <c>XmlText.Number</c> 规整）；其余键与不能解析的文本原样保留，由 <see cref="Check"/> 在派生时判定。
    /// </summary>
    internal static ImmutableSortedDictionary<string, string> ClampParams(ImmutableSortedDictionary<string, string> map)
    {
        ImmutableSortedDictionary<string, string> result = map;
        foreach (KeyValuePair<string, string> kv in map)
        {
            if (NumberRanges.TryGetValue(kv.Key, out (double Min, double Max) r)
                && double.TryParse(kv.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double x) && double.IsFinite(x) && (x < r.Min || x > r.Max))
            {
                result = result.SetItem(kv.Key, SlicerNet.Core.Mdl.ThreeMf.Write.XmlText.Number(Math.Clamp(x, r.Min, r.Max)));
            }
        }

        return result;
    }

    private static readonly string[] ParamKeys =
        ["depth", "drop", "edge", "height", "maxLift", "minWall", "offset", "plate", "plateHeight", "plateMargin", "plateRadius", "profile", "top", "width"];

    /// <summary>贴花的组合规则与参数校验（decal-edit 入口与派生共用）。合格时 <paramref name="p"/> 为规整参数、返回 null；否则返回英文原因。</summary>
    internal static string? Check(DocumentDecal d, out SolidParams? p)
    {
        ArgumentNullException.ThrowIfNull(d);
        p = null;
        if (d.Groups.IsDefaultOrEmpty || d.Groups.Length > DecalPainter.MaxGroups)
        {
            return "Decal needs 1..64 groups.";
        }

        if (IdentityError(d) is { } identity)
        {
            return identity;
        }

        bool projected = d.Placement.Kind == DecalPlacementKind.Projection;
        if (projected && d.Placement.Projection is null)
        {
            return "Projected decal has no placement.";
        }

        int raise = 0, plate = 0, carve = 0, inlay = 0, other = 0;
        foreach (DecalGroup g in d.Groups)
        {
            if (g.Filament < 0 || g.Filament > (int)EnforcerBlockerType.ExtruderMax)
            {
                return "Decal group filament must be 0..255.";
            }

            switch (g.Effect)
            {
                case DecalGroups.Raise: raise++; break;
                case DecalGroups.Plate: plate++; break;
                case DecalGroups.Engrave: carve++; break;
                case DecalGroups.Inlay: inlay++; break;
                case DecalGroups.Paint: other++; break;
                default: return "Decal group effect '" + g.Effect + "' is unknown.";
            }

            if (g.Effect == DecalGroups.Plate)
            {
                if (!g.Polygons.IsDefaultOrEmpty || g.Scale != 1)
                {
                    return "Decal plate groups have no outline and scale 1.";
                }
            }
            else if (!double.IsFinite(g.Scale) || g.Scale <= 0 || g.Polygons.IsDefaultOrEmpty)
            {
                return "Decal has no printable outline.";
            }
        }

        if (!projected && (carve + inlay + other > 0 || raise < 1 || plate > 1))
        {
            return "Standalone decals need raise groups and at most one plate group.";
        }

        if (plate > 1 || (plate == 1 && (raise < 1 || carve + inlay + other > 0)))
        {
            return "A decal with a plate needs every other group to be raise.";
        }

        var v = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> kv in d.Params)
        {
            if (Array.IndexOf(ParamKeys, kv.Key) < 0)
            {
                return "Decal param '" + kv.Key + "' is unknown.";
            }

            v[kv.Key] = kv.Value;
        }

        string? error = null;
        double Num(string key, double min, double max, double fallback, bool required, string range)
        {
            if (!v.TryGetValue(key, out string? text))
            {
                if (required)
                {
                    error ??= "Decal param " + key + " is required.";
                }

                return fallback;
            }

            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double x) || !double.IsFinite(x) || x < min || x > max)
            {
                error ??= "Decal param " + key + " must be " + range + ".";
            }

            return x;
        }

        double Ranged(string key, double fallback, bool required, string range) =>
            Num(key, NumberRanges[key].Min, NumberRanges[key].Max, fallback, required, range);

        string Word(string key, string[] allowed, string? fallback)
        {
            if (!v.TryGetValue(key, out string? text))
            {
                if (fallback is null)
                {
                    error ??= "Decal param " + key + " is required.";
                }

                return fallback ?? allowed[0];
            }

            if (Array.IndexOf(allowed, text) < 0)
            {
                error ??= "Decal param " + key + " must be one of " + string.Join(", ", allowed) + ".";
            }

            return text;
        }

        double height = Ranged("height", 0, raise + inlay > 0, "0.05..100");
        double depth = Ranged("depth", 0, carve + inlay > 0, "0.05..100");
        string profile = Word("profile", ["straight", "chamfer", "round"], "straight");
        double width = Ranged("width", 0, profile != "straight", "0.05..10");
        string top = Word("top", ["follow", "flat"], "follow");
        double minWall = Ranged("minWall", 0.42, false, "0..3");
        double drop = 0;
        if (v.ContainsKey("drop"))
        {
            drop = Num("drop", 0, Math.Max(height, 0), 0, false, "0..height");
            if (top != "flat" || profile == "straight")
            {
                error ??= "Decal param drop needs top flat and a chamfer or round profile.";
            }
            else if (height - drop < minWall)
            {
                error ??= "Decal height minus drop must be at least minWall.";
            }
        }

        double maxLift = 3 * height;
        if (v.ContainsKey("maxLift"))
        {
            maxLift = Num("maxLift", double.Epsilon, 1e6, 0, false, "greater than height");
            if (!(maxLift > height))
            {
                error ??= "Decal param maxLift must exceed height.";
            }
        }

        double offset = Ranged("offset", 0, false, "-2..2");
        string? plateShape = null;
        double margin = 0, plateHeight = 0, radius = 0;
        if (plate == 1)
        {
            plateShape = Word("plate", ["rect", "roundrect", "follow"], null);
            margin = Ranged("plateMargin", 0, false, "0..50");
            plateHeight = Ranged("plateHeight", 0, true, "0.2..20");
            if (v.ContainsKey("plateRadius"))
            {
                radius = Ranged("plateRadius", 0, false, "0..50");
                if (plateShape != "roundrect")
                {
                    error ??= "Decal param plateRadius needs plate roundrect.";
                }
            }
        }
        else if (v.ContainsKey("plate") || v.ContainsKey("plateMargin") || v.ContainsKey("plateHeight") || v.ContainsKey("plateRadius"))
        {
            error ??= "Decal plate params need a plate group.";
        }

        double edge = Ranged("edge", DecalPainter.DefaultEdge, false, "0.01..0.2");
        if (error is not null)
        {
            return error;
        }

        p = new SolidParams(height, depth, profile, width, top, drop, maxLift, minWall, offset, plateShape, margin, plateHeight, radius, edge);
        return null;
    }

    // ---------------------------------------------------------------- 结果

    /// <summary>一个贴花的派生结果：零件（按 Seq 升序）、提示（代码 → 计数）、体积零件覆盖三角形数、被裁掉的面积占比（%，0–100）。</summary>
    internal sealed record Result(List<DerivedVolume> Parts, SortedDictionary<string, int> Warnings, long Covered, double ClippedPercent);

    /// <summary>Seq 编码：凸起 / 嵌色上部 = g，刻槽 = 1024，嵌色修饰体 = 2048 + g，底板 = 3072 + g（g 为组的 GroupKey，≤ 1023）。底板也按组身份编码，换了底板组的新底板不继承旧底板零件的配置。</summary>
    internal const int EngraveSeq = 1024, InlaySeqBase = 2048, PlateSeq = 3072;

    // ---- 二维准备 ----

    /// <summary>卡片平面整数坐标的单位：1e-5 mm（10 nm）。</summary>
    internal const double Unit = 1e-5;

    /// <summary>二维准备的结果：每组（下标对应 <see cref="DocumentDecal.Groups"/>）差集后的区域（卡片平面整数坐标；plate 组与被丢弃的组为 null）、底板区域，以及图形坐标中心（同 <see
    /// cref="DecalPainter.Masks"/>）。</summary>
    internal sealed record Plan2D(PolygonSet?[] Groups, PolygonSet? Plate, double CentreX, double CentreY);

    /// <summary>规整、偏置、后组覆盖前组、底板。贴花有体积组且它们全部为空时抛"偏置后没有图形"。</summary>
    internal static Plan2D Prepare(DocumentDecal d, SolidParams p)
    {
        if (!Geo.Region.Clipper.NativeClipper.Enabled)
        {
            throw new DecalDeriveException(NativeMessage, d.Key);
        }

        (double cx, double cy) = DecalPainter.GraphicCentre(d);
        var options = default(RegionOptions);
        int n = d.Groups.Length;
        var regions = new PolygonSet?[n];
        for (int g = 0; g < n; g++)
        {
            DecalGroup group = d.Groups[g];
            if (group.Effect == DecalGroups.Plate)
            {
                continue;
            }

            var rings = new List<Point2[]>();
            foreach (DecalPolygon poly in group.Polygons)
            {
                rings.Add(CardRing(d, poly.Contour, group.Scale, cx, cy));
                foreach (ImmutableArray<Point2> h in poly.Holes.IsDefault ? [] : poly.Holes)
                {
                    rings.Add(CardRing(d, h, group.Scale, cx, cy));
                }
            }

            PolygonSet set = RegionOps.Normalize(RingInput.FromRings(rings), FillRule.NonZero, options);
            if (p.Offset != 0 && set.Count > 0)
            {
                set = RegionOps.Offset(RingInput.FromSet(set), Llround(p.Offset / Unit),
                    new OffsetOptions { Join = JoinKind.Round, ArcTolerance = 500 });
            }

            regions[g] = set.Count == 0 ? null : set;
        }

        // 2 后组覆盖前组：P_g ← P_g − ∪_{j>g} P_j（着色组也参与）。
        PolygonSet? later = null;
        for (int g = n - 1; g >= 0; g--)
        {
            if (regions[g] is not { } set)
            {
                continue;
            }

            PolygonSet own = set;
            if (later is not null)
            {
                set = RegionOps.Difference(RingInput.FromSet(set), FillRule.NonZero, RingInput.FromSet(later), FillRule.NonZero, options);
                later = RegionOps.Union(RingInput.FromRings([.. Rings(later), .. Rings(own)]), FillRule.NonZero, options);
            }
            else
            {
                later = own;
            }

            regions[g] = set.Count == 0 ? null : set;
        }

        bool anyVolume = false, anyLeft = false;
        for (int g = 0; g < n; g++)
        {
            if (d.Groups[g].Effect is DecalGroups.Raise or DecalGroups.Engrave or DecalGroups.Inlay)
            {
                anyVolume = true;
                anyLeft |= regions[g] is not null;
            }
        }

        if (anyVolume && !anyLeft)
        {
            throw new DecalDeriveException(EmptyMessage, d.Key);
        }

        // 3 底板：U = ∪ 凸起组。
        PolygonSet? plate = null;
        if (p.Plate is { } shape)
        {
            var u = new List<Point2[]>();
            for (int g = 0; g < n; g++)
            {
                if (d.Groups[g].Effect == DecalGroups.Raise && regions[g] is { } set)
                {
                    u.AddRange(Rings(set));
                }
            }

            PolygonSet union = RegionOps.Union(RingInput.FromRings(u), FillRule.NonZero, options);
            long r = Llround(p.PlateMargin / Unit);
            if (shape == "follow")
            {
                PolygonSet grown = r == 0 ? union : RegionOps.Offset(RingInput.FromSet(union), r, new OffsetOptions { Join = JoinKind.Round, ArcTolerance = 500 });
                var outers = new List<Point2[]>();
                for (int i = 0; i < grown.Count; i++)
                {
                    outers.Add(grown[i].Outer.ToArray());
                }

                plate = RegionOps.Normalize(RingInput.FromRings(outers), FillRule.NonZero, options);
            }
            else
            {
                long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
                foreach (Point2[] ring in Rings(union))
                {
                    foreach (Point2 q in ring)
                    {
                        minX = Math.Min(minX, q.X);
                        minY = Math.Min(minY, q.Y);
                        maxX = Math.Max(maxX, q.X);
                        maxY = Math.Max(maxY, q.Y);
                    }
                }

                (minX, minY, maxX, maxY) = (minX - r, minY - r, maxX + r, maxY + r);
                Point2[] rect = shape == "rect"
                    ? [new(minX, minY), new(maxX, minY), new(maxX, maxY), new(minX, maxY)]
                    : RoundRect(minX, minY, maxX, maxY, p.PlateRadius / Unit);
                plate = RegionOps.Normalize(RingInput.FromRings([rect]), FillRule.NonZero, options);
            }

            if (plate.Count == 0)
            {
                plate = null;
            }
        }

        return new Plan2D(regions, plate, cx, cy);
    }

    /// <summary>圆角矩形：四角换成半径 ρ 的圆弧，每 90° 固定 32 段；ρ 超过半边长时取半边长。</summary>
    private static Point2[] RoundRect(long minX, long minY, long maxX, long maxY, double radius)
    {
        double rho = Math.Min(radius, Math.Min(maxX - minX, maxY - minY) / 2.0);
        if (!(rho > 0))
        {
            return [new(minX, minY), new(maxX, minY), new(maxX, maxY), new(minX, maxY)];
        }

        var pts = new List<Point2>(4 * 33);
        (double X, double Y, double A0)[] corners =
        [
            (maxX - rho, minY + rho, -Math.PI / 2),
            (maxX - rho, maxY - rho, 0),
            (minX + rho, maxY - rho, Math.PI / 2),
            (minX + rho, minY + rho, Math.PI),
        ];
        foreach ((double x, double y, double a0) in corners)
        {
            for (int k = 0; k <= 32; k++)
            {
                double a = a0 + (Math.PI / 2 * k / 32);
                var q = new Point2(Llround(x + (rho * Math.Cos(a))), Llround(y + (rho * Math.Sin(a))));
                if (pts.Count == 0 || pts[^1] != q)
                {
                    pts.Add(q);
                }
            }
        }

        return [.. pts];
    }

    /// <summary>四舍五入、半数远离零（= C <c>llround</c>）：x − trunc(x) 在 |x| &lt; 2^52 时精确。</summary>
    internal static long Llround(double x)
    {
        double r = Math.Truncate(x);
        if (Math.Abs(x - r) >= 0.5)
        {
            r += Math.Sign(x);
        }

        return (long)r;
    }

    /// <summary>集合的全部环（外环在前、孔随后）。</summary>
    internal static IEnumerable<Point2[]> Rings(PolygonSet set)
    {
        for (int i = 0; i < set.Count; i++)
        {
            Polygon poly = set[i];
            yield return poly.Outer.ToArray();
            for (int h = 0; h < poly.HoleCount; h++)
            {
                yield return poly.Hole(h).ToArray();
            }
        }
    }

    /// <summary>组的整数点 → 卡片平面整数坐标：图形 g = (X·Scale − cx, Y·Scale − cy)，卡片 q = L·g + off（独立对象 q = g），乘 1e5 取整。</summary>
    private static Point2[] CardRing(DocumentDecal d, ImmutableArray<Point2> ring, double scale, double cx, double cy)
    {
        ImmutableArray<Point2> r = ring.IsDefault ? [] : ring;
        var result = new Point2[r.Length];
        DecalProjection? proj = d.Placement.Projection;
        for (int i = 0; i < r.Length; i++)
        {
            double gx = (r[i].X * scale) - cx, gy = (r[i].Y * scale) - cy;
            double qx = gx, qy = gy;
            if (proj is not null)
            {
                qx = ((proj.L00 * gx) + (proj.L01 * gy)) + proj.OffX;
                qy = ((proj.L10 * gx) + (proj.L11 * gy)) + proj.OffY;
            }

            result[i] = new Point2(Llround(qx / Unit), Llround(qy / Unit));
        }

        return result;
    }

    /// <summary>卡片平面毫米 → 图形坐标（L⁻¹(q − off)；独立对象恒等）。</summary>
    internal static (double X, double Y) CardToGraphic(DocumentDecal d, double qx, double qy)
    {
        if (d.Placement.Projection is not { } p)
        {
            return (qx, qy);
        }

        double det = (p.L00 * p.L11) - (p.L01 * p.L10);
        double x = qx - p.OffX, y = qy - p.OffY;
        return (((p.L11 * x) - (p.L01 * y)) / det, ((p.L00 * y) - (p.L10 * x)) / det);
    }

    internal static List<Paint.PolygonMask2D> PaintMasks(DocumentDecal d)
    {
        if (Check(d, out SolidParams? p) is { } error)
        {
            throw new DecalDeriveException(error.TrimEnd('.'), d.Key);
        }

        Plan2D plan = Prepare(d, p!);
        var masks = new List<Paint.PolygonMask2D>(d.Groups.Length);
        for (int g = 0; g < d.Groups.Length; g++)
        {
            var rings = new List<IReadOnlyList<(double X, double Y)>>();
            var holes = new List<bool>();
            if (d.Groups[g].Effect == DecalGroups.Paint && plan.Groups[g] is { } set)
            {
                for (int i = 0; i < set.Count; i++)
                {
                    Polygon poly = set[i];
                    rings.Add(ToGraphic(d, poly.Outer));
                    holes.Add(false);
                    for (int h = 0; h < poly.HoleCount; h++)
                    {
                        rings.Add(ToGraphic(d, poly.Hole(h)));
                        holes.Add(true);
                    }
                }
            }

            masks.Add(new Paint.PolygonMask2D(rings, holes));
        }

        return masks;
    }

    private static (double X, double Y)[] ToGraphic(DocumentDecal d, ReadOnlySpan<Point2> ring)
    {
        var r = new (double X, double Y)[ring.Length];
        for (int i = 0; i < ring.Length; i++)
        {
            r[i] = CardToGraphic(d, ring[i].X * Unit, ring[i].Y * Unit);
        }

        return r;
    }
}
