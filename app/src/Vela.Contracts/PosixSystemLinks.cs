namespace Vela.Contracts;

/// <summary>Link checks on macOS / Linux: a symbolic link directly below the file-system root (macOS <c>/var</c>, <c>/tmp</c>,
/// <c>/etc</c> point into <c>/private</c>) can only be made by the administrator, since only root may create entries in <c>/</c>.
/// Such a link is part of the system layout, not an alias someone planted, so the "no link in an owned path" checks skip it.
/// Windows: never (drive roots have no such links).</summary>
public static class PosixSystemLinks
{
    public static bool IsSystemLink(string fullPath)
    {
        if (OperatingSystem.IsWindows() || string.IsNullOrEmpty(fullPath)) return false;
        var trimmed = Path.TrimEndingDirectorySeparator(fullPath);
        return trimmed.Length > 1 && Path.GetDirectoryName(trimmed) == "/";
    }
}
