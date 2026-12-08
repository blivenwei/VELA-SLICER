using System;

namespace SlicerNet.Core.Config;

/// <summary>The `detail` text of a configuration warning record in warnings.json. A pure function of the record, with input-derived
/// data only; credential values are already redacted when the record is added to <see cref="ConfigDiagnostics"/>.</summary>
public static class ConfigWarningDetail
{
    /// <summary>
    /// "&lt;clause&gt;; key &lt;key&gt;; scope &lt;scope&gt;[&lt;slot&gt;]; &lt;detail&gt;[; value: &lt;value&gt;]". The value comes
    /// last, so any text
    /// it contains cannot be mistaken for another field; it is omitted when the record has none. The only number is the slot (invariant culture).
    /// </summary>
    public static Messages.MessageText Message(ConfigDiagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        return diagnostic.Message ?? throw new InvalidOperationException("internal error: configuration warning " + diagnostic.Code + " without a message table variant (S-MSG-001)");
    }

    /// <summary>True for the two configuration warning codes that warnings.json lists.</summary>
    public static bool IsConfigWarning(ConfigDiagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        return diagnostic.Code is ConfigCodes.Assumed or ConfigCodes.Unparsed;
    }
}
