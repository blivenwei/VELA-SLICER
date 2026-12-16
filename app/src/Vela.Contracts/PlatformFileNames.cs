namespace Vela.Contracts;

/// <summary>File names of the programs and native libraries the app ships, per system: Windows <c>name.exe</c> / <c>name.dll</c>,
/// macOS <c>name</c> / <c>libname.dylib</c>, Linux <c>name</c> / <c>libname.so</c> (the names CMake gives a shared library and the
/// .NET apphost gives a program).</summary>
public static class PlatformFileNames
{
    /// <summary>A program: <c>slicecore.exe</c> on Windows, <c>slicecore</c> elsewhere.</summary>
    public static string Executable(string baseName) => Executable(baseName, OperatingSystem.IsWindows());

    public static string Executable(string baseName, bool windows)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseName);
        return windows ? baseName + ".exe" : baseName;
    }

    /// <summary>A native library: <c>orca_bridge.dll</c> on Windows, <c>liborca_bridge.dylib</c> on macOS, <c>liborca_bridge.so</c>
    /// elsewhere.</summary>
    public static string NativeLibrary(string baseName) => NativeLibrary(baseName,
        OperatingSystem.IsWindows() ? NativePlatform.Windows : OperatingSystem.IsMacOS() ? NativePlatform.MacOS : NativePlatform.Other);

    public static string NativeLibrary(string baseName, NativePlatform platform)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseName);
        return platform switch
        {
            NativePlatform.Windows => baseName + ".dll",
            NativePlatform.MacOS => "lib" + baseName + ".dylib",
            _ => "lib" + baseName + ".so",
        };
    }

    /// <summary>The folder that holds the engine resource tree (<c>resources</c>) for a program folder: <c>&lt;program&gt;/resources</c>,
    /// else, inside a macOS app bundle (<c>X.app/Contents/MacOS</c>), <c>X.app/Contents/Resources/resources</c>. Null when neither exists.</summary>
    public static string? ResourcesBeside(string programDirectory, Func<string, bool>? directoryExists = null)
    {
        ArgumentNullException.ThrowIfNull(programDirectory);
        var exists = directoryExists ?? Directory.Exists;
        foreach (var candidate in ResourceCandidates(programDirectory))
            if (exists(candidate)) return candidate;
        return null;
    }

    /// <summary>The places <see cref="ResourcesBeside"/> looks, in order.</summary>
    public static IReadOnlyList<string> ResourceCandidates(string programDirectory)
    {
        var program = Path.TrimEndingDirectorySeparator(Path.GetFullPath(programDirectory));
        var list = new List<string> { Path.Combine(program, "resources") };
        if (BundleContents(program) is { } contents) list.Add(Path.Combine(contents, "Resources", "resources"));
        return list;
    }

    /// <summary>A data folder the program ships (I18n, handy_models, calibration, param_tips): <c>&lt;program&gt;/name</c>, else inside a
    /// macOS app bundle <c>X.app/Contents/Resources/name</c> (macOS keeps data in Resources, code in MacOS). The program folder's path
    /// when neither exists.</summary>
    public static string DataFolder(string programDirectory, string name, Func<string, bool>? directoryExists = null)
    {
        ArgumentNullException.ThrowIfNull(programDirectory);
        var exists = directoryExists ?? Directory.Exists;
        var beside = Path.Combine(Path.GetFullPath(programDirectory), name);
        if (exists(beside)) return beside;
        return BundleContents(programDirectory) is { } contents && Path.Combine(contents, "Resources", name) is var inBundle && exists(inBundle) ? inBundle : beside;
    }

    /// <summary><c>X.app/Contents</c> when <paramref name="programDirectory"/> is <c>X.app/Contents/MacOS</c>, else null.</summary>
    public static string? BundleContents(string programDirectory)
    {
        var program = Path.TrimEndingDirectorySeparator(Path.GetFullPath(programDirectory));
        if (!string.Equals(Path.GetFileName(program), "MacOS", StringComparison.Ordinal)) return null;
        var contents = Path.GetDirectoryName(program);
        if (contents is null || !string.Equals(Path.GetFileName(contents), "Contents", StringComparison.Ordinal)) return null;
        var bundle = Path.GetDirectoryName(contents);
        return bundle is not null && bundle.EndsWith(".app", StringComparison.OrdinalIgnoreCase) ? contents : null;
    }
}

public enum NativePlatform { Windows, MacOS, Other }
