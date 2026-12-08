using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.ToolChange.Type1;

/// <summary>
/// type1 擦拭塔塔体：照译原版 <c>WipeTower</c>〔Lix 3bd21e04 GCode/WipeTower.cpp / .hpp〕中 <c>_make_wipe_tower</c> 实际走到的部分
/// （构造、<c>set_extruder</c>、<c>plan_toolchange</c>、<c>generate_new</c> 及其调用链）。量与坐标照原版用 float，运算次序照原版。
/// 本文件：状态、构造、每耗材参数与公用小函数。规划见 <c>Type1TowerBuilder.Plan.cs</c>，生成见 <c>Type1TowerBuilder.Generate.cs</c>。
/// </summary>
internal sealed partial class Type1TowerBuilder : IType1TowerState
{
    // —— 原版常量 ——
    private const double WipeTowerWallInfillOverlap = 0.0;
    private const float FlatIronSpeed = 10f * 60f;
    private const double WrappingWipeTowerDepth = 10;
    private const float WidthToNozzleRatio = 1.25f;
    private const float WtEpsilon = 1e-3f;
    private const double Epsilon = 1e-4; // libslic3r EPSILON

    // 原版写出器构造时置 GCodeProcessor::s_IsBBLPrinter = true，塔内保留标记取 BBL 一列。
    internal const string TagRole = " FEATURE: ";
    internal const string TagHeight = " LAYER_HEIGHT: ";
    internal const string TagWidth = " LINE_WIDTH: ";
    internal const string TagWipeTowerStart = " WIPE_TOWER_START";
    internal const string TagWipeTowerEnd = " WIPE_TOWER_END";
    internal const string TagNozzleChangeStart = " NOZZLE_CHANGE_START";
    internal const string TagNozzleChangeEnd = " NOZZLE_CHANGE_END";
    internal const string TagToolchangeWipe = " CP_TOOLCHANGE_WIPE";

    private static readonly (float Nozzle, float Width)[] NozzleDiameterToNozzleChangeWidth = [(0.2f, 0.5f), (0.4f, 1.0f), (0.6f, 1.2f), (0.8f, 1.4f)];

    private readonly Type1TowerInputs _in;
    private readonly Cfg _cfg;

    // —— 原版成员 ——
    private readonly int _sliceUsedFilaments;
    private readonly bool _enableWrappingDetection;
    private readonly bool _enableTimelapsePrint;
    private Vector2 _wipeTowerPos;
    private float _wipeTowerWidth;
    private float _wipeTowerDepth;
    private float _wipeTowerHeight;
    private float _wipeTowerBrimWidth;
    private float _wipeTowerBrimWidthReal;
    private readonly float _internalRotation;
    private float _yShift;
    private float _zPos;
    private float _layerHeight;
    private readonly float _travelSpeed;
    private readonly float _firstLayerSpeed;
    private int _firstLayerIdx = -1; // size_t(-1)
    private readonly int[] _lastLayerId;
    private readonly (double[] ExtruderChange, double[] NozzleChange) _filamentsChangeLength;
    private int _curLayerId;
    private Type1NozzleChangeResult _nozzleChangeResult = new();
    private readonly bool _useGapWall;
    private readonly bool _useRibWall;
    private float _ribLength;
    private float _ribWidth;
    private readonly float _extraRibLength;
    private readonly bool _usedFillet;
    private Vector2 _ribOffset;
    private readonly bool _towerFramework;
    private readonly bool _enableTowerInterfaceFeatures;
    private readonly float _bridging = 10f;
    private readonly bool _sparseLayersSkipped;
    private readonly bool _sparseLayersCombined;
    private readonly bool _adhesion = true;
    private readonly bool _klipperFlavor;
    private uint[] _normalAccels = [];
    private uint[] _firstLayerNormalAccels = [];
    private uint[] _travelAccels = [];
    private uint[] _firstLayerTravelAccels = [];
    private readonly uint _maxAccels;
    private readonly bool _accelToDecelEnable;
    private readonly float _accelToDecelFactor;
    private readonly bool _enableArcFitting;
    private float _firstLayerFlowRatio;
    private float _perimeterWidth = 0.4f * WidthToNozzleRatio;
    private float _nozzleChangePerimeterWidth = 0.4f * WidthToNozzleRatio;
    private float _extrusionFlow = 0.038f;
    private readonly Dictionary<int, (float First, float Second)> _blockInfillGapWidth = [];
    private readonly List<Type1FilamentParameters> _filpar = [];
    private int _numLayerChanges;
    private int _numToolChanges;
    private int _currentTool;
    private float _depthTraversed;
    private bool _currentLayerFinished;
    private bool _leftToRight = true;
    private float _extraSpacing;
    private readonly float _tpuFixedSpacing = 2;
    private readonly float _maxSpeed;
    private List<List<Vector2>> _wallSkipPoints = [];
    private readonly SortedDictionary<float, List<List<C1.IntPoint>>> _outerWall = [];
    private readonly double[] _printableHeight;
    private readonly bool _flatIroning;
    private const bool ContactIroning = false; // 原版 m_contact_ironing 恒为 false（无设定处）
    private readonly bool _hasFilamentSwitcher;
    private readonly float _contactSpeed = 20 * 60f;
    private readonly int[] _physicalExtruderMap;
    private readonly List<float> _usedFilamentLength = [];
    private readonly List<WipeTowerInfo> _plan = [];
    private int _layerInfo; // 原版 m_layer_info 迭代器 → 下标；= _plan.Count 即 end()
    private List<int> _usedFilamentIds = [];
    private List<int> _filamentCategories = [];
    private List<List<BlockDepthInfo>> _allLayersDepth = [];
    private readonly List<WipeTowerBlock> _wipeTowerBlocks = [];
    private int _curBlock = -1; // 原版 m_cur_block 指针 → 块下标

    // —— IType1TowerState（写出器回读）——
    public float PerimeterWidth => _perimeterWidth;

    public float LayerHeight => _layerHeight;

    public float ExtrusionFlow => _extrusionFlow;

    public bool IsFirstLayer => IsFirstLayerImpl();

    internal Type1TowerBuilder(ConfigView config, Type1TowerInputs inputs)
    {
        _in = inputs;
        _cfg = new Cfg(config);
        int initialTool = inputs.FirstFilament;
        int plateIdx = inputs.PlateIndex;
        _wipeTowerPos = new Vector2((float)_cfg.FloatAt("wipe_tower_x", plateIdx), (float)_cfg.FloatAt("wipe_tower_y", plateIdx));
        _wipeTowerWidth = (float)_cfg.Float("prime_tower_width");
        _wipeTowerHeight = inputs.MaxPrintZ;
        _internalRotation = 0f;
        _wipeTowerBrimWidth = (float)_cfg.Float("prime_tower_brim_width");
        // 原版 wipe_tower_sparse_layers_skipped / _combined：延时摄影平滑档与缠绕检测时关闭。
        bool timelapseSmooth = _cfg.Text("timelapse_type") is "1" or "smooth";
        bool wrapping = _cfg.Bool("enable_wrapping_detection");
        _sparseLayersSkipped = Type1Geometry.WipeTowerSparseLayersSkipped(_cfg.Bool("wipe_tower_no_sparse_layers"), timelapseSmooth, wrapping);
        _sparseLayersCombined = Type1Geometry.WipeTowerSparseLayersCombined(
            _cfg.Bool("wipe_tower_sparse_layers_combination"), _cfg.Bool("wipe_tower_no_sparse_layers"), timelapseSmooth, wrapping);
        _klipperFlavor = _cfg.Text("gcode_flavor") == "klipper";
        int initialExtruder = ExtruderIndexOfFilament(initialTool);
        _travelSpeed = (float)_cfg.FloatAt("travel_speed", initialExtruder);
        _currentTool = initialTool;
        _enableTimelapsePrint = _cfg.Text("timelapse_type") is "1" or "smooth";
        _enableWrappingDetection = _cfg.Bool("enable_wrapping_detection");
        _sliceUsedFilaments = inputs.AllFilaments.Count;
        _useGapWall = _cfg.Bool("prime_tower_skip_points");
        _useRibWall = _cfg.Text("wipe_tower_wall_type") == "rib";
        _extraRibLength = (float)_cfg.Float("wipe_tower_extra_rib_length");
        _ribWidth = (float)_cfg.Float("wipe_tower_rib_width");
        _usedFillet = _cfg.Bool("wipe_tower_fillet_wall");
        _extraSpacing = (float)_cfg.Float("prime_tower_infill_gap") / 100f;
        _towerFramework = _cfg.Bool("prime_tower_enable_framework");
        _maxSpeed = (float)_cfg.Float("wipe_tower_max_purge_speed") * 60f;
        _accelToDecelEnable = _cfg.Bool("accel_to_decel_enable");
        _accelToDecelFactor = (float)_cfg.Float("accel_to_decel_factor");
        _printableHeight = _cfg.Floats("extruder_printable_height");
        _flatIroning = _cfg.Bool("prime_tower_flat_ironing");
        _enableTowerInterfaceFeatures = _cfg.Bool("enable_tower_interface_features");
        _physicalExtruderMap = Array.ConvertAll(_cfg.Floats("physical_extruder_map"), v => (int)v);
        _enableArcFitting = _cfg.Bool("enable_arc_fitting");
        _hasFilamentSwitcher = false; // 原版由 Print 推入 has_filament_switcher；U1 无此键

        _contactSpeed = 20 * 60f;
        _filamentsChangeLength = (_cfg.Floats("filament_change_length"), _cfg.Floats("filament_change_length_nc"));
        _flatIroning = _flatIroning && _useGapWall;
        _maxAccels = (uint)_cfg.Floats("machine_max_acceleration_extruding")[0];

        const float DefaultSpeed = 60f;
        _firstLayerSpeed = (float)_cfg.FloatAt("initial_layer_speed", initialExtruder);
        if (_firstLayerSpeed == 0f)
        {
            _firstLayerSpeed = DefaultSpeed / 2f;
        }

        int nozzles = _cfg.Floats("nozzle_diameter").Length;
        _lastLayerId = new int[nozzles];
        Array.Fill(_lastLayerId, -1);

        // 原版另求床形（m_bed_shape / m_bed_width / m_bed_bottom_left）与 m_origin、m_is_multiple_nozzle，只在旧路径与起打预挤用到，type1 新路径不读，不照译。
        _layerInfo = 0;
    }

    /// <summary>整段流程（type1 一支）。</summary>
    internal static Type1TowerOutput Run(ConfigView config, Type1TowerInputs inputs, IReadOnlyList<Type1PlanCall> calls)
    {
        var tower = new Type1TowerBuilder(config, inputs);
        tower.SetFirstLayerFlowRatio(inputs.FirstLayerFlowRatio);
        tower.SetAccelerations(inputs.DefaultAcceleration, inputs.FirstLayerAcceleration, inputs.TravelAcceleration, inputs.FirstLayerTravelAcceleration);
        int filaments = tower._cfg.Elements("filament_colour").Length; // 原版 number_of_extruders = filament_colour 元素数
        for (int i = 0; i < filaments; i++)
        {
            tower.SetExtruder(i);
        }

        foreach (Type1PlanCall c in calls)
        {
            tower.PlanToolchange(c.PrintZ, c.LayerHeight, c.OldTool, c.NewTool, c.WipeVolumeEc, c.WipeVolumeNc, c.PurgeVolume);
            if (c.OldTool == c.NewTool)
            {
                tower.SetPlanLayerOrderingIndex(c.OrderingLayerIdx);
            }
        }

        var noFill = new HashSet<int>(inputs.LastLayerNoFill);
        foreach (WipeTowerInfo layer in tower._plan)
        {
            if (layer.OrderingLayerIdx >= 0 && noFill.Contains(layer.OrderingLayerIdx))
            {
                layer.ExtruderFill = false;
            }
        }

        tower.SetUsedFilamentIds([.. inputs.UsedFilamentIds]);
        tower.SetFilamentCategories([.. inputs.Categories]);
        List<List<Type1ToolChangeResult>> layers = tower.GenerateNew();

        (float MinX, float MinY, float MaxX, float MaxY) bbx = (0f, 0f, 0f, 0f);
        var outerWalls = new List<(float Z, IReadOnlyList<Point2[]> Polylines)>(tower._outerWall.Count);
        bool firstZ = true;
        foreach (KeyValuePair<float, List<List<C1.IntPoint>>> kv in tower._outerWall)
        {
            outerWalls.Add((kv.Key, kv.Value.ConvertAll(pl => pl.ConvertAll(p => new Point2(p.X, p.Y)).ToArray())));
            if (!firstZ)
            {
                continue;
            }

            // 原版 get_bbx()：首个 z 的全部折线的外框，unscale 为 double 再存 BoundingBoxf。
            firstZ = false;
            long minX = long.MaxValue, minY = long.MaxValue, maxX = long.MinValue, maxY = long.MinValue;
            foreach (List<C1.IntPoint> pl in kv.Value)
            {
                foreach (C1.IntPoint p in pl)
                {
                    minX = Math.Min(minX, p.X);
                    minY = Math.Min(minY, p.Y);
                    maxX = Math.Max(maxX, p.X);
                    maxY = Math.Max(maxY, p.Y);
                }
            }

            if (minX != long.MaxValue)
            {
                const double S = Type1Geometry.ScalingFactor;
                bbx = ((float)(minX * S), (float)(minY * S), (float)(maxX * S), (float)(maxY * S));
            }
        }

        return new Type1TowerOutput
        {
            Layers = layers,
            FinalPurge = null,
            Depth = tower._wipeTowerDepth,
            Width = tower._wipeTowerWidth,
            BrimWidthReal = tower._wipeTowerBrimWidthReal,
            Bbx = bbx,
            RibOffset = tower._ribOffset,
            UsedFilament = [.. tower._usedFilamentLength],
            ToolChanges = tower._numToolChanges,
            OuterWalls = outerWalls,
        };
    }

    internal void SetExtruder(int idx)
    {
        var p = new FilamentParams();
        p.Material = _cfg.TextAt("filament_type", idx);
        int wipeTowerFilament = (int)_cfg.Float("wipe_tower_filament");
        p.IsSoluble = wipeTowerFilament == 0 ? _cfg.BoolAt("filament_soluble", idx) : idx != wipeTowerFilament - 1;
        p.IsSupport = _cfg.BoolAt("filament_is_support", idx);
        p.NozzleTemperature = (int)_cfg.FloatAt("nozzle_temperature", idx);
        p.NozzleTemperatureInitialLayer = (int)_cfg.FloatAt("nozzle_temperature_initial_layer", idx);
        p.Category = (int)_cfg.FloatAt("filament_adhesiveness_category", idx);
        p.FlatIronArea = (float)_cfg.FloatAt("filament_tower_ironing_area", idx);

        p.FilamentArea = (float)((Math.PI / 4f) * Math.Pow(_cfg.FloatAt("filament_diameter", idx), 2));
        float nozzleDiameter = (float)_cfg.FloatAt("nozzle_diameter", idx);
        p.NozzleDiameter = nozzleDiameter;

        {
            double[] filamentMap = _cfg.Floats("filament_map");
            int nozzleIdx = idx < filamentMap.Length && filamentMap[idx] > 0 ? (int)filamentMap[idx] - 1 : 0;
            float maxLayerHeight = (float)_cfg.FloatAt("max_layer_height", nozzleIdx);
            p.MaxLayerHeight = maxLayerHeight > 0f ? maxLayerHeight : 0.75f * (float)_cfg.FloatAt("nozzle_diameter", nozzleIdx);
        }

        _filpar.Add(null!); // 原版先 push_back 再按下标写；filament_area() 读 m_filpar[0]
        int slot = _filpar.Count - 1;
        _filpar[slot] = p.Build();

        float maxVolSpeed = (float)_cfg.FloatAt("filament_max_volumetric_speed", idx);
        if (maxVolSpeed != 0f)
        {
            p.MaxESpeed = maxVolSpeed / FilamentArea();
        }

        {
            float rammingVolSpeed = (float)_cfg.FloatAt("filament_ramming_volumetric_speed", idx);
            if (_cfg.IsNil("filament_ramming_volumetric_speed", idx) || IsApprox(_cfg.FloatAt("filament_ramming_volumetric_speed", idx), -1.0))
            {
                rammingVolSpeed = maxVolSpeed;
            }

            float rammingVolSpeedNc = (float)_cfg.FloatAt("filament_ramming_volumetric_speed_nc", idx);
            if (_cfg.IsNil("filament_ramming_volumetric_speed_nc", idx) || IsApprox(_cfg.FloatAt("filament_ramming_volumetric_speed_nc", idx), -1.0))
            {
                rammingVolSpeedNc = maxVolSpeed;
            }

            p.MaxERammingSpeed = (rammingVolSpeed / FilamentArea(), rammingVolSpeedNc / FilamentArea());
        }

        {
            int extruderCount = _in.ExtruderCount;
            var precoolEc = new float[extruderCount];
            var precoolFirstEc = new float[extruderCount];
            var precoolNc = new float[extruderCount];
            var precoolFirstNc = new float[extruderCount];
            int targetEc = 0;
            int targetNc = 0;
            float nozzleTempFirstLayer = _cfg.IsNil("nozzle_temperature_initial_layer", idx) ? -1f : (float)_cfg.FloatAt("nozzle_temperature_initial_layer", idx);
            float nozzleTempOtherLayer = _cfg.IsNil("nozzle_temperature", idx) ? -1f : (float)_cfg.FloatAt("nozzle_temperature", idx);
            double[] hotendCoolingRates = _cfg.Floats("hotend_cooling_rate");
            bool preHeating = _cfg.Bool("enable_pre_heating");
            bool needPrecoolEc = preHeating && !_cfg.IsNil("filament_pre_cooling_temperature", idx) && _cfg.FloatAt("filament_pre_cooling_temperature", idx) != 0;
            bool needPrecoolNc = preHeating && !_cfg.IsNil("filament_pre_cooling_temperature_nc", idx) && _cfg.FloatAt("filament_pre_cooling_temperature_nc", idx) != 0;
            if (needPrecoolEc)
            {
                float target = (float)_cfg.FloatAt("filament_pre_cooling_temperature", idx);
                for (int i = 0; i < precoolEc.Length; i++)
                {
                    if (_cfg.IsNil("hotend_cooling_rate", i))
                    {
                        continue;
                    }

                    precoolEc[i] = MathF.Max(0f, nozzleTempOtherLayer - target) / (float)hotendCoolingRates[i];
                    precoolFirstEc[i] = MathF.Max(0f, nozzleTempFirstLayer - target) / (float)hotendCoolingRates[i];
                }

                targetEc = (int)_cfg.FloatAt("filament_pre_cooling_temperature", idx);
            }

            if (needPrecoolNc)
            {
                float target = (float)_cfg.FloatAt("filament_pre_cooling_temperature_nc", idx);
                for (int i = 0; i < precoolNc.Length; i++)
                {
                    if (_cfg.IsNil("hotend_cooling_rate", i))
                    {
                        continue;
                    }

                    precoolNc[i] = MathF.Max(0f, nozzleTempOtherLayer - target) / (float)hotendCoolingRates[i];
                    precoolFirstNc[i] = MathF.Max(0f, nozzleTempFirstLayer - target) / (float)hotendCoolingRates[i];
                }

                targetNc = (int)_cfg.FloatAt("filament_pre_cooling_temperature_nc", idx);
            }

            p.PrecoolT = (precoolEc, precoolNc);
            p.PrecoolTFirstLayer = (precoolFirstEc, precoolFirstNc);
            p.PrecoolTargetTemp = (targetEc, targetNc);
        }

        p.RammingTravelTime = (
            _cfg.IsNil("filament_ramming_travel_time", idx) ? 0f : (float)_cfg.FloatAt("filament_ramming_travel_time", idx),
            _cfg.IsNil("filament_ramming_travel_time_nc", idx) ? 0f : (float)_cfg.FloatAt("filament_ramming_travel_time_nc", idx));
        _perimeterWidth = nozzleDiameter * WidthToNozzleRatio;
        _nozzleChangePerimeterWidth = 2f * _perimeterWidth;
        foreach ((float nozzle, float width) in NozzleDiameterToNozzleChangeWidth)
        {
            if (nozzle == nozzleDiameter)
            {
                _nozzleChangePerimeterWidth = width;
            }
        }

        while (_usedFilamentLength.Count < idx + 1)
        {
            _usedFilamentLength.Add(0f);
        }

        p.RetractLength = (float)_cfg.FloatAt("retraction_length", idx);
        p.RetractSpeed = (float)_cfg.FloatAt("retraction_speed", idx);
        p.WipeDist = (float)_cfg.FloatAt("wipe_distance", idx);
        p.FilamentCoolingBeforeTower = (float)_cfg.FloatAt("filament_cooling_before_tower", idx);
        p.FilamentPetgPreExtrusionOffsetDist = (float)_cfg.FloatAt("filament_tower_interface_pre_extrusion_dist", idx);
        if (_cfg.Bool("enable_tower_interface_features"))
        {
            p.FilamentTowerInterfacePrintTemp = _cfg.FloatAt("filament_tower_interface_print_temp", idx) == -1
                ? (float)_cfg.FloatAt("nozzle_temperature_range_high", idx)
                : (float)_cfg.FloatAt("filament_tower_interface_print_temp", idx);
            p.FilamentTowerInterfacePreExtrusionDist = (float)_cfg.FloatAt("filament_tower_interface_pre_extrusion_dist", idx);
            p.FilamentTowerInterfacePreExtrusionLength = (float)_cfg.FloatAt("filament_tower_interface_pre_extrusion_length", idx);
        }
        else
        {
            p.FilamentTowerInterfacePrintTemp = (float)_cfg.FloatAt("nozzle_temperature", idx);
            p.FilamentTowerInterfacePreExtrusionDist = 0f;
            p.FilamentTowerInterfacePreExtrusionLength = 0f;
        }

        _filpar[slot] = p.Build();
    }

    internal void SetFirstLayerFlowRatio(float flowRatio) => _firstLayerFlowRatio = flowRatio;

    internal void SetAccelerations(IReadOnlyList<double> normal, IReadOnlyList<double> firstLayerNormal, IReadOnlyList<double> travel, IReadOnlyList<double> firstLayerTravel)
    {
        static uint[] ToAccels(IReadOnlyList<double> values)
        {
            var a = new uint[values.Count];
            for (int i = 0; i < a.Length; i++)
            {
                a[i] = (uint)Math.Floor(values[i] + 0.5);
            }

            return a;
        }

        _normalAccels = ToAccels(normal);
        _firstLayerNormalAccels = ToAccels(firstLayerNormal);
        _travelAccels = ToAccels(travel);
        _firstLayerTravelAccels = ToAccels(firstLayerTravel);
    }

    internal void SetUsedFilamentIds(List<int> ids) => _usedFilamentIds = ids;

    internal void SetFilamentCategories(List<int> categories) => _filamentCategories = categories;

    internal void SetLastLayerExtruderFill(bool fill)
    {
        if (_plan.Count > 0)
        {
            _plan[^1].ExtruderFill = fill;
        }
    }

    internal void SetPlanLayerOrderingIndex(int orderingLayerIdx)
    {
        if (_plan.Count > 0)
        {
            _plan[^1].OrderingLayerIdx = orderingLayerIdx;
        }
    }

    internal float Width => _wipeTowerWidth;

    internal float Depth => _wipeTowerDepth;

    internal float BrimWidthReal => _wipeTowerBrimWidthReal;

    internal Vector2 RibOffset => _ribOffset;

    internal IReadOnlyList<float> UsedFilament => _usedFilamentLength;

    internal int NumberOfToolChanges => _numToolChanges;

    internal Vector2 Position => _wipeTowerPos;

    internal float Height => _wipeTowerHeight;

    internal float RibWidth => _ribWidth;

    internal float RibLength => _ribLength;

    internal bool LayerFinished => _currentLayerFinished;

    /// <summary>原版 <c>get_outer_wall()</c>：按 z 的外墙折线（nm，塔局部坐标）。</summary>
    internal IReadOnlyDictionary<float, List<List<C1.IntPoint>>> OuterWalls => _outerWall;

    // —— 公用小函数 ——

    private float FilamentArea() => _filpar[0].FilamentArea;

    private float ExtrusionFlowFor(float layerHeight = -1f) =>
        layerHeight < 0 ? _extrusionFlow : layerHeight * (_perimeterWidth - (layerHeight * (1f - (MathF.PI / 4f)))) / FilamentArea();

    private float NozzleChangeExtrusionFlow(float layerHeight = -1f) =>
        layerHeight < 0 ? _extrusionFlow : layerHeight * (_nozzleChangePerimeterWidth - (layerHeight * (1f - (MathF.PI / 4f)))) / FilamentArea();

    private static float VolumeToLength(float volume, float lineWidth, float layerHeight) =>
        MathF.Max(0f, volume / (layerHeight * (lineWidth - (layerHeight * (1f - (MathF.PI / 4f))))));

    private static float LengthToVolume(float length, float lineWidth, float layerHeight) =>
        MathF.Max(0f, length * (layerHeight * (lineWidth - (layerHeight * (1f - (MathF.PI / 4f))))));

    private bool IsFirstLayerImpl() => _layerInfo == _firstLayerIdx;

    private int NozzleLayerId(int planLayerId) =>
        planLayerId >= 0 && planLayerId < _plan.Count && _plan[planLayerId].OrderingLayerIdx >= 0 ? _plan[planLayerId].OrderingLayerIdx : planLayerId;

    private (int NozzleGroup, int Extruder)? NozzleFor(int filament, int planLayerId) => _in.NozzleForFilament(filament, NozzleLayerId(planLayerId));

    /// <summary>原版 <c>is_need_ramming</c> 等：查不到喷嘴时"同喷嘴 / 同头"为假。</summary>
    private bool IsNeedRamming(int f1, int f2, int layerId) => !IsSameNozzle(f1, f2, layerId);

    private bool IsSameExtruder(int f1, int f2, int layerId) =>
        NozzleFor(f1, layerId) is { } a && NozzleFor(f2, layerId) is { } b && a.Extruder == b.Extruder;

    private bool IsSameNozzle(int f1, int f2, int layerId) =>
        NozzleFor(f1, layerId) is { } a && NozzleFor(f2, layerId) is { } b && a.NozzleGroup == b.NozzleGroup;

    private int GetNozzleId(int filament, int layerId) => NozzleFor(filament, layerId)?.NozzleGroup ?? -1;

    private int GetExtruderId(int filament, int layerId) => NozzleFor(filament, layerId)?.Extruder ?? -1;

    private bool IsTpuFilament(int filamentId) => _filpar[filamentId].Material == "TPU";

    private bool IsPetgFilament(int filamentId) => _filpar[filamentId].Material == "PETG";

    private bool IsNeedReverseTravel(int filamentId, bool extruderChange) =>
        extruderChange
            ? _filpar[filamentId].RammingTravelTime.ExtruderChange > Epsilon && _filamentsChangeLength.ExtruderChange[filamentId] > Epsilon
            : _filpar[filamentId].RammingTravelTime.NozzleChange > Epsilon && _filamentsChangeLength.NozzleChange[filamentId] > Epsilon;

    private bool IsValidLastLayer(int tool, int layerId, double layerZ)
    {
        int extruderId = GetExtruderId(tool, layerId);
        if (extruderId < 0 || extruderId >= _printableHeight.Length)
        {
            return true;
        }

        return !(_lastLayerId[extruderId] == layerId && layerZ > _printableHeight[extruderId]);
    }

    private float GetBlockGapWidth(int tool, bool isNozzleChange)
    {
        if (!_blockInfillGapWidth.TryGetValue(_filpar[tool].Category, out (float First, float Second) gap))
        {
            return isNozzleChange ? _nozzleChangePerimeterWidth : _perimeterWidth;
        }

        return isNozzleChange ? gap.Second : gap.First;
    }

    private int GetFilamentCategory(int filamentId) => filamentId >= _filamentCategories.Count ? 0 : _filamentCategories[filamentId];

    private void SetLayer(float printZ, float layerHeight, bool isFirstLayer)
    {
        _zPos = printZ;
        _layerHeight = layerHeight;
        _depthTraversed = 0f;
        _currentLayerFinished = false;
        if (isFirstLayer)
        {
            _numLayerChanges = 0;
            _numToolChanges = 0;
        }
        else
        {
            ++_numLayerChanges;
        }

        _extrusionFlow = ExtrusionFlowFor(layerHeight);
        while (_plan.Count > 0 && _plan[_layerInfo].Z < printZ - WtEpsilon && _layerInfo + 1 != _plan.Count)
        {
            ++_layerInfo;
        }
    }

    private WipeTowerInfo LayerInfo => _plan[_layerInfo];

    private Type1Box AlignPerimeter(Type1Box perimeterBox)
    {
        Type1Box aligned = perimeterBox;
        float spacing = _extraSpacing * _perimeterWidth;
        float up = perimeterBox.Lu.Y - _perimeterWidth - (float)Epsilon;
        up = AlignCeil(up, spacing);
        up += _perimeterWidth;
        up = MathF.Min(up, _wipeTowerDepth);

        float down = perimeterBox.Ld.Y - _perimeterWidth + (float)Epsilon;
        down = AlignFloor(down, spacing);
        down += _perimeterWidth;
        down = MathF.Max(down, -_yShift);

        aligned.Lu = new Vector2(aligned.Lu.X, up);
        aligned.Ru = new Vector2(aligned.Ru.X, up);
        aligned.Ld = new Vector2(aligned.Ld.X, down);
        aligned.Rd = new Vector2(aligned.Rd.X, down);
        return aligned;
    }

    private void SetForWipeTowerWriter(Type1Writer writer)
    {
        writer.SetNormalAcceleration(_normalAccels);
        writer.SetTravelAcceleration(_travelAccels);
        writer.SetFirstLayerNormalAcceleration(_firstLayerNormalAccels);
        writer.SetFirstLayerTravelAcceleration(_firstLayerTravelAccels);
        writer.SetMaxAcceleration(_maxAccels);
        writer.SetNozzleForFilament(_in.NozzleForFilament);
        writer.SetAccelToDecelEnable(_accelToDecelEnable);
        writer.SetAccelToDecelFactor(_accelToDecelFactor);
        writer.SetFirstLayer(_curLayerId == 0);
        writer.SetLayerId(NozzleLayerId(_curLayerId));
        writer.SetPhysicalExtruderMap(_physicalExtruderMap);
    }

    private Type1Writer NewWriter(float layerHeight, float lineWidth) =>
        new(layerHeight, lineWidth, _klipperFlavor, _filpar, _enableArcFitting);

    private Type1ToolChangeResult ConstructTcr(Type1Writer writer, bool priming, int oldTool, bool isFinish, bool isToolChange, float purgeVolume, bool isContact)
    {
        Vector2 start = writer.StartPosRotated;
        return new Type1ToolChangeResult
        {
            Priming = priming,
            InitialTool = oldTool,
            NewTool = _currentTool,
            PrintZ = _zPos,
            LayerHeight = _layerHeight,
            ElapsedTime = writer.ElapsedTime,
            StartPos = start,
            EndPos = priming ? writer.Pos : writer.PosRotated,
            Gcode = writer.Gcode,
            Extrusions = [.. writer.Extrusions],
            WipePath = [.. writer.WipePath],
            IsFinishFirst = isFinish,
            NozzleChange = _nozzleChangeResult,
            IsToolChange = isToolChange,
            ToolChangeStartPos = isToolChange ? start : Vector2.Zero,
            IsContact = isContact,
            PurgeVolume = purgeVolume,
        };
    }

    private Type1ToolChangeResult ConstructBlockTcr(Type1Writer writer, bool priming, int filamentId, bool isFinish, float purgeVolume) =>
        new()
        {
            Priming = priming,
            InitialTool = filamentId,
            NewTool = filamentId,
            PrintZ = _zPos,
            LayerHeight = _layerHeight,
            ElapsedTime = writer.ElapsedTime,
            StartPos = writer.StartPosRotated,
            EndPos = priming ? writer.Pos : writer.PosRotated,
            Gcode = writer.Gcode,
            Extrusions = [.. writer.Extrusions],
            WipePath = [.. writer.WipePath],
            IsFinishFirst = isFinish,
            IsToolChange = false,
            ToolChangeStartPos = Vector2.Zero,
            PurgeVolume = purgeVolume,
        };

    private Type1ToolChangeResult MergeTcr(Type1ToolChangeResult first, Type1ToolChangeResult second)
    {
        string gcode = first.Gcode;
        if ((first.EndPos - second.StartPos).Length() > (float)Epsilon)
        {
            string travel = "G1 X" + GCode.SpiralVasePass.Fixed(second.StartPos.X, 3) + " Y" + GCode.SpiralVasePass.Fixed(second.StartPos.Y, 3) + " F" + GCode.SpiralVasePass.Fixed(_maxSpeed, 6) + "\n";
            bool needInsertTravel = !(second.IsToolChange
                && IsApprox(second.StartPos.X, second.ToolChangeStartPos.X)
                && IsApprox(second.StartPos.Y, second.ToolChangeStartPos.Y));
            if (needInsertTravel)
            {
                gcode += travel;
            }
        }

        gcode += second.Gcode;
        var extrusions = new List<Type1Extrusion>(first.Extrusions);
        extrusions.AddRange(second.Extrusions);
        Type1NozzleChangeResult nozzle = first.NozzleChange;
        if (string.IsNullOrEmpty(first.NozzleChange.Gcode) && !string.IsNullOrEmpty(second.NozzleChange.Gcode))
        {
            nozzle = second.NozzleChange;
        }

        bool isToolChange = first.IsToolChange || second.IsToolChange;
        Vector2 tcStart = first.IsToolChange ? first.ToolChangeStartPos : second.IsToolChange ? second.ToolChangeStartPos : first.ToolChangeStartPos;
        return first with
        {
            Gcode = gcode,
            Extrusions = extrusions,
            EndPos = second.EndPos,
            WipePath = second.WipePath,
            InitialTool = first.InitialTool,
            NewTool = second.NewTool,
            IsContact = first.IsContact || second.IsContact,
            NozzleChange = nozzle,
            IsToolChange = isToolChange,
            ToolChangeStartPos = tcStart,
            PurgeVolume = first.PurgeVolume + second.PurgeVolume,
        };
    }

    /// <summary>原版塔把耗材号映射到头号（<c>get_extruder_index</c>：filament_map − 1，缺省 0）。</summary>
    private int ExtruderIndexOfFilament(int filament)
    {
        double[] map = _cfg.Floats("filament_map");
        return filament >= 0 && filament < map.Length && map[filament] > 0 ? (int)map[filament] - 1 : 0;
    }

    /// <summary>libslic3r <c>is_approx</c>（EPSILON 1e-4，同类型比较）。</summary>
    private static bool IsApprox(double a, double b) => Math.Abs(a - b) < Epsilon;

    private static bool IsApprox(float a, float b) => MathF.Abs(a - b) < (float)Epsilon;

    private static float AlignRound(float value, float b) => Type1Geometry.AlignRound(value, b);

    private static float AlignCeil(float value, float b) => Type1Geometry.AlignCeil(value, b);

    private static float AlignFloor(float value, float b) => Type1Geometry.AlignFloor(value, b);

    // —— 原版内部结构 ——

    private sealed class ToolChangeInfo
    {
        public int OldTool;
        public int NewTool;
        public float RequiredDepth;
        public float RammingDepth;
        public float FirstWipeLine;
        public float WipeVolume;
        public float WipeLength;
        public float NozzleChangeDepth;
        public float NozzleChangeLength;
        public float PurgeVolume;

        public ToolChangeInfo(int oldTool, int newTool, float depth = 0f, float rammingDepth = 0f, float fwl = 0f, float wv = 0f, float wl = 0, float pv = 0)
        {
            OldTool = oldTool;
            NewTool = newTool;
            RequiredDepth = depth;
            RammingDepth = rammingDepth;
            FirstWipeLine = fwl;
            WipeVolume = wv;
            WipeLength = wl;
            PurgeVolume = pv;
        }

        public ToolChangeInfo Clone() => (ToolChangeInfo)MemberwiseClone();
    }

    private sealed class WipeTowerInfo
    {
        public float Z;
        public float Height;
        public float Depth;
        public float ExtraSpacing = 1f;
        public bool ExtruderFill = true;
        public bool CombinedAway;
        public List<ToolChangeInfo> ToolChanges = [];
        public int StartTool = -1;
        public int OrderingLayerIdx = -1;

        public WipeTowerInfo(float z, float height)
        {
            Z = z;
            Height = height;
        }

        public float ToolchangesDepth()
        {
            float sum = 0f;
            foreach (ToolChangeInfo a in ToolChanges)
            {
                sum += a.RequiredDepth;
            }

            return sum;
        }

        /// <summary>原版 <c>for (auto layer : m_plan)</c> 的按值拷贝。</summary>
        public WipeTowerInfo Clone()
        {
            var c = (WipeTowerInfo)MemberwiseClone();
            c.ToolChanges = ToolChanges.ConvertAll(t => t.Clone());
            return c;
        }
    }

    private enum LayerType : byte
    {
        Normal,
        Contact,
        Solid,
        ContactUp,
    }

    private sealed class WipeTowerBlock
    {
        public int BlockId;
        public int FilamentAdhesivenessCategory;
        public List<float> LayerDepths = [];
        public List<float> FinishDepth = [0f];
        public List<LayerType> LayersType = [];
        public float Depth;
        public float StartDepth;
        public float CurDepth;
        public int LastFilamentChangeId = -1;
        public int LastNozzleChangeId = -1;
    }

    private sealed class BlockDepthInfo
    {
        public int Category = -1;
        public float Depth;
        public float NozzleChangeDepth;
    }

    /// <summary>每耗材参数的可变草稿（<see cref="Type1FilamentParameters"/> 是只读记录）。</summary>
    private sealed class FilamentParams
    {
        public string Material = "PLA";
        public int Category;
        public bool IsSoluble;
        public bool IsSupport;
        public int NozzleTemperature;
        public int NozzleTemperatureInitialLayer;
        public float MaxESpeed = float.MaxValue;
        public float NozzleDiameter;
        public float FilamentArea;
        public float RetractLength;
        public float RetractSpeed;
        public float WipeDist;
        public (float, float) MaxERammingSpeed;
        public (float, float) RammingTravelTime;
        public (float[], float[]) PrecoolT = ([], []);
        public (float[], float[]) PrecoolTFirstLayer = ([], []);
        public (int, int) PrecoolTargetTemp;
        public float FilamentCoolingBeforeTower;
        public float FlatIronArea;
        public float FilamentTowerInterfacePrintTemp;
        public float FilamentTowerInterfacePreExtrusionDist;
        public float FilamentTowerInterfacePreExtrusionLength;
        public float FilamentPetgPreExtrusionOffsetDist;
        public float MaxLayerHeight;

        public Type1FilamentParameters Build() => new()
        {
            Material = Material,
            Category = Category,
            IsSoluble = IsSoluble,
            IsSupport = IsSupport,
            NozzleTemperature = NozzleTemperature,
            NozzleTemperatureInitialLayer = NozzleTemperatureInitialLayer,
            MaxESpeed = MaxESpeed,
            NozzleDiameter = NozzleDiameter,
            FilamentArea = FilamentArea,
            RetractLength = RetractLength,
            RetractSpeed = RetractSpeed,
            WipeDist = WipeDist,
            MaxERammingSpeed = MaxERammingSpeed,
            RammingTravelTime = RammingTravelTime,
            PrecoolT = PrecoolT,
            PrecoolTFirstLayer = PrecoolTFirstLayer,
            PrecoolTargetTemp = PrecoolTargetTemp,
            FilamentCoolingBeforeTower = FilamentCoolingBeforeTower,
            FlatIronArea = FlatIronArea,
            FilamentTowerInterfacePrintTemp = FilamentTowerInterfacePrintTemp,
            FilamentTowerInterfacePreExtrusionDist = FilamentTowerInterfacePreExtrusionDist,
            FilamentTowerInterfacePreExtrusionLength = FilamentTowerInterfacePreExtrusionLength,
            FilamentPetgPreExtrusionOffsetDist = FilamentPetgPreExtrusionOffsetDist,
            MaxLayerHeight = MaxLayerHeight,
        };
    }

    /// <summary>
    /// 原版 <c>PrintConfig</c> 的读取口径：按文本取逗号分隔元素，<c>get_at(i)</c> 越界取第 0 个；<c>nil</c> 为空值。
    /// 键须由调用方声明（<see cref="Type1Tower.ConfigKeys"/>）。
    /// </summary>
    private sealed class Cfg(ConfigView view)
    {
        private readonly Dictionary<string, string[]> _cache = [];

        public string Text(string key) => view.GetText(key) is { IsOk: true } r ? r.Value.Trim() : string.Empty;

        public string[] Elements(string key)
        {
            if (!_cache.TryGetValue(key, out string[]? e))
            {
                // 原版 ConfigOptionStrings 以 ';' 分隔，数值向量以 ',' 分隔。
                string t = Text(key);
                e = t.Length == 0 ? [] : t.Split(t.Contains(';', StringComparison.Ordinal) ? ';' : ',', StringSplitOptions.TrimEntries);
                _cache[key] = e;
            }

            return e;
        }

        public string TextAt(string key, int i)
        {
            // 按耗材槽位的键（多变体布局，元素数不等于耗材数）：原版切片前已把配置展平为每耗材一个值，get_at(i) 取到的是耗材 i 所在头的选定变体；
            // 这里按同一槽位口径取（同写出器的按耗材读取，ConfigView.GetFilamentElementText）。
            if (i >= 0 && i < view.FilamentCount && KeyRegistry.Find(key) is { Expansion: VectorExpansion.PerFilamentSlot }
                && view.GetFilamentElementText(key, i, HeadOf(i)) is { IsOk: true } slot)
            {
                return slot.Value.Trim();
            }

            string[] e = Elements(key);
            return e.Length == 0 ? string.Empty : e[i < e.Length ? i : 0];
        }

        /// <summary>耗材 i 所在头：<c>filament_map[i] − 1</c>，缺省或越界取 0。</summary>
        private int HeadOf(int i)
        {
            string[] map = Elements("filament_map");
            int h = i < map.Length && int.TryParse(map[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m) ? m - 1 : 0;
            return h >= 0 && h < view.HeadCount ? h : 0;
        }

        public bool IsNil(string key, int i) => TextAt(key, i) == "nil";

        public double FloatAt(string key, int i) => Parse(TextAt(key, i));

        public double Float(string key) => FloatAt(key, 0);

        public bool BoolAt(string key, int i) => TextAt(key, i) is "1" or "true";

        public bool Bool(string key) => BoolAt(key, 0);

        public double[] Floats(string key) => Array.ConvertAll(Elements(key), Parse);

        private static double Parse(string s)
        {
            s = s.TrimEnd('%');
            return s == "nil" || !double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? 0.0 : v;
        }
    }
}
