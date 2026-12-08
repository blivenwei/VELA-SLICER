using System;
using System.Collections.Generic;
using SlicerNet.Core.Numerics;
using SlicerNet.Core.Geo;

namespace SlicerNet.Core.GCode;

/// <summary>模板读回的某个轴：是否被赋值，以及赋值后的 nm。</summary>
internal readonly record struct AxisReadback(bool Assigned, long Nm)
{
    public static AxisReadback NotAssigned => default;
}

/// <summary>
/// 只含 E 的行（无 X / Y / Z）的来源，由调用方显式给出。只有回抽恢复类（<see cref="Deretract"/>、<see cref="ToolchangeRestore"/>、<see cref="TowerDeretract"/>）可以写正向 E；
/// 起挤（料架起挤、开打模板中的起挤线）只由模板写，不经本类型。
/// </summary>
internal enum EOnlySource : byte
{
    /// <summary>挤出路径、擦嘴、塔路径的一段（带 XY 的运动）因 XY 文本未变化退化成只含 E：正向即违反断言。</summary>
    PathSegment,

    Retract,

    /// <summary>回抽恢复：空驶之后、下一次挤出之前，进塔之后。</summary>
    Deretract,

    ToolchangeRetract,

    ToolchangeRestore,

    TowerRetract,

    TowerDeretract,

    /// <summary>塔接口层零长度预挤出的显式 E〔照 Lix WipeTower2.cpp〕：长度固定、F 受体积流量限，原版同样写出。</summary>
    TowerPreExtrude,
}

/// <summary>
/// 写出器唯一的位置 / 运动模态状态与普通 G1 的成行。X、Y 总是成对写出（任一轴的输出文本变化或未知则两轴都写；唯一例外是换刀前安全移动 <see cref="TrySafetyY"/>）；
/// 带 XY 的挤出行不带 F，速度变化写成单独一行 <c>G1 F{f}</c>（<see cref="TryFeed"/>）；Z 运动不同时挤出；"值未变化"按输出文本判断；模板含运动后 F 未知。
/// 文本经 <see cref="LineFamilyTable"/> 的 <c>move.plain</c> 族渲染。
/// <para>坐标偏移：<see cref="X"/>、<see cref="Y"/>、<see cref="Z"/> 与各方法的坐标参数都是床 / 打印坐标；只在排成文本时换成 G-code 坐标：
/// x − 当前头 <c>extruder_offset</c>.x、y − .y、z + <c>z_offset</c>〔照 Lix GCode.cpp point_to_gcode〕。文本缓存存 G-code 文本。</para>
/// </summary>
internal sealed class MotionState
{
    private const int AxisCount = 3;
    private const int TextCapacity = 64;

    private readonly LineFamily _plain;
    private readonly LineFamily _tower;
    private readonly LineFamily _towerE;
    private readonly LineFamily _towerArc;
    private readonly LineFamily _arcCw;
    private readonly LineFamily _arcCcw;
    private readonly LineFamily _spiralArc;
    private readonly long?[] _position = new long?[AxisCount];
    private long? _towerGenX, _towerGenY;   // 塔生成器的当前点（上一次塔 G1 的目标，不论是否写出）：精确点
    private long? _towerSnapX, _towerSnapY; // 同一点吸附后的坐标
    private bool _towerGenExact;            // 上一点给了精确点
    private readonly byte[][] _lastText = [new byte[TextCapacity], new byte[TextCapacity], new byte[TextCapacity]];
    private readonly int[] _lastTextLength = new int[AxisCount];
    private readonly byte[] _lastFeedText = new byte[TextCapacity];
    private int _lastFeedLength = -1;
    private double _lastFeedValue;
    private double _lastFeedMin = SpeedPlanner.MinFeedMmPerMin;
    private readonly long _zOffset;
    private long _offX;
    private long _offY;

    public MotionState(LineFamilyTable families, long zOffsetNm = 0)
    {
        ArgumentNullException.ThrowIfNull(families);
        _zOffset = zOffsetNm;
        _plain = families["move.plain"];
        _tower = families["move.tower"];
        _towerE = families["move.tower_e"];
        _towerArc = families["move.tower_arc"];
        _arcCw = families["move.arc_cw"];
        _arcCcw = families["move.arc_ccw"];
        _spiralArc = families["move.spiral_arc"];
        InvalidateAll();
    }

    private bool _extruded;

    /// <summary>
    /// 上一条写出的运动行是否为挤出（XY 运动且 E 增量 &gt; 0：直线、圆弧、塔路径）；读后清零。各头范围检查用。
    /// </summary>
    public bool TakeExtruded()
    {
        bool e = _extruded;
        _extruded = false;
        return e;
    }

    public long? X => _position[0];

    public long? Y => _position[1];

    public long? Z => _position[2];

    public long ZOffsetNm => _zOffset;

    /// <summary>
    /// 挤出运动打印坐标 Z 的下限（nm）：写出器取第 0 输出层 Z − 100 nm；
    /// 写过 Z 抗锯齿路径后降到原版 "very low z" 的 0.1 mm − 100 nm（轮廓 Z 另由该下限拦截）。未设为 <see cref="long.MinValue"/>，只查物理 Z ≥ 0。
    /// </summary>
    public long ExtrudeFloorNm { get; set; } = long.MinValue;

    public long HeadOffsetXNm => _offX;

    /// <summary>当前头的 <c>extruder_offset</c>.y（nm）。</summary>
    public long HeadOffsetYNm => _offY;

    /// <summary>当前位置的 G-code 坐标（模板 <c>position</c> 用；未知轴为 null）；写出器位置含两种偏移。</summary>
    public long?[] GcodePosition() => [_position[0] - _offX, _position[1] - _offY, _position[2] + _zOffset];

    /// <summary>当前 Y 的 G-code 坐标（换刀前安全 Y 的判据按机器坐标比较）；未知为 null。</summary>
    public long? GcodeY => _position[1] - _offY;

    /// <summary>F 是否已知（上一次写出的 F 在固件中仍然有效）。</summary>
    public bool FeedKnown => _lastFeedLength >= 0;

    /// <summary>当前生效的 F（mm/min）；未知为 null（温度解析的简化估时用）。</summary>
    public double? FeedValue => _lastFeedLength >= 0 ? _lastFeedValue : null;

    /// <summary>下一条含 XYZ 的运动必须是首条定位运动（同时写 X、Y）。</summary>
    public bool NeedsPositioning { get; private set; }

    /// <summary>
    /// 平面运动（挤出或空移）：<c>G1 X Y [Z] [E] [F]</c>。<paramref name="eUnits"/> 为本行的相对 E 增量（10⁻⁵ mm 整数，0 不写）；
    /// <paramref name="feedMmPerMin"/> 只用于空移（挤出行不带 F，传 null）。返回 false 表示整行省略。
    /// </summary>
    public bool TryMove(Span<byte> buffer, long x, long y, long? z, long eUnits, double? feedMmPerMin, out int length) =>
        TryMove(buffer, x, y, z, eUnits, feedMmPerMin, forceZ: false, out length);

    public bool TryMove(Span<byte> buffer, long x, long y, long? z, long eUnits, double? feedMmPerMin, bool forceZ, out int length) =>
        TryMove(buffer, x, y, z, eUnits, feedMmPerMin, forceZ, zeroE: false, out length);

    /// <summary>
    /// 挤出路径段：挤出量不为 0（<paramref name="nonzero"/>）时 E 恒写，增量取整为 0 也写 <c>E0</c>；挤出量恰为 0 时同空驶不写 E〔照 Lix GCodeWriter.cpp extrude_to_xy：|dE| ≤ ε 才不 emit_e〕。
    /// 没有 XY 时同 <see cref="TryMove(Span{byte}, long, long, long?, long, double?, out int)"/>。
    /// </summary>
    public bool TryExtrude(Span<byte> buffer, long x, long y, long? z, long eUnits, bool nonzero, out int length) =>
        TryMove(buffer, x, y, z, eUnits, null, forceZ: false, zeroE: nonzero, out length);

    private bool TryMove(Span<byte> buffer, long x, long y, long? z, long eUnits, double? feedMmPerMin, bool forceZ, bool zeroE, out int length)
    {
        if (eUnits != 0 && feedMmPerMin.HasValue)
        {
            throw new InvalidOperationException("an extruding XY move must not carry F (S-GC-000 3.2.3-2(a))");
        }


        if (_position[2] is null && !z.HasValue)
        {
            throw new InvalidOperationException("Z is unknown and must be written by this move (S-MACRO-001 3.3.7 rule 5)");
        }

        Span<byte> xt = stackalloc byte[TextCapacity];
        Span<byte> yt = stackalloc byte[TextCapacity];
        Span<byte> zt = stackalloc byte[TextCapacity];
        int xn = WriteGrid.FormatXy(x - _offX, xt);
        int yn = WriteGrid.FormatXy(y - _offY, yt);
        // forceZ（抬升余段）时 XY 也恒写：原版 emit_xyz 三轴都写，余段终点取整后与抬升终点重合时仍写一行。
        bool writeXy = (forceZ && z.HasValue) || NeedsPositioning || Changed(0, xt[..xn]) || Changed(1, yt[..yn]);
        bool writeZ = false;
        int zn = 0;
        if (z is long zv)
        {
            zn = NumberFormatter.FormatNm(Physical(zv, eUnits > 0), 3, zt, NumberFormatOptions.TokenS);
            writeZ = forceZ || Changed(2, zt[..zn]);
        }
        else if (eUnits > 0 && _position[2] is long cz)
        {
            Physical(cz, extruding: true);
        }

        bool writeF = feedMmPerMin is double f && FeedTextChanged(f, out _);
        if (!writeXy && !writeZ && eUnits == 0 && !writeF)
        {
            length = 0;
            return false;
        }

        if (!writeXy && (writeZ || eUnits != 0 || writeF))
        {
            if (writeZ && eUnits != 0)
            {
                throw new InvalidOperationException("Z may change together with extrusion only on a move with XY (S-GC-000 3.2.3-2(a): X Y Z E)");
            }

            return TryAxisOnly(buffer, writeZ ? z : null, eUnits, writeF ? feedMmPerMin : null, EOnlySource.PathSegment, out length);
        }

        length = LineFamilyTable.RenderG1Plain(_plain, WriteGrid.Round(x - _offX), WriteGrid.Round(y - _offY), writeZ ? z + _zOffset : null, eUnits != 0 || zeroE ? eUnits : null, writeF ? feedMmPerMin : null, buffer);
        Remember(0, xt[..xn], x);
        Remember(1, yt[..yn], y);
        if (writeZ)
        {
            Remember(2, zt[..zn], z!.Value);
        }

        if (writeF)
        {
            RememberFeed(feedMmPerMin!.Value);
        }

        _extruded = eUnits > 0;
        NeedsPositioning = false;
        return true;
    }

    /// <summary>
    /// 圆弧挤出：<c>G2</c>（<paramref name="ccw"/> 为假）/ <c>G3</c> <c>X Y I J E</c>〔照 Lix GCodeWriter.cpp extrude_arc_to_xy：X Y 恒写、I J
    /// 为圆心相对起点的偏移（mm 3 位）、E 恒写（增量取整为 0 也写 E0）〕。
    /// 终点 XY 须与当前写出位置不同（调用方按 <see cref="WouldWriteExtrusionXy"/> 判过；终点等于起点的 G2 / G3 在固件中是整圈）。
    /// <paramref name="iNm"/>、<paramref name="jNm"/> 为圆心 − 起点（nm，与头偏移无关）。
    /// </summary>
    public bool TryArc(Span<byte> buffer, long x, long y, long iNm, long jNm, long eUnits, bool ccw, out int length)
    {
        if (_position[2] is null)
        {
            throw new InvalidOperationException("Z is unknown before an arc extrusion (S-MACRO-001 3.3.7 rule 5)");
        }

        Physical(_position[2]!.Value, extruding: eUnits > 0);

        Span<byte> xt = stackalloc byte[TextCapacity];
        Span<byte> yt = stackalloc byte[TextCapacity];
        int xn = WriteGrid.FormatXy(x - _offX, xt);
        int yn = WriteGrid.FormatXy(y - _offY, yt);
        ReadOnlySpan<KeyValuePair<string, GcArg>> args =
        [
            new("x", GcArg.Of(WriteGrid.Round(x - _offX))),
            new("y", GcArg.Of(WriteGrid.Round(y - _offY))),
            new("i", GcArg.Of(iNm)),
            new("j", GcArg.Of(jNm)),
            new("e", GcArg.Of(eUnits)),
        ];
        length = LineFamilyTable.RenderTemplate(ccw ? _arcCcw : _arcCw, args, buffer);
        Remember(0, xt[..xn], x);
        Remember(1, yt[..yn], y);
        _extruded = eUnits > 0;
        NeedsPositioning = false;
        return true;
    }

    /// <summary>螺旋抬升的整圈圆弧：<c>G3 Z I J P1  F</c>〔照 Lix GCodeWriter.cpp _spiral_travel_to_z 的 enable_arc_fitting 分支：XY 不动、整圈逆时针升到 Z，F
    /// 恒写〕。<c>G17</c> 由调用方先写。XY 须已知。</summary>
    public bool TrySpiralArc(Span<byte> buffer, long z, long iNm, long jNm, double feedMmPerMin, out int length)
    {
        if (_position[0] is null || _position[1] is null)
        {
            throw new InvalidOperationException("XY is unknown before a spiral lift arc");
        }

        SpeedPlanner.RequireFeed(feedMmPerMin);
        Span<byte> zt = stackalloc byte[TextCapacity];
        int zn = NumberFormatter.FormatNm(Physical(z, extruding: false), 3, zt, NumberFormatOptions.TokenS);
        ReadOnlySpan<KeyValuePair<string, GcArg>> args =
        [
            new("z", GcArg.Of(z + _zOffset)),
            new("i", GcArg.Of(iNm)),
            new("j", GcArg.Of(jNm)),
            new("f", GcArg.Of(feedMmPerMin)),
        ];
        length = LineFamilyTable.RenderTemplate(_spiralArc, args, buffer);
        Remember(2, zt[..zn], z);
        RememberFeed(feedMmPerMin);
        return true;
    }

    /// <summary>平面运动到 (x, y) 时 <see cref="TryMove"/> 会不会写 X、Y（同一判据）。为 false 时这次运动在输出中没有 XY 位移。</summary>
    /// <summary>挤出段到 (x, y) 是否写出：需要首条定位，或量化后与当前写出位置相距不小于 <see cref="WriteGrid.MinExtrusionStepNm"/>（同 <see cref="WriteGrid.Written"/>
    /// 判据）。为 false 时该段不写、E 顺延。</summary>
    public bool WouldWriteExtrusionXy(long x, long y) =>
        NeedsPositioning || X is not long px || Y is not long py
        || WriteGrid.Keeps(new Geo.Point2(WriteGrid.Round(px - _offX), WriteGrid.Round(py - _offY)), new Geo.Point2(WriteGrid.Round(x - _offX), WriteGrid.Round(y - _offY)));

    public bool WouldWriteXy(long x, long y)
    {
        Span<byte> xt = stackalloc byte[TextCapacity];
        Span<byte> yt = stackalloc byte[TextCapacity];
        int xn = WriteGrid.FormatXy(x - _offX, xt);
        int yn = WriteGrid.FormatXy(y - _offY, yt);
        return NeedsPositioning || Changed(0, xt[..xn]) || Changed(1, yt[..yn]);
    }

    /// <summary>单独的 Z 运动：<c>G1 Z</c> 或 <c>G1 Z F</c>。返回 false 表示文本未变化、整行省略。</summary>
    public bool TryZ(Span<byte> buffer, long z, double? feedMmPerMin, out int length) =>
        TryAxisOnly(buffer, z, 0, feedMmPerMin, EOnlySource.PathSegment, out length);

    /// <summary>
    /// 只含 E 的运动（回抽、恢复）：<c>G1 E</c> 或 <c>G1 E F</c>。<paramref name="eUnits"/> 为 0 时整行省略。
    /// <paramref name="source"/> 为本行的来源，正向 E 只允许回抽恢复类（<see cref="AssertEOnly"/>）。
    /// </summary>
    public bool TryE(Span<byte> buffer, long eUnits, double? feedMmPerMin, EOnlySource source, out int length)
    {
        if (eUnits == 0)
        {
            length = 0;
            return false;
        }

        return TryAxisOnly(buffer, null, eUnits, feedMmPerMin, source, out length);
    }

    public bool TryFeed(Span<byte> buffer, double feedMmPerMin, out int length) =>
        TryAxisOnly(buffer, null, 0, feedMmPerMin, EOnlySource.PathSegment, out length);

    /// <summary>层时间降速之后的 <c>G1 F{f}</c>：F 下界取 <paramref name="minFeed"/>（<see cref="CoolingFeed.MinFeed"/>）而不是 60
    /// mm/min；<c>slow_down_min_speed</c> = 0 的耗材按原版不设下限。</summary>
    public bool TryCooledFeed(Span<byte> buffer, double feedMmPerMin, double minFeed, out int length) =>
        TryAxisOnly(buffer, null, 0, feedMmPerMin, EOnlySource.PathSegment, out length, minFeed);

    /// <summary>令下一次 F 必写（规格逐字要求的 F 行：换刀 <c>G1 F30000</c>、塔块末 <c>G1 F{travel}</c>、末层空 CP 块空移）。只清除文本缓存。</summary>
    public void ForgetFeedText() => _lastFeedLength = -1;

    /// <summary>Z 视为未知（下一条 Z 必定写出）；料架起挤之后的 Z 重申用（宏对 Z 的影响未知）。</summary>
    public void ForgetZ() => _position[2] = null;

    /// <summary>不写出而把 Z 记为 <paramref name="z"/>（打印坐标）：原版换刀模板之后写出器取模板最后一个 Z 字面值、不写重申行〔照 Lix GCode.cpp〕。文本缓存清空。</summary>
    public void AssumeZ(long z)
    {
        _position[2] = z;
        _lastTextLength[2] = 0;
    }

    /// <summary>
    /// 不写出而把 X、Y 记为 (<paramref name="x"/>, <paramref name="y"/>)（床坐标）：type1 塔段文本不经本状态，段末照原版"虚移"到塔段终点〔照 Lix GCode.cpp travel_to_xy(end_pos)〕。文本缓存清空。
    /// 最远点延时摄影行内拍照之后另调 <see cref="RequireXy"/>：原版只把位置标为需要重申、不作废位置值；行内模板带 XY 运动已判 R2，喷嘴仍在原处。
    /// </summary>
    public void AssumeXy(long x, long y)
    {
        _position[0] = x;
        _position[1] = y;
        _lastTextLength[0] = 0;
        _lastTextLength[1] = 0;
    }

    /// <summary>下一条平面运动必须写出 X、Y（即使与当前位置相同）：对象片段出口之后的第一次空驶在起点与当前位置重合时仍写一行零距离 XY 空驶，使出口次序"[回抽]? → [纯 Z]? → 一条只带 XY 的行"成立。位置不变。</summary>
    public void RequireXy() => NeedsPositioning = true;

    /// <summary>分道塔上升行已由 <c>tower.lane_rise</c> 族写出：登记 Z（打印坐标，不含 z_offset）与 F。</summary>
    public void NoteLaneRise(long z, double feedMmPerMin)
    {
        Span<byte> zt = stackalloc byte[TextCapacity];
        int zn = NumberFormatter.FormatNm(Physical(z, extruding: false), 3, zt, NumberFormatOptions.TokenS);
        Remember(2, zt[..zn], z);
        SpeedPlanner.RequireFeed(feedMmPerMin);
        _ = FeedTextChanged(feedMmPerMin, out _);
        RememberFeed(feedMmPerMin);
    }

    public void NoteFeedWritten(double feedMmPerMin)
    {
        SpeedPlanner.RequireFeed(feedMmPerMin);
        _ = FeedTextChanged(feedMmPerMin, out _);
        RememberFeed(feedMmPerMin);
    }

    /// <summary>
    /// 塔 G1：<c>G1␣</c> + [<c>␣X</c>] + [<c>␣Y</c>] + S + [<c>␣E</c>] + [<c>␣F</c>]。轴只在输出文本变化时写；<paramref name="positioning"/>（塔段首条定位）两轴必写且 S = 0；
    /// <paramref name="bothAxes"/> 两轴必写（末层空 CP 块逐字写法）。S 照原版按生成器这一行的 X、Y 记号数（见方法内注释）。
    /// <paramref name="eTowerUnits"/> 为 10⁻⁴ mm 整数（0 不写）；<paramref name="feed"/> 为整数 mm/min，文本未变化时不写。返回 false 表示整行省略。
    /// </summary>
    /// <param name="eOnlySource">两轴都不写时只含 E 行的来源（断言用）；显式预挤出传 <see cref="EOnlySource.TowerPreExtrude"/>。</param>
    /// <param name="exact">原版生成器所在的精确点（吸附之前）；省略时取 (<paramref name="x"/>, <paramref name="y"/>)。只用于求空位个数。</param>
    public bool TryTower(Span<byte> buffer, long x, long y, long eTowerUnits, long? feed, bool positioning, bool bothAxes, out int length, Point2? exact = null, EOnlySource eOnlySource = EOnlySource.PathSegment)
    {
        if (_position[2] is null)
        {
            throw new InvalidOperationException("tower moves need a known Z (S-TC-001 3.4.1 step 16)");
        }

        Span<byte> xt = stackalloc byte[TextCapacity];
        Span<byte> yt = stackalloc byte[TextCapacity];
        int xn = WriteGrid.FormatXy(x - _offX, xt);
        int yn = WriteGrid.FormatXy(y - _offY, yt);
        bool xChanged = Changed(0, xt[..xn]);
        bool yChanged = Changed(1, yt[..yn]);
        bool force = positioning || bothAxes || NeedsPositioning;
        bool writeX = force || xChanged;
        bool writeY = force || yChanged;
        bool writeF = feed is long f && FeedTextChanged(f, out _);

        // 原版生成器只写移动超过 EPSILON（1e-4 mm）的轴，后处理去掉 X、Y 记号时各留下记号前的空格，所以空位个数 = 生成器行里的 X、Y 记号数 k
        // （写出了轴时 S = k；一轴都没写时去掉 k 个记号后 "G1" 之后剩 k 个空格，即 S = k − 1）〔照 RC1 GCode.cpp、WipeTower2.cpp〕。
        // k 由本引擎规划的上一个塔点求出；k = 0（规划点未动、轴因强制写出）时沿用此前的取法。
        const long GeneratorEpsilonNm = 100;
        // 两点都有精确点时比精确点，否则比吸附后的点（精确点与吸附点之差可达半个写出格，混比会误判）。
        bool useExact = exact is not null && _towerGenExact;
        long cx = useExact ? exact!.Value.X : x, cy = useExact ? exact!.Value.Y : y;
        long? px = useExact ? _towerGenX : _towerSnapX, py = useExact ? _towerGenY : _towerSnapY;
        int k = (px is not long gx || Math.Abs(cx - gx) > GeneratorEpsilonNm ? 1 : 0) + (py is not long gy || Math.Abs(cy - gy) > GeneratorEpsilonNm ? 1 : 0);
        NoteTowerPoint(new Point2(x, y), exact);
        if (!writeX && !writeY && eTowerUnits == 0 && !writeF)
        {
            length = 0;
            return false;
        }

        if (!writeX && !writeY)
        {
            AssertEOnly(eTowerUnits, eOnlySource);   // 显式预挤出的 XY 在写出格上没变化时退化成只含 E（原版同样只写 E）
        }

        int gap = positioning ? 0
            : k > 0 ? (writeX || writeY ? k : k - 1)
            : writeX && writeY ? (xChanged && yChanged ? 2 : 1)
            : writeX || writeY ? 1
            : 2;
        length = LineFamilyTable.RenderG1Tower(_tower, writeX ? WriteGrid.Round(x - _offX) : null, writeY ? WriteGrid.Round(y - _offY) : null, eTowerUnits != 0 ? eTowerUnits : null, writeF ? feed : null, gap, buffer);
        if (writeX)
        {
            Remember(0, xt[..xn], x);
        }

        if (writeY)
        {
            Remember(1, yt[..yn], y);
        }

        if (writeF)
        {
            RememberFeed(feed!.Value);
        }

        _extruded = eTowerUnits > 0;
        NeedsPositioning = false;
        return true;
    }

    /// <summary>
    /// 塔墙圆弧（<c>move.tower_arc</c>）〔照 Lix WipeTower2.cpp、GCode.cpp〕：X、Y 只在输出文本变化时写（塔段首条定位要求时两轴必写），I J 恒写（nm，圆心 − 起点），
    /// E 恒写（<paramref name="eTowerUnits"/> 为 10⁻⁴ mm 整数），F 文本变化时写。终点 XY 须与当前写出位置不同（调用方按 <see cref="WouldWriteXy"/> 判过；不同才不会成为固件里的整圈）。
    /// </summary>
    public bool TryTowerArc(Span<byte> buffer, long x, long y, long iNm, long jNm, long eTowerUnits, long? feed, bool ccw, out int length, Point2? exact = null)
    {
        if (_position[2] is null)
        {
            throw new InvalidOperationException("tower moves need a known Z (S-TC-001 3.4.1 step 16)");
        }

        Span<byte> xt = stackalloc byte[TextCapacity];
        Span<byte> yt = stackalloc byte[TextCapacity];
        int xn = WriteGrid.FormatXy(x - _offX, xt);
        int yn = WriteGrid.FormatXy(y - _offY, yt);
        bool writeX = NeedsPositioning || Changed(0, xt[..xn]);
        bool writeY = NeedsPositioning || Changed(1, yt[..yn]);
        if (!writeX && !writeY)
        {
            throw new InvalidOperationException("a tower arc must move in XY (an arc ending at its start is a full circle in firmware, D-GC-011)");
        }

        bool writeF = feed is long f && FeedTextChanged(f, out _);
        NoteTowerPoint(new Point2(x, y), exact);
        length = LineFamilyTable.RenderTowerArc(_towerArc, ccw, writeX ? WriteGrid.Round(x - _offX) : null, writeY ? WriteGrid.Round(y - _offY) : null, iNm, jNm, eTowerUnits, writeF ? feed : null, buffer);
        if (writeX)
        {
            Remember(0, xt[..xn], x);
        }

        if (writeY)
        {
            Remember(1, yt[..yn], y);
        }

        if (writeF)
        {
            RememberFeed(feed!.Value);
        }

        _extruded = eTowerUnits > 0;
        NeedsPositioning = false;
        return true;
    }

    public void NoteTowerPoint(Point2 snapped, Point2? exact)
    {
        _towerSnapX = snapped.X;
        _towerSnapY = snapped.Y;
        _towerGenX = exact?.X;
        _towerGenY = exact?.Y;
        _towerGenExact = exact is not null;
    }

    public bool TryTowerE(Span<byte> buffer, long eTowerUnits, double? feedMmPerMin, EOnlySource source, out int length)
    {
        if (eTowerUnits == 0)
        {
            length = 0;
            return false;
        }

        AssertEOnly(eTowerUnits, source);

        bool writeF = feedMmPerMin is double f && FeedTextChanged(f, out _);
        length = LineFamilyTable.RenderG1Plain(_towerE, null, null, null, eTowerUnits, writeF ? feedMmPerMin : null, buffer);
        if (writeF)
        {
            RememberFeed(feedMmPerMin!.Value);
        }

        return true;
    }

    /// <summary>换刀前安全移动 <c>G1 Y{y}</c>：只含 Y，不算首条定位运动，不清除"需要定位"；之后 Y 已知、X 保持原状态。<paramref name="y"/> 是机器固定的 G-code 坐标，不减头偏移；记入的床坐标为 y +
    /// 当前头偏移。</summary>
    public bool TrySafetyY(Span<byte> buffer, long y, double feedMmPerMin, out int length)
    {
        if (_position[2] is null)
        {
            throw new InvalidOperationException("the safety Y move must follow an absolute Z (S-TC-001 3.4.7)");
        }

        Span<byte> yt = stackalloc byte[TextCapacity];
        int yn = WriteGrid.FormatXy(y, yt);
        if (_position[1] is not null && !Changed(1, yt[..yn]))
        {
            length = 0;
            return false;
        }

        length = LineFamilyTable.RenderG1Plain(_plain, null, WriteGrid.Round(y), null, null, feedMmPerMin, buffer, safetyMove: true);
        Remember(1, yt[..yn], y + _offY);
        RememberFeed(feedMmPerMin);
        return true;
    }

    /// <summary>
    /// 引擎写出 <c>T{n}</c> 之后：X、Y 未知，Z 不变；F 未知。
    /// 换入头的 <c>extruder_offset</c>（nm）自此生效；XY 已未知，下一条首条定位按新偏移写出，相当于原版换头后的重定位行〔照 Lix GCode.cpp〕。
    /// </summary>
    public void AfterToolChange(long headOffsetXNm, long headOffsetYNm)
    {
        _offX = headOffsetXNm;
        _offY = headOffsetYNm;
        Invalidate(0);
        Invalidate(1);
        _lastFeedLength = -1;
        NeedsPositioning = true;
    }

    /// <summary>会移动工具头的命令之后：三轴全部未知，F 未知。</summary>
    public void InvalidateAll()
    {
        for (int a = 0; a < AxisCount; a++)
        {
            Invalidate(a);
        }

        _lastFeedLength = -1;
        NeedsPositioning = true;
    }

    /// <summary>
    /// 模板展开文本之后的位置接管。每轴读回值：<c>position[i]</c> 被赋值取其值；否则 <c>*_after_toolchange</c> 被赋值取其值；都未赋值为原值。
    /// 文本含运动（<paramref name="makesXyzUnknown"/>）时：先全部未知、F 未知，再把显式赋值的轴置为读回值。读回值是 G-code 坐标，换回床 / 打印坐标：x + 头偏移、y + 头偏移、z −
    /// <c>z_offset</c>〔照 Lix GCode.cpp gcode_to_point〕。
    /// 例外：含运动的文本给 Z 赋了读回值时，Z 取文本扫完时由字面量确定的 Z（<paramref name="exitZNm"/>，G-code 坐标），不可确定时 Z 未知
    /// （U1 换料模板 <c>G91</c> / <c>G1 Z1.5</c> / <c>G90</c> 又写 <c>position[2] + 2.0</c>，读回值比实际高 0.5 mm）。
    /// 未赋值的轴取 <paramref name="exitXyzNm"/>（最后一个使位置未知的命令之后的绝对 G0 / G1 字面值，G-code 坐标；null 仍为未知）。
    /// </summary>
    public void AfterTemplate(bool makesXyzUnknown, ReadOnlySpan<AxisReadback> position, ReadOnlySpan<AxisReadback> afterToolchange, long? exitZNm = null,
        ReadOnlySpan<long?> exitXyzNm = default)
    {
        if (position.Length != AxisCount || afterToolchange.Length != AxisCount)
        {
            throw new ArgumentException("readback must have 3 axes");
        }

        if (makesXyzUnknown)
        {
            InvalidateAll();
        }

        for (int a = 0; a < AxisCount; a++)
        {
            AxisReadback chosen = position[a].Assigned ? position[a] : afterToolchange[a];
            if (chosen.Assigned)
            {
                // 显式赋值的轴：读回值是固件位置，文本缓存一律清空，下次涉及该轴时照写。
                _position[a] = a == 2 && makesXyzUnknown ? exitZNm - _zOffset : chosen.Nm + (a == 0 ? _offX : a == 1 ? _offY : -_zOffset);
                _lastTextLength[a] = 0;
            }
            else if (makesXyzUnknown && exitXyzNm.Length == AxisCount && exitXyzNm[a] is long g)
            {
                // 未经宏赋值、但文本在最后一个使位置未知的命令之后以绝对 G0 / G1 写明的轴：照固件位置重建（原版写出器不因开打模板作废位置）。
                // 文本缓存清空，下次涉及该轴时照写。
                _position[a] = g + (a == 0 ? _offX : a == 1 ? _offY : -_zOffset);
                _lastTextLength[a] = 0;
            }
        }

        if (makesXyzUnknown && _position[0] is not null && _position[1] is not null)
        {
            NeedsPositioning = false;
        }
    }

    /// <summary>
    /// 只含 E 的行的断言：写出器不得产生"只含 E、正向、且不属于回抽恢复"的行。违反是写出器缺陷（例如零 XY 位移判据被绕过），抛 <see cref="InvalidOperationException"/>，
    /// 阶段按内部错误结束（退出码 70），Release 下同样生效。
    /// </summary>
    internal static void AssertEOnly(long eUnits, EOnlySource source)
    {
        if (eUnits > 0 && source is not (EOnlySource.Deretract or EOnlySource.ToolchangeRestore or EOnlySource.TowerDeretract or EOnlySource.TowerPreExtrude))
        {
            throw new InvalidOperationException(
                "the writer produced a positive E-only line (E units " + eUnits.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + ", source " + source.ToString() + ") that is not a retraction restore (Q-0348 answer 2; D-GC-001 2.31)");
        }
    }

    /// <summary>写出的 Z（打印坐标）换成物理 Z 并断言：物理 Z（含 <c>z_offset</c>）&lt; 0，或挤出运动的打印 Z 低于 <see cref="ExtrudeFloorNm"/>，为内部错误 70；Release 下同样生效。</summary>
    private long Physical(long z, bool extruding)
    {
        long g = z + _zOffset;
        if (g < 0 || (extruding && z < ExtrudeFloorNm))
        {
            throw new InvalidOperationException("the writer produced a Z below the bed or an extrusion below the first layer (Z "
                + z.ToString(System.Globalization.CultureInfo.InvariantCulture) + " nm, z_offset " + _zOffset.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + " nm, floor " + ExtrudeFloorNm.ToString(System.Globalization.CultureInfo.InvariantCulture) + " nm; S-SLC-001 C-5)");
        }

        return g;
    }

    private bool TryAxisOnly(Span<byte> buffer, long? z, long eUnits, double? feed, EOnlySource source, out int length, double minFeed = SpeedPlanner.MinFeedMmPerMin)
    {
        Span<byte> zt = stackalloc byte[TextCapacity];
        int zn = 0;
        bool writeZ = false;
        if (z is long zv)
        {
            zn = NumberFormatter.FormatNm(Physical(zv, extruding: false), 3, zt, NumberFormatOptions.TokenS);
            writeZ = _position[2] is null || Changed(2, zt[..zn]);
        }

        bool writeF = feed is double f && FeedTextChanged(f, out _);
        if (!writeZ && eUnits == 0 && !writeF)
        {
            length = 0;
            return false;
        }

        if (!writeZ)
        {
            AssertEOnly(eUnits, source);
        }

        length = LineFamilyTable.RenderG1Plain(_plain, null, null, writeZ ? z + _zOffset : null, eUnits != 0 ? eUnits : null, writeF ? feed : null, buffer, minFeed: minFeed);
        if (writeZ)
        {
            Remember(2, zt[..zn], z!.Value);
        }

        if (writeF)
        {
            RememberFeed(feed!.Value, minFeed);
        }

        return true;
    }

    /// <summary>当前 F（请求值与写出时用的下界）；F 未知时为 null。行内模板之前取快照，之后用 <see cref="TryRewriteFeed"/> 照写。</summary>
    public (double Value, double MinFeed)? FeedSnapshot => _lastFeedLength >= 0 ? (_lastFeedValue, _lastFeedMin) : null;

    /// <summary>单独一行 <c>G1 F{f}</c>，必写：最远点延时摄影的行内拍照模板之后恢复挤出进给——模板可能改了固件的 F，而路径余下各段不带 F（原版不恢复）。下界照快照。</summary>
    public bool TryRewriteFeed(Span<byte> buffer, (double Value, double MinFeed) snapshot, out int length)
    {
        ForgetFeedText();
        return TryAxisOnly(buffer, null, 0, snapshot.Value, EOnlySource.PathSegment, out length, snapshot.MinFeed);
    }

    private bool Changed(int axis, ReadOnlySpan<byte> text) =>
        _position[axis] is null || !text.SequenceEqual(_lastText[axis].AsSpan(0, _lastTextLength[axis]));

    private void Remember(int axis, ReadOnlySpan<byte> text, long nm)
    {
        text.CopyTo(_lastText[axis]);
        _lastTextLength[axis] = text.Length;
        _position[axis] = nm;
    }

    private bool FeedTextChanged(double f, out int n)
    {
        if (!(f > 0))
        {
            throw new ArgumentOutOfRangeException(nameof(f), "G1 F must be > 0 (S-GC-000 3.2.3-1(8))");
        }

        Span<byte> ft = stackalloc byte[TextCapacity];
        n = NumberFormatter.FormatDoubleExact(f, 3, ft, NumberFormatOptions.TokenS);

        // F 按整数部分与上一次写出的 F 比较，相同不写。整数部分取写出后的文本（舍入之后、小数点之前），不取舍入前的数值
        // （小数部分 ≥ 0.9995 时两者不同）。接受的偏差：只在小数部分变化时沿用上一行的 F，差 < 1 mm/min，与原版相同。上一次 F 未知（模板、换刀之后）时必写。
        return _lastFeedLength < 0 || !IntegerPart(ft[..n]).SequenceEqual(IntegerPart(_lastFeedText.AsSpan(0, _lastFeedLength)));
    }

    /// <summary>F 文本的整数部分（小数点之前；没有小数点时为全文）。</summary>
    private static ReadOnlySpan<byte> IntegerPart(ReadOnlySpan<byte> text)
    {
        int dot = text.IndexOf((byte)'.');
        return dot >= 0 ? text[..dot] : text;
    }

    private void RememberFeed(double f, double minFeed = SpeedPlanner.MinFeedMmPerMin)
    {
        _lastFeedLength = NumberFormatter.FormatDoubleExact(f, 3, _lastFeedText, NumberFormatOptions.TokenS);
        _lastFeedValue = f;
        _lastFeedMin = minFeed;
    }

    private void Invalidate(int axis)
    {
        _position[axis] = null;
        _lastTextLength[axis] = 0;
    }
}
