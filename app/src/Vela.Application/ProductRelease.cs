using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace Vela.Application;

/// <summary>Product version of a packaged build, written as release.json next to the desktop. Two writers:
/// <list type="bullet">
/// <item>schema <see cref="Schema"/> ("u1tco.release/1"): the internal packages of scripts/package-internal.ps1, with the libslic3r
/// components (C# commit, orca-core, orca-deps, orca-resources and their manifest SHA-256), all required;</item>
/// <item>schema <see cref="PublicSchema"/> ("vela.release/2"): the public Windows packages (installer and portable zip) of
/// packaging/build-packages.ps1 in the open-source tree, with the version, the SliceCore engine commit, the app commit when the
/// build had one, and the packaging time (owner 12-14: the public 1.0.0 packages showed "dev 1.0.0+…" in "About").</item>
/// </list>
/// A development build (source build, dev deployment) has none and shows "dev " + its assembly version.</summary>
public sealed record ProductRelease(string Version, string? CSharpCommit, string? NativeCommit, string? Core, string? Deps, string? Resources,
    string? CoreManifestSha256, string? DepsManifestSha256, string? ResourcesManifestSha256, string PackagedUtc, string? EngineCommit = null)
{
    public const string FileName = "release.json";
    public const string Schema = "u1tco.release/1";
    public const string PublicSchema = "vela.release/2";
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

    /// <summary>True for an internal libslic3r package record (orca-core/deps/resources present).</summary>
    public bool HasNativeComponents => Core is not null;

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
        if (root.ValueKind != JsonValueKind.Object) return null;
        return Text(root, "schema") switch
        {
            Schema => ParseInternal(root),
            PublicSchema => ParsePublic(root),
            _ => null,
        };
    }

    private static ProductRelease? ParseInternal(JsonElement root)
    {
        var release = new ProductRelease(Text(root, "version") ?? "", Text(root, "csharp_commit") ?? "", Text(root, "native_commit") ?? "",
            Text(root, "core") ?? "", Text(root, "deps") ?? "", Text(root, "resources") ?? "",
            Text(root, "core_manifest_sha256") ?? "", Text(root, "deps_manifest_sha256") ?? "", Text(root, "resources_manifest_sha256") ?? "",
            Text(root, "packaged_utc") ?? "");
        var valid = VersionPattern.IsMatch(release.Version) && Commit.IsMatch(release.CSharpCommit!) && Commit.IsMatch(release.NativeCommit!)
            && release.Core!.StartsWith("orca-core-", StringComparison.Ordinal) && release.Deps!.StartsWith("orca-deps-", StringComparison.Ordinal)
            && release.Resources!.StartsWith("orca-resources-", StringComparison.Ordinal)
            && Sha256.IsMatch(release.CoreManifestSha256!) && Sha256.IsMatch(release.DepsManifestSha256!) && Sha256.IsMatch(release.ResourcesManifestSha256!);
        return valid ? release : null;
    }

    /// <summary>Version and engine commit required; the app commit is optional (a snapshot built without git history has none) but,
    /// when present, a full commit.</summary>
    private static ProductRelease? ParsePublic(JsonElement root)
    {
        var version = Text(root, "version") ?? "";
        var engine = Text(root, "engine_commit") ?? "";
        var app = Text(root, "app_commit");
        if (!VersionPattern.IsMatch(version) || !Commit.IsMatch(engine) || (app is not null && !Commit.IsMatch(app))) return null;
        return new ProductRelease(version, app, null, null, null, null, null, null, null, Text(root, "packaged_utc") ?? "", engine);
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public string Describe() => string.Join(Environment.NewLine, new[]
    {
        ProductBrand.DisplayName + " " + Version,
        CSharpCommit is null ? null : "C# " + CSharpCommit,
        EngineCommit is null ? null : "SliceCore " + EngineCommit,
        Core is null ? null : Core + " (native " + NativeCommit + ")",
        Deps,
        Resources,
        CoreManifestSha256 is null ? null : "core manifest " + CoreManifestSha256,
        DepsManifestSha256 is null ? null : "deps manifest " + DepsManifestSha256,
        ResourcesManifestSha256 is null ? null : "resources manifest " + ResourcesManifestSha256,
        "packaged " + PackagedUtc,
    }.Where(line => line is not null));
}
