namespace Vela.Application;

/// <summary>Model files the app takes: official Orca's "Supported files" list limited to what SliceCore reads (3MF, STL, OBJ,
/// AMF, SVG). STEP / OLTP are not read by the engine. Import, open, drop, start-up files, Load part and replace / reload all
/// use this one list.</summary>
public static class ModelFileFormats
{
    public static readonly IReadOnlyList<string> Extensions = [".3mf", ".stl", ".svg", ".amf", ".obj"];

    public static readonly IReadOnlyList<string> Patterns = Extensions.Select(x => "*" + x).ToArray();

    public const string FilterName = "Supported files";

    public static bool IsModelFile(string path) => Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    public static bool IsMeshFile(string path) => IsModelFile(path) && !Path.GetExtension(path).Equals(".3mf", StringComparison.OrdinalIgnoreCase);

    /// <summary>Official Orca hands exactly one dropped .svg to the SVG emboss tool; this app has no such tool, so that drop is not
    /// taken. Several files with an .svg among them load it as a model, as here.</summary>
    public static bool IsLoneSvgDrop(IReadOnlyList<string> paths) =>
        paths.Count == 1 && Path.GetExtension(paths[0]).Equals(".svg", StringComparison.OrdinalIgnoreCase);
}
