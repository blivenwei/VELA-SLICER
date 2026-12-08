using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;

namespace Vela.Rendering.WebGpu;

/// <summary>The parameters of a user preview style file (schema orca.preview_style/1): the base style and the keys that override
/// it. Values are clamped to their range, unknown keys and malformed values reported and skipped. Shared by the desktop's style
/// catalog and the offscreen tools.</summary>
public static class PreviewStyleFile
{
    public const string Schema = "orca.preview_style/1";

    /// <summary>Every key with its range. A test keeps it in step with the parser.</summary>
    public const string Help = "base: smooth, matte or clay. Parameters (all optional): smoothing_mm 0.1-10, ambient 0-2, key 0-2, fill 0-2, wrap 0-1, "
        + "specular 0-4, shininess 1-512, sheen 0-4, sheen_shininess 1-512, fresnel 0-2, saturation 0-2, lighten 0-1, shadow 0-1, tone true/false, "
        + "material_color #RRGGBB, material_mix 0-1 (0: the model's colours, 1: material_color on the whole part), own_scene true/false, "
        + "background_top, background_bottom, bed_color, grid_color #RRGGBB, grain 0-1 (fine surface grain, 0: off), grain_mm 0.02-2 (grain cell size in mm), "
        + "reflection 0-2 (studio reflection, 0: off), roughness 0-1 (0: sharp reflection, 1: broad), environment_light 0-1 (ambient light following the studio, 0: flat), "
        + "ao_strength 0-2 (ambient occlusion in creases, default 0.6, 0: off; preview quality high or ultra), rim_strength 0-2 (edge light, 0: off), "
        + "rim_color #RRGGBB (default white), metallic 0-1 (0: plastic, 1: metal), shader_type smooth/toon, toon_steps 2-5 (light bands of toon), "
        + "outline_width 0-8 (contour line in pixels, 0: off), outline_color #RRGGBB (default black), emission 0-2 (glow independent of the lights, 0: off), "
        + "emission_color #RRGGBB (default: the model's own colours).";

    private static readonly (string Key, float Min, float Max, Func<PreviewStyleParameters, float, PreviewStyleParameters> Set)[] numbers =
    [
        ("smoothing_mm", 0.1f, 10f, (p, v) => p with { SmoothingMm = v }), ("ambient", 0f, 2f, (p, v) => p with { Ambient = v }),
        ("key", 0f, 2f, (p, v) => p with { Key = v }), ("fill", 0f, 2f, (p, v) => p with { Fill = v }),
        ("wrap", 0f, 1f, (p, v) => p with { Wrap = v }), ("specular", 0f, 4f, (p, v) => p with { Specular = v }),
        ("shininess", 1f, 512f, (p, v) => p with { Shininess = v }), ("sheen", 0f, 4f, (p, v) => p with { Sheen = v }),
        ("sheen_shininess", 1f, 512f, (p, v) => p with { SheenShininess = v }), ("fresnel", 0f, 2f, (p, v) => p with { Fresnel = v }),
        ("saturation", 0f, 2f, (p, v) => p with { Saturation = v }), ("lighten", 0f, 1f, (p, v) => p with { Lighten = v }),
        ("shadow", 0f, 1f, (p, v) => p with { Shadow = v }), ("material_mix", 0f, 1f, (p, v) => p with { MaterialMix = v }),
        ("grain", 0f, 1f, (p, v) => p with { Grain = v }), ("grain_mm", 0.02f, 2f, (p, v) => p with { GrainMm = v }),
        ("reflection", 0f, 2f, (p, v) => p with { Reflection = v }), ("roughness", 0f, 1f, (p, v) => p with { Roughness = v }),
        ("environment_light", 0f, 1f, (p, v) => p with { EnvironmentLight = v }),
        ("ao_strength", 0f, 2f, (p, v) => p with { AoStrength = v }), ("rim_strength", 0f, 2f, (p, v) => p with { RimStrength = v }),
        ("metallic", 0f, 1f, (p, v) => p with { Metallic = v }), ("toon_steps", 2f, 5f, (p, v) => p with { ToonSteps = (int)MathF.Round(v) }),
        ("outline_width", 0f, 8f, (p, v) => p with { OutlineWidth = v }), ("emission", 0f, 2f, (p, v) => p with { Emission = v }),
    ];
    private static readonly (string Key, Func<PreviewStyleParameters, Vector3, PreviewStyleParameters> Set)[] colours =
    [
        ("material_color", (p, v) => p with { MaterialColor = v }), ("background_top", (p, v) => p with { BackgroundTop = v }),
        ("background_bottom", (p, v) => p with { BackgroundBottom = v }), ("bed_color", (p, v) => p with { BedColor = v }),
        ("grid_color", (p, v) => p with { GridColor = v }), ("rim_color", (p, v) => p with { RimColor = v }),
        ("outline_color", (p, v) => p with { OutlineColor = v }), ("emission_color", (p, v) => p with { EmissionColor = v }),
    ];
    private static readonly (string Key, Func<PreviewStyleParameters, bool, PreviewStyleParameters> Set)[] switches =
    [
        ("tone", (p, v) => p with { Tone = v }), ("own_scene", (p, v) => p with { OwnScene = v }),
    ];
    private static readonly (string Key, string[] Values, Func<PreviewStyleParameters, string, PreviewStyleParameters> Set)[] choices =
    [
        ("shader_type", ["smooth", "toon"], (p, v) => p with { Shader = v == "toon" ? PreviewShader.Toon : PreviewShader.Smooth }),
    ];

    public static IEnumerable<string> Keys =>
        numbers.Select(x => x.Key).Concat(colours.Select(x => x.Key)).Concat(switches.Select(x => x.Key)).Concat(choices.Select(x => x.Key));

    public static (PreviewStyle Style, PreviewStyleParameters Look)? Base(string name) => name.ToLowerInvariant() switch
    {
        "smooth" => (PreviewStyle.Smooth, PreviewStyleParameters.Smooth),
        "matte" => (PreviewStyle.Smooth, PreviewStyleParameters.Matte),
        "clay" => (PreviewStyle.Clay, PreviewStyleParameters.Clay),
        _ => null,
    };

    /// <summary>The look of a style file's root object: null (and a warning) when the schema or base is wrong. Throws on values of
    /// the wrong JSON type (InvalidOperationException, FormatException) and keys written twice (ArgumentException): the caller skips
    /// the file.</summary>
    public static (PreviewStyle Style, PreviewStyleParameters Look)? Read(JsonObject root, Action<string> warn)
    {
        if (root["schema"]?.GetValue<string>() != Schema) { warn("schema is not " + Schema + ", skipped"); return null; }
        if (Base(root["base"]?.GetValue<string>() ?? "smooth") is not { } start) { warn("base must be smooth, matte or clay, skipped"); return null; }
        var (style, look) = start;
        if (root["parameters"] is JsonObject parameters) look = Apply(look, parameters, warn);
        return (style, look);
    }

    public static PreviewStyleParameters Apply(PreviewStyleParameters look, JsonObject parameters, Action<string> warn)
    {
        foreach (var (key, value) in parameters)
        {
            if (key.StartsWith('_') || value is null) continue;
            if (numbers.FirstOrDefault(x => x.Key == key) is { Key: not null } number)
            {
                var v = value.GetValue<float>();
                var clamped = Math.Clamp(v, number.Min, number.Max);
                if (clamped != v) warn($"{key} {v.ToString(CultureInfo.InvariantCulture)} clamped to {clamped.ToString(CultureInfo.InvariantCulture)}");
                look = number.Set(look, clamped);
            }
            else if (colours.FirstOrDefault(x => x.Key == key) is { Key: not null } colour)
            {
                if (ParseColour(value.GetValue<string>()) is { } rgb) look = colour.Set(look, rgb);
                else warn($"{key} is not #RRGGBB, ignored");
            }
            else if (switches.FirstOrDefault(x => x.Key == key) is { Key: not null } flag) look = flag.Set(look, value.GetValue<bool>());
            else if (choices.FirstOrDefault(x => x.Key == key) is { Key: not null } choice)
            {
                var text = value.GetValue<string>().Trim().ToLowerInvariant();
                if (choice.Values.Contains(text)) look = choice.Set(look, text);
                else warn($"{key} must be one of {string.Join(", ", choice.Values)}, ignored");
            }
            else warn("unknown parameter " + key + ", ignored");
        }
        return look;
    }

    public static Vector3? ParseColour(string text)
    {
        if (text.Length != 7 || text[0] != '#' || !int.TryParse(text.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb)) return null;
        return new Vector3(((rgb >> 16) & 255) / 255f, ((rgb >> 8) & 255) / 255f, (rgb & 255) / 255f);
    }
}
