using System.Text.Json.Nodes;
using Vela.Contracts;

namespace Vela.Rendering.WebGpu.PreviewModel;

/// <summary>The preview summary the desktop reads (legend, sliders, times), computed from the converted path in the same order
/// and float precision as the native viewer.</summary>
public sealed class PreviewSummary
{
    private readonly PathVertices v;
    public float[] LayersZ { get; }
    public byte[] UsedExtruders { get; }
    /// <summary>Per libvgcode role: estimated time (normal, stealth) of its extrusion vertices; null when unused.</summary>
    public float[]?[] RoleTimes { get; } = new float[]?[(int)LibRole.Count];
    public float[] TotalTime { get; } = new float[2];
    public bool[] OptionsUsed { get; } = new bool[(int)OptionType.Count];
    public uint[] Tools { get; init; } = [];
    public uint[] ColorPrints { get; init; } = [];
    public bool SpiralVase { get; init; }

    public PreviewSummary(PathVertices vertices)
    {
        v = vertices;
        var zs = new List<float>();
        var extruders = new SortedSet<byte>();
        uint layers = 0;
        for (var i = 0; i < v.Count; i++)
        {
            var extrusion = v.Type[i] == PreviewMoveType.Extrude;
            var z = v.Position[3 * i + 2];
            if (zs.Count == 0 || v.LayerId[i] == layers)
            {
                zs.Add(extrusion && v.Role[i] != LibRole.Custom ? z : 0f);
                layers++;
            }
            else if (extrusion && v.Role[i] != LibRole.Custom && zs[^1] != z) zs[^1] = z;
            TotalTime[0] += v.TimeNormal[i];
            TotalTime[1] += v.TimeStealth[i];
            var option = PathVertices.ToOption(v.Type[i]);
            if (option != OptionType.Count) OptionsUsed[(int)option] = true;
            if (extrusion)
            {
                var times = RoleTimes[(int)v.Role[i]] ??= new float[2];
                times[0] += v.TimeNormal[i];
                times[1] += v.TimeStealth[i];
                extruders.Add(v.ExtruderId[i]);
            }
        }
        LayersZ = zs.ToArray();
        UsedExtruders = extruders.ToArray();
    }

    private static JsonArray Rgb(uint color) => new((byte)color, (byte)(color >> 8), (byte)(color >> 16));
    private static JsonArray Range((uint Min, uint Max) range) => new(range.Min, range.Max);

    public JsonObject ToJson(ViewState view, uint viewType, uint timeMode = 0)
    {
        var mode = (int)Math.Min(timeMode, 1u);
        var roles = new JsonArray();
        for (uint native = 0; native < 20; native++)
        {
            var lib = PathVertices.MapRole((PreviewRole)native);
            roles.Add(new JsonObject
            {
                ["nativeRole"] = native, ["libRole"] = (uint)lib, ["rgb"] = Rgb(VertexColors.RoleColors[(int)lib]),
                ["time"] = RoleTimes[(int)lib]?[mode] ?? 0f, ["used"] = RoleTimes[(int)lib] is not null, ["visible"] = view.RoleVisible[(int)lib]
            });
        }
        var options = new JsonArray();
        var rangeEntries = new JsonArray();
        var colorRange = VertexColors.Range(v, (ViewType)viewType, view.RoleVisible, view.OptionVisible, mode);
        if (colorRange is { Count: > 0 })
            foreach (var value in colorRange.Values().Where(float.IsFinite).Reverse())
                rangeEntries.Add(new JsonObject { ["value"] = value, ["rgb"] = Rgb(colorRange.ColorAt(value)) });
        for (var o = 0; o < (int)OptionType.Count; o++)
            options.Add(new JsonObject { ["option"] = o, ["rgb"] = Rgb(VertexColors.OptionColors[o]), ["visible"] = view.OptionVisible[o], ["used"] = OptionsUsed[o] });
        return new JsonObject
        {
            ["schemaVersion"] = 1, ["initialized"] = true, ["rangesPendingGl"] = false, ["stepsSource"] = "viewerEnabledRange",
            ["previewGeneration"] = v.Info.Generation, ["inputMoveCount"] = v.Info.MoveCount, ["vertexCount"] = v.Count,
            ["layersZ"] = new JsonArray(LayersZ.Select(z => (JsonNode)z).ToArray()),
            ["usedExtruders"] = new JsonArray(UsedExtruders.Select(e => (JsonNode)e).ToArray()),
            ["viewType"] = viewType, ["timeMode"] = (uint)mode, ["stepCount"] = view.StepCount(), ["totalTime"] = TotalTime[mode],
            ["roleEntries"] = roles, ["optionEntries"] = options,
            ["rangeEntries"] = rangeEntries,
            ["toolsRgb"] = new JsonArray(Tools.Select(c => (JsonNode)Rgb(c)).ToArray()),
            ["colorPrintRgb"] = new JsonArray(ColorPrints.Select(c => (JsonNode)Rgb(c)).ToArray()),
            ["spiralVase"] = SpiralVase,
            ["ranges"] = new JsonObject
            {
                ["full"] = Range(view.Full), ["enabled"] = Range(view.Enabled), ["visible"] = Range(view.Visible), ["layers"] = Range(view.LayerRange)
            },
            ["source"] = "webgpu"
        };
    }
}
