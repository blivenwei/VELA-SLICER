using Vela.Contracts;

namespace Vela.Application.DimensionCalibration;

/// <summary>The user filament presets of this machine as dimension calibration sees them. Built from the user preset folder; when the
/// engine's <c>user-presets</c> list is known it decides which names are user presets and which file each is (a system preset wins
/// a name clash, the first file of a name is the preset). Immutable.</summary>
public sealed class DimCalCatalog
{
    private readonly Dictionary<string, DimCalPresetState> byName;

    public static DimCalCatalog Empty { get; } = new([], null, "");

    public IReadOnlyDictionary<string, DimCalPresetState> Presets => byName;
    /// <summary>The engine's list was used (null: the folder alone decided).</summary>
    public IReadOnlyList<string>? Listed { get; }
    public IReadOnlyList<(string Name, string File)>? ListedFiles { get; private init; }
    public string Directory { get; }

    public DimCalCatalog(IEnumerable<DimCalPresetState> presets, IReadOnlyList<string>? listed, string directory)
    {
        byName = new(StringComparer.Ordinal);
        foreach (var p in presets) byName.TryAdd(p.Name, p);
        Listed = listed;
        Directory = directory;
    }

    public DimCalPresetState? Find(string? name) => name is not null && byName.TryGetValue(name, out var p) ? p : null;

    public string Digest => DimCalNumbers.Sha256Hex(string.Join('\n', byName.Values.OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => p.Name + "\t" + p.File + "\t" + p.Sha256)));

    /// <summary>Reads the folder <paramref name="directory"/><c>/filament</c>. With <paramref name="listed"/> only those names count,
    /// each read from its listed file; without it every user preset file counts. Files that do not read are left out. Pool thread.</summary>
    public static DimCalCatalog Load(string directory, IReadOnlyList<(string Name, string File)>? listed)
    {
        var states = new List<DimCalPresetState>();
        var folder = Path.Combine(directory, "filament");
        if (listed is not null)
        {
            foreach (var (name, file) in listed)
                if (ReadFile(file) is { } state) states.Add(state with { Name = name });
            return new(states, listed.Select(x => x.Name).ToArray(), directory) { ListedFiles = listed };
        }
        if (!System.IO.Directory.Exists(folder)) return new([], null, directory);
        string[] files;
        try { files = System.IO.Directory.GetFiles(folder, "*.json", SearchOption.TopDirectoryOnly); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new([], null, directory); }
        Array.Sort(files, StringComparer.Ordinal);
        var read = files.Select(ReadFile).OfType<DimCalPresetState>().ToList();
        foreach (var group in read.GroupBy(s => s.Name, StringComparer.Ordinal))
            states.Add(group.FirstOrDefault(s => string.Equals(Path.GetFileNameWithoutExtension(s.File), s.Name, StringComparison.Ordinal)) ?? group.First());
        return new(states, null, directory);
    }

    public static DimCalPresetState? ReadFile(string file)
    {
        try { return DimCalPresetFile.Read(file, File.ReadAllBytes(file)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>The same presets with every file read again (the engine's list kept); used before a slice builds its table and before an
    /// upload. A file added since is found by the next full load (the folder watcher starts one).</summary>
    public DimCalCatalog Reread() =>
        new(byName.Values.Select(p => ReadFile(p.File) is { } fresh ? fresh with { Name = p.Name } : null).OfType<DimCalPresetState>(), Listed, Directory)
            { ListedFiles = ListedFiles };

    public static IReadOnlyList<(string Name, string File)>? FromList(UserPresetList? list) =>
        list?.Filaments?.Where(f => f is { Name.Length: > 0, File.Length: > 0 }).Select(f => (f.Name, f.File)).ToArray();
}
