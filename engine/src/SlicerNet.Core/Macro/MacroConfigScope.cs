using System;
using System.Collections.Generic;
using System.Linq;
using SlicerNet.Core.Config;

namespace SlicerNet.Core.Macro;

/// <summary>
/// Configuration variables, built once per job from the expanded configuration; immutable and thread-safe afterwards. Every known key and
/// every key of the combined configuration gets a binding. Template environment: head-indexed keys are re-indexed by logical filament through
/// <c>filament_map</c>; per-filament keys come from <see cref="ExpandedConfig.FilamentView"/> (a single element expanded to N);
/// machine limits keep the head index (2 × head + set).
/// Unavailable (MACRO_UNSUPPORTED_KEY; evaluation ends not-supported): W-CFG-UNPARSED values, unrecognized keys, known keys missing
/// from the configuration,
/// empty vectors, slots without a value, and filaments whose head has no element.
/// </summary>
public sealed class MacroConfigScope
{
    private readonly Dictionary<string, MacroBinding> bindings = new(StringComparer.Ordinal);
    private readonly HashSet<string> reserved = new(StringComparer.Ordinal);
    private readonly List<ConfigDiagnostic> diagnostics = [];

    private readonly bool ownMapping;

    private MacroConfigScope(ExpandedConfig config, bool templateMode, IReadOnlyList<int> filamentHeads, bool ownMapping = true)
    {
        Config = config;
        TemplateMode = templateMode;
        FilamentHeads = filamentHeads;
        this.ownMapping = ownMapping;
        foreach (KeyDefinition def in KeyRegistry.All)
        {
            reserved.Add(def.Name);
            bindings[def.Name] = Bind(def, config.Effective.Get(def.Name));
        }

        foreach (KeyValuePair<string, string> kv in config.Effective.UnrecognizedTexts)
        {
            reserved.Add(kv.Key);
            bindings[kv.Key] = Unavailable();
        }

        if (templateMode)
        {
            RecordShadowedKeys();
        }
    }

    /// <summary>Configuration diagnostics of the template environment, in a deterministic order: W-CFG-ASSUMED for a configuration key
    /// that a table 3-1 name shadows (<c>chamber_cooling_mode</c>). Never makes the job unsupported by itself.</summary>
    public IReadOnlyList<ConfigDiagnostic> Diagnostics => diagnostics;

    internal ExpandedConfig Config { get; }

    internal bool TemplateMode { get; }

    /// <summary>Head (0-based) of each logical filament used for re-indexing; -1 when invalid.</summary>
    internal IReadOnlyList<int> FilamentHeads { get; }

    /// <summary>N, the logical filament count (0 when unknown).</summary>
    internal int FilamentCount => Config.FilamentCount;

    public static MacroConfigScope ForTemplates(ExpandedConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new MacroConfigScope(config, templateMode: true, config.FilamentHeads);
    }

    /// <summary>Template environment with the filament → head mapping decided by slicing (`Auto For Flush`).</summary>
    public static MacroConfigScope ForTemplates(ExpandedConfig config, IReadOnlyList<int> filamentHeads)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(filamentHeads);
        if (filamentHeads.Count != config.FilamentCount)
        {
            throw new ArgumentException("one head per logical filament is required", nameof(filamentHeads));
        }

        bool same = filamentHeads.SequenceEqual(config.FilamentHeads);
        return new MacroConfigScope(config, templateMode: true, [.. filamentHeads], ownMapping: same);
    }

    public static MacroConfigScope ForConditions(ExpandedConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return new MacroConfigScope(config, templateMode: false, config.FilamentHeads);
    }

    internal bool TryLookup(string name, out MacroBinding binding) => bindings.TryGetValue(name, out binding);

    internal bool IsReserved(string name) => reserved.Contains(name);

    /// <summary>Head of filament <paramref name="filament"/> (0-based), or -1.</summary>
    internal int HeadOf(int filament) => filament >= 0 && filament < FilamentHeads.Count ? FilamentHeads[filament] : -1;

    /// <summary>A configuration key named like a derived table 3-1 variable is ignored (the variable is looked up first) and recorded
    /// as W-CFG.</summary>
    private void RecordShadowedKeys()
    {
        foreach (string name in MacroProvision.ShadowsConfiguration)
        {
            string? text = null;
            string? scope = null;
            if (Config.Effective.Get(name) is { } known)
            {
                text = known.LineText();
                scope = known.Count > 0 ? Config.Effective.ScopeOf(known.Sources[0]) : "missing";
            }
            else if (Config.Effective.GetUnrecognizedText(name) is { } raw)
            {
                text = raw;
                foreach (UnrecognizedKey u in Config.Effective.Unrecognized)
                {
                    if (string.Equals(u.Key, name, StringComparison.Ordinal))
                    {
                        scope = u.Scope; // the last (topmost) layer that wrote it
                    }
                }
            }

            if (text is not null)
            {
                diagnostics.Add(ConfigDiagnostic.Of("W-CFG-ASSUMED.derived_variable", "S-MACRO-001 3.4.2", name, scope ?? "unknown", -1, text, new Messages.MessageArg("option", name)));
            }
        }
    }

    internal static MacroBinding Unavailable(string reason = MacroCodes.UnsupportedKey) =>
        new(MacroValue.Nil, MacroSubscriptClass.Other, MacroAccess.ReadOnly, MacroAvailability.Unsupported, reason);

    private MacroBinding Bind(KeyDefinition def, EffectiveValue? v)
    {
        if (v is null || v.IsUnparsed || v.HasMissingSlots)
        {
            return Unavailable();
        }

        if (def.Type is ConfigValueType.Point or ConfigValueType.PointsGroups)
        {
            return Ok(MacroValue.String(v.LineText()), MacroSubscriptClass.Other);
        }

        if (!def.IsVector)
        {
            return v.Count == 1 && TryElement(def, v.Texts[0], inVector: false, out MacroValue s) ? Ok(s, MacroSubscriptClass.Other) : Unavailable();
        }

        if (v.Count == 0)
        {
            return Unavailable();
        }

        if (def.Type == ConfigValueType.Enum)
        {
            // 原版模板里枚举向量的元素按枚举序号（整数）读，本库没有各键的原版序号表，引用即不支持（〔Lix 3bd21e04 PlaceholderParser.cpp〕；标量枚举仍为字符串，同原版）。
            return Unavailable(MacroCodes.UnsupportedValue);
        }

        switch (def.Expansion)
        {
            case VectorExpansion.PerFilament:
            case VectorExpansion.PerFilamentSlot:
                {
                    if (TemplateMode && def.Expansion == VectorExpansion.PerFilamentSlot && !VariantsSelected(v))
                    {
                        return Unavailable(); // never the first slot for a head without a selected variant
                    }

                    IReadOnlyList<HeadEntry?>? view = Config.FilamentView(def.Name, FilamentHeads.Count == Config.FilamentCount ? FilamentHeads : null);
                    if (view is null)
                    {
                        return TemplateMode ? Unavailable() : FromTexts(def, v.Texts, MacroSubscriptClass.PerFilament);
                    }

                    if (TemplateMode && def.Expansion == VectorExpansion.PerFilamentSlot && ownMapping is false)
                    {
                        RecordAssumedSlots(def.Name);
                    }

                    return FromEntries(def, view, MacroSubscriptClass.PerFilament);
                }

            case VectorExpansion.PerExtruder:
            case VectorExpansion.PerExtruderSlot:
            case VectorExpansion.PrinterSlot:
            case VectorExpansion.ProcessSlot:
                {
                    PerHeadTable? table = Config.GetHeadTable(def.Name);
                    if (table is null)
                    {
                        return TemplateMode ? Unavailable() : FromTexts(def, v.Texts, MacroSubscriptClass.PerFilament);
                    }

                    if (!TemplateMode)
                    {
                        return FromEntries(def, table.Entries, MacroSubscriptClass.PerFilament);
                    }

                    // template difference: element i = per-head value of head filament_map[i] − 1.
                    int n = Config.FilamentCount;
                    if (n == 0)
                    {
                        return Unavailable();
                    }

                    var entries = new HeadEntry?[n];
                    for (int i = 0; i < n; i++)
                    {
                        int head = HeadOf(i);
                        entries[i] = head >= 0 && head < table.HeadCount ? table.Get(head) : null;
                    }

                    return FromEntries(def, entries, MacroSubscriptClass.PerFilament);
                }

            case VectorExpansion.MachineLimits:
                {
                    PerHeadTable? table = Config.GetHeadTable(def.Name);
                    return table is null ? Unavailable() : FromEntries(def, table.Entries, MacroSubscriptClass.MachineLimits);
                }

            case VectorExpansion.FixedPair when SlicerNet.Core.Config.ConfigExpansion.OneElementSetIndexed(v):
                // 只写 1 个元素：照原版越界取第 0 个，下标 1 读到同一值。
                return FromTexts(def, [v.Texts[0], v.Texts[0]], MacroSubscriptClass.SetIndexed);
            case VectorExpansion.FixedPair:
                return FromTexts(def, v.Texts, MacroSubscriptClass.SetIndexed);
            default:
                return FromTexts(def, v.Texts, MacroSubscriptClass.Other);
        }
    }

    /// <summary>
    /// Filament layout B: every head that holds a filament must have a selected variant (by <c>extruder_variant_list</c> under printer
    /// layout B, by table 3-1 under layout A).
    /// A head without one makes the per-filament-slot keys unavailable instead of the configuration's first-slot fallback. A value
    /// with one element is valid for every variant and stays available.
    /// </summary>
    private bool VariantsSelected(EffectiveValue v)
    {
        if (Config.FilamentLayout != VectorLayout.B || v.Count <= 1)
        {
            return true;
        }

        foreach (int head in FilamentHeads)
        {
            if (head >= 0 && head < Config.SelectedVariants.Count && Config.SelectedVariants[head] is null)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>A filament → head mapping decided by slicing was not seen by the expansion, so its first-slot fallbacks are recorded
    /// here as W-CFG-ASSUMED; under the configuration's own <c>filament_map</c> the expansion records them.</summary>
    private void RecordAssumedSlots(string key)
    {
        for (int i = 0; i < FilamentHeads.Count; i++)
        {
            int head = FilamentHeads[i];
            if (head >= 0 && head < Config.HeadCount && Config.GetFilamentEntry(key, i, head, out bool assumed) is { } e && assumed)
            {
                diagnostics.Add(ConfigDiagnostic.Of(
                    "W-CFG-ASSUMED.filament_no_slot", "S-CFG-001 3.6.4", key, e.Source.IsMissing ? "missing" : Config.Effective.ScopeOf(e.Source), e.Element, e.Text,
                    new Messages.MessageArg("filament", (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)),
                    new Messages.MessageArg("head", (head + 1).ToString(System.Globalization.CultureInfo.InvariantCulture))));
            }
        }
    }

    private static MacroBinding Ok(MacroValue value, MacroSubscriptClass cls) => new(value, cls);

    private static MacroBinding FromTexts(KeyDefinition def, IReadOnlyList<string> texts, MacroSubscriptClass cls)
    {
        var items = new MacroValue[texts.Count];
        for (int i = 0; i < items.Length; i++)
        {
            if (!TryElement(def, texts[i], inVector: true, out items[i]))
            {
                return Unavailable();
            }
        }

        return Ok(MacroValue.VectorOwned(items), cls);
    }

    private static MacroBinding FromEntries(KeyDefinition def, IReadOnlyList<HeadEntry?> entries, MacroSubscriptClass cls)
    {
        var items = new MacroValue[entries.Count];
        for (int i = 0; i < items.Length; i++)
        {
            if (entries[i] is not { } e || e.Source.IsMissing || !TryElement(def, e.Text, inVector: true, out items[i]))
            {
                return Unavailable();
            }
        }

        return items.Length == 0 ? Unavailable() : Ok(MacroValue.VectorOwned(items), cls);
    }

    internal static bool TryElement(KeyDefinition def, string text, bool inVector, out MacroValue value)
    {
        value = default;
        if (inVector && string.Equals(text, ConfigTypes.NilText, StringComparison.Ordinal))
        {
            value = MacroValue.Nil;
            return true;
        }

        switch (def.Type)
        {
            case ConfigValueType.Text:
            case ConfigValueType.Enum:
            case ConfigValueType.Point:
            case ConfigValueType.PointsGroups:
                value = MacroValue.String(text);
                return true;
        }

        if (!ConfigTypes.TryParseElement(def, text, inVector, out TypedElement t, out _))
        {
            return false;
        }

        if (t.Kind is TypedKind.Real or TypedKind.Percent && !double.IsFinite(t.Number))
        {
            return false; // non-finite values are unavailable
        }

        value = t.Kind switch
        {
            TypedKind.Whole => MacroValue.Int(t.IntegerValue),
            TypedKind.Real => MacroValue.Float(t.Number),
            TypedKind.Percent => MacroValue.Float(t.Number, text),
            TypedKind.Bool => MacroValue.Bool(t.IntegerValue != 0),
            TypedKind.Nil => MacroValue.Nil,
            _ => MacroValue.String(text),
        };
        return true;
    }
}
