using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace Vela.Application;

/// <summary>Product version of a packaged build (C# commit, orca-core, orca-deps, orca-resources with their manifest SHA-256),
/// written as release.json next to the desktop by scripts/package-internal.ps1. A development build has none.</summary>
public sealed record ProductRelease(string Version, string CSharpCommit, string NativeCommit, string Core, string Deps, string Resources,
    string CoreManifestSha256, string DepsManifestSha256, string ResourcesManifestSha256, string PackagedUtc)
{
    public const string FileName = "release.json";
    public const string Schema = "u1tco.release/1";
    private static readonly Regex VersionPattern = new(@"^(0\.\d+\.\d+-(alpha|beta|rc)\.\d+|\d+\.\d+\.\d+)$", RegexOptions.CultureInvariant);
    private static readonly Regex Sha256 = new("^[0-9a-f]{64}$", RegexOptions.CultureInvariant);
    private static readonly Regex Commit = new("^[0-9a-f]{40}$", RegexOptions.CultureInvariant);
    private static readonly Lazy<ProductRelease?> current = new(() => TryRead(DeploymentDirectory));

    public static string DeploymentDirectory => Environment.GetEnvironmentVariable("VELA_DEPLOYMENT_DIR") is { Length: > 0 } configured
        ? Path.GetFullPath(configured) : AppContext.BaseDirectory;

    public static ProductRelease? Current => current.Value;

    public static string DisplayVersion => Current?.Version ?? "dev " + AssemblyVersion;

    public static string AssemblyVersion
    {
        get
        {
            var assembly = Assembly.GetEntryAssembly() ?? typeof(ProductRelease).Assembly;
            return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? assembly.GetName().Version?.ToString() ?? "unknown";
        }
    }

    public static ProductRelease? TryRead(string directory)
    {
        try
        {
            var path = Path.Combine(directory, FileName);
            if (!File.Exists(path) || new FileInfo(path).Length > 64 * 1024) return null;
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            return Parse(document.RootElement);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    public static ProductRelease? Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || Text(root, "schema") != Schema) return null;
        var release = new ProductRelease(Text(root, "version") ?? "", Text(root, "csharp_commit") ?? "", Text(root, "native_commit") ?? "",
            Text(root, "core") ?? "", Text(root, "deps") ?? "", Text(root, "resources") ?? "",
            Text(root, "core_manifest_sha256") ?? "", Text(root, "deps_manifest_sha256") ?? "", Text(root, "resources_manifest_sha256") ?? "",
            Text(root, "packaged_utc") ?? "");
        var valid = VersionPattern.IsMatch(release.Version) && Commit.IsMatch(release.CSharpCommit) && Commit.IsMatch(release.NativeCommit)
            && release.Core.StartsWith("orca-core-", StringComparison.Ordinal) && release.Deps.StartsWith("orca-deps-", StringComparison.Ordinal)
            && release.Resources.StartsWith("orca-resources-", StringComparison.Ordinal)
            && Sha256.IsMatch(release.CoreManifestSha256) && Sha256.IsMatch(release.DepsManifestSha256) && Sha256.IsMatch(release.ResourcesManifestSha256);
        return valid ? release : null;
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public string Describe() => string.Join(Environment.NewLine,
        ProductBrand.DisplayName + " " + Version,
        "C# " + CSharpCommit,
        Core + " (native " + NativeCommit + ")",
        Deps,
        Resources,
        "core manifest " + CoreManifestSha256,
        "deps manifest " + DepsManifestSha256,
        "resources manifest " + ResourcesManifestSha256,
        "packaged " + PackagedUtc);
}
