using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Application;
using Vela.Contracts;
namespace Vela.Desktop;

/// <summary><c>Vela.Desktop.exe --self-check &lt;result.json&gt;</c>: starts no window. Resolves the deployment as a normal start
/// does, starts the Worker, requires a native-ready hello (identity and resource tree verified) and compares it with release.json.
/// The engine's profile data directory must be a runtime one (user data), never the build tree baked into the identity. With
/// <c>--slice-smoke</c> it also imports a generated cube, selects the U1 presets and slices it. Exit code 0 = passed.
/// A standalone SliceCore deployment (VELA_SLICECORE_STANDALONE=1) has no native engine: there the hello must carry the SliceCore
/// identity with a validator the upload gate accepts, and the native-only checks do not apply.</summary>
internal static class SelfCheck
{
    public const string Argument = "--self-check";
    public const string SliceSmokeArgument = "--slice-smoke";
    // The desktop's own startup budget (a 3-minute one was exceeded once while the first hello still hashed every resource file).
    private static readonly TimeSpan HelloBudget = StartupHandshakeBudget.NativeDefault;

    public static int Run(string outputPath, bool sliceSmoke = false)
    {
        var result = new JsonObject { ["schema"] = "u1tco.self-check/1", ["version"] = ProductRelease.DisplayVersion,
            ["deployment"] = ProductRelease.DeploymentDirectory };
        var release = ProductRelease.Current;
        var ok = false;
        // Per-step milliseconds and the step that was running on a failure. The Worker's own startup trace goes next to the result.
        var timings = new JsonObject();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var step = "supplements";
        void Done(string next) { timings[step] = clock.ElapsedMilliseconds; clock.Restart(); step = next; }
        result["timings"] = timings;
        try
        {
            // First, so a bad supplement is reported even when the engine part below fails.
            var supplements = SupplementProblems(result);
            Done("resolveDeployment");
            var options = DeploymentPaths.Resolve();
            result["worker"] = options.WorkerPath; result["native"] = options.NativeLibraryPath; result["resources"] = options.ResourcesPath;
            var trace = Path.GetFullPath(outputPath) + ".worker-trace";
            Environment.SetEnvironmentVariable("VELA_WORKER_STARTUP_TRACE_DIRECTORY", trace);
            result["workerStartupTrace"] = trace;
            Done("workerStart");
            var hello = Hello(options, Done).GetAwaiter().GetResult();
            Done("checks");
            result["hello"] = JsonNode.Parse(hello.GetRawText());
            if (options.FrontWorker is { Standalone: true })
            {
                ok = StandaloneChecks(result, hello, supplements, release);
                if (sliceSmoke && ok)
                {
                    Done("sliceSmoke");
                    var smoke = SliceSmoke(options).GetAwaiter().GetResult();
                    result["sliceSmoke"] = smoke;
                    ok = smoke["ok"]!.GetValue<bool>();
                    ((JsonObject)result["checks"]!)["sliceSmoke"] = ok;
                }
                Done("done");
                result["ok"] = ok;
                File.WriteAllText(Path.GetFullPath(outputPath), result.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                return ok ? 0 : 1;
            }
            var nativeReady = hello.TryGetProperty("nativeReady", out var ready) && ready.ValueKind == JsonValueKind.True;
            var core = hello.TryGetProperty("coreManifestSha256", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            var commit = hello.TryGetProperty("engineIdentity", out var identity) && identity.ValueKind == JsonValueKind.Object
                && identity.TryGetProperty("kernel", out var kernel) && kernel.TryGetProperty("sourceHeadAtBuild", out var head) ? head.GetString() : null;
            var coreMatches = release?.CoreManifestSha256 is null || string.Equals(core, release.CoreManifestSha256, StringComparison.OrdinalIgnoreCase);
            var commitMatches = release?.NativeCommit is null || string.Equals(commit, release.NativeCommit, StringComparison.OrdinalIgnoreCase);
            var dataDir = hello.TryGetProperty("profileDataDirectory", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
            var buildProfile = identity.ValueKind == JsonValueKind.Object && identity.TryGetProperty("profile", out var profile)
                && profile.TryGetProperty("buildProfilePath", out var dp) && dp.ValueKind == JsonValueKind.String ? dp.GetString() : null;
            // hello creates no context, so the directory itself appears with the first one (checked after the smoke).
            // A missing buildProfilePath fails the check: a renamed identity field must not turn it into a silent pass.
            var dataDirRuntime = dataDir is { Length: > 0 } && Path.IsPathFullyQualified(dataDir)
                && (buildProfile is not null && !Path.GetFullPath(dataDir).StartsWith(Path.GetFullPath(buildProfile), StringComparison.OrdinalIgnoreCase));
            result["profileDataDirectory"] = dataDir;
            var checks = new JsonObject { ["nativeReady"] = nativeReady, ["releaseRecordPresent"] = release is not null,
                ["coreManifestMatchesRelease"] = coreMatches, ["nativeCommitMatchesRelease"] = commitMatches,
                ["profileDataDirectoryIsRuntime"] = dataDirRuntime, ["uiTextSupplementsClean"] = supplements };
            result["checks"] = checks;
            ok = nativeReady && coreMatches && commitMatches && dataDirRuntime && supplements;
            if (sliceSmoke && ok)
            {
                Done("sliceSmoke");
                var smoke = SliceSmoke(options).GetAwaiter().GetResult();
                result["sliceSmoke"] = smoke;
                checks["sliceSmoke"] = smoke["ok"]!.GetValue<bool>();
                checks["profileDataDirectoryCreated"] = Directory.Exists(dataDir);
                ok = checks["sliceSmoke"]!.GetValue<bool>() && Directory.Exists(dataDir);
            }
            Done("done");
        }
        catch (Exception ex) { ok = false; result["error"] = ex.GetType().Name + ": " + ex.Message; result["failedStep"] = step; timings[step] = clock.ElapsedMilliseconds; }
        result["ok"] = ok;
        File.WriteAllText(Path.GetFullPath(outputPath), result.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        return ok ? 0 : 1;
    }

    private static bool StandaloneChecks(JsonObject result, JsonElement hello, bool supplements, ProductRelease? release)
    {
        var identity = SliceCoreIdentity.TryRead(hello);
        var validatorReady = identity is { ValidatorVersion: { } version, RulesVersion: { } rules }
            && Vela.Application.Tco.SliceCoreFileValidationProvider.Accepts(version, rules);
        result["sliceCore"] = identity is null ? null : new JsonObject { ["engine"] = identity.Engine, ["version"] = identity.Version,
            ["commit"] = identity.Commit, ["validatorVersion"] = identity.ValidatorVersion, ["rulesVersion"] = identity.RulesVersion };
        // A public package's release.json names the engine it was packaged with; the running engine must be that one.
        var engineMatches = release?.EngineCommit is not { } recorded || string.Equals(identity?.Commit, recorded, StringComparison.OrdinalIgnoreCase);
        result["checks"] = new JsonObject { ["standalone"] = true, ["sliceCoreIdentity"] = identity is not null,
            ["sliceCoreValidatorAccepted"] = validatorReady, ["releaseRecordPresent"] = release is not null,
            ["engineCommitMatchesRelease"] = engineMatches, ["uiTextSupplementsClean"] = supplements };
        return identity is not null && validatorReady && engineMatches && supplements;
    }

    private static bool SupplementProblems(JsonObject result)
    {
        var root = Vela.Contracts.PlatformFileNames.DataFolder(AppContext.BaseDirectory, "I18n");
        var problems = Vela.Localization.SupplementCatalog.ValidateTree(root);
        int files = Directory.Exists(root) ? Directory.GetFiles(root, "*.json", SearchOption.AllDirectories)
            .Count(f => string.Equals(Path.GetFileName(Path.GetDirectoryName(f)), Vela.Localization.SupplementCatalog.DirectoryName, StringComparison.Ordinal)) : 0;
        result["uiTextSupplements"] = new JsonObject
        {
            ["files"] = files,
            ["problems"] = new JsonArray(problems.Select(p => (JsonNode)p).ToArray()),
        };
        return problems.Count == 0;
    }

    private static async Task<JsonObject> SliceSmoke(WorkerLaunchOptions options)
    {
        var scratch = Vela.Contracts.AppTemp.CreateSubdirectory("u1tco-self-check-");
        var smoke = new JsonObject();
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            await using var editor = await EditorSession.StartAsync(options, budget.Token);
            var model = Path.Combine(scratch, "cube.stl");
            File.WriteAllText(model, Cube(20));
            string? Step(string name, KernelResult result) { smoke[name] = result.ErrorCode.ToString(); return result.IsSuccess ? null : name + ": " + result.ErrorCode + " " + result.Message; }
            var failure = Step("import", await editor.ImportAsync(model, budget.Token))
                ?? Step("selectU1", await editor.SelectPresetsAsync(new PresetSelection("Snapmaker", "Snapmaker U1 (0.4 nozzle)",
                    "0.20mm Standard @Snapmaker U1 (0.4 nozzle)", ["Generic PLA", "Generic PLA", "Generic PLA", "Generic PLA"], [1, 2, 3, 4], [0, 0, 0, 0]), budget.Token));
            var gcode = Path.Combine(scratch, "self-check.gcode");
            if (failure is null)
            {
                var sliced = await editor.SliceAsync(gcode, budget.Token);
                smoke["slice"] = sliced.ErrorCode.ToString();
                if (!sliced.IsSuccess) failure = "slice: " + sliced.ErrorCode + " " + sliced.Message;
            }
            var moves = failure is null && File.Exists(gcode) ? File.ReadLines(gcode).Count(l => l.StartsWith("G1 ", StringComparison.Ordinal)) : 0;
            smoke["gcodeMoves"] = moves;
            if (failure is null && moves == 0) failure = "slice produced no G1 moves";
            smoke["error"] = failure;
            smoke["ok"] = failure is null;
        }
        catch (Exception ex) { smoke["error"] = ex.GetType().Name + ": " + ex.Message; smoke["ok"] = false; }
        finally { try { Directory.Delete(scratch, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        return smoke;
    }

    private static string Cube(double edge)
    {
        double[][] v = [[0, 0, 0], [edge, 0, 0], [edge, edge, 0], [0, edge, 0], [0, 0, edge], [edge, 0, edge], [edge, edge, edge], [0, edge, edge]];
        int[][] faces = [[0, 2, 1], [0, 3, 2], [4, 5, 6], [4, 6, 7], [0, 1, 5], [0, 5, 4], [1, 2, 6], [1, 6, 5], [2, 3, 7], [2, 7, 6], [3, 0, 4], [3, 4, 7]];
        var text = new System.Text.StringBuilder("solid cube\n");
        foreach (var f in faces)
        {
            text.Append("facet normal 0 0 0\nouter loop\n");
            foreach (var i in f) text.Append(System.FormattableString.Invariant($"vertex {v[i][0] + 100} {v[i][1] + 100} {v[i][2]}\n"));
            text.Append("endloop\nendfacet\n");
        }
        return text.Append("endsolid cube\n").ToString();
    }

    private static async Task<JsonElement> Hello(WorkerLaunchOptions options, Action<string> done)
    {
        using var budget = new CancellationTokenSource(HelloBudget);
        await using var worker = await WorkerClient.StartAsync(options, budget.Token);
        done("hello");
        WorkerResponse hello;
        try { hello = await worker.RequestAsync("hello", new { }, budget.Token); }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        { throw new TimeoutException("Worker hello did not finish within " + HelloBudget.TotalSeconds.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " s."); }
        if (hello.ErrorCode != ErrorCode.Success || hello.Data is not { } data)
            throw new IOException("Worker hello failed: " + hello.ErrorCode + " " + hello.Message);
        return data.Clone();
    }
}
