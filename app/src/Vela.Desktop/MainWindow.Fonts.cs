using Vela.Application.Decals;
namespace Vela.Desktop;

public sealed partial class MainWindow
{
    private static IReadOnlyList<DecalFontChoice>? installedFonts;
    /// <summary>Installed TrueType / OpenType fonts (shared by the decal panel and the conversion of old text parts): font registry plus
    /// the system font folder, .ttf / .ttc / .otf only; the folder is scanned when the registry lists none.</summary>
    private static IReadOnlyList<DecalFontChoice> InstalledTextFonts() => TextFontsForTests ?? (installedFonts ??= EnumerateTextFonts());
    internal static IReadOnlyList<DecalFontChoice>? TextFontsForTests { get; set; }

    private static IReadOnlyList<DecalFontChoice> EnumerateTextFonts()
    {
        // One entry per font: a .ttc per font of the collection under its own name; symbol fonts last.
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var windowsFonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        void Add(string name, string path)
        {
            if (!Path.IsPathFullyQualified(path)) path = Path.Combine(windowsFonts, path);
            var ext = Path.GetExtension(path);
            if (File.Exists(path) && (ext.Equals(".ttf", StringComparison.OrdinalIgnoreCase) || ext.Equals(".ttc", StringComparison.OrdinalIgnoreCase) || ext.Equals(".otf", StringComparison.OrdinalIgnoreCase)))
                files.TryAdd(path, name.Replace(" (TrueType)", "", StringComparison.Ordinal).Replace(" (OpenType)", "", StringComparison.Ordinal));
        }
        if (OperatingSystem.IsWindows())
        {
            foreach (var hive in new[] { Microsoft.Win32.Registry.LocalMachine, Microsoft.Win32.Registry.CurrentUser })
            {
                try
                {
                    using var fonts = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts");
                    if (fonts is null) continue;
                    foreach (var name in fonts.GetValueNames()) if (fonts.GetValue(name) is string path) Add(name, path);
                }
                catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { System.Diagnostics.Trace.WriteLine("Font enumeration: " + ex.Message); }
            }
        }
        if (files.Count == 0 && Directory.Exists(windowsFonts))
            foreach (var file in Directory.EnumerateFiles(windowsFonts)) Add(Path.GetFileNameWithoutExtension(file), file);
        return DecalFonts.Ordered(files.SelectMany(f => DecalFonts.Choices(f.Value, f.Key, DecalFontFaces.Read(f.Key))));
    }

    /// <summary>The panel's font is a symbol font of the list (text cannot be set in it): nothing is sent for it.</summary>
    private static bool DecalSymbolFont(string? path, int collection) => DecalFonts.Choice(InstalledTextFonts(), path, collection) is { Symbol: true };

    /// <summary>The default font of a new text: Microsoft YaHei, else Segoe UI, else the first.</summary>
    private static DecalFontChoice? DefaultTextFont(IReadOnlyList<DecalFontChoice> fonts) =>
        fonts.FirstOrDefault(x => x.Name.StartsWith("Microsoft YaHei", StringComparison.OrdinalIgnoreCase))
        ?? fonts.FirstOrDefault(x => x.Name.StartsWith("Segoe UI", StringComparison.OrdinalIgnoreCase)) ?? fonts.FirstOrDefault();
}
