using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
namespace Vela.Contracts;

/// <summary>The `slicer-cli` command line and the app's command endpoint. One request frame and one reply frame per connection
/// (UTF-8 JSON, one line each), on a current-user named pipe <c>orca-ctl-</c> + the UI host digest.</summary>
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
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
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
