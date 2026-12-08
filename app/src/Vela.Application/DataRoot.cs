namespace Vela.Application;

public enum DataRootSource { CommandLine, Environment, SourceTree, Platform }

public enum DataRootPlatform { Windows, MacOS, Other }

public sealed record DataRootInput(string? CommandLine, string? Environment, string BaseDirectory, DataRootPlatform Platform, Func<string, bool> FileExists);

public sealed record DataRootResolution(string Root, DataRootSource Source);

public static class DataRootResolver
{
    public const string EnvironmentVariable = "VELA_DATA_DIR";
    public const string SourceTreeMarker = "VelaSlicer.sln";
    public const string PortableDirectoryName = "user-data";

    public static DataRootResolution Resolve(DataRootInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!string.IsNullOrWhiteSpace(input.CommandLine)) return new(Path.GetFullPath(input.CommandLine), DataRootSource.CommandLine);
        if (!string.IsNullOrWhiteSpace(input.Environment)) return new(Path.GetFullPath(input.Environment), DataRootSource.Environment);
        if (SourceTree(input.BaseDirectory, input.FileExists) is { } tree) return new(Path.Combine(tree, "artifacts", "user-state"), DataRootSource.SourceTree);
        return new(PlatformRoot(input.BaseDirectory, input.Platform), DataRootSource.Platform);
    }

    public static string? SourceTree(string baseDirectory, Func<string, bool> fileExists)
    {
        var directory = new DirectoryInfo(Path.GetFullPath(baseDirectory));
        while (directory is not null && !fileExists(Path.Combine(directory.FullName, SourceTreeMarker))) directory = directory.Parent;
        return directory?.FullName;
    }

    /// <summary>Platform policy. Windows: <c>&lt;program directory&gt;\user-data</c>, installed and portable alike. macOS is deferred
    /// (it will use <c>~/Library/Application Support/Vela Slicer.NET</c>); every platform uses the Windows rule until then.</summary>
    public static string PlatformRoot(string baseDirectory, DataRootPlatform platform)
    {
        _ = platform; // one policy today; the macOS branch goes here
        return Path.Combine(Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory)), PortableDirectoryName);
    }

    public static DataRootPlatform CurrentPlatform => OperatingSystem.IsWindows() ? DataRootPlatform.Windows
        : OperatingSystem.IsMacOS() ? DataRootPlatform.MacOS : DataRootPlatform.Other;
}

/// <summary>The single data root: every long-lived file the software writes is below <see cref="Root"/>. Only Program.Main calls
/// <see cref="Initialize"/> (once, before the first read). Hosts that do not pass Program.Main (tests, tools) resolve lazily:
/// <c>VELA_DATA_DIR</c> is read on every read; the source tree / platform result is cached.</summary>
public static class DataRoot
{
    public const string DownloadsName = "downloads";
    public const string LogsName = "logs";
    public const string PreferencesName = "preferences.json";
    private static readonly object Gate = new();
    private static bool initialized, read;
    private static string? commandLine;
    private static DataRootResolution? cached;

    public static void Initialize(string? explicitRoot)
    {
        lock (Gate)
        {
            if (initialized) throw new InvalidOperationException("DataRoot is already initialized.");
            if (read) throw new InvalidOperationException("DataRoot was read before it was initialized.");
            initialized = true;
            commandLine = string.IsNullOrWhiteSpace(explicitRoot) ? null : Path.GetFullPath(explicitRoot);
        }
    }

    public static DataRootResolution Current
    {
        get
        {
            lock (Gate)
            {
                read = true;
                if (commandLine is not null) return new(commandLine, DataRootSource.CommandLine);
                if (System.Environment.GetEnvironmentVariable(DataRootResolver.EnvironmentVariable) is { } env && !string.IsNullOrWhiteSpace(env))
                    return new(Path.GetFullPath(env), DataRootSource.Environment);
                return cached ??= DataRootResolver.Resolve(new(null, null, AppContext.BaseDirectory, DataRootResolver.CurrentPlatform, File.Exists));
            }
        }
    }

    public static string Root => Current.Root;
    public static DataRootSource Source => Current.Source;
    public static string Downloads => Path.Combine(Root, DownloadsName);
    public static string Logs => Path.Combine(Root, LogsName);
    public static string Preferences => Path.Combine(Root, PreferencesName);
    public static string ProfileWorkspace => Path.Combine(Root, DeploymentPaths.ProfileWorkspaceName);

    /// <summary>Running apps with the command endpoint on register here (one file per process), across data roots, so
    /// <c>slicer-cli instances</c> can list them.</summary>
    public static string CliInstances =>
        Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.LocalApplicationData), "Vela", "cli-instances");

    /// <summary>Where older versions kept the data (only read, by the one-time migration). Null when the system has no such folder.</summary>
    public static string? LegacyRoot =>
        System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData) is { Length: > 0 } appData
            ? Path.Combine(appData, "NewCSharpORCA") : null;
}
