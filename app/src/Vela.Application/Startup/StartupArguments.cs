using Vela.Contracts;
namespace Vela.Application.Startup;

/// <summary>The options Program.Main takes before <see cref="UiHostLauncher.NormalizeArguments"/>.</summary>
public sealed record StartupArguments(bool NoPlugins, string? DataDirectory, string? RestartAfter, IReadOnlyList<string> Remaining)
{
    public const string NoPluginsArgument = "--no-plugins";
    public const string DataDirArgument = "--datadir";
    public const string RestartArgument = "--restart-after";

    /// <summary>
    /// Takes <c>--no-plugins</c> and <c>--datadir &lt;dir&gt;</c> from anywhere before the first <c>--</c>, then <c>--restart-after &lt;pid&gt;</c>
    /// when it is first. With <c>--</c>, only these options may precede it; a file before <c>--</c> is an argument error. A relative
    /// <c>--datadir</c> is completed against <paramref name="workingDirectory"/>.
    /// </summary>
    public static KernelResult<StartupArguments> Parse(IReadOnlyList<string> arguments, string workingDirectory)
    {
        if (arguments is null || string.IsNullOrWhiteSpace(workingDirectory) || !Path.IsPathFullyQualified(workingDirectory))
            return new(ErrorCode.InvalidArgument, null, "Invalid arguments or working directory.");
        var marker = -1;
        for (var i = 0; i < arguments.Count; i++) if (arguments[i] == "--") { marker = i; break; }
        var head = marker < 0 ? arguments.Count : marker;
        var noPlugins = false;
        string? dataDirectory = null;
        var kept = new List<string>();
        for (var i = 0; i < head; i++)
        {
            var argument = arguments[i];
            if (string.Equals(argument, NoPluginsArgument, StringComparison.OrdinalIgnoreCase)) { noPlugins = true; continue; }
            if (string.Equals(argument, DataDirArgument, StringComparison.OrdinalIgnoreCase))
            {
                if (dataDirectory is not null) return new(ErrorCode.InvalidArgument, null, DataDirArgument + " is given more than once.");
                if (i + 1 >= head) return new(ErrorCode.InvalidArgument, null, DataDirArgument + " needs a folder.");
                var value = arguments[++i];
                if (string.IsNullOrWhiteSpace(value) || value.StartsWith('-')) return new(ErrorCode.InvalidArgument, null, DataDirArgument + " needs a folder.");
                if (value.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || value.Contains('\0'))
                    return new(ErrorCode.InvalidArgument, null, DataDirArgument + " is not a valid folder path.");
                try
                {
                    dataDirectory = Path.GetFullPath(value, workingDirectory);
                    // A drive root keeps its separator ("D:\"); other folders lose a trailing one.
                    if (!string.Equals(Path.GetPathRoot(dataDirectory), dataDirectory, StringComparison.Ordinal))
                        dataDirectory = Path.TrimEndingDirectorySeparator(dataDirectory);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                { return new(ErrorCode.InvalidArgument, null, DataDirArgument + " is not a valid folder path."); }
                continue;
            }
            kept.Add(argument);
        }
        string? restart = null;
        if (kept.Count > 0 && kept[0] == RestartArgument)
        {
            if (kept.Count < 2) return new(ErrorCode.InvalidArgument, null, RestartArgument + " needs a process id.");
            restart = kept[1];
            kept.RemoveRange(0, 2);
        }
        if (marker >= 0)
        {
            if (kept.Count > 0) return new(ErrorCode.InvalidArgument, null, "Files go either all after -- or without --.");
            for (var i = marker; i < arguments.Count; i++) kept.Add(arguments[i]);
        }
        return new(ErrorCode.Success, new(noPlugins, dataDirectory, restart, kept.AsReadOnly()));
    }
}
