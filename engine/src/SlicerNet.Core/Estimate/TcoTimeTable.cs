using System;
using System.Text.Json;

namespace SlicerNet.Core.Estimate;

/// <summary>
/// S7 时间模型的参数：由收下的 <c>tco.calibration/1</c> 表读出，缺省或 null 的字段取内置 v0 值；没有表时为 <see cref="V0"/>。
/// 读法照原版〔源码 Core RC1 <c>U1TCO/TimeModel.cpp</c> <c>from_json</c>〕：逐块逐字段读，块不存在即整块取缺省；<c>docks</c>、<c>pairs</c>、<c>heads</c> 按项中的头号就位，头号不在 0–3 的项不读；
/// <c>fixed_s</c> 只读前 4 项；<c>max_concurrent_heating</c> 截断为整数；<c>official_probe_count</c> 为两项时取乘积。只在 <see
/// cref="Machine.MachineCalibration.Check"/> 收下之后读，所以不再报格式错误。
/// </summary>
public sealed class TcoTimeTable
{
    /// <summary>内置 v0（<c>calibration_v0.json</c>；没有表时）。</summary>
    internal static TcoTimeTable V0 { get; } = new();

    private TcoTimeTable()
    {
        double[,] b = { { 0, 3.453, 3.622, 3.791 }, { 3.457, 0, 3.456, 3.625 }, { 3.63, 3.439, 0, 3.461 }, { 3.78, 3.588, 3.42, 0 } };
        double[] perMm = [0.0024, 0.00241, 0.00236, 0.00243];
        for (int from = 0; from < 4; from++)
        {
            for (int to = 0; to < 4; to++)
            {
                Pairs[from, to] = (b[from, to], from == to ? 0 : perMm[from]);
            }
        }
    }

    /// <summary>标定表标识（作业报告 <c>calibration</c>）〔Core Calibration.cpp calibration_label〕：内置 v0 为 <c>built-in v0</c>。</summary>
    internal string Label { get; private set; } = "built-in v0";

    /// <summary>表中 <c>kinematics.firmware_family</c> 为 <c>paxx</c>（我方衔接公式在两者不同之处已与 paxx 相同）。</summary>
    internal bool Paxx { get; private set; }

    internal double MaxVelocity { get; private set; } = 500;
    internal double MaxAccel { get; private set; } = 20000;
    internal double MaxZVelocity { get; private set; } = 30;
    internal double MaxZAccel { get; private set; } = 500;
    internal double SquareCornerVelocity { get; private set; } = 8;
    internal double MinimumCruiseRatio { get; private set; } = 0.5;
    internal double BufferTimeStart { get; private set; } = 0.25;
    internal double InstantCornerVelocity { get; private set; } = 1;
    internal double ExtrudeOnlyVelocity { get; private set; } = 100;
    internal double ExtrudeOnlyAccel { get; private set; } = 5000;
    internal double ArcResolution { get; private set; } = MachineDefaults.V0ArcResolutionMm;

    internal double YIdle { get; private set; } = MachineDefaults.ToolchangeParkY;

    /// <summary><see cref="YIdle"/> 的十进制原文（换刀后位置的精确值，<see cref="GcodeScanner"/>）。</summary>
    internal string YIdleText { get; private set; } = MachineDefaults.ToolchangeParkYText;

    internal double[] DockX { get; } = [.. MachineDefaults.DockX];
    internal string[] DockXText { get; } = [.. MachineDefaults.DockXText];
    internal bool[] GrabDir { get; } = [true, false, false, false];
    internal double BeyondIdle { get; private set; }
    internal double GrabEndOffset { get; private set; }
    internal string GrabEndOffsetText { get; private set; } = "0";

    /// <summary>[换出头, 换入头] = (base_s, per_mm_s)。</summary>
    internal (double Base, double PerMm)[,] Pairs { get; } = new (double, double)[4, 4];

    internal int MaxConcurrentHeating { get; private set; } = 2;
    internal double InactiveTempDelta { get; private set; } = 2;
    internal double SettleDelta { get; private set; } = 1.5;
    internal double WaitPoll { get; private set; }
    internal double TailBand { get; private set; }
    internal double TailTau { get; private set; } = 2;
    internal double SettleSlope { get; private set; } = 0.5;
    internal double[] HeatRate { get; } = [4.69, 4.69, 4.69, 4.69];
    internal double[] HeatLag { get; } = [2, 2, 2, 2];
    internal double[] CoolRate { get; } = [1, 1, 1, 1];

    internal double[] PreextrudeFixed { get; } = [9.04, 9.02, 9.02, 9.02];
    internal double PreextrudeSpeed { get; private set; } = 6;
    internal double PreextrudeFirstLength { get; private set; } = 20;
    internal bool PreextrudeFirstRuns { get; private set; } = true;

    /// <summary>不调平的开打段（s）；S7 开打段即取此值（或 <see cref="StartToHeat"/>），不随探测点数增减。</summary>
    internal double StartTotal { get; private set; } = 480;

    /// <summary>每个探测点的调平时长（s）。引擎估时不用；应用的发送对话框读同一张表的这个字段，打开自动调平时加"点数 × 本值"（单一来源）。</summary>
    internal double MeshProbePoint { get; private set; } = 1.06;
    internal double StartToHeat { get; private set; } = -1;

    /// <summary>官方床网点数（11 × 11）；同 <see cref="MeshProbePoint"/>，引擎估时不用，应用在文件没有 PROBE_COUNT 时取它。</summary>
    internal int OfficialProbePoints { get; private set; } = 121;
    internal double EndPark { get; private set; } = -1;
    internal double BiasMotion { get; private set; } = 1;
    internal double BiasToolchange { get; private set; } = 1;
    internal double BiasHeatWait { get; private set; } = 1;

    /// <summary>读收下的表；不是 JSON 对象时为 null（收表判定已先拒收，不会到这里）。</summary>
    public static TcoTimeTable? Parse(byte[] calibration)
    {
        ArgumentNullException.ThrowIfNull(calibration);
        try
        {
            using var doc = JsonDocument.Parse(calibration);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? Read(doc.RootElement) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static TcoTimeTable Read(JsonElement doc)
    {
        var t = new TcoTimeTable { Label = Machine.MachineCalibration.Label(doc) };
        if (Block(doc, "kinematics") is JsonElement k)
        {
            t.Paxx = k.TryGetProperty("firmware_family", out JsonElement fam) && fam.ValueKind == JsonValueKind.String && fam.GetString() == "paxx";
            t.MaxVelocity = Num(k, "max_velocity", t.MaxVelocity);
            t.MaxAccel = Num(k, "max_accel", t.MaxAccel);
            t.MaxZVelocity = Num(k, "max_z_velocity", t.MaxZVelocity);
            t.MaxZAccel = Num(k, "max_z_accel", t.MaxZAccel);
            t.SquareCornerVelocity = Num(k, "square_corner_velocity", t.SquareCornerVelocity);
            t.MinimumCruiseRatio = Num(k, "minimum_cruise_ratio", t.MinimumCruiseRatio);
            t.BufferTimeStart = Num(k, "buffer_time_start_s", t.BufferTimeStart);
            t.InstantCornerVelocity = Num(k, "instant_corner_velocity", t.InstantCornerVelocity);
            t.ExtrudeOnlyVelocity = Num(k, "max_extrude_only_velocity", t.ExtrudeOnlyVelocity);
            t.ExtrudeOnlyAccel = Num(k, "max_extrude_only_accel", t.ExtrudeOnlyAccel);
            t.ArcResolution = Num(k, "arc_resolution_mm", t.ArcResolution);
        }

        if (Block(doc, "toolchange") is JsonElement tc)
        {
            (t.YIdle, t.YIdleText) = NumText(tc, "y_idle_mm", t.YIdle, t.YIdleText);
            t.BeyondIdle = Num(tc, "beyond_idle_s", t.BeyondIdle);
            (t.GrabEndOffset, t.GrabEndOffsetText) = NumText(tc, "grab_end_offset_mm", t.GrabEndOffset, t.GrabEndOffsetText);
            if (tc.TryGetProperty("docks", out JsonElement docks) && docks.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement d in docks.EnumerateArray())
                {
                    if (Head(d, "head") is int h)
                    {
                        (t.DockX[h], t.DockXText[h]) = NumText(d, "park_x_mm", t.DockX[h], t.DockXText[h]);
                        if (d.TryGetProperty("grab_dir", out JsonElement g) && g.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        {
                            t.GrabDir[h] = g.ValueKind == JsonValueKind.True;
                        }
                    }
                }
            }

            if (tc.TryGetProperty("pairs", out JsonElement pairs) && pairs.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement p in pairs.EnumerateArray())
                {
                    if (Head(p, "from") is int a && Head(p, "to") is int b)
                    {
                        t.Pairs[a, b] = (Num(p, "base_s", t.Pairs[a, b].Base), Num(p, "per_mm_s", t.Pairs[a, b].PerMm));
                    }
                }
            }
        }

        if (Block(doc, "heaters") is JsonElement ht)
        {
            t.MaxConcurrentHeating = (int)Num(ht, "max_concurrent_heating", t.MaxConcurrentHeating);
            t.InactiveTempDelta = Num(ht, "inactive_temp_delta_c", t.InactiveTempDelta);
            t.SettleDelta = Num(ht, "settle_delta_c", t.SettleDelta);
            t.WaitPoll = Num(ht, "wait_poll_s", t.WaitPoll);
            t.TailBand = Num(ht, "tail_band_c", t.TailBand);
            t.TailTau = Num(ht, "tail_tau_s", t.TailTau);
            t.SettleSlope = Num(ht, "settle_slope_c_per_s", t.SettleSlope);
            if (ht.TryGetProperty("heads", out JsonElement heads) && heads.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement d in heads.EnumerateArray())
                {
                    if (Head(d, "head") is int h)
                    {
                        t.HeatRate[h] = Num(d, "heat_rate_c_per_s", t.HeatRate[h]);
                        t.HeatLag[h] = Num(d, "lag_s", t.HeatLag[h]);
                        t.CoolRate[h] = Num(d, "cool_rate_c_per_s", t.CoolRate[h]);
                    }
                }
            }
        }

        if (Block(doc, "macros") is JsonElement m && m.TryGetProperty("preextrude", out JsonElement pre) && pre.ValueKind == JsonValueKind.Object)
        {
            if (pre.TryGetProperty("fixed_s", out JsonElement fixedS) && fixedS.ValueKind == JsonValueKind.Array)
            {
                int i = 0;
                foreach (JsonElement f in fixedS.EnumerateArray())
                {
                    if (i < 4 && f.ValueKind == JsonValueKind.Number)
                    {
                        t.PreextrudeFixed[i] = f.GetDouble();
                    }

                    i++;
                }
            }

            t.PreextrudeSpeed = Num(pre, "speed_mm_s", t.PreextrudeSpeed);
            t.PreextrudeFirstLength = Num(pre, "first_length_mm", t.PreextrudeFirstLength);
            if (pre.TryGetProperty("first_use_runs", out JsonElement runs) && runs.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                t.PreextrudeFirstRuns = runs.ValueKind == JsonValueKind.True;
            }
        }

        if (Block(doc, "start_sequence") is JsonElement s)
        {
            t.StartTotal = Num(s, "total_s", t.StartTotal);
            t.MeshProbePoint = Num(s, "mesh_probe_point_s", t.MeshProbePoint);
            t.StartToHeat = Num(s, "to_first_heat_s", t.StartToHeat);
            if (s.TryGetProperty("official_probe_count", out JsonElement count) && count.ValueKind == JsonValueKind.Array && count.GetArrayLength() == 2)
            {
                t.OfficialProbePoints = (int)(count[0].GetDecimal() * count[1].GetDecimal());   // 已核为整数（CalibrationFields）
            }
        }

        if (Block(doc, "end_sequence") is JsonElement e)
        {
            t.EndPark = Num(e, "park_s", t.EndPark);
        }

        if (Block(doc, "bias") is JsonElement bias)
        {
            t.BiasMotion = Num(bias, "motion", t.BiasMotion);
            t.BiasToolchange = Num(bias, "toolchange", t.BiasToolchange);
            t.BiasHeatWait = Num(bias, "heat_wait", t.BiasHeatWait);
        }

        return t;
    }

    private static JsonElement? Block(JsonElement t, string name) => t.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Object ? v : null;

    private static double Num(JsonElement obj, string field, double fallback) =>
        obj.TryGetProperty(field, out JsonElement v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : fallback;

    /// <summary>数值与其十进制原文（原文不是定点十进制时由数值换算）。</summary>
    private static (double Value, string Text) NumText(JsonElement obj, string field, double fallback, string fallbackText)
    {
        if (!obj.TryGetProperty(field, out JsonElement v) || v.ValueKind != JsonValueKind.Number)
        {
            return (fallback, fallbackText);
        }

        string raw = v.GetRawText();
        return (v.GetDouble(), EstimateFormat.TryParseNano(raw, out _) ? raw : v.GetDecimal().ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private static int? Head(JsonElement obj, string field) =>
        obj.TryGetProperty(field, out JsonElement v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out decimal d) && d >= 0 && d < 4 && d == decimal.Truncate(d) ? (int)d : null;

    /// <summary>换刀后头停的 X 文本（停靠座 X ± <c>grab_end_offset</c>，<c>grab_dir</c> 为真取 +）。</summary>
    internal (double Value, Int128 Nano)? StopX(int head)
    {
        if (head < 0 || head >= 4 || !EstimateFormat.TryParseNano(DockXText[head], out Int128 dock) || !EstimateFormat.TryParseNano(GrabEndOffsetText, out Int128 offset))
        {
            return null;
        }

        return GrabDir[head] ? (DockX[head] + GrabEndOffset, dock + offset) : (DockX[head] - GrabEndOffset, dock - offset);
    }
}
