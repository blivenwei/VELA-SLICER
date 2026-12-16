using System.Reflection;
using System.Text.Json;
using Vela.Contracts;
using Python.Runtime;

namespace Vela.Desktop.Plugins;

internal sealed record PythonAnswer(bool Ok, ErrorCode Code, string Detail, string Trace, JsonElement Value)
{
    internal static PythonAnswer Parse(string? json)
    {
        try
        {
            using var document = JsonDocument.Parse(json ?? "");
            var root = document.RootElement;
            if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
                return new(true, ErrorCode.Success, "", "", root.TryGetProperty("value", out var v) ? v.Clone() : default);
            var code = root.TryGetProperty("code", out var c) && c.TryGetInt32(out var n) && Enum.IsDefined((ErrorCode)n) ? (ErrorCode)n : ErrorCode.InternalError;
            return new(false, code == ErrorCode.Success ? ErrorCode.InternalError : code,
                root.TryGetProperty("detail", out var d) ? d.GetString() ?? "" : "", root.TryGetProperty("trace", out var t) ? t.GetString() ?? "" : "", default);
        }
        catch (JsonException ex) { return new(false, ErrorCode.ProtocolMismatch, "unreadable answer from Python: " + ex.Message, "", default); }
    }

    internal static PythonAnswer Failed(ErrorCode code, string detail) => new(false, code, detail, "", default);
}

/// <summary>
/// The embedded interpreter: CPython 3.12 through pythonnet, one for every plugin, started on a background thread. The search path is
/// set by the app, never from the user's PYTHONPATH. After start-up no thread holds the GIL: each call takes it
/// (<see cref="Call"/>) and every waiting function of the call bridge runs without it (<see cref="WithoutGil{T}"/>).
/// </summary>
internal static class PluginPython
{
    private static readonly object gate = new();
    private static bool ready;
    private static KernelResult? failure;

    internal static bool Ready { get { lock (gate) return ready; } }

    internal static IReadOnlyList<LinkRule> StandardRules { get; private set; } = [];

    internal static KernelResult Initialize(string pythonHome, Action<string, string, string> sink)
    {
        lock (gate)
        {
            if (ready) return new(ErrorCode.Success);
            if (failure is not null) return failure;
            failure = Start(pythonHome, sink);
            if (failure.IsSuccess) { ready = true; var ok = failure; failure = null; return ok; }
            return failure;
        }
    }

    private static KernelResult Start(string home, Action<string, string, string> sink)
    {
        try
        {
            // Windows: python312.dll + python312.zip; macOS: lib/libpython3.12.dylib + lib/python3.12/ (PluginRuntime).
            var dll = PluginRuntime.PythonLibrary(home);
            var stdlib = PluginRuntime.StandardLibrary(home);
            var lib = PluginRuntime.SlicerLib(home);
            if (!File.Exists(dll) || !(File.Exists(stdlib) || Directory.Exists(stdlib))) return new(ErrorCode.NativeUnavailable, "The Python runtime is missing (" + home + ").");
            if (!File.Exists(Path.Combine(lib, "slicer", "__init__.py"))) return new(ErrorCode.NativeUnavailable, "The slicer package is missing (" + Path.Combine(lib, "slicer") + ").");
            // Only the app decides where Python looks: drop the user's settings before the interpreter reads them.
            foreach (var name in new[] { "PYTHONPATH", "PYTHONHOME", "PYTHONSTARTUP", "PYTHONUSERBASE", "PYTHONSAFEPATH", "PYTHONPLATLIBDIR" })
                Environment.SetEnvironmentVariable(name, null);
            Environment.SetEnvironmentVariable("PYTHONNOUSERSITE", "1");
            Environment.SetEnvironmentVariable("PYTHONDONTWRITEBYTECODE", "1");
            Runtime.PythonDLL = dll;
            // sys.executable: the bundled interpreter program (plugins start helpers with it). Windows derives python.exe from the home
            // already; elsewhere it must be named, or CPython guesses <home>/python.exe.
            if (!OperatingSystem.IsWindows()) PythonEngine.ProgramName = PluginRuntime.PythonProgram(home);
            PythonEngine.PythonHome = home;
            PythonEngine.PythonPath = string.Join(Path.PathSeparator, PluginRuntime.SearchPath(home));
            PythonEngine.Initialize(setSysArgv: false, initSigs: false);
            DetachExitHandlers();
            using (Py.GIL())
            {
                using var runtime = Py.Import("slicer._runtime");
                using var host = new LogSink(sink).ToPython();
                runtime.InvokeMethod("set_host", host).Dispose();
                using var rules = runtime.InvokeMethod("standard_rules");
                var answer = PythonAnswer.Parse(rules.As<string>());
                if (answer.Ok && answer.Value.ValueKind == JsonValueKind.Array)
                    StandardRules = answer.Value.EnumerateArray().Select(r => new LinkRule(r.GetProperty("event").GetString() ?? "", r.GetProperty("match").GetString() ?? "")).ToArray();
            }
            PythonEngine.BeginAllowThreads();
            return new(ErrorCode.Success);
        }
        catch (Exception ex) when (ex is PythonException or DllNotFoundException or BadImageFormatException or InvalidOperationException or TypeInitializationException or EntryPointNotFoundException or IOException)
        {
            return new(ErrorCode.NativeUnavailable, "Python could not start: " + ex.Message);
        }
    }

    /// <summary>pythonnet's shutdown at process exit waits for the GIL, so a plugin call that never ends would keep the app from
    /// exiting; the process ends without that shutdown.</summary>
    private static void DetachExitHandlers()
    {
        foreach (var (name, remove) in new (string, Action<EventHandler>)[] { ("OnProcessExit", h => AppDomain.CurrentDomain.ProcessExit -= h), ("OnDomainUnload", h => AppDomain.CurrentDomain.DomainUnload -= h) })
            if (typeof(PythonEngine).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static) is { } method)
                remove((EventHandler)Delegate.CreateDelegate(typeof(EventHandler), method));
    }

    /// <summary>Calls a function of slicer._runtime with the GIL held on the calling thread; the answer is the function's JSON text.</summary>
    internal static PythonAnswer Call(string function, params object?[] args)
    {
        if (!Ready) return PythonAnswer.Failed(ErrorCode.NativeUnavailable, "Python is not running.");
        try
        {
            using (Py.GIL())
            {
                using var runtime = Py.Import("slicer._runtime");
                var converted = args.Select(a => a is null ? PyObject.None : a.ToPython()).ToArray();
                try
                {
                    using var result = runtime.InvokeMethod(function, converted);
                    return PythonAnswer.Parse(result.As<string>());
                }
                finally { foreach (var c in converted) c.Dispose(); }
            }
        }
        catch (PythonException ex) { return PythonAnswer.Failed(ErrorCode.InternalError, ex.Message); }
    }

    /// <summary>Runs a wait of a bridge function. pythonnet already releases the GIL around every .NET method Python calls and takes it
    /// back on the same thread, so the wait runs without it; calling PyEval_SaveThread again here would abort the process.</summary>
    internal static T WithoutGil<T>(Func<T> wait) => wait();

    public sealed class LogSink(Action<string, string, string> sink)
    {
        public void Log(string package, string level, string text) => sink(package, level, text);
    }
}
