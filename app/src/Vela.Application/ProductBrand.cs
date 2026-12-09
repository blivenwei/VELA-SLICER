namespace Vela.Application;

/// <summary>The product name the user sees (window titles, About, splash, tips, executable file details). Not the name written
/// into printer files: G-code and 3MF keep <see cref="Vela.Contracts.SliceSoftware"/> ("Snapmaker Orca") for firmware compatibility.</summary>
public static class ProductBrand
{
    public const string DisplayName = "Vela Slicer.NET";

    /// <summary>Where the source code of this software is published (About, AGPL §13 / §5(d)). The repository is private until release
    /// (owner 12-08); change it here only.</summary>
    public const string SourceCodeUrl = "https://github.com/blivenwei/VELA-SLICER";

    /// <summary>The everyday short name.</summary>
    public const string ShortName = "VELA";

    /// <summary>The original's name as its hints text says it. The base catalogs translate those hints with the name in them and
    /// win over supplements, so the name is swapped after translation (<see cref="Brand"/>).</summary>
    public const string OriginalAppName = "Snapmaker Orca";

    public static string Brand(string text) => text.Replace(OriginalAppName, DisplayName, StringComparison.Ordinal);
}
