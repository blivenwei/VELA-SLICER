using System.Text.Json;
namespace Vela.Contracts;

/// <summary>Worker "project-repair-volumes": the edit binding and the targets [{objectId, instanceId, volumeId}] (entity ids;
/// instanceId 0 = every instance, volumeId 0 = the whole object).</summary>
public sealed record ProjectRepairVolumesInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision, long ExpectedSceneRevision,
    long PublishedSceneRevision, JsonElement Targets);

/// <summary>One object (or part) the repair could not fix, with the reason.</summary>
public sealed record RepairFailure(string Name, string Reason);

/// <summary>What a repair did: the repaired object (or part) names, the failures, notices (paint may be misplaced) and whether any
/// mesh changed.</summary>
public sealed record RepairOutcome(IReadOnlyList<string> Repaired, IReadOnlyList<RepairFailure> Failed, IReadOnlyList<string> Notices, bool Changed)
{
    public static RepairOutcome None { get; } = new([], [], [], false);
}

/// <summary>"Fix model": the engine repairs the meshes with the Windows 3D printing repair service (Windows.Graphics.Printing3D).
/// Model mode "model-repair-volumes" {targets [{object, instance, volume}] (scene summary indices, -1 = all), ownedPath} answers
/// {sceneValidation, changed, repaired, failed [{name, reason}], notices}; complete projects use <see cref="ProjectCommand"/> and
/// carry the same four in workflowReport. Accepted and cancellable; one undo step; a cancel changes nothing. Off Windows 10 the
/// engine answers Unsupported "Only Windows 10 is supported.".</summary>
public static class ModelRepairProtocol
{
    public const string Command = "model-repair-volumes";
    public const string ProjectCommand = "project-repair-volumes";
    public const int MaximumTargets = 4096;

    public static RepairOutcome Outcome(JsonElement? data)
    {
        if (data is not { ValueKind: JsonValueKind.Object } d) return RepairOutcome.None;
        if (d.TryGetProperty("workflowReport", out var report) && report.ValueKind == JsonValueKind.Object) d = report;
        static IReadOnlyList<string> Strings(JsonElement o, string name) =>
            o.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? [.. a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)] : [];
        IReadOnlyList<RepairFailure> failed = d.TryGetProperty("failed", out var f) && f.ValueKind == JsonValueKind.Array
            ? [.. f.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object
                    && x.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && x.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String)
                .Select(x => new RepairFailure(x.GetProperty("name").GetString()!, x.GetProperty("reason").GetString()!))]
            : [];
        return new(Strings(d, "repaired"), failed, Strings(d, "notices"), d.TryGetProperty("changed", out var c) && c.ValueKind == JsonValueKind.True);
    }
}
