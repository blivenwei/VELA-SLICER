using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Geo.Arcs;
using SlicerNet.Core.GCode;
using SlicerNet.Core.Mixed;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.ToolChange.Type1;

/// <summary>挤出限速（原版 <c>LimitFlow</c>；nc = 换喷嘴）。</summary>
internal enum Type1LimitFlow
{
    None,
    LimitPrintFlow,
    LimitRammingFlow,
    LimitRammingFlowNC,
}

/// <summary>写出器分支用到的 G-code 方言（原版 <c>GCodeFlavor</c> 中 WipeTowerWriter 区分的几种；其余方言走缺省分支，记为 <see cref="Other"/>）。</summary>
internal enum Type1GcodeFlavor
{
    /// <summary>gcfMarlinLegacy（配置 "marlin"）。</summary>
    MarlinLegacy,

    /// <summary>gcfMarlinFirmware（"marlin2"）。</summary>
    MarlinFirmware,

    /// <summary>gcfKlipper。</summary>
    Klipper,

    /// <summary>gcfRepRapFirmware。</summary>
    RepRapFirmware,

    /// <summary>gcfRepetier。</summary>
    Repetier,

    /// <summary>其余方言。</summary>
    Other,
}

/// <summary>
/// type1 塔写出器（原版 <c>WipeTowerWriter</c>，照译）。方法与原版一一对应，链式返回自身；
/// 坐标为塔局部坐标（mm，float）。浮点口径照原版（float 处用 float、double 处用 double，求值次序不变）；数字写法：
/// <c>float_to_string_decimal_point</c> 与 <c>std::to_string(float)</c> 为按精确值的定点舍入（<see cref="CText.FormatFixed"/>），
/// F 为 <c>int(floor(f + 0.5f))</c>。标记行照原版构造时置 <c>s_IsBBLPrinter = true</c> 的 BBL 写法（<c>; LAYER_HEIGHT: </c>、<c>; FEATURE: </c>、
/// <c>; LINE_WIDTH: </c>）；<c>ENABLE_GCODE_VIEWER_DATA_CHECKING</c> 分支（发布版关闭）不移植。
/// </summary>
internal sealed class Type1Writer
{
    /// <summary>原版 <c>GCodeProcessor::Reserved_Tags[Height]</c>（BBL 写法）。</summary>
    private const string TagHeight = " LAYER_HEIGHT: ";

    /// <summary>原版 <c>Reserved_Tags[Role]</c>（BBL 写法）。</summary>
    private const string TagRole = " FEATURE: ";

    /// <summary>原版 <c>Reserved_Tags[Width]</c>（BBL 写法）。</summary>
    private const string TagWidth = " LINE_WIDTH: ";

    /// <summary>原版 <c>WipeTower::WT_EPSILON</c>。</summary>
    private const float WtEpsilon = 1e-3f;

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly StringBuilder _gcode = new();
    private readonly List<Type1Extrusion> _extrusions = [];
    private readonly List<Vector2> _wipePath = [];
    private readonly IReadOnlyList<Type1FilamentParameters> _filpar;
    private readonly Type1GcodeFlavor _flavor;
    private readonly bool _enableArcFitting;
    private readonly float _layerHeight;

    private Vector2 _startPos;
    private Vector2 _currentPos;
    private float _currentZ;
    private float _currentFeedrate;
    private int _currentTool;
    private float _extrusionFlow;
    private bool _previewSuppressed;
    private float _elapsedTime;
    private float _internalAngle;
    private float _yShift;
    private float _wipeTowerWidth;
    private float _wipeTowerDepth;
    private uint _lastFanSpeed;
    private float _usedFilamentLength;

    private List<uint> _normalAccelerations = [];
    private List<uint> _firstLayerNormalAccelerations = [];
    private List<uint> _travelAccelerations = [];
    private List<uint> _firstLayerTravelAccelerations = [];
    private bool _isFirstLayer;
    private uint _maxAcceleration;
    private uint _lastAcceleration;

    // 原版 m_accel_to_decel_enable / m_accel_to_decel_factor 未初始化；这里取 false / 0。
    private bool _accelToDecelEnable;
    private float _accelToDecelFactor;
    private Func<int, int, (int NozzleGroup, int Extruder)?>? _nozzleForFilament;
    private int _layerId = -1;
    private List<int> _physicalExtruderMap = [];

    /// <summary><paramref name="klipperFlavor"/> 为假时按 gcfMarlinLegacy；需要别的方言用另一重载。</summary>
    public Type1Writer(float layerHeight, float lineWidth, bool klipperFlavor, IReadOnlyList<Type1FilamentParameters> filamentParameters, bool enableArcFitting)
        : this(layerHeight, lineWidth, klipperFlavor ? Type1GcodeFlavor.Klipper : Type1GcodeFlavor.MarlinLegacy, filamentParameters, enableArcFitting)
    {
    }

    /// <summary>构造：写塔段头 <c>; LAYER_HEIGHT: </c>（%f）、<c>; FEATURE: Prime tower</c>、<c>; LINE_WIDTH: </c>。</summary>
    public Type1Writer(float layerHeight, float lineWidth, Type1GcodeFlavor flavor, IReadOnlyList<Type1FilamentParameters> filamentParameters, bool enableArcFitting)
    {
        ArgumentNullException.ThrowIfNull(filamentParameters);
        _currentPos = new Vector2(float.MaxValue, float.MaxValue);
        _currentZ = 0f;
        _currentFeedrate = 0f;
        _layerHeight = layerHeight;
        _extrusionFlow = 0f;
        _previewSuppressed = false;
        _elapsedTime = 0f;
        _flavor = flavor;
        _enableArcFitting = enableArcFitting;
        _filpar = filamentParameters;
        _gcode.Append(';').Append(TagHeight).Append(ToStringF(_layerHeight)).Append('\n');
        _gcode.Append(';').Append(TagRole).Append("Prime tower").Append('\n');
        ChangeAnalyzerLineWidth(lineWidth);
    }

    // —— 状态设定 ——

    public Type1Writer ChangeAnalyzerLineWidth(float lineWidth)
    {
        _gcode.Append(';').Append(TagWidth).Append(ToStringF(lineWidth)).Append('\n');
        return this;
    }

    public Type1Writer SetInitialPosition(Vector2 pos, float width = 0f, float depth = 0f, float internalAngle = 0f)
    {
        _wipeTowerWidth = width;
        _wipeTowerDepth = depth;
        _internalAngle = internalAngle;
        _startPos = Rotate(pos);
        _currentPos = pos;
        return this;
    }

    public Type1Writer SetInitialTool(int tool)
    {
        _currentTool = tool;
        return this;
    }

    public Type1Writer SetZ(float z)
    {
        _currentZ = z;
        return this;
    }

    public Type1Writer SetExtrusionFlow(float flow)
    {
        _extrusionFlow = flow;
        return this;
    }

    public Type1Writer SetYShift(float shift)
    {
        _currentPos.Y -= shift - _yShift;
        _yShift = shift;
        return this;
    }

    public Type1Writer DisableLinearAdvance()
    {
        if (_flavor == Type1GcodeFlavor.Klipper)
        {
            _gcode.Append("SET_PRESSURE_ADVANCE ADVANCE=0\n");
        }
        else if (_flavor == Type1GcodeFlavor.RepRapFirmware)
        {
            _gcode.Append("M572 D").Append(_currentTool.ToString(Inv)).Append(" S0\n");
        }
        else
        {
            _gcode.Append("M900 K0\n");
        }

        return this;
    }

    public Type1Writer SuppressPreview()
    {
        _previewSuppressed = true;
        return this;
    }

    public Type1Writer ResumePreview()
    {
        _previewSuppressed = false;
        return this;
    }

    public Type1Writer Feedrate(float f)
    {
        if (f != _currentFeedrate)
        {
            _gcode.Append("G1").Append(SetFormatF(f)).Append('\n');
            _currentFeedrate = f;
        }

        return this;
    }

    // —— 读出 ——
    public string Gcode => _gcode.ToString();

    public IReadOnlyList<Type1Extrusion> Extrusions => _extrusions;

    public float X => _currentPos.X;

    public float Y => _currentPos.Y;

    public Vector2 Pos => _currentPos;

    public Vector2 StartPosRotated => _startPos;

    public Vector2 PosRotated => Rotate(_currentPos);

    public float ElapsedTime => _elapsedTime;

    public float GetAndResetUsedFilamentLength()
    {
        float temp = _usedFilamentLength;
        _usedFilamentLength = 0f;
        return temp;
    }

    public IReadOnlyList<Vector2> WipePath => _wipePath;

    // —— 运动 ——

    /// <summary>显式给定挤出量的直线；记预览挤出段、加速度行、G1 X Y E F、粗估用时。</summary>
    public Type1Writer ExtrudeExplicit(float x, float y, float e, float f = 0f, bool recordLength = false, Type1LimitFlow limitFlow = Type1LimitFlow.LimitPrintFlow)
    {
        if ((MathF.Abs(x - _currentPos.X) <= (float)Type1Geometry.Epsilon) && (MathF.Abs(y - _currentPos.Y) < (float)Type1Geometry.Epsilon) && e == 0f
            && (f == 0f || f == _currentFeedrate))
        {
            return this;
        }

        float dx = x - _currentPos.X;
        float dy = y - _currentPos.Y;
        float len = MathF.Sqrt((dx * dx) + (dy * dy));
        if (recordLength)
        {
            _usedFilamentLength += e;
        }

        Vector2 rotatedCurrentPos = PosRotated;
        Vector2 rot = Rotate(new Vector2(x, y));
        if (!_previewSuppressed && e > 0f && len > 0f)
        {
            float width = e * _filpar[0].FilamentArea / (len * _layerHeight);
            width += _layerHeight * (float)(1.0 - (Math.PI / 4.0));
            if (_extrusions.Count == 0 || _extrusions[^1].Pos != rotatedCurrentPos)
            {
                _extrusions.Add(new Type1Extrusion(rotatedCurrentPos, 0, _currentTool));
            }

            _extrusions.Add(new Type1Extrusion(rot, width, _currentTool));
        }

        _gcode.Append(e == 0f ? SetTravelAccelerationLine() : SetNormalAccelerationLine());
        _gcode.Append("G1");
        if (MathF.Abs(rot.X - rotatedCurrentPos.X) > (float)Type1Geometry.Epsilon)
        {
            _gcode.Append(SetFormatX(rot.X));
        }

        if (MathF.Abs(rot.Y - rotatedCurrentPos.Y) > (float)Type1Geometry.Epsilon)
        {
            _gcode.Append(SetFormatY(rot.Y));
        }

        if (e != 0f)
        {
            _gcode.Append(SetFormatE(e));
        }

        if (f != 0f && f != _currentFeedrate)
        {
            f = LimitFeedrate(f, e, len, limitFlow);
            _gcode.Append(SetFormatF(f));
        }

        _currentPos.X = x;
        _currentPos.Y = y;
        _elapsedTime += ((len == 0f) ? MathF.Abs(e) : len) / _currentFeedrate * 60f;
        _gcode.Append('\n');
        return this;
    }

    public Type1Writer ExtrudeExplicit(Vector2 dest, float e, float f = 0f, bool recordLength = false, Type1LimitFlow limitFlow = Type1LimitFlow.LimitPrintFlow) =>
        ExtrudeExplicit(dest.X, dest.Y, e, f, recordLength, limitFlow);

    /// <summary>圆弧挤出：挤出量 = 弧长 × 流量；预览段按 20 点离散；G2 / G3 X Y I J E F。</summary>
    public Type1Writer ExtrudeArcExplicit(ArcSegment arc, float f = 0f, bool recordLength = false, Type1LimitFlow limitFlow = Type1LimitFlow.LimitPrintFlow)
    {
        float x = (float)(arc.EndPoint.X * Type1Geometry.ScalingFactor);
        float y = (float)(arc.EndPoint.Y * Type1Geometry.ScalingFactor);
        float len = (float)arc.Length * (float)Type1Geometry.ScalingFactor;
        float e = len * _extrusionFlow;
        if (len < (float)Type1Geometry.Epsilon && e == 0f && (f == 0f || f == _currentFeedrate))
        {
            return this;
        }

        if (recordLength)
        {
            _usedFilamentLength += e;
        }

        Vector2 rotatedCurrentPos = PosRotated;
        Vector2 rot = Rotate(new Vector2(x, y));
        if (!_previewSuppressed && e > 0f && len > 0f)
        {
            float width = e * _filpar[0].FilamentArea / (len * _layerHeight);
            width += _layerHeight * (float)(1.0 - (Math.PI / 4.0));
            if (_extrusions.Count == 0 || _extrusions[^1].Pos != rotatedCurrentPos)
            {
                _extrusions.Add(new Type1Extrusion(rotatedCurrentPos, 0, _currentTool));
            }

            for (int j = 0; j < Type1Geometry.ArcFitSize; j++)
            {
                C1.IntPoint tmp = Type1Geometry.ArcPoint(arc, j);
                _extrusions.Add(new Type1Extrusion(Rotate(Type1Geometry.UnscaledF(tmp)), width, _currentTool));
            }

            _extrusions.Add(new Type1Extrusion(rot, width, _currentTool));
        }

        _gcode.Append(e == 0f ? SetTravelAccelerationLine() : SetNormalAccelerationLine());
        _gcode.Append(arc.Direction == ArcDirection.Ccw ? "G3" : "G2");
        Vector2 centerOffset = Rotate(Type1Geometry.UnscaledF(arc.Center)) - rotatedCurrentPos;
        _gcode.Append(SetFormatX(rot.X));
        _gcode.Append(SetFormatY(rot.Y));
        _gcode.Append(" I").Append(CText.FormatFixed(centerOffset.X, 3));
        _gcode.Append(" J").Append(CText.FormatFixed(centerOffset.Y, 3));
        if (e != 0f)
        {
            _gcode.Append(SetFormatE(e));
        }

        if (f != 0f && f != _currentFeedrate)
        {
            f = LimitFeedrate(f, e, len, limitFlow);
            _gcode.Append(SetFormatF(f));
        }

        _currentPos.X = x;
        _currentPos.Y = y;
        _elapsedTime += ((len == 0f) ? MathF.Abs(e) : len) / _currentFeedrate * 60f;
        _gcode.Append('\n');
        return this;
    }

    /// <summary>f = 0 沿用当前速度。</summary>
    public Type1Writer Travel(float x, float y, float f = 0f) => ExtrudeExplicit(x, y, 0f, f);

    public Type1Writer Travel(Vector2 dest, float f = 0f) => ExtrudeExplicit(dest.X, dest.Y, 0f, f);

    /// <summary>挤出量 = 长度 × 当前流量。</summary>
    public Type1Writer Extrude(float x, float y, float f = 0f, Type1LimitFlow limitFlow = Type1LimitFlow.LimitPrintFlow)
    {
        float dx = x - _currentPos.X;
        float dy = y - _currentPos.Y;
        return ExtrudeExplicit(x, y, MathF.Sqrt((dx * dx) + (dy * dy)) * _extrusionFlow, f, false, limitFlow);
    }

    public Type1Writer Extrude(Vector2 dest, float f = 0f) => Extrude(dest.X, dest.Y, f);

    public Type1Writer ExtrudeArc(ArcSegment arc, float f = 0f, Type1LimitFlow limitFlow = Type1LimitFlow.LimitPrintFlow) =>
        ExtrudeArcExplicit(arc, f, false, limitFlow);

    /// <summary>矩形：先空移到最近角，再逆时针挤一圈。</summary>
    public Type1Writer Rectangle(Vector2 ld, float width, float height, float f = 0f)
    {
        Vector2[] corners = Corners(ld, width, height);
        int indexOfClosest = ClosestCorner(ld, width, height);
        Travel(corners[indexOfClosest].X, Y);
        Travel(X, corners[indexOfClosest].Y);
        int i = indexOfClosest;
        do
        {
            ++i;
            if (i == 4)
            {
                i = 0;
            }

            Extrude(corners[i], f);
        }
        while (i != indexOfClosest);
        return this;
    }

    public Type1Writer Rectangle(Type1Box box, float f = 0f)
    {
        Rectangle(new Vector2(box.Ld.X, box.Ld.Y), box.Ru.X - box.Lu.X, box.Ru.Y - box.Rd.Y, f);
        return this;
    }

    /// <summary>
    /// 原版 <c>rectangle_fill_box(const WipeTower*, ld, width, height, f)</c>；塔状态由 A2 以 <paramref name="tower"/> 传入。
    /// 需加厚桥接流量时，第 1 边（下边）改用 0.2 层高流量并写 <c>; LAYER_HEIGHT: 0.200000</c>，第 2 边恢复。
    /// </summary>
    public Type1Writer RectangleFillBox(IType1TowerState tower, Vector2 ld, float width, float height, float f = 0f)
    {
        ArgumentNullException.ThrowIfNull(tower);
        bool needChangeFlow = tower.NeedThickBridgeFlow(ld.Y);
        Vector2[] corners = Corners(ld, width, height);
        int indexOfClosest = ClosestCorner(ld, width, height);
        Travel(corners[indexOfClosest].X, Y);
        Travel(X, corners[indexOfClosest].Y);
        int i = indexOfClosest;
        bool flowChanged = false;
        do
        {
            ++i;
            if (i == 4)
            {
                i = 0;
            }

            if (needChangeFlow)
            {
                if (i == 1)
                {
                    SetExtrusionFlow(tower.ExtrusionFlowAt(0.2f));
                    Append(";" + TagHeight + CText.FormatFixed(0.2, 6) + "\n");
                    flowChanged = true;
                }
                else if (i == 2 && flowChanged)
                {
                    SetExtrusionFlow(tower.ExtrusionFlow);
                    Append(";" + TagHeight + ToStringF(_layerHeight) + "\n");
                }
            }

            Extrude(corners[i], f);
        }
        while (i != indexOfClosest);
        return this;
    }

    /// <summary>高度够一圈则填框，否则只走一条线；擦嘴路径追加当前点与下一角。</summary>
    public Type1Writer RectangleFillBox(IType1TowerState tower, Type1Box fillBox, List<Vector2> finishRectWipePath, float f = 0f)
    {
        ArgumentNullException.ThrowIfNull(tower);
        ArgumentNullException.ThrowIfNull(finishRectWipePath);
        float width = fillBox.Rd.X - fillBox.Ld.X;
        float height = fillBox.Ru.Y - fillBox.Rd.Y;
        if (height > tower.PerimeterWidth - WtEpsilon)
        {
            RectangleFillBox(tower, fillBox.Ld, width, height, f);
            Vector2 p = Pos;
            Vector2 target = p == fillBox.Ld ? fillBox.Rd : (p == fillBox.Rd ? fillBox.Ru : (p == fillBox.Ru ? fillBox.Lu : fillBox.Ld));
            finishRectWipePath.Add(Pos);
            finishRectWipePath.Add(target);
        }
        else if (height > WtEpsilon)
        {
            Line(tower, fillBox.Ld, fillBox.Rd);
            Vector2 target = Pos == fillBox.Ld ? fillBox.Rd : fillBox.Ld;
            finishRectWipePath.Add(Pos);
            finishRectWipePath.Add(target);
        }

        return this;
    }

    /// <summary>从较近端点挤到另一端；需加厚桥接流量时整条用 0.2 层高流量。</summary>
    public Type1Writer Line(IType1TowerState tower, Vector2 p0, Vector2 p1, float f = 0f)
    {
        ArgumentNullException.ThrowIfNull(tower);
        bool needChangeFlow = tower.NeedThickBridgeFlow(p0.Y);
        if (needChangeFlow)
        {
            SetExtrusionFlow(tower.ExtrusionFlowAt(0.2f));
            Append(";" + TagHeight + CText.FormatFixed(0.2, 6) + "\n");
        }

        if (MathF.Abs(X - p0.X) > MathF.Abs(X - p1.X))
        {
            (p0, p1) = (p1, p0);
        }

        Travel(p0.X, Y);
        Travel(X, p0.Y);
        Extrude(p1, f);
        if (needChangeFlow)
        {
            SetExtrusionFlow(tower.ExtrusionFlow);
            Append(";" + TagHeight + ToStringF(_layerHeight) + "\n");
        }

        return this;
    }

    /// <summary>
    /// 规范多边形版：取外环（<see cref="Geo.Polygon"/> 已改为规范起点与方向，点序可能与原版不同）；
    /// 照原版点序请用 <see cref="Polygon(List{C1.IntPoint}, float)"/>。
    /// </summary>
    public Type1Writer Polygon(Polygon wallPolygon, float f = 0f)
    {
        ArgumentNullException.ThrowIfNull(wallPolygon);
        return Polygon(ToRing(wallPolygon.Outer), f);
    }

    /// <summary>墙多边形：简化（及圆弧拟合）后从离当前点最近的段起挤一圈。</summary>
    public Type1Writer Polygon(List<C1.IntPoint> wallPolygon, float f = 0f)
    {
        ArgumentNullException.ThrowIfNull(wallPolygon);
        var pl = new FittedPolyline(ToPoint2(Type1Geometry.ToPolyline(wallPolygon)));
        pl.Simplify(Type1Geometry.WtSimplifyToleranceScaled);
        if (_enableArcFitting)
        {
            pl.SimplifyByFittingArc(Type1Geometry.ScaledWipeTowerResolution);
        }
        else
        {
            pl.Simplify(Type1Geometry.ScaledWipeTowerResolution);
            pl.ResetToLinearMove();
        }

        var segments = new List<Type1Segment>();
        AppendSegments(pl, segments);
        if (segments.Count == 0)
        {
            return this;
        }

        int indexOfClosest = ClosestSegment(segments);
        int i = indexOfClosest;
        Travel(segments[i].Start);
        ExtrudeSegment(segments[i], f);
        while (true)
        {
            i = (i + 1) % segments.Count;
            if (i == indexOfClosest)
            {
                break;
            }

            ExtrudeSegment(segments[i], f);
        }

        return this;
    }

    public Type1Writer Load(float e, float f = 0f)
    {
        if (e == 0f && (f == 0f || f == _currentFeedrate))
        {
            return this;
        }

        _gcode.Append("G1");
        if (e != 0f)
        {
            _gcode.Append(SetFormatE(e));
        }

        if (f != 0f && f != _currentFeedrate)
        {
            _gcode.Append(SetFormatF(f));
        }

        _gcode.Append('\n');
        return this;
    }

    public Type1Writer Retract(float e, float f = 0f) => Load(-e, f);

    public Type1Writer LoadMoveXAdvanced(float farthestX, float loadingDist, float loadingSpeed, float maxXSpeed = 50f)
    {
        float time = MathF.Abs(loadingDist / loadingSpeed);
        float xDistance = MathF.Abs(farthestX - X);
        float xSpeed = xDistance / time;
        if (xSpeed > maxXSpeed)
        {
            xDistance = maxXSpeed * time;
            xSpeed = maxXSpeed;
        }

        float endPoint = X + ((farthestX > X ? 1f : -1f) * xDistance);
        return ExtrudeExplicit(endPoint, Y, loadingDist, xSpeed * 60f, false, Type1LimitFlow.None);
    }

    public Type1Writer ZHop(float hop, float f = 0f)
    {
        _gcode.Append("G1").Append(" Z").Append(CText.FormatFixed(_currentZ + hop, 3));
        if (f != 0 && f != _currentFeedrate)
        {
            _gcode.Append(SetFormatF(f));
        }

        _gcode.Append('\n');
        return this;
    }

    public Type1Writer ZHopReset(float f = 0f) => ZHop(0, f);

    public Type1Writer Ram(float x1, float x2, float dy, float e0, float e, float f)
    {
        ExtrudeExplicit(x1, _currentPos.Y + dy, e0, f, true, Type1LimitFlow.None);
        ExtrudeExplicit(x2, _currentPos.Y, e, 0f, true, Type1LimitFlow.None);
        return this;
    }

    public Type1Writer Cool(float x1, float x2, float e1, float e2, float f)
    {
        ExtrudeExplicit(x1, _currentPos.Y, e1, f, false, Type1LimitFlow.None);
        ExtrudeExplicit(x2, _currentPos.Y, e2, 0f, false, Type1LimitFlow.None);
        return this;
    }

    // —— 指令行 ——

    public Type1Writer SetTool(int tool)
    {
        _currentTool = tool;
        return this;
    }

    public Type1Writer SetExtruderTemp(int temperature, bool wait = false)
    {
        _gcode.Append('M').Append(wait ? "109" : "104").Append(" S").Append(temperature.ToString(Inv)).Append('\n');
        return this;
    }

    public Type1Writer Wait(float time)
    {
        if (time == 0f)
        {
            return this;
        }

        _gcode.Append(Type1Geometry.WaitCommand(_flavor, time));
        return this;
    }

    public Type1Writer SpeedOverride(int speed)
    {
        _gcode.Append("M220 S").Append(speed.ToString(Inv)).Append('\n');
        return this;
    }

    /// <summary>只有 Marlin 方言写 M220 B。</summary>
    public Type1Writer SpeedOverrideBackup()
    {
        if (_flavor is Type1GcodeFlavor.MarlinLegacy or Type1GcodeFlavor.MarlinFirmware)
        {
            _gcode.Append("M220 B\n");
        }

        return this;
    }

    /// <summary>只有 Marlin 方言写 M220 R。</summary>
    public Type1Writer SpeedOverrideRestore()
    {
        if (_flavor is Type1GcodeFlavor.MarlinLegacy or Type1GcodeFlavor.MarlinFirmware)
        {
            _gcode.Append("M220 R\n");
        }

        return this;
    }

    /// <summary>原版整段 <c>#if 0</c>，不写任何内容。</summary>
    public Type1Writer SetExtruderTrimpot(int current) => this;

    public Type1Writer FlushPlannerQueue()
    {
        _gcode.Append(Type1Geometry.FlushPlannerQueueCommand(_flavor));
        return this;
    }

    public Type1Writer ResetExtruder()
    {
        _gcode.Append("G92 E0\n");
        return this;
    }

    public Type1Writer CommentWithValue(string comment, int value)
    {
        _gcode.Append(';').Append(comment).Append(value.ToString(Inv)).Append('\n');
        return this;
    }

    /// <summary>0 写 M107，否则 M106 S{unsigned(255·speed/100)}；与上次相同不写。</summary>
    public Type1Writer SetFan(int speed)
    {
        uint s = unchecked((uint)speed);
        if (s == _lastFanSpeed)
        {
            return this;
        }

        if (s == 0)
        {
            _gcode.Append("M107\n");
        }
        else
        {
            _gcode.Append("M106 S").Append(((uint)(255.0 * s / 100.0)).ToString(Inv)).Append('\n');
        }

        _lastFanSpeed = s;
        return this;
    }

    public Type1Writer Append(string text)
    {
        _gcode.Append(text);
        return this;
    }

    public Type1Writer FormatLineM104(int targetTemp, int targetExtruder, bool waitForMoves = true, string comment = "")
    {
        ArgumentNullException.ThrowIfNull(comment);
        var buffer = new StringBuilder();
        if (waitForMoves)
        {
            buffer.Append("M400\n");
        }

        buffer.Append("M104");
        if (targetExtruder != -1 && targetExtruder < _physicalExtruderMap.Count)
        {
            buffer.Append(" T").Append(_physicalExtruderMap[targetExtruder].ToString(Inv));
        }

        buffer.Append(" S").Append(targetTemp.ToString(Inv)).Append(" N0");
        if (comment.Length != 0)
        {
            buffer.Append(" ;").Append(comment);
        }

        buffer.Append('\n');
        Append(buffer.ToString());
        return this;
    }

    public Type1Writer FormatLineM109(int targetTemp, int targetExtruder, string comment = "")
    {
        ArgumentNullException.ThrowIfNull(comment);
        var buffer = new StringBuilder("M109");
        if (targetExtruder != -1 && targetExtruder < _physicalExtruderMap.Count)
        {
            buffer.Append(" T").Append(_physicalExtruderMap[targetExtruder].ToString(Inv));
        }

        buffer.Append(" S").Append(targetTemp.ToString(Inv)).Append(" N0");
        if (comment.Length != 0)
        {
            buffer.Append(" ;").Append(comment);
        }

        buffer.Append('\n');
        Append(buffer.ToString());
        return this;
    }

    // —— 擦嘴路径与熨平 ——

    /// <summary>记旋转后的点。</summary>
    public Type1Writer AddWipePoint(Vector2 pt)
    {
        _wipePath.Add(Rotate(pt));
        return this;
    }

    public Type1Writer AddWipePoint(float x, float y) => AddWipePoint(new Vector2(x, y));

    /// <summary>规范多边形版（取外环，点序见 <see cref="Polygon(Polygon, float)"/> 的说明）。</summary>
    public Type1Writer AddWipePath(Polygon polygon, double wipeDist)
    {
        ArgumentNullException.ThrowIfNull(polygon);
        return AddWipePath(ToRing(polygon.Outer), wipeDist);
    }

    /// <summary>从离当前点最近的顶点起反向沿多边形取点，累计到 <paramref name="wipeDist"/> 为止。</summary>
    public Type1Writer AddWipePath(List<C1.IntPoint> polygon, double wipeDist)
    {
        ArgumentNullException.ThrowIfNull(polygon);
        int closestIdx = Type1Geometry.ClosestPointIndex(polygon, Type1Geometry.ScaledF(_currentPos));
        List<C1.IntPoint> wipePath = Type1Geometry.SplitAtIndex(polygon, closestIdx);
        wipePath.Reverse();
        for (int i = 0; i < wipePath.Count; ++i)
        {
            if (wipeDist < Type1Geometry.Epsilon)
            {
                break;
            }

            AddWipePoint(Type1Geometry.UnscaledF(wipePath[i]));
            if (i != 0)
            {
                double ddx = (wipePath[i].X * Type1Geometry.ScalingFactor) - (wipePath[i - 1].X * Type1Geometry.ScalingFactor);
                double ddy = (wipePath[i].Y * Type1Geometry.ScalingFactor) - (wipePath[i - 1].Y * Type1Geometry.ScalingFactor);
                wipeDist -= Math.Sqrt((ddx * ddx) + (ddy * ddy));
            }
        }

        return this;
    }

    /// <summary>原版 <c>Polylines</c>：每条为 nm 点列（只读入参，简化结果不回写；需回写用 <see cref="GeneratePath(List{List{C1.IntPoint}}, float, float, float, bool)"/>）。</summary>
    public void GeneratePath(IReadOnlyList<Point2[]> pls, float feedrate, float retractLength, float retractSpeed, bool usedFillet)
    {
        ArgumentNullException.ThrowIfNull(pls);
        var copy = new List<List<C1.IntPoint>>(pls.Count);
        foreach (Point2[] pl in pls)
        {
            copy.Add(ToRing(pl));
        }

        GeneratePath(copy, feedrate, retractLength, retractSpeed, usedFillet);
    }

    /// <summary>
    /// 多条折线：逐条简化（及圆弧拟合），从离当前点最近的段起依次挤出，段间断开时回抽、F600 空移、回填。
    /// 原版入参为引用，简化后的点列回写到 <paramref name="pls"/> 各条（原版调用方随后取其外框求肋墙偏移）。
    /// </summary>
    public void GeneratePath(List<List<C1.IntPoint>> pls, float feedrate, float retractLength, float retractSpeed, bool usedFillet)
    {
        ArgumentNullException.ThrowIfNull(pls);
        var fitted = new List<FittedPolyline>(pls.Count);
        foreach (List<C1.IntPoint> src in pls)
        {
            var pl = new FittedPolyline(ToPoint2(src));
            if (_enableArcFitting)
            {
                pl.SimplifyByFittingArc(Type1Geometry.ScaledWipeTowerResolution);
            }
            else
            {
                pl.Simplify(Type1Geometry.ScaledWipeTowerResolution);
                pl.ResetToLinearMove();
            }

            src.Clear();
            foreach (Point2 p in pl.Points)
            {
                src.Add(Type1Geometry.ToIntPoint(p));
            }

            fitted.Add(pl);
        }

        var segments = new List<Type1Segment>();
        foreach (FittedPolyline pl in fitted)
        {
            if (pl.Points.Count < 2)
            {
                continue;
            }

            AppendSegments(pl, segments);
        }

        if (segments.Count == 0)
        {
            return;
        }

        int indexOfClosest = ClosestSegment(segments);
        int i = indexOfClosest;
        Travel(segments[i].Start);
        ExtrudeSegment(segments[i], feedrate);
        while (true)
        {
            i = (i + 1) % segments.Count;
            if (i == indexOfClosest)
            {
                break;
            }

            float dx = segments[i].Start.X - _currentPos.X;
            float dy = segments[i].Start.Y - _currentPos.Y;
            float len = MathF.Sqrt((dx * dx) + (dy * dy));
            if (len > Type1Geometry.Epsilon)
            {
                Retract(retractLength, retractSpeed);
                Travel(segments[i].Start, 600f);
                Retract(-retractLength, retractSpeed);
            }

            ExtrudeSegment(segments[i], feedrate);
        }
    }

    /// <summary>以 <paramref name="center"/> 为心的方形螺旋空移熨平。</summary>
    public void SpiralFlatIroning(Vector2 center, float area, float stepLength, float feedrate)
    {
        float edgeLength = MathF.Sqrt(area);
        Vector2 boxMax = center + new Vector2(stepLength, stepLength);
        Vector2 boxMin = center - new Vector2(stepLength, stepLength);
        int n = (int)MathF.Ceiling(edgeLength / stepLength / 2f);
        if (n <= 0)
        {
            return;
        }

        while (n-- != 0)
        {
            Travel(boxMax.X, _currentPos.Y, feedrate);
            Travel(_currentPos.X, boxMax.Y, feedrate);
            Travel(boxMin.X, _currentPos.Y, feedrate);
            Travel(_currentPos.X, boxMin.Y, feedrate);
            boxMax += new Vector2(stepLength, stepLength);
            boxMin -= new Vector2(stepLength, stepLength);
        }
    }

    // —— 加速度 ——

    public void SetFirstLayer(bool isFirstLayer) => _isFirstLayer = isFirstLayer;

    public void SetNormalAcceleration(IReadOnlyList<uint> accelerations) => _normalAccelerations = [.. accelerations];

    public void SetFirstLayerNormalAcceleration(IReadOnlyList<uint> accelerations) => _firstLayerNormalAccelerations = [.. accelerations];

    public void SetTravelAcceleration(IReadOnlyList<uint> accelerations) => _travelAccelerations = [.. accelerations];

    public void SetFirstLayerTravelAcceleration(IReadOnlyList<uint> accelerations) => _firstLayerTravelAccelerations = [.. accelerations];

    public void SetMaxAcceleration(uint acceleration) => _maxAcceleration = acceleration;

    public void SetAccelToDecelEnable(bool enable) => _accelToDecelEnable = enable;

    public void SetAccelToDecelFactor(float factor) => _accelToDecelFactor = factor;

    public void SetLayerId(int layerId) => _layerId = layerId;

    /// <summary>
    /// 原版 <c>set_multi_nozzle_group_result</c>：<paramref name="nozzleForFilament"/>(耗材, 层号) 即原版
    /// <c>get_nozzle_for_filament(filament_id, layer_id)</c>，空 = 不在映射内（<c>get_extruder_id</c> 返回 −1）。未设置时不写加速度行（同原版空指针）。
    /// </summary>
    public void SetNozzleForFilament(Func<int, int, (int NozzleGroup, int Extruder)?> nozzleForFilament) => _nozzleForFilament = nozzleForFilament;

    public void SetPhysicalExtruderMap(IReadOnlyList<int> physicalExtruderMap) => _physicalExtruderMap = [.. physicalExtruderMap];

    /// <summary>原版私有 <c>set_normal_acceleration()</c>：按当前耗材所在头取挤出加速度，同上次则为空串。</summary>
    public string SetNormalAccelerationLine() => AccelerationLine(_isFirstLayer ? _firstLayerNormalAccelerations : _normalAccelerations);

    /// <summary>原版私有 <c>set_travel_acceleration()</c>。</summary>
    public string SetTravelAccelerationLine() => AccelerationLine(_isFirstLayer ? _firstLayerTravelAccelerations : _travelAccelerations);

    /// <summary>绕塔中心按内部角旋转（度），含 y 偏移。</summary>
    public Vector2 Rotate(Vector2 pt)
    {
        pt.X -= _wipeTowerWidth / 2f;
        pt.Y += _yShift - (_wipeTowerDepth / 2f);
        double angle = _internalAngle * (float)(Math.PI / 180.0);
        double c = Math.Cos(angle);
        double s = Math.Sin(angle);
        return new Vector2(
            (float)((pt.X * c) - (pt.Y * s)) + (_wipeTowerWidth / 2f),
            (float)((pt.X * s) + (pt.Y * c)) + (_wipeTowerDepth / 2f));
    }

    // —— 私有 ——

    private string AccelerationLine(List<uint> accelerations)
    {
        if (accelerations.Count == 0 || _nozzleForFilament is null)
        {
            return string.Empty;
        }

        int extruderId = _nozzleForFilament(_currentTool, _layerId) is { } n ? n.Extruder : -1;
        if (extruderId < 0 || extruderId >= accelerations.Count)
        {
            return string.Empty;
        }

        return SetAccelerationImpl(accelerations[extruderId]);
    }

    private string SetAccelerationImpl(uint acceleration)
    {
        if (_maxAcceleration > 0 && acceleration > _maxAcceleration)
        {
            acceleration = _maxAcceleration;
        }

        if (acceleration == 0 || acceleration == _lastAcceleration)
        {
            return string.Empty;
        }

        _lastAcceleration = acceleration;
        string a = acceleration.ToString(Inv);
        var gcode = new StringBuilder();
        if (_flavor == Type1GcodeFlavor.Repetier)
        {
            gcode.Append("M201 X").Append(a).Append(" Y").Append(a).Append('\n');
            gcode.Append("M202 X").Append(a).Append(" Y").Append(a);
        }
        else if (_flavor is Type1GcodeFlavor.RepRapFirmware or Type1GcodeFlavor.MarlinFirmware)
        {
            gcode.Append("M204 P").Append(a);
        }
        else if (_flavor == Type1GcodeFlavor.Klipper && _accelToDecelEnable)
        {
            // unsigned × float / 100：单精度；ostream 缺省写法（%g，6 位有效数字）。
            float atd = acceleration * _accelToDecelFactor / 100;
            gcode.Append("SET_VELOCITY_LIMIT ACCEL_TO_DECEL=").Append(FileFrame.OstreamG6(atd));
            gcode.Append("\nM204 S").Append(a);
        }
        else
        {
            gcode.Append("M204 S").Append(a);
        }

        gcode.Append('\n');
        return gcode.ToString();
    }

    private float LimitFeedrate(float f, float e, float len, Type1LimitFlow limitFlow)
    {
        if (limitFlow != Type1LimitFlow.None)
        {
            float eSpeed = e / (((len == 0f) ? MathF.Abs(e) : len) / f * 60f);
            Type1FilamentParameters fp = _filpar[_currentTool];
            float tmp = fp.MaxESpeed;
            if (limitFlow == Type1LimitFlow.LimitRammingFlow)
            {
                tmp = fp.MaxERammingSpeed.ExtruderChange;
            }
            else if (limitFlow == Type1LimitFlow.LimitRammingFlowNC)
            {
                tmp = fp.MaxERammingSpeed.NozzleChange;
            }

            f /= Math.Max(1f, eSpeed / tmp);
        }

        return f;
    }

    private static Vector2[] Corners(Vector2 ld, float width, float height) =>
        [ld, ld + new Vector2(width, 0f), ld + new Vector2(width, height), ld + new Vector2(0f, height)];

    private int ClosestCorner(Vector2 ld, float width, float height)
    {
        int indexOfClosest = 0;
        if (X - ld.X > ld.X + width - X)
        {
            indexOfClosest = 1;
        }

        if (Y - ld.Y > ld.Y + height - Y)
        {
            indexOfClosest = indexOfClosest == 0 ? 3 : 2;
        }

        return indexOfClosest;
    }

    private int ClosestSegment(List<Type1Segment> corners)
    {
        Vector2 anchor = _currentPos;
        int closestIndex = -1;
        float minDistance = float.MaxValue;
        for (int i = 0; i < corners.Count; ++i)
        {
            float distance = Type1Geometry.SquaredNorm(corners[i].Start - anchor);
            if (distance < minDistance)
            {
                minDistance = distance;
                closestIndex = i;
            }
        }

        return closestIndex;
    }

    private static void AppendSegments(FittedPolyline pl, List<Type1Segment> segments)
    {
        foreach (PathFittingData fr in pl.FittingResult)
        {
            if (fr.PathType == EMovePathType.LinearMove)
            {
                for (int j = fr.StartPointIndex; j < fr.EndPointIndex; j++)
                {
                    segments.Add(new Type1Segment(Type1Geometry.UnscaledF(pl.Points[j]), Type1Geometry.UnscaledF(pl.Points[j + 1])));
                }
            }
            else
            {
                var seg = new Type1Segment(Type1Geometry.UnscaledF(pl.Points[fr.StartPointIndex]), Type1Geometry.UnscaledF(pl.Points[fr.EndPointIndex]))
                {
                    IsArc = true,
                    ArcSegment = fr.ArcData,
                };
                segments.Add(seg);
            }
        }
    }

    private void ExtrudeSegment(Type1Segment seg, float f)
    {
        if (seg.IsArc)
        {
            ExtrudeArc(seg.ArcSegment, f);
        }
        else
        {
            Extrude(seg.End, f);
        }
    }

    private static List<C1.IntPoint> ToRing(ReadOnlySpan<Point2> pts)
    {
        var res = new List<C1.IntPoint>(pts.Length);
        foreach (Point2 p in pts)
        {
            res.Add(Type1Geometry.ToIntPoint(p));
        }

        return res;
    }

    private static List<Point2> ToPoint2(List<C1.IntPoint> pts)
    {
        var res = new List<Point2>(pts.Count);
        foreach (C1.IntPoint p in pts)
        {
            res.Add(Type1Geometry.ToPoint2(p));
        }

        return res;
    }

    /// <summary><c>std::to_string(float)</c>：%f（6 位小数，按精确值舍入）。</summary>
    private static string ToStringF(float v) => CText.FormatFixed(v, 6);

    private string SetFormatX(float x)
    {
        _currentPos.X = x;
        return " X" + CText.FormatFixed(x, 3);
    }

    private string SetFormatY(float y)
    {
        _currentPos.Y = y;
        return " Y" + CText.FormatFixed(y, 3);
    }

    private static string SetFormatE(float e) => " E" + CText.FormatFixed(e, 4);

    /// <summary><c>" F%d", int(floor(f + 0.5f))</c>，并置当前速度。</summary>
    private string SetFormatF(float f)
    {
        _currentFeedrate = f;
        return " F" + ((int)MathF.Floor(f + 0.5f)).ToString(Inv);
    }
}

/// <summary>塔内矩形（原版 <c>WipeTower::box_coordinates</c>）。</summary>
internal record struct Type1Box(Vector2 Ld, Vector2 Lu, Vector2 Rd, Vector2 Ru)
{
    public static Type1Box FromCorner(Vector2 leftDown, float width, float height) =>
        new(leftDown, leftDown + new Vector2(0f, height), leftDown + new Vector2(width, 0f), leftDown + new Vector2(width, height));
}

/// <summary>写出器回读的塔状态（原版写出器直接读 <c>const WipeTower*</c> 的成员；A2 实现）。</summary>
internal interface IType1TowerState
{
    public float PerimeterWidth { get; }

    public float LayerHeight { get; }

    public float ExtrusionFlow { get; }

    public bool IsFirstLayer { get; }

    public bool NeedThickBridgeFlow(float posY);

    public float ExtrusionFlowAt(float layerHeight);
}
