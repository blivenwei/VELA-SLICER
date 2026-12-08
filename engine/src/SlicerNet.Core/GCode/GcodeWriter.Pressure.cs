using System;
using System.Collections.Generic;
using SlicerNet.Core.Mixed;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 压力提前〔Lix GCode.cpp set_filament_pressure_advance〕：耗材开了 <c>enable_pressure_advance</c> 时，开打、换刀、每次出塔各写一行该耗材的 <c>pressure_advance</c>；
/// 塔卸料前后另按 <c>enable_change_pressure_when_wiping</c> 写一对（<see cref="WriteTowerItems"/>）。
/// </summary>
internal sealed partial class GcodeWriter
{
    private const double PaEpsilon = 1e-4; // 原版 EPSILON（libslic3r.h）

    /// <summary>负的卸料压力提前已夹到 0 并提示过（W-GC-041，每个作业一次）。</summary>
    private bool _rammingPaClamped;

    /// <summary>开打与换刀写的压力提前行（行号 → 值）：自适应后处理在这些行把"上次的值"重置为该值（原版 resetPreviousPA）。</summary>
    private readonly Dictionary<int, double> _paResets = [];

    /// <summary>上一条物体挤出的角色（原版 <c>m_last_extrusion_role</c>，不因进塔重置）；null = 尚无。</summary>
    private ExtrusionRole? _paLastRole;

    /// <summary>上一次悬垂变速标记所用的截面流量（原版 <c>m_last_mm3_mm</c>）。</summary>
    private double _paLastMm3;

    /// <summary>本次多段挤出已发过求值标记（原版 <c>m_multi_flow_segment_path_pa_set</c>）。</summary>
    private bool _paSet;

    /// <summary>本次多段挤出按长度加权的平均截面（原版 <c>m_multi_flow_segment_path_average_mm3_per_mm</c>）；单段路径为 0。</summary>
    private double _paAverage;

    /// <summary>最近一次挤出设定的速度（mm/min，降速封顶之前；原版 <c>writer().get_current_speed()</c>）。</summary>
    private double _paFeed;

    /// <summary>写耗材 <paramref name="f"/> 的压力提前行；未开或值为负时不写（原版负值留给固件）。</summary>
    private void WriteFilamentPressureAdvance(FilamentId f)
    {
        if (_s.Filament(f).PressureAdvance is double pa && pa >= 0)
        {
            _e.Line("pa.set", GcEmitter.A("pa", FileFrame.PressureAdvanceText(pa)));
            _paResets[Stream.Lines.Count - 1] = pa;
        }
    }

    /// <summary>有耗材开了自适应压力提前且不是螺旋花瓶（原版螺旋模式不接后处理）。</summary>
    private bool AdaptivePaPossible => _job.Settings.Spiral is null && AnyAdaptivePa(_job.Settings) && _job.Settings.Calib?.Params.IsPa != true; // 压力提前校准时不做〔OrcaSlicer GCode.cpp is_pa_calib〕

    private static bool AnyAdaptivePa(WriterSettings s)
    {
        foreach (FilamentSettings f in s.Filaments)
        {
            if (f.AdaptivePressureAdvance is not null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>一次挤出（原版 <c>extrude_loop</c> / <c>extrude_multi_path</c> / <c>extrude_path</c>）开头：清"已发标记"，设平均截面（<paramref
    /// name="average"/>：闭合路径或按段写出时为各段几何截面 mm² 按长度加权的平均，单条开放路径为 0）。</summary>
    private void BeginAdaptivePa(double average)
    {
        _paSet = false;
        _paAverage = average;
    }

    /// <summary>每段挤出在 <c>;TYPE:</c>、<c>;WIDTH:</c>、<c>;HEIGHT:</c> 之后：开了自适应压力提前时，首段或角色变化时写求值标记。返回是否求值（其后的悬垂变速标记据此不重发）。</summary>
    private bool AdaptivePaTag(ExtrusionRole role, double mm3, bool firstLayer, FilamentSettings fil)
    {
        bool roleChange = _paLastRole != role;
        _paLastRole = role;
        if (fil.AdaptivePressureAdvance is null || _s.Calib?.Params.IsPa == true) // 压力提前校准时不做
        {
            return false;
        }

        bool evaluate = !_paSet || roleChange;
        if (evaluate)
        {
            double value = _paAverage > 0 ? _paAverage : mm3;
            if (value > 0)
            {
                WritePaTag(fil, value, role, firstLayer, roleChange ? 1 : 0, role == ExtrusionRole.OverhangWall ? 1 : 0);
            }
        }

        return evaluate;
    }

    /// <summary>
    /// 悬垂变速标记（<c>adaptive_pressure_advance_overhangs</c>）：速度或截面流量变化时在写速度之前发一条，减速时按悬垂取小（OV:1），加速时取大（OV:0），都记作角色变化（RC:1）〔Lix GCode.cpp〕；不变速路径已求值时不发。
    /// </summary>
    /// <paramref name="variable"/>：逐点变速（按段写出的各段），否则为不变速路径；<c>gcode_comments</c> 开时标记之前写原版的 <c>; Ramp …</c> 说明行（逐点变速的两种名称与实际方向相反，照原版）。
    private void AdaptivePaRamp(double fromFeed, double toFeed, double mm3, ExtrusionRole role, bool firstLayer, FilamentSettings fil, bool variable = false)
    {
        if (fil.AdaptivePressureAdvance is not { Overhangs: true } || !(mm3 > 0))
        {
            return;
        }

        if (Math.Abs(fromFeed - toFeed) > PaEpsilon || Math.Abs(mm3 - _paLastMm3) > PaEpsilon)
        {
            if (_s.GcodeComments)
            {
                bool down = fromFeed > toFeed;
                _e.Line("pa.ramp_comment", GcEmitter.A("dir", variable ? (down ? "up-variable" : "down-variable") : (down ? "down-non-variable" : "up-non-variable")));
            }

            WritePaTag(fil, mm3, role, firstLayer, 1, fromFeed > toFeed ? 1 : 0);
            _paLastMm3 = mm3;
        }
    }

    private void WritePaTag(FilamentSettings fil, double mm3, ExtrusionRole role, bool firstLayer, int roleChange, int overhang)
    {
        int bridge = role is ExtrusionRole.Bridge or ExtrusionRole.OverhangWall ? 1 : 0;
        _e.Line("pa.change_tag",
            GcEmitter.A("t", fil.PressureAdvanceIndex),
            GcEmitter.A("mm3", FileFrame.OstreamG6(mm3)),
            GcEmitter.A("a", Math.Max(0, SpeedPlanner.Acceleration(role, firstLayer, _s))),
            GcEmitter.A("br", bridge),
            GcEmitter.A("rc", roleChange),
            GcEmitter.A("ov", overhang));
    }

    private static double PiecesAverageMm3(List<OverhangPiece> pieces)
    {
        double sum = 0;
        double length = 0;
        foreach (OverhangPiece piece in pieces)
        {
            double l = 0;
            for (int i = 1; i < piece.Points.Length; i++)
            {
                l += ExtrusionMath.XyLengthMm(piece.Points[i - 1], piece.Points[i]);
            }

            sum += ExtrusionMath.CrossSectionMm2(piece.WidthNm, piece.HeightNm) * l;
            length += l;
        }

        return length > 0 ? sum / length : 0;
    }

    private static double EffectiveMm3(long widthNm, long heightNm, double k) => ExtrusionMath.CrossSectionMm2(widthNm, heightNm) * k;

    /// <summary>后处理：风扇提前之后，按标记写自适应压力提前（<see cref="AdaptivePressureAdvancePass"/>）。</summary>
    private void ApplyAdaptivePa()
    {
        var byIndex = new Dictionary<int, FilamentSettings>();
        foreach (FilamentSettings f in _job.Settings.Filaments)
        {
            byIndex.TryAdd(f.PressureAdvanceIndex, f);
        }

        new AdaptivePressureAdvancePass(byIndex, _paResets,
            pa => _e.Render("pa.set", GcEmitter.A("pa", FileFrame.PressureAdvanceText(pa))), _s.GcodeComments).Apply(Stream);
    }

    /// <summary>塔卸料期间改写的压力提前（原版 float，4 位小数）：换出耗材开了压力提前且值不为负、<c>enable_change_pressure_when_wiping</c> 开时为 (卸料值, 恢复值)，否则 null〔Lix
    /// WipeTower2.cpp〕。</summary>
    private (string Ram, string Restore)? RammingPressureAdvance(FilamentSettings from)
    {
        if (_s.RammingPressureAdvance is not double ram || from.PressureAdvance is not double pa || (float)pa < 0f)
        {
            return null;
        }

        if ((float)ram < 0f)
        {
            // 负的卸料压力提前照写时固件报错、打印中途停〔u1-klipper extruder.py get_float('ADVANCE', minval=0.)〕：夹到 0 并提示一次
            // （校验器 X-STRUCTURE.27 保留阻止作兜底）。
            if (!_rammingPaClamped)
            {
                _rammingPaClamped = true;
                _issues.Add(new WriterIssue(GcWarnings.RammingPressureAdvanceClamped.Code, Stream.Lines.Count - 1, _e.OutputLayer,
                    Messages.MessageTable.Text("W-GC-041", ("value", CText.FormatFixed4((float)ram)))));
            }

            ram = 0;
        }

        return (CText.FormatFixed4((float)ram), CText.FormatFixed4((float)pa));
    }
}
