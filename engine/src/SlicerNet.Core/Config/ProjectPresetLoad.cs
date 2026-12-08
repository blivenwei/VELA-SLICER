using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Config;

/// <summary>
/// The original CLI's reading of a project configuration against its system presets〔Lix `Snapmaker_Orca.cpp`
/// `load_project_preset`；`Preset.cpp` `load_external_config`〕:
/// per type, the default preset with the project's values over it; every key the project does not list as changed and whose system
/// value differs takes the system value;
/// changed per-variant keys take the system layout with the project's columns restored where they match; the result is written back over the project.
/// </summary>
public static class ProjectPresetLoad
{
    /// <summary>The structure anomalies; each is judged R2 by the caller (value <c>structure:&lt;reason&gt;</c>).</summary>
    public static class Structures
    {
        public const string InheritsGroupEmpty = "inherits_group_empty";
        public const string FilamentColourLength = "filament_colour_length";
        public const string Layout = "layout";
        public const string NoFilaments = "no_filaments";
    }

    /// <summary>The outcome: the updated project configuration, or <see cref="Structure"/> when the original's reading is not covered;
    /// <see cref="Changed"/> lists the keys written back, in byte order.</summary>
    public sealed record Outcome(ConfigDocument? Document, string? Structure, string? Detail, IReadOnlyList<string> Changed);

    private const string DifferentSettings = "different_settings_to_system";
    private const string InheritsGroup = "inherits_group";

    /// <summary>The seven print-host keys `load_external_config` leaves out.</summary>
    private static readonly string[] PrintHostKeys =
        ["print_host", "print_host_webui", "printhost_apikey", "printhost_cafile", "printhost_user", "printhost_password", "printhost_port"];

    /// <summary>`ignore_settings_list`, always part of the changed set.</summary>
    private static readonly string[] AlwaysChanged = ["inherits", "print_settings_id", "filament_settings_id", "printer_settings_id"];

    /// <summary>The CLI's bookkeeping keys, never written back.</summary>
    private static readonly string[] Bookkeeping =
        ["inherits", "compatible_printers", "compatible_prints", "compatible_printers_condition", "compatible_prints_condition", "print_settings_id", "printer_settings_id"];

    public static Outcome Apply(ConfigDocument project, PresetTree tree, ConfigDiagnostics diagnostics)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(diagnostics);

        int n = Elements(project.Get("filament_settings_id")).Count;
        if (n == 0)
        {
            return Fail(Structures.NoFilaments, "filament_settings_id has no elements");
        }

        if (project.Get("filament_colour") is { } colour && Elements(colour).Count != n)
        {
            return Fail(Structures.FilamentColourLength, "filament_colour has " + Num(Elements(colour).Count) + " elements for " + Num(n) + " filaments");
        }

        IReadOnlyList<string>? group = project.Get(InheritsGroup) is { } g ? Elements(g) : null;
        if (group is { Count: 0 })
        {
            return Fail(Structures.InheritsGroupEmpty, "inherits_group is an empty vector");
        }

        // inherits_group / different_settings_to_system 长度不是 n + 2 时原版照读：打印机名取 inherits_group 末元素、工艺名取首元素；
        // 打印机的改动键取 different_settings_to_system[n + 1]、工艺取 [0]，越界取空串；读完后两键补到 n + 2。
        IReadOnlyList<string>? different = project.Get(DifferentSettings) is { } ds ? Elements(ds) : null;

        // 第 4 款：系统预设名。
        string printerName = group is not null && group[^1].Length > 0 ? group[^1] : TextOf(project.Get("printer_settings_id"));
        string processName = group is not null && group[0].Length > 0 ? group[0] : TextOf(project.Get("print_settings_id"));

        var current = new Dictionary<string, ConfigValue>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, ConfigValue> kv in project.Entries)
        {
            current[kv.Key] = kv.Value;
        }

        var changed = new SortedSet<string>(StringComparer.Ordinal);

        // 原版先打印机、后工艺。
        foreach ((string type, PresetCategory category, string name, int index) in
                 ((string, PresetCategory, string, int)[])[(PresetCombiner.Printer, PresetCategory.Machine, printerName, n + 1), (PresetCombiner.Print, PresetCategory.Process, processName, 0)])
        {
            // 系统名为空时原版不读该类；预设树中找不到时原版只告警、该类不按系统预设改写，仍以缺省预设补工程缺的键。
            if (name.Length == 0)
            {
                continue;
            }

            Dictionary<string, ConfigValue>? system = null;
            if (tree.Find(category, name) is { } found)
            {
                system = PresetCombiner.Loaded(found, type, diagnostics);
            }
            else
            {
                diagnostics.AddMessage("W-CFG-ASSUMED.system_preset_unresolved", "S-CFG-001 3.6.8a", type == PresetCombiner.Printer ? "printer_settings_id" : "print_settings_id",
                    "project", -1, name, new Messages.MessageArg("option", name));
            }

            var diffKeys = new HashSet<string>(AlwaysChanged, StringComparer.Ordinal);
            if (different is not null && index < different.Count)
            {
                foreach (string k in UnescapeStrings(different[index]))
                {
                    diffKeys.Add(k);
                }
            }

            string? layoutError = LoadOne(current, type, system, diffKeys, changed);
            if (layoutError is not null)
            {
                return Fail(Structures.Layout, type + ": " + layoutError);
            }
        }

        ConfigDocument.Builder b = ConfigDocument.CreateBuilder();
        foreach (KeyValuePair<string, ConfigValue> kv in project.Entries)
        {
            if (!changed.Contains(kv.Key))
            {
                b.Set(kv.Key, kv.Value);
            }
        }

        foreach (string key in changed)
        {
            b.Set(key, current[key]);
            diagnostics.AddMessage("W-CFG-ASSUMED.system_preset_value", "S-CFG-001 3.6.8a", key, "project", -1, null, new Messages.MessageArg("option", key));
        }

        // 读完后 inherits_group、different_settings_to_system 照原版截长或补空串到 n + 2；工程没写这两键时原版以 option(key, true) 新建后同样补到 n + 2。
        foreach (string key in (string[])[InheritsGroup, DifferentSettings])
        {
            if (project.Get(key) is null)
            {
                var empty = new string[n + 2];
                Array.Fill(empty, string.Empty);
                b.Set(key, ConfigValue.Create(ValueShape.Vector, string.Empty, empty, JsonForm.Array, null, null, '\0', false));
            }
            else if (project.Get(key) is { } v && Elements(v) is { } items && items.Count != n + 2)
            {
                var resized = new string[n + 2];
                for (int i = 0; i < resized.Length; i++)
                {
                    resized[i] = i < items.Count ? items[i] : string.Empty;
                }

                b.Set(key, ConfigValue.Create(ValueShape.Vector, string.Empty, resized, v.JsonForm, null, null, v.Separator, false));
            }
        }

        return new Outcome(b.Build(), null, null, [.. changed]);
    }

    /// <summary>`load_project_preset` for one type: <paramref name="current"/> is updated in place; written-back keys go to <paramref
    /// name="changed"/>. Returns a message when the original would throw.</summary>
    private static string? LoadOne(Dictionary<string, ConfigValue> current, string type, Dictionary<string, ConfigValue>? system, HashSet<string> diffKeys, SortedSet<string> changed)
    {
        // load_external_config：缺省预设为底，参与的键为缺省预设的键集减 print host 七键，套上工程值（apply_only，工程缺的键保留缺省）。
        Dictionary<string, ConfigValue> defaults = PresetCombiner.TypeDefaults(type);
        var keys = new List<string>();
        foreach (string key in LixDefaults.KeysOfPresetType(type))
        {
            if (Array.IndexOf(PrintHostKeys, key) < 0)
            {
                keys.Add(key);
            }
        }

        var cfg = new Dictionary<string, ConfigValue>(defaults, StringComparer.Ordinal);
        foreach (string key in keys)
        {
            if (current.TryGetValue(key, out ConfigValue? v))
            {
                cfg[key] = v;
            }
        }

        string? error = system is null ? null : UpdateNonDiff(cfg, system, keys, diffKeys, type);
        if (error is not null)
        {
            return error;
        }

        // 工艺类再按原版归一化列布局，父预设为系统预设，不给打印机。
        if (type == PresetCombiner.Print)
        {
            PerHeadNormalise.Apply(cfg, system);
        }

        // 写回（3189–3198）：记账七键不写；值相同不写。
        foreach (string key in keys)
        {
            if (Array.IndexOf(Bookkeeping, key) >= 0 || !cfg.TryGetValue(key, out ConfigValue? v))
            {
                continue;
            }

            if (current.TryGetValue(key, out ConfigValue? old) && (Same(key, old, v) || Same(key, old, PresetCombiner.Written(key, v))))
            {
                continue;
            }

            // 原版写出时 scalar_when_uniform 的向量各元素相同写成单值（PresetCombiner.Written），写回值照此。
            current[key] = PresetCombiner.Written(key, v);
            changed.Add(key);
        }

        return null;
    }

    /// <summary>
    /// `update_non_diff_values_to_base_config`〔Lix `PrintConfig.cpp`〕. Safety keys have no default: one missing from the project is
    /// read as differing from any system value,
    /// so it takes the system value when unchanged; never filled from a definition default.
    /// </summary>
    private static string? UpdateNonDiff(Dictionary<string, ConfigValue> cfg, Dictionary<string, ConfigValue> system, List<string> keys, HashSet<string> diffKeys, string type)
    {
        (string? idName, string variantName) = type == PresetCombiner.Printer ? ("printer_extruder_id", "printer_extruder_variant") : ((string?)"print_extruder_id", "print_extruder_variant");
        IReadOnlyList<string> curIds = idName is not null && cfg.TryGetValue(idName, out ConfigValue? ci) ? Elements(ci) : [];
        IReadOnlyList<string> tgtIds = idName is not null && system.TryGetValue(idName, out ConfigValue? ti) ? Elements(ti) : [];
        IReadOnlyList<string> curVariants = cfg.TryGetValue(variantName, out ConfigValue? cv) ? Elements(cv) : [];
        IReadOnlyList<string> tgtVariants = system.TryGetValue(variantName, out ConfigValue? tv) ? Elements(tv) : [];
        int curCount = curVariants.Count;
        int tgtCount = tgtVariants.Count;

        var index = new int[tgtCount];
        Array.Fill(index, -1);
        if (curCount == 0)
        {
            if (index.Length > 0)
            {
                index[0] = 0;
            }
        }
        else if ((curIds.Count > 0 && curCount != curIds.Count) || (tgtIds.Count > 0 && tgtCount != tgtIds.Count))
        {
            // 原版记错误日志、不恢复任何列。
        }
        else if (tgtIds.Count > 0 && curIds.Count == 0)
        {
            // 原版按系统的头编号去取工程的头编号，工程没有头编号时越界（未定义行为），判第 5 款 (e)。
            return variantName + " has columns but " + idName + " is missing";
        }
        else
        {
            for (int i = 0; i < tgtCount; i++)
            {
                for (int j = 0; j < curCount; j++)
                {
                    if (tgtVariants[i] == curVariants[j] && (tgtIds.Count == 0 || SameInt(tgtIds[i], curIds[j])))
                    {
                        index[i] = j;
                        break;
                    }
                }
            }

            // 打印机类工程列少于系统、变体都已知时，系统中未匹配的列取同头唯一的工程列（Snapmaker Orca 规则）。
            if (type == PresetCombiner.Printer && curIds.Count > 0 && tgtIds.Count > 0 && curCount < tgtCount && AllKnown(curVariants, tgtVariants))
            {
                for (int i = 0; i < tgtCount; i++)
                {
                    if (index[i] != -1)
                    {
                        continue;
                    }

                    int column = -1;
                    int columns = 0;
                    for (int j = 0; j < curCount; j++)
                    {
                        if (SameInt(curIds[j], tgtIds[i]))
                        {
                            column = j;
                            columns++;
                        }
                    }

                    if (columns == 1)
                    {
                        index[i] = column;
                    }
                }
            }
        }

        foreach (string key in keys)
        {
            if (!system.TryGetValue(key, out ConfigValue? target))
            {
                continue;
            }

            bool hasSrc = cfg.TryGetValue(key, out ConfigValue? src);
            if (!hasSrc && !LixDefaults.IsSafetyKey(key))
            {
                continue;
            }

            if (hasSrc && Same(key, src!, target))
            {
                continue;
            }

            if (!diffKeys.Contains(key))
            {
                cfg[key] = target;
                continue;
            }

            if (!hasSrc || !LixDefaults.TryGet(key, out LixDefaults.Entry e) || !e.Type.EndsWith('s'))
            {
                continue;
            }

            // 改动集中的变体键：先取系统布局，再按列恢复工程值。
            bool set1 = e.Load.Variant == (type == PresetCombiner.Printer ? "printer" : "print");
            bool set2 = type == PresetCombiner.Printer && e.Load.Variant == "printer2";
            if (!set1 && !set2)
            {
                continue;
            }

            if (curCount > tgtCount)
            {
                continue;
            }

            int stride = set2 ? 2 : 1;
            int expected = index.Length * stride;
            List<string> s;
            List<string> r;
            if (stride == 2)
            {
                if (e.Type != "coFloats")
                {
                    return key + " is expected to be coFloats for stride 2";
                }

                s = NormalizeStride2(Elements(src!), expected);
                r = NormalizeStride2(Elements(target), expected);
            }
            else
            {
                if (Elements(target).Count == 0)
                {
                    return key + " has no system value to extend by";
                }

                s = Resize(Elements(src!), expected, Elements(target));
                r = Resize(Elements(target), expected, Elements(target));
            }

            // set_with_restore。
            for (int i = 0; i < index.Length; i++)
            {
                if (index[i] == -1)
                {
                    continue;
                }

                for (int j = 0; j < stride; j++)
                {
                    int from = index[i] * stride + j;
                    if (from >= s.Count)
                    {
                        return key + " has no project column " + Num(index[i]);
                    }

                    r[i * stride + j] = s[from];
                }
            }

            cfg[key] = ConfigValue.Vector(r);
        }

        return null;
    }

    private static bool AllKnown(IReadOnlyList<string> cur, IReadOnlyList<string> target)
    {
        foreach (string v in cur)
        {
            bool found = false;
            foreach (string t in target)
            {
                if (t == v)
                {
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>`ConfigOptionVector::resize`: truncate, or extend by the first value; an empty vector by the first value of <paramref name="fallback"/>.</summary>
    private static List<string> Resize(IReadOnlyList<string> el, int n, IReadOnlyList<string> fallback)
    {
        IReadOnlyList<string> from = el.Count > 0 ? el : [fallback[0]];
        var r = new List<string>(n);
        for (int i = 0; i < n; i++)
        {
            r.Add(i < from.Count ? from[i] : from[0]);
        }

        return r;
    }

    /// <summary>`normalize_stride2_floats`: (normal, silent) pairs padded by the first pair.</summary>
    private static List<string> NormalizeStride2(IReadOnlyList<string> el, int expected)
    {
        var v = new List<string>(el);
        if (expected == 0)
        {
            return [];
        }

        if (v.Count == 0)
        {
            for (int i = 0; i < expected; i++)
            {
                v.Add("0");
            }

            return v;
        }

        string first = v[0];
        string second = v.Count >= 2 ? v[1] : first;
        if (v.Count < 2)
        {
            v.Add(second);
        }

        if (v.Count % 2 != 0)
        {
            v.Add(second);
        }

        if (v.Count > expected)
        {
            return v.GetRange(0, expected);
        }

        int have = v.Count / 2;
        while (v.Count < expected)
        {
            v.Add("0");
        }

        for (int vi = have; vi < expected / 2; vi++)
        {
            v[vi * 2] = first;
            if (vi * 2 + 1 < v.Count)
            {
                v[vi * 2 + 1] = second;
            }
        }

        return v;
    }

    /// <summary>The original's option equality (`ConfigOption::operator==`): same count and equal values by type; floats / percents
    /// within 1e-4 (nil equals nil when nullable); integers and texts exact.</summary>
    internal static bool Same(string key, ConfigValue a, ConfigValue b)
    {
        IReadOnlyList<string> x = Elements(a);
        IReadOnlyList<string> y = Elements(b);
        if (x.Count != y.Count)
        {
            return false;
        }

        string type = LixDefaults.TryGet(key, out LixDefaults.Entry e) ? e.Type : string.Empty;
        bool approx = type is "coFloat" or "coPercent" or "coFloatOrPercent" or "coFloatsOrPercents" || (e?.Nullable ?? false);
        type = type switch { "coFloats" => "coFloat", "coPercents" => "coPercent", "coFloatsOrPercents" => "coFloatOrPercent", "coInts" => "coInt", "coBools" => "coBool", "coPoints" => "coPoint", _ => type };
        for (int i = 0; i < x.Count; i++)
        {
            if (!SameElement(type, approx, x[i], y[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Whether two elements of <paramref name="key"/> serialize alike in the original (`vserialize`): numbers by value,
    /// others by text.</summary>
    internal static bool SameSerialized(string key, string a, string b)
    {
        string type = LixDefaults.TryGet(key, out LixDefaults.Entry e) ? e.Type : string.Empty;
        type = type switch { "coFloats" => "coFloat", "coPercents" => "coPercent", "coFloatsOrPercents" => "coFloatOrPercent", "coInts" => "coInt", "coBools" => "coBool", "coPoints" => "coPoint", _ => type };
        return SameElement(type, false, a, b);
    }

    private static bool SameElement(string type, bool approx, string a, string b)
    {
        if (a == b)
        {
            return true;
        }

        switch (type)
        {
            case "coFloat":
            case "coPercent":
            case "coFloatOrPercent":
                if (a == "nil" || b == "nil")
                {
                    return false;
                }

                bool pa = a.EndsWith('%');
                bool pb = b.EndsWith('%');
                if (type == "coFloatOrPercent" && pa != pb)
                {
                    return false;
                }

                if (!TryDouble(pa ? a[..^1] : a, out double da) || !TryDouble(pb ? b[..^1] : b, out double db))
                {
                    return false;
                }

                return approx ? Math.Abs(da - db) < 1e-4 : da == db;
            case "coInt":
            case "coBool":
                return long.TryParse(a, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long ia)
                    && long.TryParse(b, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long ib) && ia == ib;
            case "coPoint":
                return TryPoint(a, out double ax, out double ay) && TryPoint(b, out double bx, out double by) && ax == bx && ay == by;
            default:
                return false;
        }
    }

    private static bool SameInt(string a, string b) =>
        a == b || (long.TryParse(a, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long x)
                   && long.TryParse(b, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long y) && x == y);

    private static bool TryDouble(string s, out double v) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v);

    private static bool TryPoint(string s, out double x, out double y)
    {
        x = y = 0;
        int sep = s.IndexOf('x', StringComparison.Ordinal);
        if (sep < 0)
        {
            sep = s.IndexOf(',', StringComparison.Ordinal);
        }

        return sep > 0 && TryDouble(s[..sep], out x) && TryDouble(s[(sep + 1)..], out y);
    }

    /// <summary>`unescape_strings_cstyle`〔Lix `Config.cpp`〕: ';'-separated words (blanks skipped); a quoted word takes backslash
    /// escapes. On malformed text the words read so far are kept.</summary>
    internal static List<string> UnescapeStrings(string s)
    {
        var r = new List<string>();
        int i = 0;
        while (i < s.Length)
        {
            while (i < s.Length && s[i] is ' ' or '\t')
            {
                i++;
            }

            if (i == s.Length)
            {
                break;
            }

            var word = new System.Text.StringBuilder();
            if (s[i] == '"')
            {
                for (i++; i < s.Length && s[i] != '"'; i++)
                {
                    if (s[i] == '\\')
                    {
                        if (++i == s.Length)
                        {
                            return r;
                        }

                        word.Append(s[i] switch { 'r' => '\r', 'n' => '\n', char c => c });
                    }
                    else
                    {
                        word.Append(s[i]);
                    }
                }

                if (i == s.Length)
                {
                    return r;
                }

                i++;
            }
            else
            {
                for (; i < s.Length && s[i] != ';'; i++)
                {
                    word.Append(s[i]);
                }
            }

            r.Add(word.ToString());
            while (i < s.Length && s[i] is ' ' or '\t')
            {
                i++;
            }

            if (i == s.Length || s[i] != ';')
            {
                break;
            }

            if (++i == s.Length)
            {
                r.Add(string.Empty);
            }
        }

        return r;
    }

    private static Outcome Fail(string structure, string detail) => new(null, structure, detail, []);

    private static IReadOnlyList<string> Elements(ConfigValue? v) => v is null ? [] : v.Shape == ValueShape.Vector ? v.Elements : [v.Text];

    private static string TextOf(ConfigValue? v) => v is null ? string.Empty : v.Shape == ValueShape.Vector ? (v.Elements.Count > 0 ? v.Elements[0] : string.Empty) : v.Text;

    private static string Num(int v) => v.ToString(CultureInfo.InvariantCulture);
}
