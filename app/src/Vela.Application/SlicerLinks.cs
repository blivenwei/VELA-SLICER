using System.Text.RegularExpressions;
namespace Vela.Application;

public sealed record SlicerLinkFile(string Url, string Name, string Scheme);

/// <summary>
/// Slicer links, shared by the Home page and the command line:
/// <c>snapmaker-orca|snapmaker_orca|prusaslicer|bambustudio|orcaslicer|cura://open[/]?file=&lt;url&gt;[&amp;name=&lt;name&gt;]</c>
/// or <c>bambustudioopen://&lt;url&gt;</c> (the forms the reference accepts; scheme names ignore case). Only https file addresses are taken.
/// </summary>
public static partial class SlicerLinks
{
    /// <summary>The protocol of the main switch: the Snapmaker U1 "open in slicer" links.</summary>
    public const string OwnScheme = "snapmaker-orca";
    /// <summary>The registry names the main switch registers, the same two the official Snapmaker Orca registers.
    /// <c>Snapmaker_Orca</c> parses as <c>snapmaker_orca</c> (names ignore case).</summary>
    public static readonly IReadOnlyList<string> OwnSchemes = Array.AsReadOnly(new[] { OwnScheme, "Snapmaker_Orca" });
    /// <summary>Other slicers' protocols the user may let this software handle (default off).</summary>
    public static readonly IReadOnlyList<string> OtherSchemes = Array.AsReadOnly(new[] { "bambustudio", "orcaslicer" });
    public const int MaximumLinkCharacters = 8 * 1024;

    [GeneratedRegex(@"^(?:(?<scheme>snapmaker-orca|snapmaker_orca|prusaslicer|bambustudio|orcaslicer|cura)://open/?\?file=|(?<scheme>bambustudioopen)://)(?<rest>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LinkPattern();

    public static SlicerLinkFile? Parse(string? link)
    {
        if (string.IsNullOrEmpty(link) || link.Length > MaximumLinkCharacters) return null;
        var match = LinkPattern().Match(link);
        if (!match.Success) return null;
        var rest = match.Groups["rest"].Value;
        var name = "";
        try
        {
            var cut = rest.IndexOf("&name=", StringComparison.Ordinal);
            if (cut >= 0) { name = Uri.UnescapeDataString(rest[(cut + 6)..]); rest = rest[..cut]; }
            var url = Uri.UnescapeDataString(rest);
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return null;
            if (name.Length == 0) name = Path.GetFileName(uri.LocalPath);
            return new(uri.AbsoluteUri, name, match.Groups["scheme"].Value.ToLowerInvariant());
        }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException) { return null; }
    }

    /// <summary>A link the system may hand to this program: one of <see cref="OwnSchemes"/> or <see cref="OtherSchemes"/> (which
    /// really reach it is decided by the registry); null for anything else.</summary>
    public static SlicerLinkFile? ParseCommandLine(string? link) =>
        Parse(link) is { } file && OwnSchemes.Concat(OtherSchemes).Contains(file.Scheme, StringComparer.OrdinalIgnoreCase) ? file : null;
}
