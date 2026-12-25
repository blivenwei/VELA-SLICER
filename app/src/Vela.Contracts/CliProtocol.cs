using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
namespace Vela.Contracts;

/// <summary>The `slicer-cli` command line and the app's command endpoint. One request frame and one reply frame per connection
/// (UTF-8 JSON, one line each), on a current-user named pipe <c>vela-ctl-</c> + the UI host digest.</summary>
public static class CliProtocol
{
    public const int Version = 1;
    public const string EndpointPrefix = "vela-ctl-";
    /// <summary>"1" / "0" forces the command endpoint on / off for this run; otherwise the preference app.cli_disabled decides (on by
    /// default).</summary>
    public const string EnableVariable = "SLICER_CLI";
    public const int MaximumFrameCharacters = 1 << 20;
    /// <summary>Written into a data root by <c>slicer-cli instance start</c>: that instance is an isolated test instance.</summary>
    public const string StartedMarkerFile = "vela-cli-started.json";
    /// <summary>"1": the process is a test instance (docs/test-hooks.md). <c>slicer-cli instance start</c> sets it for the app it
    /// starts.</summary>
    public const string NoActivateVariable = "VELA_TEST_NO_ACTIVATE";
    /// <summary>"1" together with <see cref="NoActivateVariable"/>: the test instance may reach real printers
    /// (<c>slicer-cli instance start --real-printer</c>). Without it a test instance does not (D-AUT-001 20.7).</summary>
    public const string RealPrinterVariable = "VELA_TEST_REAL_PRINTER";
    /// <summary>Set by <c>slicer-cli instance start</c> to a file in the new data root (<see cref="StartFailureFile"/>). A test
    /// instance (VELA_TEST_NO_ACTIVATE=1) that fails before its windows exist appends there what it writes to stderr about the
    /// failure, and <c>instance start</c> reports that text: it has no pipe to the app's stderr, because the app is started
    /// through the shell so that it inherits none of slicer-cli's handles. Any other process ignores the variable.</summary>
    public const string StartFailureFileVariable = "VELA_TEST_START_FAILURE_FILE";
    public const string StartFailureFile = "vela-cli-start-failure.txt";
    /// <summary>The file's encoding on both ends: UTF-8 without a mark (the lines carry texts in the system language).</summary>
    public static readonly System.Text.Encoding StartFailureEncoding = new System.Text.UTF8Encoding(false);
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>The value of a flag: "true" (what the bare flag carries) and "false", in any letter case (PowerShell writes
    /// <c>=False</c> for <c>--flag=$false</c>). Null for every other value: it is refused (<see cref="FlagUsage"/>), never taken for a
    /// yes.</summary>
    public static bool? FlagValue(string value) =>
        value.Equals("true", StringComparison.OrdinalIgnoreCase) ? true : value.Equals("false", StringComparison.OrdinalIgnoreCase) ? false : null;
    public static string FlagUsage(string name, string value) =>
        "--" + name + " takes true or false, not \"" + value + "\": the bare flag or =true means yes, =false or no flag means no.";
}

/// <summary>A command: <c>group.name</c>, positional words in order, and <c>--key value</c> options (flags carry "true").</summary>
public sealed record CliRequest(int V, string Command, IReadOnlyList<string> Positional, IReadOnlyDictionary<string, string> Options);

/// <summary>Exit codes.</summary>
public static class CliExit
{
    public const int Ok = 0, Usage = 1, Busy = 2, NoInstance = 3, Failed = 4, Refused = 5, Expectation = 6;
}

/// <summary><paramref name="Code"/> is the app ErrorCode name; <paramref name="Reason"/> names a command-line situation such as
/// <c>busy</c>, <c>blocked_by_dialog</c>, <c>needs_answer</c>, <c>session_closed</c>.</summary>
public sealed record CliError(string Code, string? Reason, string? Message, JsonNode? Detail = null);

public sealed record CliReply(int V, bool Ok, int Exit, JsonNode? Data, CliError? Error)
{
    public static CliReply Success(JsonNode? data) => new(CliProtocol.Version, true, CliExit.Ok, data, null);
    public static CliReply Failure(int exit, ErrorCode code, string? reason, string? message, JsonNode? detail = null) =>
        new(CliProtocol.Version, false, exit, null, new(code.ToString(), reason, message, detail));
}
