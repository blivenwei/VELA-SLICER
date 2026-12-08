using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;

public sealed record ParameterRejection(string Key, ErrorCode ErrorCode, string? Message);
public sealed record ParameterReapplyResult(IReadOnlyDictionary<string, string> Applied, IReadOnlyList<ParameterRejection> Rejected);

/// <summary>"保留修改" after a preset recomposition (nozzle / flow change): the user's parameter edits (previous configuration
/// vs its preset baseline) are put back on top of the recomposed configuration through the normal parameter-edit path, and
/// native rejections are reported.</summary>
public static class ParameterReapply
{
    /// <summary>Edits to reapply on <paramref name="recomposedJson"/>. Vectors of equal length merge element by element, so only
    /// the elements the user changed overwrite the new preset values. u1tco_* switches are never carried. Keys whose result equals
    /// the recomposed value are dropped.</summary>
    public static IReadOnlyDictionary<string, string> UserEdits(string previousBaselineJson, string previousJson, string recomposedJson)
    {
        using var baseline = JsonDocument.Parse(previousBaselineJson);
        using var previous = JsonDocument.Parse(previousJson);
        using var recomposed = JsonDocument.Parse(recomposedJson);
        var edits = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in previous.RootElement.EnumerateObject())
        {
            var key = property.Name;
            if (key.StartsWith("u1tco_", StringComparison.Ordinal) || property.Value.ValueKind != JsonValueKind.String) continue;
            var user = property.Value.GetString()!;
            if (!baseline.RootElement.TryGetProperty(key, out var preset) || preset.ValueKind != JsonValueKind.String || preset.GetString() == user) continue;
            var target = recomposed.RootElement.TryGetProperty(key, out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
            var merged = Merge(preset.GetString()!, user, target);
            if (merged != target) edits[key] = merged;
        }
        return edits;
    }

    private static string Merge(string preset, string user, string? target)
    {
        if (target is null || user.Contains('"') || target.Contains('"') || !user.Contains(',') && !preset.Contains(',') && !target.Contains(',')) return user;
        var p = ParameterValues.Items(preset); var u = ParameterValues.Items(user); var t = ParameterValues.Items(target);
        if (p.Length != u.Length || u.Length != t.Length) return user;
        for (var i = 0; i < t.Length; i++) if (u[i] != p[i]) t[i] = u[i];
        return string.Join(",", t);
    }

    public static async Task<KernelResult<ParameterReapplyResult>> RunAsync(IReadOnlyDictionary<string, string> edits,
        Func<IReadOnlyDictionary<string, string>, Task<KernelResult>> commit)
    {
        if (edits.Count == 0) return new(ErrorCode.Success, new(edits, []));
        var all = await commit(edits);
        if (all.IsSuccess) return new(ErrorCode.Success, new(edits, []));
        if (!IsRejection(all.ErrorCode)) return new(all.ErrorCode, null, all.Message);
        var applied = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var rejected = new List<ParameterRejection>();
        foreach (var (key, value) in edits)
        {
            var one = await commit(new Dictionary<string, string> { [key] = value });
            if (one.IsSuccess) applied[key] = value;
            else if (IsRejection(one.ErrorCode)) rejected.Add(new(key, one.ErrorCode, one.Message));
            else return new(one.ErrorCode, null, one.Message);
        }
        return new(ErrorCode.Success, new(applied, rejected));
    }

    private static bool IsRejection(ErrorCode code) => code is ErrorCode.ConfigurationInvalid or ErrorCode.InvalidArgument or ErrorCode.Unsupported;
}

public sealed partial class EditorSession
{
    public Task<KernelResult<ParameterReapplyResult>> ReapplyParametersAsync(IReadOnlyDictionary<string, string> edits, CancellationToken ct = default)
        => ParameterReapply.RunAsync(edits, changes => SetParametersAsync(changes, ct));
}
