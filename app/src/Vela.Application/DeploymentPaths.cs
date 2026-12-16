namespace Vela.Application;
public static class DeploymentPaths
{
    /// <summary>Engine profile data directory below the user data directory (portable package: user-data\profile-workspace).</summary>
    public const string ProfileWorkspaceName = "profile-workspace";
    /// <summary>Opt-in only: the SliceCore front Worker executable. Unset starts the Worker directly. SliceCore output has no verdict yet,
    /// so its slices stay blocked from upload.</summary>
    public const string FrontWorkerEnvironment = "VELA_SLICECORE_WORKER";

    /// <summary>Opt-in only, with <see cref="FrontWorkerEnvironment"/>: "1" starts SliceCore alone, with no Worker, native bridge or SDK
    /// binding. Resources: <c>VELA_RESOURCES_PATH</c> when set, else the deployment's <c>resources</c> directory.</summary>
    public const string StandaloneEnvironment = "VELA_SLICECORE_STANDALONE";

    /// <summary>The deployment directory override (also read by the contracts locator, the release file and the preview renderer).</summary>
    public const string DeploymentEnvironment = "VELA_DEPLOYMENT_DIR";

    /// <summary>The portable layout: <c>slicecore\slicecore.exe</c> beside the program and no <c>Vela.Worker.exe</c>. Null otherwise.
    /// The program then runs SliceCore alone, as run-slicecore-standalone.cmd sets it up.</summary>
    public static string? SliceCoreBeside(string baseDirectory, Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(baseDirectory);
        ArgumentNullException.ThrowIfNull(fileExists);
        var root = Path.GetFullPath(baseDirectory);
        var sliceCore = Path.Combine(root, "slicecore", Vela.Contracts.PlatformFileNames.Executable("slicecore"));
        return fileExists(sliceCore) && !fileExists(Path.Combine(root, Vela.Contracts.PlatformFileNames.Executable("Vela.Worker"))) ? sliceCore : null;
    }

    /// <summary>The variables a portable program sets for itself when nothing chose an engine: both <see cref="StandaloneEnvironment"/>
    /// and <see cref="FrontWorkerEnvironment"/> unset and <see cref="SliceCoreBeside"/> found. A set variable always wins, so the
    /// start scripts and test hosts keep their choice; <see cref="DeploymentEnvironment"/> is only filled in when unset.</summary>
    public static IReadOnlyList<(string Name, string Value)> PortableDefaults(Func<string, string?> environment, string baseDirectory, Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(environment);
        if (environment(StandaloneEnvironment) is { Length: > 0 } || environment(FrontWorkerEnvironment) is { Length: > 0 }) return [];
        if (SliceCoreBeside(baseDirectory, fileExists) is not { } sliceCore) return [];
        var defaults = new List<(string, string)> { (StandaloneEnvironment, "1"), (FrontWorkerEnvironment, sliceCore) };
        if (environment(DeploymentEnvironment) is not { Length: > 0 }) defaults.Add((DeploymentEnvironment, Path.GetFullPath(baseDirectory)));
        return defaults;
    }

    /// <summary>Sets <see cref="PortableDefaults"/> in this process (and so in the engine it starts): Vela.Desktop.exe double-clicked
    /// in the portable layout finds slicecore\, resources\ and contracts\ beside it with no start script. Call after
    /// <see cref="Vela.Contracts.LegacyEnvironment.Apply"/> so the old ORCA_* names count as set.</summary>
    public static void ApplyPortableDefaults()
    {
        foreach (var (name, value) in PortableDefaults(Environment.GetEnvironmentVariable, AppContext.BaseDirectory, File.Exists))
            Environment.SetEnvironmentVariable(name, value);
    }

    public static WorkerLaunchOptions Resolve()
    {
        if (Environment.GetEnvironmentVariable(StandaloneEnvironment) == "1")
        {
            if (Environment.GetEnvironmentVariable(FrontWorkerEnvironment) is not {Length:>0} sliceCore)
                throw new InvalidDataException(StandaloneEnvironment + "=1 needs the SliceCore executable in " + FrontWorkerEnvironment + ".");
            var executable = Path.GetFullPath(sliceCore);
            var basePath = Environment.GetEnvironmentVariable(DeploymentEnvironment) is {Length:>0} deployment ? Path.GetFullPath(deployment) : AppContext.BaseDirectory;
            var resources = Environment.GetEnvironmentVariable("VELA_RESOURCES_PATH") is {Length:>0} configuredResources ? Path.GetFullPath(configuredResources)
                : Vela.Contracts.PlatformFileNames.ResourcesBeside(basePath);
            return new(executable, ResourcesPath: resources, FrontWorker: new(executable, DataRoot.Logs, Standalone: true));
        }
        var options = Resolve(Environment.GetEnvironmentVariable(DeploymentEnvironment) is {Length:>0} configured ? Path.GetFullPath(configured) : AppContext.BaseDirectory);
        return Environment.GetEnvironmentVariable(FrontWorkerEnvironment) is {Length:>0} front
            ? options with { FrontWorker = new(Path.GetFullPath(front), DataRoot.Logs) }
            : options;
    }

    public static WorkerLaunchOptions Resolve(string basePath)
    {
        // A self-contained package carries Vela.Worker.exe; the framework-dependent worker\Vela.Worker.dll is still accepted and runs through
        // dotnet, which WorkerClient refuses in a self-contained app.
        var workerProgram = Vela.Contracts.PlatformFileNames.Executable("Vela.Worker");
        foreach (var packagedWorker in new[] { Path.Combine(basePath, workerProgram), Path.Combine(basePath, "worker", workerProgram), Path.Combine(basePath, "worker", "Vela.Worker.dll") })
            if (File.Exists(packagedWorker))
                return Bound(packagedWorker, Path.Combine(basePath, "native", Vela.Contracts.PlatformFileNames.NativeLibrary("orca_bridge")),
                    Vela.Contracts.PlatformFileNames.ResourcesBeside(basePath) ?? Path.Combine(basePath, "resources"));
        var directory = new DirectoryInfo(basePath);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "VelaSlicer.sln")))
            directory = directory.Parent;
        if (directory is null) throw new FileNotFoundException("Worker deployment not found.");
        var root = directory.FullName;
#if DEBUG
        const string configuration = "Debug";
#else
        const string configuration = "Release";
#endif
        return Bound(Path.Combine(root, "src", "Vela.Worker", "bin", configuration, "net10.0", "Vela.Worker.dll"),
            Path.Combine(root, "native", "build-project-state", "Release", Vela.Contracts.PlatformFileNames.NativeLibrary("orca_bridge")),
            Path.Combine(root, "native", "build-project-state", "resources"));
    }
    private static WorkerLaunchOptions Bound(string worker,string library,string resources)
    {
        var selected=Vela.Contracts.SdkDeploymentBinding.Read(Path.Combine(Path.GetDirectoryName(library)!,"orca-sdk"));
        if(!selected.IsSuccess)throw new InvalidDataException("SDK deployment binding refused: "+selected.Message);
        var package=Vela.Contracts.EnginePackageVerifier.ReadAndVerifyBinary(library);
        if(!package.IsSuccess)throw new InvalidDataException("Bridge package refused: "+package.Message);
        var binary=selected.Value!.MatchBinaryDigest(Path.GetFileName(library),package.Value!.BridgeDll.Sha256);
        var declared=selected.Value.MatchDeclaredEngineIdentity(package.Value.EngineIdentity);
        if(!binary.IsSuccess||!declared.IsSuccess)throw new InvalidDataException("Selected SDK and verified bridge package differ.");
        return new(worker,library,resources,selected.Value!.CoreNativeCommit);
    }
}
