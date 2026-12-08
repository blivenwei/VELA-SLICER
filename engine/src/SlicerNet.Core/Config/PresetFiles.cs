using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Config;

/// <summary>
/// A vendor index's printer model (<c>machine_model_list</c> entry): <c>name</c>, <c>model_id</c> and <c>default_materials</c>.
/// Used for a printer's default filament slots when none of its own <c>default_filament_profile</c> is compatible.
/// </summary>
public sealed record VendorModel(string Name, string ModelId, IReadOnlyList<string> DefaultMaterials)
{
    /// <summary>The <c>machine_model_list</c> entry's <c>name</c> (Lix <c>PrinterModel::id</c>); the model file's own name when the
    /// entry has none.</summary>
    public string ListName { get; init; } = Name;

    /// <summary>The model file's <c>nozzle_diameter</c> split by <c>unescape_strings_cstyle</c>, duplicates dropped (Lix
    /// <c>PrinterModel::variants</c>).</summary>
    public IReadOnlyList<string> NozzleDiameters { get; init; } = [];

    /// <summary>The model file's <c>default_materials</c> as Lix keeps it: unescaped, sorted, no duplicates, a leading empty item dropped.</summary>
    public IReadOnlyList<string> GuideMaterials { get; init; } = [];
}

/// <summary>One vendor's files: the preset sources in list order and the printer models of its index.</summary>
public sealed record VendorFiles(string Vendor, IReadOnlyList<PresetSource> Sources, IReadOnlyList<VendorModel> Models);

/// <summary>
/// Reads a profiles tree: every vendor index <c>&lt;vendor&gt;.json</c> at the root with a <c>&lt;vendor&gt;/</c> subdirectory; the
/// files its three lists name are loaded,
/// other <c>.json</c> files are passed as unlisted (recorded, not loaded). The CLI reads the whole tree (<see cref="Load"/>); the
/// Worker reads one vendor (<see cref="LoadVendor"/>).
/// </summary>
public static class PresetFiles
{
    private static readonly (string List, string Dir, PresetCategory Category)[] Lists =
    [
        ("machine_list", "machine", PresetCategory.Machine),
        ("process_list", "process", PresetCategory.Process),
        ("filament_list", "filament", PresetCategory.Filament),
    ];

    /// <summary>The tree's sources in (vendor, list, index) order; throws <see cref="IOException"/> when the root or an index cannot be read.</summary>
    public static List<PresetSource> Load(string root)
    {
        var sources = new List<PresetSource>();
        string[] indexes = Directory.GetFiles(root, "*.json", SearchOption.TopDirectoryOnly);
        StableSort.Sort(indexes.AsSpan(), StringComparer.Ordinal);
        foreach (string index in indexes)
        {
            string vendorDir = Path.Combine(root, Path.GetFileNameWithoutExtension(index));
            if (Directory.Exists(vendorDir))
            {
                ReadVendor(root, index, vendorDir, sources, null);
            }
        }

        return sources;
    }

    /// <summary>
    /// One vendor (<c>&lt;root&gt;/&lt;vendor&gt;.json</c> and <c>&lt;root&gt;/&lt;vendor&gt;/</c>); null when the index does not exist.
    /// Throws <see cref="IOException"/> when the index or a listed file cannot be read. Source paths are relative to <paramref name="root"/>.
    /// </summary>
    public static VendorFiles? LoadVendor(string root, string vendor)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(vendor);
        string index = Path.Combine(root, vendor + ".json");
        if (!File.Exists(index))
        {
            return null;
        }

        var sources = new List<PresetSource>();
        var models = new List<VendorModel>();
        string vendorDir = Path.Combine(root, vendor);
        ReadVendor(root, index, vendorDir, sources, models);
        return new VendorFiles(vendor, sources, models);
    }

    private static void ReadVendor(string root, string index, string vendorDir, List<PresetSource> sources, List<VendorModel>? models)
    {
        var listed = new HashSet<string>(StringComparer.Ordinal);
        using (JsonDocument doc = Parse(File.ReadAllBytes(index), index, "vendor index"))
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new IOException("vendor index is not a JSON object: " + Path.GetFileName(index));
            }

            foreach ((string list, _, PresetCategory category) in Lists)
            {
                foreach (string path in ListedPaths(doc.RootElement, list, vendorDir))
                {
                    if (listed.Add(path))
                    {
                        sources.Add(new PresetSource(category, Path.GetRelativePath(root, path), File.ReadAllBytes(path), true));
                    }
                }
            }

            if (models is not null)
            {
                foreach ((string? listName, string path) in ListedEntries(doc.RootElement, "machine_model_list", vendorDir))
                {
                    if (ReadModel(path) is { } m)
                    {
                        models.Add(listName is { Length: > 0 } ? m with { ListName = listName } : m);
                    }
                }
            }
        }

        foreach ((_, string dir, PresetCategory category) in Lists)
        {
            string sub = Path.Combine(vendorDir, dir);
            if (!Directory.Exists(sub))
            {
                continue;
            }

            string[] files = Directory.GetFiles(sub, "*.json", SearchOption.AllDirectories);
            StableSort.Sort(files.AsSpan(), StringComparer.Ordinal);
            foreach (string f in files)
            {
                string full = Path.GetFullPath(f);
                if (!listed.Contains(full))
                {
                    sources.Add(new PresetSource(category, Path.GetRelativePath(root, full), [], false));
                }
            }
        }
    }

    private static IEnumerable<(string? Name, string Path)> ListedEntries(JsonElement index, string list, string vendorDir)
    {
        if (!index.TryGetProperty(list, out JsonElement items) || items.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (JsonElement item in items.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("sub_path", out JsonElement sub)
                && sub.ValueKind == JsonValueKind.String && sub.GetString() is { Length: > 0 } rel)
            {
                yield return (Str(item, "name"), Path.GetFullPath(Path.Combine(vendorDir, rel)));
            }
        }
    }

    private static IEnumerable<string> ListedPaths(JsonElement index, string list, string vendorDir)
    {
        if (!index.TryGetProperty(list, out JsonElement items) || items.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        foreach (JsonElement item in items.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("sub_path", out JsonElement sub)
                && sub.ValueKind == JsonValueKind.String && sub.GetString() is { Length: > 0 } rel)
            {
                yield return Path.GetFullPath(Path.Combine(vendorDir, rel));
            }
        }
    }

    /// <summary>A printer model file; a model file that is not a JSON object or has no name is skipped (the original skips it too).</summary>
    private static VendorModel? ReadModel(string path)
    {
        using JsonDocument doc = Parse(File.ReadAllBytes(path), path, "printer model");
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || Str(root, "name") is not { Length: > 0 } name)
        {
            return null;
        }

        var materials = new List<string>();
        foreach (string m in (Str(root, "default_materials") ?? string.Empty).Split(';'))
        {
            if (m.Trim() is { Length: > 0 } t)
            {
                materials.Add(t);
            }
        }

        var nozzles = new List<string>();
        foreach (string n in ProjectPresetLoad.UnescapeStrings(Str(root, "nozzle_diameter") ?? string.Empty))
        {
            if (!nozzles.Contains(n))
            {
                nozzles.Add(n);
            }
        }

        return new VendorModel(name, Str(root, "model_id") ?? string.Empty, materials)
        {
            NozzleDiameters = nozzles,
            GuideMaterials = GuideMaterialsOf(Str(root, "default_materials") ?? string.Empty),
        };
    }

    private static List<string> GuideMaterialsOf(string text)
    {
        string[] sorted = [.. ProjectPresetLoad.UnescapeStrings(text)];
        StableSort.Sort(sorted.AsSpan(), StringComparer.Ordinal);
        var list = new List<string>(sorted);
        for (int i = list.Count - 1; i > 0; i--)
        {
            if (string.Equals(list[i], list[i - 1], StringComparison.Ordinal))
            {
                list.RemoveAt(i);
            }
        }

        if (list.Count > 0 && list[0].Length == 0)
        {
            list.RemoveAt(0);
        }

        return list;
    }

    private static string? Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out JsonElement e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null;

    private static JsonDocument Parse(byte[] bytes, string path, string what)
    {
        ReadOnlyMemory<byte> m = bytes;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            m = m[3..];
        }

        try
        {
            return JsonDocument.Parse(m);
        }
        catch (JsonException e)
        {
            throw new IOException(what + " is not valid JSON: " + Path.GetFileName(path), e);
        }
    }
}
