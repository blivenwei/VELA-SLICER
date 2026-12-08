using System.Collections.Immutable;
using Vela.Contracts;
using Vela.Contracts.Tco;
using Vela.Contracts.TcoHeaderCandidate;

namespace Vela.Application.Tco;

public enum TcoBlockReason
{
    None,
    NoTcoJob,
    BindingMismatch,
    /// <summary>Switch line present but no TCO_HEADER: the file is incomplete.</summary>
    HeaderMissing,
    /// <summary>TCO_HEADER state is "pending": unvalidated. A later passing validation never lifts this.</summary>
    Unvalidated,
    HeaderInvalid,
    HeaderReportsFail,
    ValidatorError,
    ValidationFailed,
    /// <summary>A rule that is never overridable (X-OVERLAP, X-AIR, X-LANE-PLAN, ...) was reported.</summary>
    NonOverridableRule,
    VersionMismatch,
    /// <summary>The slice itself reported warnings that block printing (SliceWarning.BlocksPrint: toolhead collisions, a collision check that
    /// could not run). Checked before the file validator.</summary>
    BlockingSliceWarning,
}

public sealed record TcoVerdictBinding(Guid JobId, string ContentSha256, long ValidatorVersion, string RulesVersion);

/// <summary>Result of the upload gate. There is no override: when blocked, the only actions are "fall back and re-slice" and "close".</summary>
public sealed record TcoUploadVerdict(TcoBlockReason Reason, string Message, ImmutableArray<TcoValidationFinding> Failures,
    ImmutableArray<string> NonOverridableRules, TcoVerdictBinding? Binding)
{
    public bool Allowed => Reason == TcoBlockReason.None;
    /// <summary>Always false: no "upload anyway". Kept explicit so UI code cannot invent one.</summary>
    public bool OverrideAvailable => false;
    /// <summary>Turning off the B/C switches cannot clear a blocking slice warning (a toolhead collision comes from the geometry), so
    /// it is not offered.</summary>
    public bool CanFallBackAndReslice => !Allowed && Reason != TcoBlockReason.BlockingSliceWarning;
    public ImmutableArray<SliceWarning> BlockingWarnings { get; init; } = ImmutableArray<SliceWarning>.Empty;
    public ImmutableArray<TcoValidationFinding> Warnings { get; init; } = ImmutableArray<TcoValidationFinding>.Empty;
    /// <summary>Warnings whose rule id the Application does not know. Allowed, but the UI must show them.</summary>
    public ImmutableArray<TcoValidationFinding> UnknownRuleWarnings =>
        Warnings.IsDefault ? ImmutableArray<TcoValidationFinding>.Empty : Warnings.Where(w => !TcoUploadGate.IsKnownRule(w.Rule)).ToImmutableArray();

    public static TcoUploadVerdict Block(TcoBlockReason reason, string message, ImmutableArray<TcoValidationFinding> failures = default,
        TcoVerdictBinding? binding = null)
    {
        var f = failures.IsDefault ? ImmutableArray<TcoValidationFinding>.Empty : failures;
        return new(reason, message, f, TcoUploadGate.NonOverridableIn(f.Select(x => x.Rule)), binding);
    }
    public static TcoUploadVerdict Pass(TcoVerdictBinding binding, ImmutableArray<TcoValidationFinding> warnings = default) =>
        new(TcoBlockReason.None, "Validated.", ImmutableArray<TcoValidationFinding>.Empty, ImmutableArray<string>.Empty, binding)
        { Warnings = warnings.IsDefault ? ImmutableArray<TcoValidationFinding>.Empty : warnings };
}

public static class TcoUploadGate
{
    /// <summary>Rules that can never be overridden by any future "upload anyway"; V-A3, V-A4 and X-STRUCT-L are reserved names.</summary>
    public static ImmutableHashSet<string> NonOverridableRules { get; } =
        ImmutableHashSet.Create(StringComparer.Ordinal, "X-OVERLAP", "X-AIR", "X-LANE-PLAN", "V-A3", "V-A4", "X-STRUCT-L");

    /// <summary>SliceCore validator lane-tower families with no original id; never overridable, like the original lane rules.</summary>
    public static ImmutableHashSet<string> SliceCoreNonOverridableFamilies { get; } = ImmutableHashSet.Create(StringComparer.Ordinal, "X-LANE-RESULT");

    /// <summary>Sub-ids such as X-AIR.1 or X-RETRACT.4 belong to the family before the first dot.</summary>
    public static string? FamilyOf(string rule)
    {
        int dot = rule.IndexOf('.');
        if (dot <= 0 || rule[^1] == '.' || rule.Contains("..", StringComparison.Ordinal)) return null;
        foreach (char c in rule) if (c is not (>= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '.')) return null;
        return rule[..dot];
    }

    public static bool IsNonOverridable(string rule) =>
        NonOverridableRules.Contains(rule) || SliceCoreNonOverridableFamilies.Contains(rule)
        || FamilyOf(rule) is { } family && (NonOverridableRules.Contains(family) || SliceCoreNonOverridableFamilies.Contains(family)
            || family == "V-A" && rule.StartsWith("V-A.L", StringComparison.Ordinal));

    /// <summary>Rule ids of tco.validation/1 this Application understands. A failure blocks whatever its rule; an unknown warning is
    /// shown, not blocking.</summary>
    public static ImmutableHashSet<string> KnownRules { get; } =
        ImmutableHashSet.Create(StringComparer.Ordinal, "V-A", "V-B", "V-C", "X-BOUNDS", "X-FLOW", "X-RETRACT", "X-STRUCTURE").Union(NonOverridableRules);

    public static bool IsKnownRule(string? rule) => rule is not null && (KnownRules.Contains(rule) || IsNonOverridable(rule)
        || FamilyOf(rule) is { } family && KnownRules.Contains(family));

    public static ImmutableArray<string> NonOverridableIn(IEnumerable<string?> rules) =>
        rules.Where(r => r is not null && IsNonOverridable(r)).Select(r => r!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToImmutableArray();

    public const int MaximumNamedBlockingWarnings = 5;

    /// <summary>Step 0: the warnings of the slice being sent. Any warning with BlocksPrint refuses upload and printing; yellow warnings never
    /// do. Null when the gate may proceed. The verdict binds the slice job and bytes it was taken for (no validator ran: versions 0 / "").</summary>
    public static TcoUploadVerdict? EvaluateSliceWarnings(IReadOnlyList<SliceWarning>? warnings, Guid jobId, string contentSha256)
    {
        var blocking = SliceWarningColours.Blocking(warnings);
        if (blocking.Count == 0) return null;
        var named = blocking.Select(w => w.Message.Trim()).Distinct(StringComparer.Ordinal).ToList();
        var message = "Printing is blocked by this slice: " + string.Join("; ", named.Take(MaximumNamedBlockingWarnings))
            + (named.Count > MaximumNamedBlockingWarnings ? "; and " + (named.Count - MaximumNamedBlockingWarnings) + " more" : "") + ".";
        return TcoUploadVerdict.Block(TcoBlockReason.BlockingSliceWarning, message, binding: new(jobId, contentSha256, 0, ""))
            with { BlockingWarnings = [.. blocking] };
    }

    /// <summary>Step 2: the file header. Null when the gate may proceed to native validation; <paramref name="headerVersion"/> is set
    /// when a final header was read.</summary>
    public static TcoUploadVerdict? EvaluateHeader(TcoHeaderFileObservation? observation, ErrorCode readCode, bool switchLinePresent,
        out (long ValidatorVersion, string RulesVersion)? headerVersion)
    {
        headerVersion = null;
        if (observation is null) return TcoUploadVerdict.Block(TcoBlockReason.HeaderInvalid, "The file header could not be read: " + readCode);
        if (observation.Assessment == TcoHeaderAssessment.Missing && readCode == ErrorCode.Unsupported)
            return switchLinePresent
                ? TcoUploadVerdict.Block(TcoBlockReason.HeaderMissing, "The file has a u1tco_switches line but no TCO_HEADER; the file is incomplete. Re-slice.")
                : null; // No TCO switches in the file: native validation (step 3) still decides.
        if (observation.Header is not { } header)
            return TcoUploadVerdict.Block(TcoBlockReason.HeaderInvalid, "TCO_HEADER is invalid: " + (observation.Diagnostic ?? observation.Assessment.ToString()));
        if (header.State == "pending" || observation.Assessment == TcoHeaderAssessment.Pending)
            return TcoUploadVerdict.Block(TcoBlockReason.Unvalidated, "TCO_HEADER is pending: the file was never validated. Re-slice.");
        var rules = header.Validation?.FailedRules ?? [];
        if (NonOverridableIn(rules) is { Length: > 0 } critical)
            return TcoUploadVerdict.Block(TcoBlockReason.NonOverridableRule, "The file header reports " + string.Join(", ", critical) + "; no override is available.",
                rules.Select(r => new TcoValidationFinding { Rule = r }).ToImmutableArray());
        if (observation.Assessment == TcoHeaderAssessment.FinalClaimedFail)
            return TcoUploadVerdict.Block(TcoBlockReason.HeaderReportsFail, "The file header reports a failed validation.",
                rules.Select(r => new TcoValidationFinding { Rule = r }).ToImmutableArray());
        if (observation.Assessment != TcoHeaderAssessment.FinalClaimedPass || header.Validation is not { } v)
            return TcoUploadVerdict.Block(TcoBlockReason.HeaderInvalid, "TCO_HEADER is incomplete or inconsistent (" + observation.Assessment + ").");
        if (v.ValidatorVersion < 1) return TcoUploadVerdict.Block(TcoBlockReason.HeaderInvalid, "TCO_HEADER validator_version is missing.");
        headerVersion = (v.ValidatorVersion, v.RulesVersion);
        return null;
    }

    public static TcoUploadVerdict EvaluateReport(TcoValidationReport report, (long ValidatorVersion, string RulesVersion)? headerVersion,
        Guid jobId, string contentSha256)
    {
        var binding = new TcoVerdictBinding(jobId, contentSha256, report.ValidatorVersion, report.RulesVersion);
        var failures = report.Failures;
        if (NonOverridableIn(failures.Select(f => f.Rule)) is { Length: > 0 } critical)
            return TcoUploadVerdict.Block(TcoBlockReason.NonOverridableRule, string.Join(", ", critical) + " blocks output; no override is available.", failures, binding);
        if (!report.Pass || failures.Length != 0 || report.FailureCount is > 0)
            return TcoUploadVerdict.Block(TcoBlockReason.ValidationFailed, "Native validation reports blocking failures.", failures, binding);
        if (headerVersion is { } h && (h.ValidatorVersion != report.ValidatorVersion || h.RulesVersion != report.RulesVersion))
            return TcoUploadVerdict.Block(TcoBlockReason.VersionMismatch,
                $"Header validator {h.ValidatorVersion}/{h.RulesVersion} differs from native {report.ValidatorVersion}/{report.RulesVersion}.", failures, binding);
        return TcoUploadVerdict.Pass(binding, report.Warnings ?? ImmutableArray<TcoValidationFinding>.Empty);
    }

    public static bool SameBinding(TcoVerdictBinding? verdict, Guid jobId, string contentSha256, long validatorVersion, string rulesVersion) =>
        verdict is not null && verdict.JobId == jobId && verdict.ContentSha256 == contentSha256
        && verdict.ValidatorVersion == validatorVersion && verdict.RulesVersion == rulesVersion;
}

/// <summary>Detects the <c>; u1tco_switches = </c> line in the leading comment block, with the block rules of TcoHeaderFileReader.</summary>
public static class TcoSwitchLineProbe
{
    private static ReadOnlySpan<byte> SwitchPrefix => "; u1tco_switches = "u8;

    public static async Task<bool> HasSwitchLineAsync(Stream file, CancellationToken ct)
    {
        file.Position = 0;
        var buffer = new byte[TcoHeaderFileReader.MaximumHeaderBlockBytes];
        int read = 0;
        while (read < buffer.Length)
        {
            int n = await file.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0) break;
            read += n;
        }
        file.Position = 0;
        return Scan(buffer.AsSpan(0, read));
    }

    public static bool Scan(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) data = data[3..];
        while (!data.IsEmpty)
        {
            int nl = data.IndexOf((byte)'\n');
            var line = nl < 0 ? data : data[..nl];
            if (line.Length > 0 && line[^1] == '\r') line = line[..^1];
            if (line.StartsWith(SwitchPrefix)) return true;
            if (line.Trim(" \t"u8).Length != 0 && !line.StartsWith(";"u8)) return false;
            if (nl < 0) break;
            data = data[(nl + 1)..];
        }
        // A block longer than the scan budget is already Invalid in TcoHeaderFileReader (blocked there).
        return false;
    }
}
