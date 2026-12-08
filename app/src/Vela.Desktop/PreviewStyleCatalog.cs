using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Rendering.WebGpu;
namespace Vela.Desktop;

internal sealed record PreviewStyleEntry(string Id, string Name, bool BuiltIn, PreviewStyle Style, PreviewStyleParameters? Look);

/// <summary>The WebGPU preview styles: the built-in ones and the user's, one JSON file each in preview-styles\ of the user data
/// directory (keys in <see cref="PreviewStyleFile.Help"/>, user documentation docs/preview-styles.md). A user style starts from a
/// built-in surface style ("base": smooth, matte or clay) and overrides any of its parameters; values are clamped to their range,
/// unknown keys and unreadable files are logged and skipped. The folder is read again whenever the style box opens; it holds a
/// README.txt (never read as a style).</summary>
internal static class PreviewStyleCatalog
{
    public const string Schema = PreviewStyleFile.Schema;
    public static string Folder => Path.Combine(Vela.Application.DataRoot.Root, "preview-styles");

    private static readonly PreviewStyleEntry[] builtIn =
    [
        new("layers", "Layer lines", true, PreviewStyle.Layers, null),
        new("smooth", "Smooth plastic", true, PreviewStyle.Smooth, null),
        new("matte", "Matte plastic", true, PreviewStyle.Smooth, PreviewStyleParameters.Matte),
        new("clay", "Matte clay", true, PreviewStyle.Clay, null),
        new("realistic", "Realistic plastic", true, PreviewStyle.Smooth, PreviewStyleParameters.Realistic),
    ];

    public static IReadOnlyList<PreviewStyleEntry> Load() => Load(Folder);

    internal static IReadOnlyList<PreviewStyleEntry> Load(string folder)
    {
        var entries = new List<PreviewStyleEntry>(builtIn);
        EnsureFolder(folder);
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*.json").OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                if (Parse(file) is { } entry) entries.Add(entry);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("preview", "preview styles folder unreadable: " + error.Message);
        }
        return entries;
    }

    /// <summary>Creates the folder with its README.txt on first use (the README again whenever it is missing). The glossy plastic
    /// example is retired: untouched copies of every example ever written are removed; an edited copy is the user's own style and stays.</summary>
    public static void EnsureFolder() => EnsureFolder(Folder);

    internal static void EnsureFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) RemoveUntouchedExamples(folder);
            else Directory.CreateDirectory(folder);
            EnsureReadme(folder);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("preview", "preview styles folder not created: " + error.Message);
        }
    }

    private static void RemoveUntouchedExamples(string folder)
    {
        RemoveIfUntouched(Path.Combine(folder, GreenExampleFile), [GreenExample]);
        RemoveIfUntouched(Path.Combine(folder, ExampleFile), [Example, .. GlossyV1Helps.Select(GlossyV1)]);
    }

    private static void RemoveIfUntouched(string path, IEnumerable<string> asWritten)
    {
        if (!File.Exists(path)) return;
        var text = Normalized(File.ReadAllText(path));
        if (!asWritten.Any(x => text == Normalized(x))) return;
        File.Delete(path);
        Vela.Application.Diagnostics.AppLog.Info("preview", "untouched example style removed: " + Path.GetFileName(path));
    }
    private static string Normalized(string text) => text.ReplaceLineEndings("\n").Trim();

    // The first glossy example (specular 0.8 / shininess 60, before the studio reflections) as written by earlier builds;
    // RemoveUntouchedExamples compares against it.
    internal static string GlossyV1(string help) => """
        {
          "schema": "orca.preview_style/1",
          "name": "Glossy plastic (example)",
          "name_zh_CN": "亮面塑料（示例）",
          "name_zh_TW": "亮面塑膠（範例）",
          "base": "smooth",
          "parameters": {
            "specular": 0.8,
            "shininess": 60
          },
          "_help": "
        """ + help + """
        "
        }
        """;
    internal static readonly string[] GlossyV1Helps =
    [
        "base: smooth or clay. Parameters (all optional): smoothing_mm 0.1-10, ambient 0-2, key 0-2, fill 0-2, wrap 0-1, specular 0-4, shininess 1-512, sheen 0-4, sheen_shininess 1-512, fresnel 0-2, saturation 0-2, lighten 0-1, shadow 0-1, tone true/false, material_color #RRGGBB, material_mix 0-1 (0: the model's colours, 1: material_color on the whole part), own_scene true/false, background_top, background_bottom, bed_color, grid_color #RRGGBB.",
        "base: smooth, matte or clay. Parameters (all optional): smoothing_mm 0.1-10, ambient 0-2, key 0-2, fill 0-2, wrap 0-1, specular 0-4, shininess 1-512, sheen 0-4, sheen_shininess 1-512, fresnel 0-2, saturation 0-2, lighten 0-1, shadow 0-1, tone true/false, material_color #RRGGBB, material_mix 0-1 (0: the model's colours, 1: material_color on the whole part), own_scene true/false, background_top, background_bottom, bed_color, grid_color #RRGGBB, grain 0-1 (fine surface grain, 0: off), grain_mm 0.02-2 (grain cell size in mm).",
    ];

    public const string ExampleFile = "example-glossy-plastic.json";
    private const string GreenExampleFile = "example-green-plastic.json";
    internal static readonly IReadOnlyDictionary<string, string> LegacyIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    { ["user:example-green-plastic"] = "smooth", ["user:example-glossy-plastic"] = "smooth" };

    /// <summary>The last glossy example exactly as earlier builds wrote it (its _help frozen; the current key list is
    /// <see cref="PreviewStyleFile.Help"/>): RemoveUntouchedExamples compares against it.</summary>
    public const string Example = """
        {
          "schema": "orca.preview_style/1",
          "name": "Glossy plastic (example)",
          "name_zh_CN": "亮面塑料（示例）",
          "name_zh_TW": "亮面塑膠（範例）",
          "base": "smooth",
          "parameters": {
            "specular": 0.4,
            "shininess": 60,
            "reflection": 1.4,
            "roughness": 0.08
          },
          "_help": "base: smooth, matte or clay. Parameters (all optional): smoothing_mm 0.1-10, ambient 0-2, key 0-2, fill 0-2, wrap 0-1, specular 0-4, shininess 1-512, sheen 0-4, sheen_shininess 1-512, fresnel 0-2, saturation 0-2, lighten 0-1, shadow 0-1, tone true/false, material_color #RRGGBB, material_mix 0-1 (0: the model's colours, 1: material_color on the whole part), own_scene true/false, background_top, background_bottom, bed_color, grid_color #RRGGBB, grain 0-1 (fine surface grain, 0: off), grain_mm 0.02-2 (grain cell size in mm), reflection 0-2 (studio reflection, 0: off), roughness 0-1 (0: sharp reflection, 1: broad), environment_light 0-1 (ambient light following the studio, 0: flat)."
        }
        """;

    private const string GreenExample = """
        {
          "schema": "orca.preview_style/1",
          "name": "Green plastic (example)",
          "name_zh_CN": "绿色塑料（示例）",
          "name_zh_TW": "綠色塑膠（範例）",
          "base": "smooth",
          "parameters": {
            "material_color": "#22CC22",
            "material_mix": 1.0,
            "specular": 0.8,
            "shininess": 60
          },
          "_help": "base: smooth or clay. Parameters (all optional): smoothing_mm 0.1-10, ambient 0-2, key 0-2, fill 0-2, wrap 0-1, specular 0-4, shininess 1-512, sheen 0-4, sheen_shininess 1-512, fresnel 0-2, saturation 0-2, lighten 0-1, shadow 0-1, tone true/false, material_color #RRGGBB, material_mix 0-1 (1: one colour for the whole part), own_scene true/false, background_top, background_bottom, bed_color, grid_color #RRGGBB."
        }
        """;


    private static PreviewStyleEntry? Parse(string file)
    {
        var id = "user:" + Path.GetFileNameWithoutExtension(file);
        void Warn(string message) => Vela.Application.Diagnostics.AppLog.Warning("preview", $"preview style {Path.GetFileName(file)}: {message}");
        try
        {
            if (JsonNode.Parse(File.ReadAllText(file)) is not JsonObject root) { Warn("not a JSON object, skipped"); return null; }
            if (PreviewStyleFile.Read(root, Warn) is not { } read) return null;
            var language = LocalText.Current.Language;
            var name = root["name_" + language]?.GetValue<string>() ?? root["name"]?.GetValue<string>() ?? Path.GetFileNameWithoutExtension(file);
            return new(id, name, false, read.Style, read.Look);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException
            or ArgumentException)
        {
            Warn("unreadable, skipped: " + error.Message);
            return null;
        }
    }

    public const string ReadmeFile = "README.txt";

    /// <summary>The note written into the styles folder when it has none: a .txt, so it is never read as a style; an existing one,
    /// edited or not, is left alone.</summary>
    public const string Readme = """
        预览自定义风格文件夹
        ====================

        这里的每个 .json 文件是一个预览风格，出现在预览页的"渲染风格"框里（框的最后一项"打开风格文件夹…"打开这里）。
        每次打开风格框都会重新读取本文件夹；改完文件后重新选一次风格即可看到效果。
        本文件（README.txt）不是风格，程序只在它不存在时写一次，不会覆盖你的修改。

        最小示例（存成 my-style.json）：

        {
          "schema": "orca.preview_style/1",
          "name": "My style",
          "name_zh_CN": "我的风格",
          "base": "smooth",
          "parameters": {
            "metallic": 0.8,
            "roughness": 0.3
          }
        }

        base：smooth（光滑塑料）、matte（磨砂塑料）或 clay（哑光陶土），parameters 里只写想改的键。
        常用键：
          specular 0-4 / shininess 1-512   高光强度 / 高光大小（越大越小越锐）
          reflection 0-2 / roughness 0-1   工作室反射强度 / 反射模糊程度
          metallic 0-1                     金属度（0 塑料，1 金属）
          ao_strength 0-2                  凹处变暗（默认 0.6，0 关；预览画质为"高 / 超高"时有效）
          rim_strength 0-2 / rim_color     边缘轮廓光 / 颜色
          shader_type smooth|toon          着色方式；toon 为卡通色带，toon_steps 2-5 设色带数
          outline_width 0-8 / outline_color  描边宽度（像素）/ 颜色
          emission 0-2 / emission_color    自发光强度 / 颜色（不写颜色则用模型本身的颜色）
          material_color / material_mix    统一材质色 / 混合比例（0 保留耗材颜色）
          own_scene / background_top / background_bottom / bed_color / grid_color  自带背景与热床

        数值超出范围会被夹到范围内；颜色写成 #RRGGBB；写错的文件会被跳过，原因记在程序日志里（用户数据目录 logs\app-*.log，preview 分类）。
        完整说明（全部参数、现成配方、排错）：程序源码仓库 docs/preview-styles.md。
        """;

    internal static void EnsureReadme(string folder)
    {
        var path = Path.Combine(folder, ReadmeFile);
        try
        {
            if (File.Exists(path)) return;
            File.WriteAllText(path, Readme.ReplaceLineEndings("\r\n"), new System.Text.UTF8Encoding(true));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("preview", "preview styles readme not written: " + error.Message);
        }
    }
}
