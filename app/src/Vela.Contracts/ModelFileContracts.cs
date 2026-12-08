using System.Text.Json;
namespace Vela.Contracts;

/// <summary>Worker "project-export-stl": the authority binding (read-only), the targets [{objectId, instanceId}] (entity ids;
/// instanceId 0 = every instance), one output per target when <paramref name="Each"/>, else one.</summary>
public sealed record ProjectExportStlInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision, JsonElement Targets, bool Each,
    string[] Outputs);

/// <summary>Worker "project-reload-volumes": the edit binding, the files [{path (the app's copy), sourceFile (the user's file)}], the
/// reload targets and the replacements [{objectId, volumeId, file}] (entity ids, file = index in files).</summary>
public sealed record ProjectReloadVolumesInput(Guid SessionId, Guid AuthorityId, ulong ExpectedNativeRevision, long ExpectedSceneRevision,
    long PublishedSceneRevision, JsonElement Files, JsonElement Targets, JsonElement Replacements);

/// <summary>What a replace / reload did: parts it could not match, files with more than one volume, notices, and whether any part changed.</summary>
public sealed record ReloadOutcome(IReadOnlyList<string> Failed, IReadOnlyList<string> MultiVolume, IReadOnlyList<string> Notices, bool Changed)
{
    public static ReloadOutcome None { get; } = new([], [], [], false);
}

/// <summary>Model files. Model mode "model-export-stl" {targets [{object, instance}] (scene summary indices, instance -1 = every
/// instance), each, outputs} writes binary STL files and answers {notices}; complete projects use "project-export-stl". Both are
/// read-only, accepted and cancellable. An engine that serves them also takes "sourceFile" (the user's own path) on import,
/// append-model, project-open and project-append.</summary>
public static class ModelFileProtocol
{
    public const string ExportStlCommand = "model-export-stl";
    public const string ProjectExportStlCommand = "project-export-stl";
    public const int MaximumTargets = 4096;

    /// <summary>"Replace with STL", "Reload from disk", "Reload All": model mode {files, targets, replacements [{object, volume, file}],
    /// ownedPath} answers {sceneValidation, changed, failed, multiVolume, notices}; complete projects use
    /// <see cref="ProjectReloadVolumesCommand"/> and carry the same four in workflowReport. Accepted and cancellable; one undo step.</summary>
    public const string ReloadVolumesCommand = "model-reload-volumes";
    public const string ProjectReloadVolumesCommand = "project-reload-volumes";
    public const int MaximumFiles = 256;

    public static ReloadOutcome Reload(JsonElement? data)
    {
        if (data is not { ValueKind: JsonValueKind.Object } d) return ReloadOutcome.None;
        if (d.TryGetProperty("workflowReport", out var report) && report.ValueKind == JsonValueKind.Object) d = report;
        static IReadOnlyList<string> List(JsonElement o, string name) =>
            o.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? [.. a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)] : [];
        return new(List(d, "failed"), List(d, "multiVolume"), List(d, "notices"), d.TryGetProperty("changed", out var c) && c.ValueKind == JsonValueKind.True);
    }

    /// <summary>The engine's notices of an export reply (one per object whose boolean operation failed).</summary>
    public static IReadOnlyList<string> Notices(JsonElement? data)
    {
        if (data is not { ValueKind: JsonValueKind.Object } d || !d.TryGetProperty("notices", out var notices) || notices.ValueKind != JsonValueKind.Array)
            return [];
        return [.. notices.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.String).Select(n => n.GetString()!)];
    }
}
