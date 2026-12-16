using System.Diagnostics;
using System.Text;
using Vela.Contracts;

namespace Vela.Desktop.Plugins;

/// <summary>Where a plugin's dependencies come from.</summary>
internal enum DependencySource { None, Wheels, Network }

/// <summary>
/// Python packages of plugins, offline first: wheels in the plugin zip's <c>wheels\</c> folder install without the network; only
/// when they are missing or incomplete does uv download (the install card says so first). Installs go into a staging folder that is
/// renamed into &lt;user data&gt;\python-packages only when complete, so a failure or cancel leaves every other folder as it was.
/// </summary>
internal static class PluginDependencies
{
    internal static string[] ExtraArguments { get; set; } = [];
    internal static Func<IProgress<string>?, CancellationToken, Task>? BeforeRun { get; set; }

    internal static string UvPath(PluginHost host) => PluginRuntime.UvProgram(host.PythonHome);

    internal static string Root(PluginHost host) => Path.Combine(host.UserData, "python-packages");

    internal static string FolderFor(PluginHost host, string id, string versionDirectory) =>
        Path.Combine(Root(host), id, Path.GetFileName(Path.GetFullPath(versionDirectory).TrimEnd('\\', '/')));

    internal static IReadOnlyList<string> Resolved(string? folder)
    {
        if (folder is null || !Directory.Exists(folder)) return [];
        try
        {
            return Directory.EnumerateDirectories(folder, "*.dist-info").Select(d => Path.GetFileName(d)[..^".dist-info".Length])
                .Select(n => { var dash = n.LastIndexOf('-'); return dash > 0 ? n[..dash].Replace('_', '-').ToLowerInvariant() + "==" + n[(dash + 1)..] : n.ToLowerInvariant(); })
                .Order(StringComparer.Ordinal).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    internal sealed record Outcome(KernelResult Result, string? Staging, string Output);

    internal static string? WheelsOf(string pluginDirectory)
    {
        var folder = Path.Combine(pluginDirectory, "wheels");
        try { return Directory.Exists(folder) && Directory.EnumerateFiles(folder, "*.whl").Any() ? folder : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static async Task<DependencySource> SourceAsync(PluginHost host, IReadOnlyList<string> requirements, string? wheels, CancellationToken ct)
    {
        if (requirements.Count == 0) return DependencySource.None;
        if (wheels is null) return DependencySource.Network;
        var probe = await RunAsync(host, requirements, wheels, offline: true, dryRun: true, null, ct).ConfigureAwait(false);
        if (probe.Staging is not null) PluginArchive.TryDelete(probe.Staging);
        return probe.Result.IsSuccess ? DependencySource.Wheels : DependencySource.Network;
    }

    /// <summary>Installs into a new staging folder: from the shipped wheels only (<paramref name="offline"/>), or with downloads (shipped
    /// wheels still preferred). Off the UI thread; cancellable (the started uv process is ended with its children).</summary>
    internal static Task<Outcome> InstallAsync(PluginHost host, IReadOnlyList<string> requirements, string? wheels, bool offline, IProgress<string>? progress, CancellationToken ct) =>
        RunAsync(host, requirements, wheels, offline, dryRun: false, progress, ct);

    private static async Task<Outcome> RunAsync(PluginHost host, IReadOnlyList<string> requirements, string? wheels, bool offline, bool dryRun, IProgress<string>? progress, CancellationToken ct)
    {
        // Requirements reach uv only as plain PEP 508 requirements (the manifest check refuses others first; this is the last line of defence).
        if (requirements.FirstOrDefault(r => !PluginManifest.IsPlainRequirement(r)) is { } bad)
            return new(new(ErrorCode.InvalidArgument, "dependency \"" + bad + "\" is not a plain requirement."), null, "");
        var uv = UvPath(host);
        var python = PluginRuntime.PythonProgram(host.PythonHome);
        if (!PluginRuntime.EnsureExecutable(uv)) return new(new(ErrorCode.NativeUnavailable, "uv is missing (" + uv + ")."), null, "");
        if (!PluginRuntime.EnsureExecutable(python)) return new(new(ErrorCode.NativeUnavailable, Path.GetFileName(python) + " is missing (" + python + ")."), null, "");
        var staging = Path.Combine(Root(host), ".staging", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        // The working directory is the empty staging folder: uv finds no pyproject.toml, uv.toml or requirements there.
        var start = new ProcessStartInfo(uv) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = staging };
        // Wheels only (--no-build): no source distribution is built, so no author code runs while resolving or installing. "--" ends the options.
        var arguments = new List<string> { "pip", "install", "--python", python, "--target", staging, "--no-progress", "--no-build" };
        if (dryRun) arguments.Add("--dry-run");
        if (offline) { arguments.Add("--offline"); arguments.Add("--no-index"); }
        if (wheels is not null) { arguments.Add("--find-links"); arguments.Add(wheels); }
        foreach (var a in arguments.Concat(ExtraArguments).Append("--").Concat(requirements)) start.ArgumentList.Add(a);
        // No uv or pip setting of the user's environment (indexes, find-links, build or binary rules, offline off) applies.
        foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("UV_", StringComparison.OrdinalIgnoreCase) || k.StartsWith("PIP_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(name);
        foreach (var name in new[] { "PYTHONPATH", "PYTHONHOME", "VIRTUAL_ENV", "CONDA_PREFIX" }) start.Environment.Remove(name);
        start.Environment["UV_CACHE_DIR"] = Path.Combine(Root(host), ".uv-cache");
        start.Environment["UV_NO_CONFIG"] = "1";
        start.Environment["UV_PYTHON_DOWNLOADS"] = "never";
        start.Environment["NO_COLOR"] = "1";
        var output = new StringBuilder();
        void Line(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            lock (output) output.AppendLine(text);
            progress?.Report(text.Trim());
        }
        if (BeforeRun is { } pause && !dryRun) { try { await pause(progress, ct).ConfigureAwait(false); } catch (OperationCanceledException) { } }
        Process process;
        try { process = Process.Start(start) ?? throw new InvalidOperationException("uv did not start."); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            PluginArchive.TryDelete(staging);
            return new(new(ErrorCode.NativeUnavailable, "uv could not start: " + ex.Message), null, "");
        }
        using (process)
        {
            process.OutputDataReceived += (_, e) => Line(e.Data);
            process.ErrorDataReceived += (_, e) => Line(e.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            try { await process.WaitForExitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                // Only the process this install started (and its children) is ended.
                try { process.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                try { await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); } catch (TimeoutException) { }
                await Task.Run(() => PluginArchive.TryDelete(staging)).ConfigureAwait(false);
                return new(new(ErrorCode.Cancelled, "cancelled"), null, Summary(output));
            }
            process.WaitForExit();   // the output handlers have run
            if (process.ExitCode == 0) return new(new(ErrorCode.Success), staging, Summary(output));
            await Task.Run(() => PluginArchive.TryDelete(staging)).ConfigureAwait(false);
            return new(new(ErrorCode.ImportFailed, "uv exited with " + process.ExitCode + "."), null, Summary(output));
        }
    }

    internal static string Summary(StringBuilder output)
    {
        string text;
        lock (output) text = output.ToString();
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join("\n", lines.TakeLast(40));
    }
}
