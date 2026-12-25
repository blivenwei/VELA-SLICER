using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Vela.Contracts;
namespace Vela.Cli;

/// <summary><c>slicer-cli test run &lt;scenario.json | directory&gt; [--report file] [--allow-owner-instance]</c>.
/// A scenario lists commands and what each reply must contain:
/// <code>{"name": "...", "instance": "isolated", "steps": [
///   {"run": "param.set", "args": {"session": "$s", "key": "layer_height", "value": "0.12"}, "expect": {"value": "0.12"}}]}</code>
/// Args are sent as options (<c>$name</c> is a saved value; a relative "path" is taken from the scenario's folder). "save"
/// keeps reply fields (a JSON path into data); "expect" compares fields: a value (equal), or {"&gt;": n, "&lt;=": n, "contains": s,
/// "exists": b, "==": v, "!=": v}; "exit_code" compares the exit code (default 0). The first step that does not match ends
/// the scenario. Exit 6 when any scenario fails.</summary>
internal static partial class Scenario
{
    public static async Task<int> RunAsync(CommandLine parsed, string dataRoot)
    {
        if (parsed.Words.Count != 3) return Program.Print(Usage("slicer-cli test run <scenario.json | directory> [--report <file>] [--allow-owner-instance]"), parsed.Human);
        if (parsed.UnknownOption("test.run") is { } unknown) return Program.Print(unknown, parsed.Human);
        var allowOwner = false;
        if (parsed.Options.TryGetValue("allow_owner_instance", out var allow))
        {
            if (CliProtocol.FlagValue(allow) is not { } yes) return Program.Print(Usage(CliProtocol.FlagUsage("allow_owner_instance", allow)), parsed.Human);
            allowOwner = yes;
        }
        var target = Path.GetFullPath(parsed.Words[2]);
        var files = Directory.Exists(target) ? Directory.GetFiles(target, "*.json").OrderBy(f => f, StringComparer.Ordinal).ToArray()
            : File.Exists(target) ? [target] : [];
        if (files.Length == 0) return Program.Print(Usage("No scenario at " + target + "."), parsed.Human);
        var report = new JsonArray();
        var failed = 0;
        foreach (var file in files)
        {
            var result = await RunFileAsync(file, dataRoot, allowOwner, parsed.Human);
            report.Add(result);
            if (result["ok"]?.GetValue<bool>() != true) failed++;
        }
        AppTemp.ReleaseRun();
        var summary = new JsonObject { ["scenarios"] = files.Length, ["failed"] = failed, ["results"] = report };
        if (parsed.Options.TryGetValue("report", out var reportPath))
            await File.WriteAllTextAsync(Path.GetFullPath(reportPath), summary.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = CliProtocol.JsonOptions.Encoder }));
        var reply = failed == 0 ? CliReply.Success(summary)
            : new CliReply(CliProtocol.Version, false, CliExit.Expectation, null, new("InvalidArgument", "expectation", failed + " of " + files.Length + " scenario(s) failed.", summary));
        return Program.Print(reply, parsed.Human);
    }

    private static CliReply Usage(string message) => CliReply.Failure(CliExit.Usage, ErrorCode.InvalidArgument, "usage", message);

    private static async Task<JsonObject> RunFileAsync(string file, string ownerRoot, bool allowOwner, bool human)
    {
        var result = new JsonObject { ["file"] = file };
        JsonObject scenario;
        try { scenario = JsonNode.Parse(await File.ReadAllTextAsync(file))!.AsObject(); }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException) { result["ok"] = false; result["error"] = "unreadable: " + ex.Message; return result; }
        result["name"] = scenario["name"]?.GetValue<string>() ?? Path.GetFileNameWithoutExtension(file);
        var isolated = (scenario["instance"]?.GetValue<string>() ?? "isolated") == "isolated";
        if (!isolated && !allowOwner) { result["ok"] = false; result["error"] = "instance \"owner\" needs --allow-owner-instance."; return result; }
        string dataRoot = ownerRoot;
        if (isolated)
        {
            dataRoot = AppTemp.CreateSubdirectory("slicer-cli-test-");
            var started = await Instance.StartAsync(new CommandLine([], [], dataRoot, false, false, null), dataRoot);
            if (!started.Ok) { result["ok"] = false; result["error"] = "instance start: " + started.Error?.Message; Instance.KillStarted(dataRoot); TryDelete(dataRoot); return result; }
        }
        var variables = new Dictionary<string, string>(StringComparer.Ordinal);
        var steps = new JsonArray();
        var ok = true;
        try
        {
            var index = 0;
            foreach (var node in scenario["steps"]?.AsArray() ?? [])
            {
                index++;
                var step = node!.AsObject();
                var run = step["run"]?.GetValue<string>() ?? "";
                var options = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var (key, value) in step["args"]?.AsObject() ?? [])
                {
                    var text = Substitute(value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value?.ToJsonString() ?? "", variables);
                    if (key == "path" && !Path.IsPathRooted(text)) text = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, text));
                    options[key] = text;
                }
                var command = run.Contains('.') ? run : run == "wait" ? "op.wait" : run;
                var clock = Stopwatch.StartNew();
                var reply = await Endpoint.SendAsync(dataRoot, new(CliProtocol.Version, command, [], options));
                var expect = step["expect"] is JsonObject raw ? (JsonObject)SubstituteValues(raw.DeepClone(), variables)! : null;
                var failures = Check(expect, reply);
                foreach (var (name, path) in step["save"]?.AsObject() ?? [])
                    if (Select(reply.Data, path!.GetValue<string>()) is { } saved) variables[name] = saved is JsonValue sv && sv.TryGetValue<string>(out var ss) ? ss : saved.ToJsonString();
                    else failures.Add("save " + name + ": no " + path + " in the reply");
                steps.Add(new JsonObject
                {
                    ["step"] = index, ["run"] = command, ["args"] = JsonSerializer.SerializeToNode(options),
                    ["ms"] = clock.ElapsedMilliseconds, ["ok"] = failures.Count == 0,
                    ["failures"] = new JsonArray(failures.Select(f => (JsonNode?)f).ToArray()),
                    ["reply"] = JsonSerializer.SerializeToNode(reply, CliProtocol.JsonOptions),
                });
                if (human) Console.Error.WriteLine((failures.Count == 0 ? "  ok   " : "  FAIL ") + index + " " + command + (failures.Count == 0 ? "" : ": " + string.Join("; ", failures)));
                if (failures.Count > 0) { ok = false; break; }
            }
        }
        finally
        {
            if (isolated)
            {
                // Close every tab without saving (after it is idle), then the app; the folder goes with it. An app that does
                // not go is the one this run started: it is ended.
                for (var i = 0; i < 12; i++)
                {
                    await Endpoint.SendAsync(dataRoot, new(CliProtocol.Version, "op.wait", [], new Dictionary<string, string> { ["until"] = "idle", ["timeout"] = "30" }));
                    var closed = await Endpoint.SendAsync(dataRoot, new(CliProtocol.Version, "project.close", [], new Dictionary<string, string> { ["discard"] = "true" }));
                    if (closed.Exit == CliExit.NoInstance || closed.Data?["app_closing"]?.GetValue<bool>() == true) break;
                    if (!closed.Ok && closed.Exit != CliExit.Busy) break;
                }
                if (!(await Instance.StopAsync(dataRoot)).Ok) Instance.KillStarted(dataRoot);
                TryDelete(dataRoot);
            }
        }
        result["ok"] = ok;
        result["steps"] = steps;
        return result;
    }

    /// <summary>$names in the string values of <paramref name="node"/> (keys and numbers stay as written).</summary>
    internal static JsonNode? SubstituteValues(JsonNode? node, Dictionary<string, string> variables)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var key in o.Select(p => p.Key).ToArray()) o[key] = SubstituteValues(o[key]?.DeepClone(), variables);
                return o;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++) a[i] = SubstituteValues(a[i]?.DeepClone(), variables);
                return a;
            case JsonValue v when v.TryGetValue<string>(out var text):
                return JsonValue.Create(Substitute(text, variables));
            default: return node;
        }
    }

    private static string Substitute(string text, Dictionary<string, string> variables) =>
        VariablePattern().Replace(text, m => variables.TryGetValue(m.Groups[1].Value, out var value) ? value : m.Value);

    [GeneratedRegex(@"\$([A-Za-z_][A-Za-z0-9_]*)")]
    private static partial Regex VariablePattern();

    internal static JsonNode? Select(JsonNode? root, string path)
    {
        var node = root;
        foreach (var part in path.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var name = part; var bracket = part.IndexOf('[');
            if (bracket >= 0) name = part[..bracket];
            if (name.Length > 0) node = node is JsonObject o && o.TryGetPropertyValue(name, out var child) ? child : null;
            foreach (Match index in IndexPattern().Matches(part))
                node = node is JsonArray a && int.Parse(index.Groups[1].Value, CultureInfo.InvariantCulture) is var i && i < a.Count ? a[i] : null;
            if (node is null) return null;
        }
        return node;
    }

    [GeneratedRegex(@"\[(\d+)\]")]
    private static partial Regex IndexPattern();

    internal static List<string> Check(JsonObject? expect, CliReply reply)
    {
        var failures = new List<string>();
        var exit = expect?["exit_code"] is JsonValue e && e.TryGetValue<int>(out var code) ? code : CliExit.Ok;
        if (reply.Exit != exit) failures.Add("exit " + reply.Exit + " (expected " + exit + ")" + (reply.Error is { } err ? ": " + err.Code + " " + err.Reason + " " + err.Message : ""));
        foreach (var (key, wanted) in expect ?? [])
        {
            if (key == "exit_code") continue;
            var root = key.StartsWith("error.", StringComparison.Ordinal) ? JsonSerializer.SerializeToNode(reply.Error, CliProtocol.JsonOptions) : reply.Data;
            var actual = Select(root, key.StartsWith("error.", StringComparison.Ordinal) ? key[6..] : key);
            if (wanted is JsonObject conditions)
                foreach (var (op, operand) in conditions)
                {
                    if (!Compare(actual, op, operand)) failures.Add(key + " " + op + " " + operand?.ToJsonString() + ": got " + (actual?.ToJsonString() ?? "nothing"));
                }
            else if (!Compare(actual, "==", wanted)) failures.Add(key + ": got " + (actual?.ToJsonString() ?? "nothing") + ", expected " + wanted?.ToJsonString());
        }
        return failures;
    }

    private static bool Compare(JsonNode? actual, string op, JsonNode? operand)
    {
        static double? Number(JsonNode? n) => n is JsonValue v && (v.TryGetValue<double>(out var d) || v.TryGetValue<string>(out var s)
            && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) ? d : null;
        static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : n?.ToJsonString();
        switch (op)
        {
            case "exists": return (actual is not null) == (operand?.GetValue<bool>() ?? true);
            case "contains": return Text(actual)?.Contains(Text(operand) ?? "", StringComparison.Ordinal) == true;
            case "==" or "!=":
                var same = Number(actual) is { } a && Number(operand) is { } b ? Math.Abs(a - b) < 1e-9 : Text(actual) == Text(operand);
                return op == "==" ? same : !same;
            case ">" or ">=" or "<" or "<=":
                if (Number(actual) is not { } x || Number(operand) is not { } y) return false;
                return op switch { ">" => x > y, ">=" => x >= y, "<" => x < y, _ => x <= y };
            default: return false;
        }
    }

    private static void TryDelete(string directory)
    {
        for (var i = 0; i < 10; i++)
        {
            try { if (Directory.Exists(directory)) Directory.Delete(directory, true); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Thread.Sleep(500); }
        }
    }
}
