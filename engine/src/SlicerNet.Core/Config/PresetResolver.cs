using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Config;

/// <summary>Preset category = vendor subdirectory.</summary>
public enum PresetCategory
{
    Machine,
    Process,
    Filament,
}

/// <summary>One preset file: category from its subdirectory, the file bytes, and whether the vendor index lists it.</summary>
public sealed record PresetSource(PresetCategory Category, string Path, byte[] Content, bool Listed);

/// <summary>A preset resolved along its inheritance chain.</summary>
public sealed class ResolvedPreset
{
    internal ResolvedPreset(PresetCategory category, string name, bool instantiable, ConfigDocument document, IReadOnlyList<string> chain, IReadOnlyList<string> unsupportedReasons)
    {
        Category = category;
        Name = name;
        Instantiable = instantiable;
        Document = document;
        Chain = chain;
        UnsupportedReasons = unsupportedReasons;
    }

    public PresetCategory Category { get; }

    public string Name { get; }

    /// <summary>`instantiation` is "true".</summary>
    public bool Instantiable { get; }

    /// <summary>Merged configuration keys; meta fields of the preset itself plus inherited ones (`filament_id`).</summary>
    public ConfigDocument Document { get; }

    /// <summary>Names from the root to this preset.</summary>
    public IReadOnlyList<string> Chain { get; }

    /// <summary>Reasons the preset is unsupported (e.g. `include`); empty when none.</summary>
    public IReadOnlyList<string> UnsupportedReasons { get; }

    /// <summary>The preset file's own top-level meta fields (<c>filament_id</c>, <c>inherits</c> …), not inherited (the original CLI
    /// reads <c>filament_id</c> from the file's top level only). Null when not read from a file.</summary>
    internal ConfigDocument? File { get; init; }

    /// <summary>Set on the effective preset of a user preset: its <c>inherits</c> and system parent (null when detached). Saving
    /// writes a user filament as the original's <c>full_fff_config</c> does.</summary>
    internal UserPresetOrigin? UserOrigin { get; init; }

    /// <summary>A top-level meta field of the preset file as text (first element of a vector), or null when the file does not write it.</summary>
    internal string? FileMeta(string field) =>
        File?.GetMeta(field) is { } v ? (v.Shape == ValueShape.Vector ? (v.Elements.Count > 0 ? v.Elements[0] : string.Empty) : v.Text) : null;
}

/// <summary>Where a user preset comes from: its <c>inherits</c> (empty when detached) and the system parent it was merged on (null when detached).</summary>
internal sealed record UserPresetOrigin(string Inherits, ResolvedPreset? Parent);

/// <summary>A preset that cannot be used, with the error code and the preset that caused it.</summary>
public sealed record UnavailablePreset(PresetCategory Category, string Name, string Code, string Culprit);

/// <summary>Result of resolving a preset tree.</summary>
public sealed class PresetTree
{
    private readonly SortedDictionary<string, ResolvedPreset>[] byName;
    private readonly SortedDictionary<string, string>[] oldNames;

    internal PresetTree(
        IReadOnlyList<ResolvedPreset> presets,
        IReadOnlyList<UnavailablePreset> unavailable,
        IReadOnlyList<string> unlisted,
        IReadOnlyList<ConfigDiagnostic> diagnostics,
        SortedDictionary<string, ResolvedPreset>[] byName,
        SortedDictionary<string, string>[] oldNames)
    {
        Presets = presets;
        Unavailable = unavailable;
        UnlistedPaths = unlisted;
        Diagnostics = diagnostics;
        this.byName = byName;
        this.oldNames = oldNames;
    }

    /// <summary>Usable presets ordered by (category, name byte order).</summary>
    public IReadOnlyList<ResolvedPreset> Presets { get; }

    public IReadOnlyList<UnavailablePreset> Unavailable { get; }

    /// <summary>Files not listed in the vendor index: not loaded.</summary>
    public IReadOnlyList<string> UnlistedPaths { get; }

    /// <summary>Diagnostics ordered by (category, preset name, code).</summary>
    public IReadOnlyList<ConfigDiagnostic> Diagnostics { get; }

    /// <summary>
    /// This tree with <paramref name="extra"/> added (user presets): a name the tree already resolves, by name or <c>renamed_from</c>,
    /// keeps the tree's preset (system presets win).
    /// </summary>
    internal PresetTree With(IEnumerable<ResolvedPreset> extra)
    {
        ArgumentNullException.ThrowIfNull(extra);
        var names = new SortedDictionary<string, ResolvedPreset>[byName.Length];
        for (int i = 0; i < byName.Length; i++)
        {
            names[i] = new SortedDictionary<string, ResolvedPreset>(byName[i], StringComparer.Ordinal);
        }

        foreach (ResolvedPreset p in extra)
        {
            if (Find(p.Category, p.Name) is null)
            {
                names[(int)p.Category].TryAdd(p.Name, p);
            }
        }

        var all = new List<ResolvedPreset>();
        foreach (SortedDictionary<string, ResolvedPreset> d in names)
        {
            all.AddRange(d.Values);
        }

        return new PresetTree(all, Unavailable, UnlistedPaths, Diagnostics, names, oldNames);
    }

    /// <summary>Lookup by name, then by `renamed_from`.</summary>
    public ResolvedPreset? Find(PresetCategory category, string name)
    {
        if (byName[(int)category].TryGetValue(name, out ResolvedPreset? p))
        {
            return p;
        }

        return oldNames[(int)category].TryGetValue(name, out string? current) && byName[(int)category].TryGetValue(current, out p) ? p : null;
    }
}

/// <summary>Inheritance resolution. Independent of input and index order.</summary>
public static class PresetResolver
{
    /// <summary>Maximum inheritance depth; the root is level 1.</summary>
    public const int MaxDepth = 64;

    private static readonly string[] CategoryNames = ["machine", "process", "filament"];

    public static PresetTree Resolve(IEnumerable<PresetSource> sources)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var diags = new List<(int Cat, string Name, ConfigDiagnostic D)>();
        var unlisted = new List<string>();
        var nodes = new List<Node>();

        // 1. Parse listed files.
        foreach (PresetSource s in sources)
        {
            if (!s.Listed)
            {
                unlisted.Add(s.Path);
                continue;
            }

            ConfigReadResult r = ConfigJsonFormat.Read(s.Content, JsonDocumentKind.Preset, ParseMode.Import, "preset:" + s.Path);
            int cat = (int)s.Category;
            if (r.Document is null)
            {
                foreach (ConfigDiagnostic d in r.Diagnostics.InOrder)
                {
                    diags.Add((cat, s.Path, d with { Scope = "preset:" + s.Path }));
                }

                continue;
            }

            // 系统预设中的完全悬空墙速度照 Orca 系删去（handle_legacy 废弃键表）：
            // U1 工艺预设沿用 BBL 旧模板写着 50 / 24，在 Orca 里从未生效；参数本身照 Bambu 读。
            ConfigDocument document = r.Document;
            if (document.Contains(GCode.BambuOverhangKeys.TotallySpeed))
            {
                ConfigDocument.Builder vendor = document.ToBuilder();
                vendor.Remove(GCode.BambuOverhangKeys.TotallySpeed);
                document = vendor.Build();
            }

            string? name = MetaText(document, "name");
            if (name is null)
            {
                diags.Add((cat, s.Path, ConfigDiagnostic.Of("E-PRS-JSON.no_name", "S-CFG-001 3.3.3", "name", "preset:" + s.Path, -1, null)));
                continue;
            }

            var node = new Node(cat, name, s.Path, document);
            string scope = "preset:" + name;
            foreach (ConfigDiagnostic d in r.Diagnostics.InOrder)
            {
                diags.Add((cat, name, d with { Scope = scope }));
            }

            string? type = MetaText(document, "type");
            if (!string.Equals(type, CategoryNames[cat], StringComparison.Ordinal))
            {
                node.Fail(ConfigCodes.PresetType, name);
                diags.Add((cat, name, ConfigDiagnostic.Of("E-PRS-TYPE.directory", "S-CFG-001 3.4.3", "type", scope, -1, null, ("type", type ?? string.Empty), ("directory", CategoryNames[cat]))));
            }

            if (document.GetMeta("include") is not null || document.GetMeta("includes") is not null)
            {
                node.Unsupported.Add("include field present (S-CFG-001 3.8.4(e))");
            }

            // A "工程级 / 未定" key in a preset is taken by the preset's category and recorded once per (preset, key); it does not make the
            // preset unsupported.
            foreach (KeyValuePair<string, ConfigValue> kv in document.Entries)
            {
                if (KeyRegistry.Find(kv.Key) is { Category: KeyCategory.ProjectOnly })
                {
                    diags.Add((cat, name, ConfigDiagnostic.Of("W-CFG-ASSUMED.project_key_in_preset", "S-CFG-001 3.1.3", kv.Key, scope, -1, ConfigValueFactory.ToLineText(kv.Key, kv.Value), new Messages.MessageArg("category", CategoryNames[cat]))));
                }
            }

            nodes.Add(node);
        }

        // Deterministic node order: (category, name, path).
        Node[] ordered = nodes.ToArray();
        StableSort.Sort(ordered, Comparer<Node>.Create((a, b) =>
        {
            int c = a.Category.CompareTo(b.Category);
            if (c == 0)
            {
                c = Utf8Order.Instance.Compare(a.Name, b.Name);
            }

            return c != 0 ? c : string.CompareOrdinal(a.Path, b.Path);
        }));

        // Name index and renamed_from: ambiguous names make every involved preset unavailable.
        var current = new SortedDictionary<string, List<Node>>[3];
        var old = new SortedDictionary<string, List<Node>>[3];
        for (int c = 0; c < 3; c++)
        {
            current[c] = new SortedDictionary<string, List<Node>>(StringComparer.Ordinal);
            old[c] = new SortedDictionary<string, List<Node>>(StringComparer.Ordinal);
        }

        foreach (Node n in ordered)
        {
            Add(current[n.Category], n.Name, n);
            foreach (string o in n.OldNames)
            {
                Add(old[n.Category], o, n);
            }
        }

        var ambiguous = new SortedSet<string>[3];
        for (int c = 0; c < 3; c++)
        {
            ambiguous[c] = new SortedSet<string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, List<Node>> kv in current[c])
            {
                if (kv.Value.Count > 1)
                {
                    // 同名预设照原版保留排序靠前的一个，其余作废并出黄色提示（原版 "Found duplicated settings" 后继续）。
                    for (int i = 1; i < kv.Value.Count; i++)
                    {
                        Node n = kv.Value[i];
                        if (n.Error is { Code: ConfigCodes.PresetDuplicateName })
                        {
                            continue;
                        }

                        n.Fail(ConfigCodes.PresetDuplicateName, n.Name);
                        diags.Add((n.Category, n.Name, ConfigDiagnostic.Of("W-CFG-ASSUMED.duplicate_preset", "S-CFG-001 3.4.1", "name", "preset:" + n.Name, -1, null,
                            ("name", kv.Key), ("kept", kv.Value[0].Path))));
                    }

                    kv.Value.RemoveRange(1, kv.Value.Count - 1);
                }
            }

            foreach (KeyValuePair<string, List<Node>> kv in old[c])
            {
                bool clash = current[c].TryGetValue(kv.Key, out List<Node>? owners);
                if (kv.Value.Count > 1 || clash)
                {
                    ambiguous[c].Add(kv.Key);
                    foreach (Node n in kv.Value)
                    {
                        FailDup(n, "E-PRS-DUPNAME.old_name", kv.Key, diags);
                    }

                    if (owners is not null)
                    {
                        foreach (Node n in owners)
                        {
                            FailDup(n, "E-PRS-DUPNAME.name_is_old_name", kv.Key, diags);
                        }
                    }
                }
            }
        }

        // Walk the chains iteratively (no recursion).
        foreach (Node start in ordered)
        {
            if (start.Resolved)
            {
                continue;
            }

            var path = new List<Node>();
            var onPath = new HashSet<Node>(ReferenceEqualityComparer.Instance);
            Node? cur = start;
            int baseDepth = 0;
            (string Code, string Culprit)? baseError = null;
            while (true)
            {
                if (cur.Resolved)
                {
                    if (cur.Error is not null)
                    {
                        baseError = cur.Error;
                    }
                    else
                    {
                        baseDepth = cur.Depth;
                    }

                    break;
                }

                if (onPath.Contains(cur))
                {
                    int idx = path.IndexOf(cur);
                    for (int k = idx; k < path.Count; k++)
                    {
                        Node m = path[k];
                        m.Fail(ConfigCodes.PresetCycle, m.Name);
                        m.Resolved = true;
                        diags.Add((m.Category, m.Name, ConfigDiagnostic.Of("E-PRS-CYCLE.through", "S-CFG-001 3.4.3", "inherits", "preset:" + m.Name, -1, null, ("preset", cur.Name))));
                    }

                    baseError = (ConfigCodes.PresetCycle, cur.Name);
                    path.RemoveRange(idx, path.Count - idx);
                    break;
                }

                if (cur.Error is not null)
                {
                    cur.Resolved = true;
                    baseError = cur.Error;
                    break;
                }

                onPath.Add(cur);
                path.Add(cur);
                string? parentName = cur.Inherits;
                if (parentName is null)
                {
                    break;
                }

                int c = cur.Category;
                if (ambiguous[c].Contains(parentName))
                {
                    path.RemoveAt(path.Count - 1);
                    cur.Fail(ConfigCodes.PresetDuplicateName, parentName);
                    cur.Resolved = true;
                    baseError = cur.Error;
                    break;
                }

                Node? parent = Lookup(current[c], old[c], parentName);
                if (parent is null && GenericFallbackName(parentName) is { } alter && Lookup(current[c], old[c], alter) is { } fallback)
                {
                    // 父级找不到、名字含 Generic 时照原版再按 "Generic <材料> @System" 找一次（find_preset2）。
                    parent = fallback;
                    diags.Add((c, cur.Name, ConfigDiagnostic.Of("W-CFG-ASSUMED.parent_fallback", "S-CFG-001 3.4.3", "inherits", "preset:" + cur.Name, -1, null,
                        ("parent", parentName), ("fallback", alter))));
                }

                if (parent is null)
                {
                    path.RemoveAt(path.Count - 1);
                    cur.Fail(ConfigCodes.PresetParent, cur.Name);
                    cur.Resolved = true;
                    diags.Add((c, cur.Name, ConfigDiagnostic.Of("E-PRS-PARENT.missing", "S-CFG-001 3.4.3", "inherits", "preset:" + cur.Name, -1, null, ("parent", parentName))));
                    baseError = cur.Error;
                    break;
                }

                cur.Parent = parent;
                cur = parent;
            }

            for (int k = path.Count - 1; k >= 0; k--)
            {
                Node n = path[k];
                n.Resolved = true;
                if (baseError is not null)
                {
                    n.Error = (baseError.Value.Code, baseError.Value.Culprit);
                    n.Inherited = true;
                    continue;
                }

                n.Depth = baseDepth + 1;
                if (n.Depth > MaxDepth)
                {
                    n.Fail(ConfigCodes.PresetDepth, n.Name);
                    diags.Add((n.Category, n.Name, ConfigDiagnostic.Of("E-PRS-DEPTH.depth", "S-CFG-001 3.4.5", "inherits", "preset:" + n.Name, -1, null)));
                    baseError = n.Error;
                    continue;
                }

                baseDepth = n.Depth;
            }
        }

        // Merge usable presets from the root down.
        var usable = new List<ResolvedPreset>();
        var unavailable = new List<UnavailablePreset>();
        var byName = new SortedDictionary<string, ResolvedPreset>[3];
        var oldIndex = new SortedDictionary<string, string>[3];
        for (int c = 0; c < 3; c++)
        {
            byName[c] = new SortedDictionary<string, ResolvedPreset>(StringComparer.Ordinal);
            oldIndex[c] = new SortedDictionary<string, string>(StringComparer.Ordinal);
        }

        foreach (Node n in ordered)
        {
            if (n.Error is not null)
            {
                unavailable.Add(new UnavailablePreset((PresetCategory)n.Category, n.Name, n.Error.Value.Code, n.Error.Value.Culprit));
                continue;
            }

            var chain = new List<Node>();
            for (Node? p = n; p is not null; p = p.Parent)
            {
                chain.Add(p);
            }

            chain.Reverse();
            ConfigDocument.Builder b = ConfigDocument.CreateBuilder();
            var reasons = new List<string>();
            foreach (Node p in chain)
            {
                foreach (KeyValuePair<string, ConfigValue> kv in p.Document.Entries)
                {
                    b.Set(kv.Key, kv.Value);
                }

                foreach (KeyValuePair<string, ConfigValue> kv in p.Document.MetaEntries)
                {
                    if (ReferenceEquals(p, n) || ConfigTables.IsInheritedMetaField(kv.Key))
                    {
                        b.SetMeta(kv.Key, kv.Value);
                    }
                }

                reasons.AddRange(p.Unsupported);
            }

            if (n.Category == (int)PresetCategory.Filament && FilamentId(chain) is { } fid)
            {
                b.SetMeta("filament_id", fid);
            }

            var names = new List<string>();
            foreach (Node p in chain)
            {
                names.Add(p.Name);
            }

            var rp = new ResolvedPreset((PresetCategory)n.Category, n.Name, string.Equals(MetaText(n.Document, "instantiation"), "true", StringComparison.Ordinal), b.Build(), names, reasons) { File = n.Document };
            usable.Add(rp);
            byName[n.Category][n.Name] = rp;
            foreach (string o in n.OldNames)
            {
                oldIndex[n.Category][o] = n.Name;
            }
        }

        // Diagnostics by (category, name byte order, code); stable for equal keys.
        (int Cat, string Name, ConfigDiagnostic D)[] sorted = diags.ToArray();
        StableSort.Sort(sorted, Comparer<(int Cat, string Name, ConfigDiagnostic D)>.Create((a, b) =>
        {
            int c = a.Cat.CompareTo(b.Cat);
            if (c == 0)
            {
                c = Utf8Order.Instance.Compare(a.Name, b.Name);
            }

            return c != 0 ? c : string.CompareOrdinal(a.D.Code, b.D.Code);
        }));
        var outDiags = new List<ConfigDiagnostic>(sorted.Length);
        foreach ((int _, string _, ConfigDiagnostic d) in sorted)
        {
            outDiags.Add(d);
        }

        string[] unlistedSorted = unlisted.ToArray();
        StableSort.Sort(unlistedSorted, StringComparer.Ordinal);
        return new PresetTree(usable, unavailable, unlistedSorted, outDiags, byName, oldIndex);
    }

    private static void FailDup(Node n, string messageId, string name, List<(int, string, ConfigDiagnostic)> diags)
    {
        if (n.Error is { Code: ConfigCodes.PresetDuplicateName })
        {
            return;
        }

        n.Fail(ConfigCodes.PresetDuplicateName, n.Name);
        diags.Add((n.Category, n.Name, ConfigDiagnostic.Of(messageId, "S-CFG-001 3.4.1", "name", "preset:" + n.Name, -1, null, ("name", name))));
    }

    private static readonly System.Text.RegularExpressions.Regex GenericParent = new(@"^(?:.*?\b(?:\w+_)?)(Generic)\b\s+([^@]+?)\s*(?:@.*)?$",
        System.Text.RegularExpressions.RegexOptions.ECMAScript | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>原版 find_preset2 的回退名：含 <c>Generic</c> 的名字改写成 <c>Generic &lt;材料&gt; @System</c>（同一正则）；不含或改写后不变时 null。</summary>
    internal static string? GenericFallbackName(string name)
    {
        if (!name.Contains("Generic", StringComparison.Ordinal))
        {
            return null;
        }

        string alter = GenericParent.Replace(name, "Generic $2 @System");
        return string.Equals(alter, name, StringComparison.Ordinal) ? null : alter;
    }

    private static Node? Lookup(SortedDictionary<string, List<Node>> current, SortedDictionary<string, List<Node>> old, string name)
    {
        if (current.TryGetValue(name, out List<Node>? list) && list.Count == 1)
        {
            return list[0];
        }

        return old.TryGetValue(name, out list) && list.Count == 1 ? list[0] : null;
    }

    private static void Add(SortedDictionary<string, List<Node>> map, string key, Node n)
    {
        if (!map.TryGetValue(key, out List<Node>? list))
        {
            list = [];
            map[key] = list;
        }

        list.Add(n);
    }


    /// <summary>A filament's <c>filament_id</c> as the original loads system presets: its own <c>filament_id</c>, else its own
    /// <c>setting_id</c> (before the parent), else the parent's.</summary>
    private static ConfigValue? FilamentId(List<Node> chain)
    {
        ConfigValue? id = null;
        foreach (Node p in chain)
        {
            if (p.Document.GetMeta("filament_id") is { } own && MetaText(p.Document, "filament_id") is { Length: > 0 })
            {
                id = own;
            }
            else if (p.Document.GetMeta("setting_id") is { } setting && MetaText(p.Document, "setting_id") is { Length: > 0 })
            {
                id = setting;
            }
        }

        return id;
    }

    private static string? MetaText(ConfigDocument d, string field)
    {
        ConfigValue? v = d.GetMeta(field);
        return v is { Shape: ValueShape.Scalar } ? v.Text : null;
    }

    private sealed class Node
    {
        public Node(int category, string name, string path, ConfigDocument document)
        {
            Category = category;
            Name = name;
            Path = path;
            Document = document;
            Inherits = MetaText(document, "inherits") is { Length: > 0 } p ? p : null;
            var olds = new List<string>();
            if (MetaText(document, "renamed_from") is { } r)
            {
                foreach (string o in r.Split(';'))
                {
                    if (o.Length > 0)
                    {
                        olds.Add(o);
                    }
                }
            }

            OldNames = olds;
        }

        public int Category { get; }

        public string Name { get; }

        public string Path { get; }

        public ConfigDocument Document { get; }

        public string? Inherits { get; }

        public List<string> OldNames { get; }

        public List<string> Unsupported { get; } = [];

        public Node? Parent { get; set; }

        public bool Resolved { get; set; }

        public bool Inherited { get; set; }

        public int Depth { get; set; }

        public (string Code, string Culprit)? Error { get; set; }

        public void Fail(string code, string culprit) => Error ??= (code, culprit);
    }
}
