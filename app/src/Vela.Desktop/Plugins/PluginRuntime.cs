using System.Runtime.InteropServices;

namespace Vela.Desktop.Plugins;

/// <summary>
/// The platform side of plugins (D-PKG-004 4, D-PLG-007 9): which release platform this app is ("win-x64" or "macos-arm64", the names
/// plugin.json's "platforms" and the release file names use), and where the bundled Python runtime keeps its files on it.
/// Windows: the CPython embeddable package (python312.dll, python312.zip, python.exe, uv.exe). macOS: a python-build-standalone build
/// (lib/libpython3.12.dylib, lib/python3.12/, bin/python3.12, uv). The slicer package is in Lib/slicer on both.
/// </summary>
internal static class PluginRuntime
{
    internal const string WinX64 = "win-x64", MacArm64 = "macos-arm64";
    internal static readonly string[] KnownPlatforms = [WinX64, MacArm64];

    /// <summary>This app's release platform; null where no plugin platform is defined (e.g. an x64 build on a Mac under Rosetta).</summary>
    internal static string? Current { get; } = Detect();

    private static string? Detect()
    {
        if (OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64) return WinX64;
        if (OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64) return MacArm64;
        return null;
    }

    /// <summary>The system name the user knows for a platform (also for <see cref="Current"/> null: the running system's).</summary>
    internal static string SystemName(string? platform) => platform switch
    {
        WinX64 => "Windows",
        MacArm64 => "macOS",
        _ => OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsMacOS() ? "macOS" : OperatingSystem.IsLinux() ? "Linux" : RuntimeInformation.OSDescription,
    };

    private static bool Mac => OperatingSystem.IsMacOS();

    /// <summary>The python folder: beside the executable (Windows, dev builds, tests), else on macOS the .app's Contents/Resources/python
    /// (codesign cannot seal folders with dots such as lib/python3.12 under Contents/MacOS, so the package moves it there).</summary>
    internal static string FindHome(string installDirectory) => FindBeside(installDirectory, "python", PythonLibraryName);

    /// <summary>The seed plugins folder, looked up the same way as <see cref="FindHome"/> (plugin ids have dots too).</summary>
    internal static string FindSeed(string installDirectory) => FindBeside(installDirectory, "plugins", null);

    private static string FindBeside(string installDirectory, string name, string? marker)
    {
        var beside = Path.Combine(installDirectory, name);
        if (!Mac) return beside;
        bool Has(string folder) => marker is null ? Directory.Exists(folder) : File.Exists(Path.Combine(folder, marker));
        if (Has(beside)) return beside;
        var resources = Path.GetFullPath(Path.Combine(installDirectory, "..", "Resources", name));
        return Has(resources) ? resources : beside;
    }

    /// <summary>The CPython shared library pythonnet loads, relative to the python folder.</summary>
    internal static string PythonLibraryName => Mac ? Path.Combine("lib", "libpython3.12.dylib") : "python312.dll";

    internal static string PythonLibrary(string home) => Path.Combine(home, PythonLibraryName);

    /// <summary>The folder of the slicer package (and the plugin templates).</summary>
    internal static string SlicerLib(string home) => Path.Combine(home, "Lib");

    /// <summary>The standard library: python312.zip on Windows, lib/python3.12 on macOS.</summary>
    internal static string StandardLibrary(string home) => Mac ? Path.Combine(home, "lib", "python3.12") : Path.Combine(home, "python312.zip");

    /// <summary>sys.path of the interpreter, set by the app (never from the user's PYTHONPATH).</summary>
    internal static string[] SearchPath(string home) => Mac
        ? [StandardLibrary(home), Path.Combine(home, "lib", "python3.12", "lib-dynload"), SlicerLib(home)]
        : [StandardLibrary(home), home, SlicerLib(home)];

    /// <summary>The interpreter program uv installs packages for.</summary>
    internal static string PythonProgram(string home) => Mac ? Path.Combine(home, "bin", "python3.12") : Path.Combine(home, "python.exe");

    internal static string UvProgram(string home) => Path.Combine(home, OperatingSystem.IsWindows() ? "uv.exe" : "uv");

    /// <summary>The slicer-cli program beside the app (given to plugins by ctx.app.info()).</summary>
    internal static string SlicerCli(string appDirectory) => Path.Combine(appDirectory, OperatingSystem.IsWindows() ? "slicer-cli.exe" : "slicer-cli");

    /// <summary>On macOS and Linux a program unpacked or copied without its execute bit cannot start; adds u+x (and g/o+x where they
    /// may read). False when the file is missing or the mode cannot be changed (the start then fails with its own message).</summary>
    internal static bool EnsureExecutable(string path)
    {
        if (OperatingSystem.IsWindows()) return File.Exists(path);
        try
        {
            if (!File.Exists(path)) return false;
            var mode = File.GetUnixFileMode(path);
            var want = mode | UnixFileMode.UserExecute
                | (mode.HasFlag(UnixFileMode.GroupRead) ? UnixFileMode.GroupExecute : 0)
                | (mode.HasFlag(UnixFileMode.OtherRead) ? UnixFileMode.OtherExecute : 0);
            if (want != mode) File.SetUnixFileMode(path, want);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException) { return false; }
    }
}
