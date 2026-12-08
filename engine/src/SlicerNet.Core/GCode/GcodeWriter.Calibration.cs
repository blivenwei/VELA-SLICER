using System;
using System.Globalization;
using System.Text;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;

namespace SlicerNet.Core.GCode;

/// <summary>校准件的逐层指令与改值〔OrcaSlicer GCode.cpp "Calibration Layer-specific GCode"〕。写在换层模板与 <c>;_SET_FAN_SPEED_CHANGING_LAYER</c>
/// 之后、首层加速度之前（原版同位置）。带式打印机分支不移植（U1 不是带式机）。</summary>
internal sealed partial class GcodeWriter
{
    private int _calibLayerCount;

    private CalibState? Calib => _s.Calib;

    /// <summary>
    /// 原版 <c>interpolate_value_across_layers</c>：层序号 ≤ 1 取起值；否则 ratio = index / (count − 1)；step &gt; 0 时按 step 分等宽档
    /// （档数 lround(|end − start| / step) + 1，档号不超过最后一档），否则线性。原版全程 float，这里照 float 算。
    /// </summary>
    internal static float InterpolateAcrossLayers(int layerIndex, int layerCount, float start, float end, float step = 0f)
    {
        if (layerIndex <= 1)
        {
            return start;
        }

        float ratio = layerIndex / (layerCount - 1f);
        if (step > 0f)
        {
            int bands = (int)RoundHalfAway(Math.Abs(end - start) / step) + 1; // std::lround
            int band = Math.Min(bands - 1, (int)(ratio * bands));
            return start + ((end >= start ? 1f : -1f) * band * step);
        }

        return start + (ratio * (end - start));
    }

    /// <summary>本层的校准指令与改值；不是校准件时什么都不做。<paramref name="printZMm"/> 为本层 print_z（mm）。</summary>
    private void WriteCalibrationLayer(OutputLayer layer)
    {
        if (Calib is not CalibState st)
        {
            return;
        }

        CalibParams p = st.Params;
        int index = _seqLayer >= 0 ? _seqOut : layer.Index;
        double z = layer.ZNm / 1e6;
        float Interp(double a, double b, double step = 0) => InterpolateAcrossLayers(index, _calibLayerCount, (float)a, (float)b, (float)step);
        if (index == 0 && p.Mode is CalibMode.VolSpeedTower or CalibMode.Cornering)
        {
            // 我方加的标记注释（原版不写）：校验器据此对这两种校准件照原版不拦流量上限。
            CalibText(p.Mode == CalibMode.VolSpeedTower ? "; Calib_Vol_speed_Tower\n" : "; Calib_Cornering\n");
        }
        switch (p.Mode)
        {
            case CalibMode.PaTower:
                CalibText("SET_PRESSURE_ADVANCE ADVANCE=" + FileFrame.OstreamG4(Interp(p.Start, p.End, p.Step)) + "; Override pressure advance value\n");
                break;
            case CalibMode.TempTower:
                {
                    // 原版写出器 set_temperature(t, false, tool)：用到的耗材号最大值 > 0 时带 T（multiple_extruders），否则不带〔OrcaSlicer GCodeWriter.cpp〕。
                    int t = (int)(uint)Interp(p.Start, p.End, 5.0);
                    int maxUsed = -1;
                    for (int f = 0; f < _used.Length; f++)
                    {
                        if (_used[f])
                        {
                            maxUsed = f;
                        }
                    }

                    CheckNozzleTemp(_tool, t);
                    NoteTemp(_tool, t, confirms: false);
                    if (TempWithTool(maxUsed))
                    {
                        _e.Line("temp.layer2", GcEmitter.A("t", t), GcEmitter.A("n", _tool.Value));
                    }
                    else
                    {
                        _e.Line("temp.layer2_single", GcEmitter.A("t", t));
                    }

                    break;
                }

            case CalibMode.RetractionTower:
                CalibText(string.Create(CultureInfo.InvariantCulture, $"; Calib_Retraction_tower: Z_HEIGHT: {FileFrame.OstreamG6(z)}, length:{FileFrame.OstreamG6(RetractionTowerLength(p, z))}\n"));
                break;

            case CalibMode.InputShapingFreq:
                if (index == 1)
                {
                    CalibText(InputShaping('A', (float)p.Start, 0f, p.ShaperType));
                }
                else if (p.FreqStartX == p.FreqStartY && p.FreqEndX == p.FreqEndY)
                {
                    CalibText(InputShaping('A', 0f, Interp(p.FreqStartX, p.FreqEndX), string.Empty));
                }
                else
                {
                    CalibText(InputShaping('X', 0f, Interp(p.FreqStartX, p.FreqEndX), string.Empty));
                    CalibText(InputShaping('Y', 0f, Interp(p.FreqStartY, p.FreqEndY), string.Empty));
                }

                break;
            case CalibMode.InputShapingDamp:
                if (index == 1)
                {
                    CalibText(InputShaping('X', 0f, (float)p.FreqStartX, p.ShaperType));
                    CalibText(InputShaping('Y', 0f, (float)p.FreqStartY, p.ShaperType));
                }
                else
                {
                    CalibText(InputShaping('A', Interp(p.Start, p.End), 0f, string.Empty));
                }

                break;
            case CalibMode.Cornering:
                {
                    // Klipper：set_jerk_xy（与上次写出的值相同或 ≤ 0.01 不写；按头封顶）〔OrcaSlicer GCodeWriter.cpp〕。Junction Deviation 只在 Marlin。
                    double jerk = Interp(p.Start, p.End);
                    if (jerk < 0.01 || Math.Abs(jerk - _lastJerk) < Config.PerHeadProcess.Epsilon)
                    {
                        break;
                    }

                    _lastJerk = jerk;
                    _e.CommentedLine("jerk.limit", "adjust jerk", GcEmitter.A("j", FileFrame.OstreamG6(CapJerk(jerk))));
                    break;
                }
        }
    }

    internal static double RetractionTowerLength(CalibParams p, double z) => p.Start + (Math.Floor(Math.Max(0.0, z - 0.4)) * p.Step);

    /// <summary>
    /// 本层的外墙速度 / 回抽长度改值（原版 <c>m_calib_config</c>、<c>writer().config.apply</c>），在本层冷却计划之前设好，使层时间与写出用同一值。
    /// </summary>
    private void UpdateCalibrationState(OutputLayer layer, int index)
    {
        if (Calib is not CalibState st)
        {
            return;
        }

        CalibParams p = st.Params;
        double z = layer.ZNm / 1e6;
        switch (p.Mode)
        {
            case CalibMode.VfaTower:
                st.OuterWallSpeed = RoundHalfAway(InterpolateAcrossLayers(index, _calibLayerCount, (float)p.Start, (float)p.End, (float)p.Step));
                break;
            case CalibMode.VolSpeedTower:
                st.OuterWallSpeed = RoundHalfAway(p.Start + (Math.Max(0.0, z) * p.Step));
                break;
            case CalibMode.RetractionTower:
                st.RetractLengthNm = (long)RoundHalfAway(RetractionTowerLength(p, z) * 1e6);
                break;
        }
    }

    /// <summary>改外墙速度或回抽长度的模式：不做悬垂先行计算（先行在别的层的改值下算）。</summary>
    private bool CalibChangesPathSettings => _job.Settings.Calib?.Params.Mode is CalibMode.VfaTower or CalibMode.VolSpeedTower or CalibMode.RetractionTower;

    /// <summary>std::round / std::lround（中点远离零）。</summary>
    internal static double RoundHalfAway(double v) => v < 0 ? -Math.Floor(-v + 0.5) : Math.Floor(v + 0.5);

    private void CalibText(string text)
    {
        if (text.Length != 0)
        {
            _e.EngineText(text);
        }
    }

    /// <summary>原版 <c>set_input_shaping</c> 的 Klipper 一支（U1 固件为 Klipper）。</summary>
    internal string InputShaping(char axis, float damp, float freq, string type)
    {
        bool disable = type == "Disable";
        if (disable)
        {
            freq = 0f;
            damp = 0f;
            axis = 'A';
            type = "Default";
        }
        else if (freq < 0f || damp < 0f || damp > 1f || axis is not ('X' or 'Y' or 'Z' or 'A'))
        {
            throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Invalid input shaping parameters: axis={axis}, freq={freq}, damp={damp}"));
        }

        var ps = new StringBuilder();
        if (type.Length != 0 && type != "Default")
        {
            ps.Append(" SHAPER_TYPE=").Append(type);
        }

        if (axis != 'A')
        {
            if (freq > 0f)
            {
                ps.Append(" SHAPER_FREQ_").Append(axis).Append('=').Append(Fixed(freq, 2));
            }

            if (damp > 0f)
            {
                ps.Append(" DAMPING_RATIO_").Append(axis).Append('=').Append(Fixed(damp, 3));
            }
        }
        else
        {
            if (freq > 0f || disable)
            {
                ps.Append(" SHAPER_FREQ_X=").Append(Fixed(freq, 2)).Append(" SHAPER_FREQ_Y=").Append(Fixed(freq, 2));
            }

            if (damp > 0f || disable)
            {
                ps.Append(" DAMPING_RATIO_X=").Append(Fixed(damp, 3)).Append(" DAMPING_RATIO_Y=").Append(Fixed(damp, 3));
            }
        }

        if (ps.Length == 0)
        {
            return string.Empty;
        }

        return "SET_INPUT_SHAPER" + ps + (_s.GcodeComments ? " ; Override input shaping" : string.Empty) + "\n";

        static string Fixed(float v, int digits)
        {
            Span<byte> buf = stackalloc byte[64];
            int n = Numerics.NumberFormatter.FormatDoubleExact(v, digits, buf, new Numerics.NumberFormatOptions { TrimTrailingZeros = false });
            return Encoding.ASCII.GetString(buf[..n]);
        }
    }
}
