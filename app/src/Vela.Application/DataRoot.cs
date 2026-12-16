namespace Vela.Application;

/// <summary>Platform: the per-user folder. Portable: a data_dir or (older layout) user-data folder beside the program.</summary>
public enum DataRootSource { CommandLine, Environment, SourceTree, Platform, Portable }

public enum DataRootPlatform { Windows, MacOS, Other }

/// <param name="DirectoryExists">Checks the portable <c>data_dir</c> folder; null = <see cref="Directory.Exists(string?)"/>.</param>
/// <param name="UserDataBase">The per-user application data folder (<c>%APPDATA%</c>); null = the current user's.</param>
public sealed record DataRootInput(string? CommandLine, string? Environment, string BaseDirectory, DataRootPlatform Platform, Func<string, bool> FileExists,
    Func<string, bool>? DirectoryExists = null, string? UserDataBase = null);

public sealed record DataRootResolution(string Root, DataRootSource Source);

public static class DataRootResolver
{
    public const string EnvironmentVariable = "VELA_DATA_DIR";
    public const string SourceTreeMarker = "VelaSlicer.sln";
    /// <summary>The portable marker, as OrcaSlicer: a folder of this name beside the program holds the data (OrcaSlicer 2.5.2
    /// <c>src/slic3r/GUI/GUI_App.cpp:2774-2777</c>). The release zip does not ship it; the user creates it.</summary>
    public const string PortableDirectoryName = "data_dir";
    /// <summary>The folder earlier versions kept beside the program (D-DATA-001; start scripts set VELA_DATA_DIR to it). An existing one
    /// also marks a portable program, so those users keep their data (owner 2026-12-08); data_dir wins when both exist.</summary>
    public const string LegacyPortableDirectoryName = "user-data";
    /// <summary>The per-user folder below <c>%APPDATA%</c> (OrcaSlicer: <c>%APPDATA%\OrcaSlicer</c>, <c>GUI_App.cpp:2779</c>).</summary>
    public const string UserFolderName = "Vela Slicer.NET";

    /// <summary>Order (owner 2026-12-08): <c>--datadir</c>, <c>VELA_DATA_DIR</c>, a <c>data_dir</c> folder beside the program (portable, as
    /// OrcaSlicer), an existing <c>user-data</c> folder beside it (earlier portable layout), the source tree (development), the per-user
    /// folder <c>%APPDATA%\Vela Slicer.NET</c> (installed and unpacked alike; macOS <c>~/Library/Application Support/Vela Slicer.NET</c>).
    /// On macOS the program sits in <c>Vela Slicer.NET.app/Contents/MacOS</c>; a <c>data_dir</c> there is still honoured but nothing
    /// creates it (the .app bundle is replaced as a whole on update).</summary>
    public static DataRootResolution Resolve(DataRootInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!string.IsNullOrWhiteSpace(input.CommandLine)) return new(Path.GetFullPath(input.CommandLine), DataRootSource.CommandLine);
        if (!string.IsNullOrWhiteSpace(input.Environment)) return new(Path.GetFullPath(input.Environment), DataRootSource.Environment);
        if (PortableRoot(input.BaseDirectory, input.DirectoryExists ?? Directory.Exists) is { } portable) return new(portable, DataRootSource.Portable);
        if (SourceTree(input.BaseDirectory, input.FileExists) is { } tree) return new(Path.Combine(tree, "artifacts", "user-state"), DataRootSource.SourceTree);
        return new(PlatformRoot(input.UserDataBase, input.Platform), DataRootSource.Platform);
    }

    public static string? SourceTree(string baseDirectory, Func<string, bool> fileExists)
    {
        var directory = new DirectoryInfo(Path.GetFullPath(baseDirectory));
        while (directory is not null && !fileExists(Path.Combine(directory.FullName, SourceTreeMarker))) directory = directory.Parent;
        return directory?.FullName;
    }

    /// <summary><c>&lt;program directory&gt;\data_dir</c> when that folder exists, else <c>&lt;program directory&gt;\user-data</c> when that
    /// one exists, else null.</summary>
    public static string? PortableRoot(string baseDirectory, Func<string, bool> directoryExists)
    {
        ArgumentNullException.ThrowIfNull(directoryExists);
        var program = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirectory));
        foreach (var name in new[] { PortableDirectoryName, LegacyPortableDirectoryName })
            if (Path.Combine(program, name) is var portable && directoryExists(portable)) return portable;
        return null;
    }

    /// <summary>Platform policy without a <c>data_dir</c>: Windows <c>%APPDATA%\Vela Slicer.NET</c>, as OrcaSlicer's
    /// <c>wxStandardPaths::GetUserDataDir()</c>; macOS <c>~/Library/Application Support/Vela Slicer.NET</c> (OrcaSlicer on macOS uses
    /// <c>~/Library/Application Support/OrcaSlicer</c>, the same wx call). <paramref name="userDataBase"/> is the folder the name goes
    /// below (<c>%APPDATA%</c> on Windows, <c>~/Library/Application Support</c> on macOS); null = the current user's. Other systems use the
    /// .NET application data folder.</summary>
    public static string PlatformRoot(string? userDataBase, DataRootPlatform platform)
    {
        var baseFolder = string.IsNullOrWhiteSpace(userDataBase) ? DefaultUserDataBase(platform) : userDataBase;
        if (string.IsNullOrWhiteSpace(baseFolder))
            throw new InvalidOperationException("The system has no per-user application data folder; start with --datadir.");
        return Path.Combine(Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseFolder)), UserFolderName);
    }

    /// <summary>macOS: <c>$HOME/Library/Application Support</c> (.NET maps <c>ApplicationData</c> to <c>~/.config</c> there, which is not
    /// where Mac programs keep their data). Windows and others: <see cref="System.Environment.SpecialFolder.ApplicationData"/>.</summary>
    public static string? DefaultUserDataBase(DataRootPlatform platform)
    {
        if (platform == DataRootPlatform.MacOS)
        {
            var home = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
            if (string.IsNullOrWhiteSpace(home)) home = System.Environment.GetEnvironmentVariable("HOME");
            return string.IsNullOrWhiteSpace(home) ? null : Path.Combine(home, "Library", "Application Support");
        }
        return System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData);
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
