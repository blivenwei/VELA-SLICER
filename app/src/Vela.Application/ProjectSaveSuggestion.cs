namespace Vela.Application;

/// <summary>
/// The project save dialog's start folder and file name, as OrcaSlicer 2.5.2 <c>Plater::priv::get_export_file_path</c> (FT_3MF,
/// Plater.cpp:10488-10534) and <c>get_export_file</c> (:10536-10600) choose them. Save and Save As both use it.
/// <list type="bullet">
/// <item>The project has a project file (opened as a project, or saved): its folder and its name, as
/// <c>get_project_filename(".3mf")</c> (:14395-14403).</item>
/// <item>A model file imported into an empty scene (STL, OBJ, STEP...): its name with ".3mf" and no folder: the original names the
/// project after it (<c>set_project_name(stem)</c>, :16700-16705) without a project folder, so the dialog opens wherever the system
/// opens it.</item>
/// <item>A 3MF opened without being a complete project here (a model 3MF, another printer's project converted to the U1, "import
/// geometry"): its folder and its name. The original opens such a file through <c>load_project</c> and takes it as the project file
/// (:16247-16249); this app does not write back to it (D-PRJ-005 3.5, known difference), so the dialog opens in that folder instead.</item>
/// <item>A file in a folder the program ships models in or in its own temporary folder (handy models, calibration models, primitives,
/// copy tabs): no folder, so the system's last folder, as the original falls back to the last folder for its shapes folders
/// (<c>is_shapes_dir</c>, :10597; utils.cpp:1368-1371).</item>
/// <item>No file at all (a new project): "Untitled" (or the calibration test's title) and no folder.</item>
/// </list>
/// </summary>
public static class ProjectSaveSuggestion
{
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <param name="currentLocation">The document's save location: the saved or opened project file, else the imported file.</param>
    /// <param name="sharedSource">The file this tab shares with other tabs (copy tabs), suggested instead of the tab's own copy.</param>
    /// <param name="unsavedTitle">A calibration test's project title, used when there is no file.</param>
    /// <param name="untitled">The translated "Untitled".</param>
    /// <param name="builtInFolders">Folders the program ships models in and its temporary folder: never a start folder.</param>
    public static (string? Folder, string FileName) Suggest(string? currentLocation, string? sharedSource, string? unsavedTitle, string untitled,
        IEnumerable<string> builtInFolders)
    {
        ArgumentNullException.ThrowIfNull(builtInFolders);
        var source = sharedSource ?? currentLocation;
        if (string.IsNullOrWhiteSpace(source))
            return (null, (unsavedTitle is { Length: > 0 } title ? title : untitled) + ".3mf");
        var stem = Path.GetFileNameWithoutExtension(source);
        var name = (stem.Length == 0 ? untitled : stem) + ".3mf";
        if (!Path.IsPathFullyQualified(source) || !Path.GetExtension(source).Equals(".3mf", StringComparison.OrdinalIgnoreCase)
            || ProjectCopies.IsCopy(source))
            return (null, name);
        var folder = Path.GetDirectoryName(Path.GetFullPath(source));
        if (string.IsNullOrEmpty(folder) || builtInFolders.Any(root => IsInside(folder, root))) return (null, name);
        return (folder, name);
    }

    private static bool IsInside(string folder, string root)
    {
        if (string.IsNullOrWhiteSpace(root)) return false;
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var parent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return full.Equals(parent, PathComparison) || full.StartsWith(parent + Path.DirectorySeparatorChar, PathComparison);
    }
}
