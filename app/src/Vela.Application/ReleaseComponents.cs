using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
namespace Vela.Application;

/// <summary>The product version plus the components of a packaged version (the public packages: the SliceCore engine commit), under the same keys as the release record's
/// machine comment. Source "release.json" in a packaged build; otherwise "deployment": read from the deployed SDK manifests and
/// the assembly's source commit, with null for whatever is not there.</summary>
public sealed record ReleaseComponents(string Version, string? CSharpCommit, string? NativeCommit, string? Core, string? Deps, string? Resources,
    string? CoreManifestSha256, string? DepsManifestSha256, string? ResourcesManifestSha256, string Source, string? EngineCommit = null)
{
    private static readonly Lazy<ReleaseComponents> current = new(() => From(ProductRelease.DeploymentDirectory, ProductRelease.Current));
    private static readonly Regex SourceCommit = new(@"\+([0-9a-f]{40})", RegexOptions.CultureInvariant);

    public static ReleaseComponents Current => current.Value;

    public static ReleaseComponents From(string deployment, ProductRelease? release)
    {
        if (release is not null)
            return new(release.Version, release.CSharpCommit, release.NativeCommit, release.Core, release.Deps, release.Resources,
                release.CoreManifestSha256, release.DepsManifestSha256, release.ResourcesManifestSha256, "release.json", release.EngineCommit);
        var sdk = Path.Combine(deployment, "native", "orca-sdk");
        var (core, coreSha) = Manifest(Path.Combine(sdk, "core-manifest.json"));
        var (deps, depsSha) = Manifest(Path.Combine(sdk, "deps-manifest.json"));
        var (resources, resourcesSha) = Manifest(Path.Combine(deployment, "resources-manifest.json"));
        var commit = SourceCommit.Match(ProductRelease.AssemblyVersion);
        return new(ProductRelease.DisplayVersion, commit.Success ? commit.Groups[1].Value : null,
            Text(core, "native_commit"), Prefixed("orca-core-", Text(core, "version")), Prefixed("orca-deps-", Text(deps, "id")),
            Prefixed("orca-resources-", Text(resources, "id")), coreSha, depsSha, resourcesSha, "deployment");
    }

    public JsonObject ToJson() => new()
    {
        ["version"] = Version, ["csharp_commit"] = CSharpCommit, ["native_commit"] = NativeCommit,
        ["core"] = Core, ["deps"] = Deps, ["resources"] = Resources,
        ["core_manifest_sha256"] = CoreManifestSha256, ["deps_manifest_sha256"] = DepsManifestSha256,
        ["resources_manifest_sha256"] = ResourcesManifestSha256, ["engine_commit"] = EngineCommit, ["source"] = Source,
    };

    private static (JsonElement? Json, string? Sha) Manifest(string path)
    {
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 16 * 1024 * 1024) return (null, null);
            var bytes = File.ReadAllBytes(path);
            using var document = JsonDocument.Parse(bytes);
            return (document.RootElement.Clone(), Convert.ToHexStringLower(SHA256.HashData(bytes)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return (null, null); }
    }

    private static string? Text(JsonElement? json, string name) =>
        json is { ValueKind: JsonValueKind.Object } value && value.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static string? Prefixed(string prefix, string? id) => id is { Length: > 0 } ? prefix + id : null;
}
