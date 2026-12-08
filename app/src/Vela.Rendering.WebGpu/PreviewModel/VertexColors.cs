using Vela.Contracts;

namespace Vela.Rendering.WebGpu.PreviewModel;

public enum ViewType
{
    Summary, FeatureType, ColorPrint, Speed, ActualSpeed, Height, Width, VolumetricFlowRate, ActualVolumetricFlowRate,
    LayerTimeLinear, LayerTimeLogarithmic, FanSpeed, Temperature, PressureAdvance, Acceleration, Jerk, Tool
}

public sealed class ColorRange(bool logarithmic = false)
{
    public static readonly (byte R, byte G, byte B)[] Palette =
    [
        (11, 44, 122), (19, 89, 133), (28, 136, 145), (4, 214, 15), (170, 242, 0), (252, 249, 3), (245, 206, 10), (227, 136, 32),
        (209, 104, 48), (194, 82, 60), (148, 38, 22)
    ];
    public bool Logarithmic { get; } = logarithmic;
    public float Min { get; private set; } = float.MaxValue;
    public float Max { get; private set; } = -float.MaxValue;
    public int Count { get; private set; }

    public void Update(float value)
    {
        if (value != Min && value != Max) Count++;
        Min = Math.Min(Min, value);
        Max = Math.Max(Max, value);
    }

    private float Step() => Logarithmic
        ? (Min != 0f ? MathF.Log(Max / Min) / (Palette.Length - 1f) : 0f)
        : (Max - Min) / (Palette.Length - 1f);

    public uint ColorAt(float value)
    {
        var t = 0f;
        value = value < Min ? Min : Max < value ? Max : value;   // std::clamp, also for an empty range (Min > Max)
        var step = Step();
        if (step > 0f)
        {
            if (Logarithmic) { if (Min != 0f) t = MathF.Log(value / Min) / step; }
            else t = (value - Min) / step;
        }
        var top = Palette.Length - 1;
        var low = (int)Math.Clamp((long)t, 0, top);
        var high = Math.Min(low + 1, top);
        var f = Math.Clamp(t - low, 0f, 1f);
        static byte Lerp(byte a, byte b, float f) => (byte)((1f - f) * a + f * b);
        var (a, b) = (Palette[low], Palette[high]);
        return VertexColors.Rgb(Lerp(a.R, b.R, f), Lerp(a.G, b.G, f), Lerp(a.B, b.B, f));
    }

    public float[] Values()
    {
        if (Count == 1) return [Min];
        if (Count == 2) return [Min, Max];
        var step = Step();
        return Enumerable.Range(0, Palette.Length)
            .Select(i => Logarithmic ? MathF.Exp(MathF.Log(Min) + i * step) : Min + i * step).ToArray();
    }
}

/// <summary>Port of libvgcode's vertex colouring and colour ranges (tool palette padding). Colours are packed RGBA8 (R in the low
/// byte, WGSL unpack4x8unorm).</summary>
public static class VertexColors
{
    public static readonly uint Dummy = Pack(0.25f, 0.25f, 0.25f);

    public static readonly uint[] RoleColors =
    [
        Rgb(230, 179, 179), Rgb(255, 230, 77), Rgb(255, 125, 56), Rgb(31, 31, 255), Rgb(176, 48, 41), Rgb(150, 84, 204),
        Rgb(240, 64, 64), Rgb(255, 140, 105), Rgb(77, 128, 186), Rgb(255, 255, 255), Rgb(0, 135, 110), Rgb(0, 255, 0),
        Rgb(0, 128, 0), Rgb(179, 227, 171), Rgb(94, 209, 148), Rgb(102, 92, 199), Rgb(77, 128, 186), Rgb(0, 59, 110),
        Rgb(0, 64, 0), Rgb(128, 128, 128)
    ];

    public static readonly uint[] OptionColors =
    [
        Rgb(56, 72, 155), Rgb(255, 255, 0), Rgb(205, 34, 214), Rgb(73, 173, 207), Rgb(230, 230, 230), Rgb(193, 190, 99),
        Rgb(218, 148, 139), Rgb(82, 240, 131), Rgb(226, 210, 67)
    ];

    /// <summary>Explicit RGB triples, every channel at least 48.</summary>
    public static uint[] Palette(ReadOnlySpan<byte> rgb)
    {
        var colors = new uint[rgb.Length / 3];
        for (var i = 0; i < colors.Length; i++)
            colors[i] = Rgb(Math.Max((byte)48, rgb[3 * i]), Math.Max((byte)48, rgb[3 * i + 1]), Math.Max((byte)48, rgb[3 * i + 2]));
        return colors;
    }

    public static uint Rgb(byte r, byte g, byte b) => r | (uint)g << 8 | (uint)b << 16 | 0xFF000000u;
    public static uint Pack(float r, float g, float b) =>
        Rgb((byte)Math.Round(Math.Clamp(r, 0, 1) * 255), (byte)Math.Round(Math.Clamp(g, 0, 1) * 255), (byte)Math.Round(Math.Clamp(b, 0, 1) * 255));

    /// <summary>ViewerImpl round_to_bin: two significant digits, fast_round_up.</summary>
    private static readonly float[] BinScale = [100f, 1000f, 10000f, 100000f, 1000000f];
    private static readonly float[] BinInverse = [0.01f, 0.001f, 0.0001f, 0.00001f, 0.000001f];
    private static readonly float[] BinThreshold = [0.095f, 0.0095f, 0.00095f, 0.000095f, 0.0000095f];
    public static float RoundToBin(float value)
    {
        var i = 0;
        for (; value < BinThreshold[i] && i < 4; ++i) { }
        double a = value * BinScale[i];
        var rounded = a == 0.49999999999999994 ? 0L : (long)Math.Floor(a + 0.5);
        return rounded * BinInverse[i];
    }

    public static ColorRange? Range(PathVertices v, ViewType view, bool[] roleVisible, bool[] optionVisible, int timeMode = 0)
    {
        switch (view)
        {
            case ViewType.LayerTimeLinear or ViewType.LayerTimeLogarithmic:
            {
                var range = new ColorRange(view == ViewType.LayerTimeLogarithmic);
                foreach (var t in LayerTimes(v, timeMode)) range.Update(t);
                return range;
            }
            case ViewType.Height or ViewType.Width or ViewType.VolumetricFlowRate or ViewType.ActualVolumetricFlowRate or ViewType.FanSpeed
                or ViewType.Temperature or ViewType.PressureAdvance:
            {
                var range = new ColorRange();
                var custom = roleVisible[(int)LibRole.Custom];
                for (var i = 0; i < v.Count; i++)
                {
                    if (v.Type[i] != PreviewMoveType.Extrude) continue;
                    var widthGroup = v.Role[i] != LibRole.Custom || custom;
                    switch (view)
                    {
                        case ViewType.Height: range.Update(RoundToBin(v.Height[i])); break;
                        case ViewType.Width: if (widthGroup) range.Update(RoundToBin(v.Width[i])); break;
                        case ViewType.VolumetricFlowRate: if (widthGroup) range.Update(RoundToBin(v.Feedrate[i] * v.Mm3PerMm[i])); break;
                        case ViewType.ActualVolumetricFlowRate: if (widthGroup) range.Update(RoundToBin(v.ActualFeedrate[i] * v.Mm3PerMm[i])); break;
                        case ViewType.FanSpeed: range.Update(RoundToBin(v.FanSpeed[i])); break;
                        case ViewType.Temperature: range.Update(RoundToBin(v.Temperature[i])); break;
                        default: if (v.PressureAdvance[i] >= 0f) range.Update(v.PressureAdvance[i]); break;
                    }
                }
                return range;
            }
            case ViewType.Speed or ViewType.ActualSpeed or ViewType.Acceleration or ViewType.Jerk:
            {
                var range = new ColorRange();
                var travels = optionVisible[(int)OptionType.Travels];
                var wipes = optionVisible[(int)OptionType.Wipes];
                for (var i = 0; i < v.Count; i++)
                {
                    var type = v.Type[i];
                    if (!((type == PreviewMoveType.Travel && travels) || (type == PreviewMoveType.Wipe && wipes) || type == PreviewMoveType.Extrude)) continue;
                    range.Update(view switch
                    {
                        ViewType.Speed => v.Feedrate[i], ViewType.ActualSpeed => v.ActualFeedrate[i], ViewType.Acceleration => v.Acceleration[i], _ => v.Jerk[i]
                    });
                }
                return range;
            }
            default: return null;
        }
    }

    public static float[] LayerTimes(PathVertices v, int timeMode = 0)
    {
        var times = new float[v.Count == 0 ? 0 : v.LayerId[v.Count - 1] + 1];
        for (var i = 0; i < v.Count; i++) times[v.LayerId[i]] += timeMode == 0 ? v.TimeNormal[i] : v.TimeStealth[i];
        return times;
    }

    /// <summary>Base colours of all vertices for <paramref name="view"/>; the palettes are the explicit tool / colour print colours.</summary>
    public static uint[] Compute(PathVertices v, ViewType view, IReadOnlyList<uint> toolColors, IReadOnlyList<uint> colorPrintColors,
        bool[]? roleVisible = null, bool[]? optionVisible = null, int timeMode = 0)
    {
        roleVisible ??= Enumerable.Repeat(true, (int)LibRole.Count).ToArray();
        optionVisible ??= [false, false, false, false, true, false, false, false, false];
        var colorPrintLayers = view is ViewType.ColorPrint or ViewType.Summary ? ColorPrintLayers(v) : null;
        var range = Range(v, view, roleVisible, optionVisible, timeMode);
        var layerTimes = view is ViewType.LayerTimeLinear or ViewType.LayerTimeLogarithmic ? LayerTimes(v, timeMode) : null;
        // update_colors: the tool palette is padded with the dummy colour up to the highest used extruder
        var tools = toolColors.ToList();
        for (var i = 0; i < v.Count; i++)
            if (v.Type[i] == PreviewMoveType.Extrude) while (tools.Count <= v.ExtruderId[i]) tools.Add(Dummy);
        var colors = new uint[v.Count];
        var rangeWipes = view is ViewType.Speed or ViewType.ActualSpeed or ViewType.Acceleration or ViewType.Jerk;
        var travelColor = OptionColors[(int)OptionType.Travels];
        for (var i = 0; i < v.Count; i++)
        {
            var type = v.Type[i];
            var option = PathVertices.ToOption(type);
            var travel = type == PreviewMoveType.Travel;
            if (type == PreviewMoveType.Noop) { colors[i] = Dummy; continue; }
            if ((type == PreviewMoveType.Wipe && !rangeWipes) || (option != OptionType.Count && option != OptionType.Travels && option != OptionType.Wipes))
            { colors[i] = OptionColors[(int)option]; continue; }
            colors[i] = view switch
            {
                ViewType.FeatureType => travel ? travelColor : RoleColors[(int)v.Role[i]],
                ViewType.Height => travel ? travelColor : range!.ColorAt(v.Height[i]),
                ViewType.Width => travel ? travelColor : range!.ColorAt(v.Width[i]),
                ViewType.Speed => range!.ColorAt(v.Feedrate[i]),
                ViewType.ActualSpeed => range!.ColorAt(v.ActualFeedrate[i]),
                ViewType.FanSpeed => travel ? travelColor : range!.ColorAt(v.FanSpeed[i]),
                ViewType.Temperature => travel ? travelColor : range!.ColorAt(v.Temperature[i]),
                ViewType.PressureAdvance => travel ? travelColor : range!.ColorAt(v.PressureAdvance[i]),
                ViewType.Acceleration => range!.ColorAt(v.Acceleration[i]),
                ViewType.Jerk => range!.ColorAt(v.Jerk[i]),
                ViewType.VolumetricFlowRate => travel ? travelColor : range!.ColorAt(v.Feedrate[i] * v.Mm3PerMm[i]),
                ViewType.ActualVolumetricFlowRate => travel ? travelColor : range!.ColorAt(v.ActualFeedrate[i] * v.Mm3PerMm[i]),
                ViewType.LayerTimeLinear or ViewType.LayerTimeLogarithmic => travel ? travelColor : range!.ColorAt(layerTimes![v.RawLayerId[i]]),
                ViewType.Tool => tools[v.ExtruderId[i]],
                _ => colorPrintLayers![v.RawLayerId[i]] ? Dummy : colorPrintColors[v.ColorId[i] % colorPrintColors.Count]
            };
        }
        return colors;
    }

    private static bool[] ColorPrintLayers(PathVertices v)
    {
        var layers = new bool[v.Count == 0 ? 1 : v.LayerId[v.Count - 1] + 1];
        for (var i = 0; i < v.Count; i++)
            if (v.Type[i] is PreviewMoveType.PausePrint or PreviewMoveType.CustomGcode) layers[v.LayerId[i]] = true;
        return layers;
    }
}
