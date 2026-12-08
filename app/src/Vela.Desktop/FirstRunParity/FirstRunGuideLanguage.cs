namespace Vela.Desktop.FirstRunParity;

public static class FirstRunGuideLanguage
{
    private static readonly IReadOnlyDictionary<string, string> WebCodes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["ca"] = "ca_ES", ["es"] = "es_ES", ["it"] = "it_IT", ["de"] = "de_DE",
        ["cs"] = "cs_CZ", ["fr"] = "fr_FR", ["ru"] = "ru_RU", ["ko"] = "ko_KR",
        ["tr"] = "tr_TR", ["pl"] = "pl_PL", ["lt"] = "lt_LT"
    };
    public static string Resolve(string canonicalCode, IReadOnlyCollection<string> deployedGuideCodes)
    {
        ArgumentNullException.ThrowIfNull(canonicalCode);
        ArgumentNullException.ThrowIfNull(deployedGuideCodes);
        if (deployedGuideCodes.Contains(canonicalCode, StringComparer.Ordinal)) return canonicalCode;
        if (WebCodes.TryGetValue(canonicalCode, out var webCode)
            && deployedGuideCodes.Contains(webCode, StringComparer.Ordinal)) return webCode;
        // Matches TranslatePage's absent-table behavior. Never invent an undeployed translation.
        if (!deployedGuideCodes.Contains("en", StringComparer.Ordinal))
            throw new InvalidDataException("Guide English table is missing.");
        return "en";
    }
}
