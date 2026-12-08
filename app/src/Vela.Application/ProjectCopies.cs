using System.Globalization;
using System.Security.Cryptography;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>Copy tabs: reopening a file a tab already holds opens a temporary copy,
/// <c>&lt;AppTemp.Run&gt;/copies/&lt;n&gt;-&lt;random&gt;/&lt;name&gt;</c>.
/// A file below the copies folder is never a save target; save, unsaved state, title, recent list and dimension calibration
/// all decide with <see cref="IsCopy"/>. Copies go with the run's temporary folder at exit, not when their tab closes.</summary>
public static class ProjectCopies
{
    public const string FolderName = "copies";
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static string? root;

    internal static string Root
    {
        get => root ??= Path.Combine(AppTemp.Run, FolderName);
        set => root = value is null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
    }

    public static bool IsCopy(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
        // Cheap check first: only a path with a "copies" folder in it needs the run directory.
        var marker = Path.DirectorySeparatorChar + FolderName + Path.DirectorySeparatorChar;
        if (full.IndexOf(marker, PathComparison) < 0) return false;
        var prefix = Root + Path.DirectorySeparatorChar;
        return full.Length > prefix.Length && full.StartsWith(prefix, PathComparison);
    }

    public const string SaveTargetRefused = "A project cannot be saved into the temporary copies folder. Choose another location.";

    public static int? Number(string? path)
    {
        if (!IsCopy(path)) return null;
        var relative = Path.GetFullPath(path!)[(Root.Length + 1)..];
        var folder = relative.Split(Path.DirectorySeparatorChar)[0];
        var dash = folder.IndexOf('-');
        return dash > 0 && int.TryParse(folder.AsSpan(0, dash), NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 2 ? number : null;
    }

    internal static string NewPath(int number, string fileName)
        => Path.Combine(Root, number.ToString(CultureInfo.InvariantCulture) + "-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)), fileName);

    internal static int NextNumber(string fileName, IEnumerable<string?> paths)
    {
        var used = new HashSet<int>();
        foreach (var path in paths)
            if (Number(path) is { } n && string.Equals(Path.GetFileName(path), fileName, PathComparison)) used.Add(n);
        var next = 2;
        while (used.Contains(next)) next++;
        return next;
    }
}
