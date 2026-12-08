using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Config;

/// <summary>
/// The original CLI's <c>--load-settings</c> / <c>--load-filaments</c> layering〔Lix Snapmaker_Orca.cpp〕: the 3MF project configuration is the base
/// (empty for STL and other mesh files); the printer and the process preset are written over it key by key; each filament preset replaces its own
/// slot of the per-filament vectors and its variant columns; the bookkeeping columns (<c>different_settings_to_system</c>, <c>inherits_group</c>,
/// the expression groups, <c>filament_settings_id</c>, <c>filament_ids</c>, <c>filament_self_index</c>) are written as the original writes them.
/// Presets are taken as the original loads them (<see cref="PresetCombiner.Loaded"/>).
/// </summary>
internal static class CliPresetLayering
{
    private const string DifferentSettings = "different_settings_to_system";
    private const string InheritsGroup = "inherits_group";
    private const string DirectDriveStandard = "Direct Drive Standard";

    /// <summary>Keys <c>update_full_config</c> never writes.</summary>
    private static readonly string[] SkippedByOverlay =
        ["compatible_prints", "compatible_printers", "model_id", "inherits", "dev_model_name", "name", "from", "type", "version", "setting_id", "instantiation"];

    /// <summary>Vector keys the filament pass never writes.</summary>
    private static readonly string[] SkippedFilamentVectors = ["compatible_prints", "compatible_printers", "model_id", "dev_model_name", "filament_settings_id"];

    /// <summary>Keys <c>cli_different_settings</c> leaves out.</summary>
    private static readonly string[] NotDifferences =
    [
        "inherits", "compatible_printers", "compatible_prints", "compatible_printers_condition", "compatible_prints_condition", "print_settings_id",
        "filament_settings_id", "printer_settings_id",
    ];

    /// <summary>The outcome: the layered configuration, or an error (message id and arguments) when the original has no defined result.</summary>
    internal sealed record Outcome(ConfigDocument? Document, string? ErrorId, Messages.MessageArg[] ErrorArgs);

    /// <summary>
    /// Layers <paramref name="printer"/>, <paramref name="process"/> and the <paramref name="filaments"/> (slot order) over
    /// <paramref name="project"/> (null: no project configuration). <paramref name="tree"/> resolves the system parent of a user preset
    /// (<c>cli_different_settings</c>).
    /// </summary>
    public static Outcome Apply(ConfigDocument? project, ResolvedPreset printer, ResolvedPreset process, IReadOnlyList<ResolvedPreset> filaments, PresetTree tree,
        ConfigDiagnostics diagnostics)
    {
        ArgumentNullException.ThrowIfNull(printer);
        ArgumentNullException.ThrowIfNull(process);
        ArgumentNullException.ThrowIfNull(filaments);
        ArgumentNullException.ThrowIfNull(tree);
        ArgumentNullException.ThrowIfNull(diagnostics);
        var m = new Dictionary<string, ConfigValue>(StringComparer.Ordinal);
        if (project is not null)
        {
            foreach (KeyValuePair<string, ConfigValue> kv in project.Entries)
            {
                m[kv.Key] = kv.Value;
            }
        }

        // 工程耗材数为工程 filament_settings_id 的元素数，没有工程配置时为载入的耗材个数。
        int loadCount = filaments.Count;
        int n = m.TryGetValue("filament_settings_id", out ConfigValue? fsi) && Elements(fsi).Count > 0 ? Elements(fsi).Count : loadCount;
        if (loadCount > n)
        {
            // 原版按 N 项的数组越界读写，没有确定的结果。
            return Fail("E-CMB-FILAMENTS.project_count", ("project", Num(n)), ("count", Num(loadCount)));
        }

        // 簿记列补到 N + 2 项。
        List<string> different = Resized(Get(m, DifferentSettings), n + 2, string.Empty);
        List<string> inheritsGroup = Resized(Get(m, InheritsGroup), n + 2, string.Empty);

        // 打印机：系统预设两列为空串，用户预设求差并记继承名。
        Dictionary<string, ConfigValue> machine = PresetCombiner.Loaded(printer, PresetCombiner.Printer, diagnostics);
        machine["printer_settings_id"] = ConfigValue.Scalar(printer.Name);
        (string machineDiff, string machineParent) = Bookkeeping(printer, machine, tree, PresetCombiner.Printer);
        different[n + 1] = machineDiff;
        inheritsGroup[n + 1] = machineParent;
        Overlay(m, machine);

        // 工艺：非 3MF 输入时工艺自带的 different_settings_to_system 第 0 项优先。
        Dictionary<string, ConfigValue> print = PresetCombiner.Loaded(process, PresetCombiner.Print, diagnostics);
        print["print_settings_id"] = ConfigValue.Scalar(process.Name);
        (string printDiff, string printParent) = Bookkeeping(process, print, tree, PresetCombiner.Print);
        different[0] = project is null && print.TryGetValue(DifferentSettings, out ConfigValue? own) && Elements(own).Count > 0 && Elements(own)[0].Length > 0
            ? Elements(own)[0]
            : printDiff;
        inheritsGroup[0] = printParent;
        m["print_compatible_printers"] = ConfigValue.Vector(print.TryGetValue("compatible_printers", out ConfigValue? cp) ? Elements(cp) : []);
        Overlay(m, print);

        string? columnsError = LayerFilaments(m, filaments, n, different, inheritsGroup, tree, diagnostics);
        if (columnsError is not null)
        {
            return Fail("E-CMB-FILAMENTS.columns", ("variants", columnsError));
        }

        m[DifferentSettings] = ConfigValue.Vector(different);
        m[InheritsGroup] = ConfigValue.Vector(inheritsGroup);
        m["printer_technology"] = ConfigValue.Scalar("FFF");

        ConfigDocument.Builder b = ConfigDocument.CreateBuilder();
        if (project is not null)
        {
            foreach (KeyValuePair<string, ConfigValue> kv in project.MetaEntries)
            {
                b.SetMeta(kv.Key, kv.Value);
            }
        }

        foreach (KeyValuePair<string, ConfigValue> kv in Sorted(m))
        {
            b.Set(kv.Key, kv.Value);
        }

        return new Outcome(b.Build(), null, []);
    }

    /// <summary>
    /// The filament pass; returns the column count text when the rebuilt <c>filament_self_index</c> does not add up to
    /// <c>filament_extruder_variant</c>, else null.
    /// </summary>
    private static string? LayerFilaments(Dictionary<string, ConfigValue> m, IReadOnlyList<ResolvedPreset> filaments, int n, List<string> different, List<string> inheritsGroup,
        PresetTree tree, ConfigDiagnostics diagnostics)
    {
        // 列序号，坏了就重建为 1…N。
        List<string>? self = Get(m, ConfigTables.FilamentSelfIndex);
        bool regenerate = self is null;
        if (self is not null)
        {
            int max = 0, min = 1;
            foreach (string s in self)
            {
                int v = IntOf(s);
                max = Math.Max(max, v);
                min = Math.Min(min, v);
            }

            regenerate = max > n || min < 1;
        }

        if (regenerate)
        {
            self = [];
            for (int i = 0; i < n; i++)
            {
                self.Add(Num(i + 1));
            }

            m[ConfigTables.FilamentSelfIndex] = ConfigValue.Vector(self);
        }

        var oldStart = new int[n];
        var oldCount = new int[n];
        Array.Fill(oldCount, 1);
        int k = -1, current = 0;
        for (int i = 0; i < self!.Count; i++)
        {
            int v = IntOf(self[i]);
            if (v > current && k + 1 < n)
            {
                current = v;
                oldStart[++k] = i;
                oldCount[k] = 1;
            }
            else if (k >= 0)
            {
                oldCount[k]++;
            }
        }

        int[] newCount = (int[])oldCount.Clone();

        // 载入的耗材写了而工程没有的耗材变体键按缺省建出，再按列序号铺开。
        var created = new HashSet<string>(StringComparer.Ordinal); // 没有定义缺省、从空建出的键
        var written = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal); // 这些键各由哪些槽的预设写过
        var loaded = new List<Dictionary<string, ConfigValue>>(filaments.Count);
        foreach (ResolvedPreset f in filaments)
        {
            Dictionary<string, ConfigValue> fc = PresetCombiner.Loaded(f, PresetCombiner.Filament, diagnostics);
            loaded.Add(fc);
            foreach (string key in FilamentVariantKeys())
            {
                if (key != ConfigTables.FilamentExtruderVariant && fc.ContainsKey(key))
                {
                    Ensure(m, key, created);
                }
            }
        }

        NormalizeToVariants(m);

        for (int index = 0; index < filaments.Count; index++)
        {
            ResolvedPreset f = filaments[index];
            Dictionary<string, ConfigValue> config = loaded[index];
            int slot = index + 1; // load_filaments_index：本引擎的耗材按槽 1…k 依次载入

            // 求差在补 G 代码模板之前；然后是名称与 filament_ids。
            (string diff, string parent) = Bookkeeping(f, config, tree, PresetCombiner.Filament);
            SetSlot(m, "filament_settings_id", f.Name, n, slot - 1);
            different[slot] = diff;
            inheritsGroup[slot] = parent;
            SetSlot(m, "filament_ids", f.FileMeta("filament_id") ?? string.Empty, n, slot - 1);

            if (!m.TryGetValue(ConfigTables.FilamentExtruderVariant, out ConfigValue? cv))
            {
                cv = ConfigValue.Vector(Repeat(DirectDriveStandard, n));
                m[ConfigTables.FilamentExtruderVariant] = cv;
            }

            IReadOnlyList<string> curVariants = Elements(cv);
            IReadOnlyList<string> newVariants = config.TryGetValue(ConfigTables.FilamentExtruderVariant, out ConfigValue? nv) ? Elements(nv) : [DirectDriveStandard];
            int start = oldStart[slot - 1], count = oldCount[slot - 1], newVariantCount = newVariants.Count;
            var restore = new int[newVariantCount];
            for (int i = 0; i < newVariantCount; i++)
            {
                restore[i] = -1;
                for (int j = start; j < start + count && j < curVariants.Count; j++)
                {
                    if (curVariants[j] == newVariants[i])
                    {
                        restore[i] = j;
                        break;
                    }
                }
            }

            // 逐键，按键名字节序（DynamicConfig::keys 的次序）。
            foreach (KeyValuePair<string, ConfigValue> kv in Sorted(config))
            {
                string key = kv.Key;
                if (!IsVector(key, kv.Value))
                {
                    if (key == PresetCompatibility.CompatiblePrintersCondition)
                    {
                        SetGroup(m, "compatible_machine_expression_group", kv.Value.Text, n + 2, slot);
                    }
                    else if (key == PresetCompatibility.CompatiblePrintsCondition)
                    {
                        SetGroup(m, "compatible_process_expression_group", kv.Value.Text, n, slot - 1);
                    }

                    continue;
                }

                if (Array.IndexOf(SkippedFilamentVectors, key) >= 0 || Elements(kv.Value).Count == 0)
                {
                    continue; // 空向量：原版 set_at 抛出异常
                }

                Ensure(m, key, created);
                List<string> dst = [.. Elements(m[key])];
                if (IsFilamentVariant(key))
                {
                    var none = new int[newVariantCount];
                    Array.Fill(none, -1);
                    if (!SetWithRestore2(dst, [.. Elements(kv.Value)], none, start, count))
                    {
                        continue;
                    }
                }
                else
                {
                    SetAt(dst, Elements(kv.Value)[0], slot - 1);
                }

                m[key] = ConfigValue.Vector(dst);
                if (created.Contains(key))
                {
                    if (!written.TryGetValue(key, out HashSet<int>? slots))
                    {
                        slots = [];
                        written[key] = slots;
                    }

                    slots.Add(slot);
                }
            }

            // 预设没写的耗材变体键，新列取对上的旧列，对不上的取第一个旧列。
            var kept = new int[newVariantCount];
            for (int i = 0; i < newVariantCount; i++)
            {
                kept[i] = restore[i] < 0 ? start : restore[i];
            }

            foreach (string key in FilamentVariantKeys())
            {
                if (config.ContainsKey(key) || !m.TryGetValue(key, out ConfigValue? old) || Elements(old).Count < start + count)
                {
                    continue;
                }

                List<string> dst = [.. Elements(old)];
                if (SetWithRestore2(dst, [.. Elements(old)], kept, start, count))
                {
                    m[key] = ConfigValue.Vector(dst);
                }
            }

            newCount[slot - 1] = newVariantCount;
            if (count != newVariantCount)
            {
                for (int i = index + 1; i < n; i++)
                {
                    oldStart[i] += newVariantCount - count;
                }
            }
        }

        // 从空建出的键，只要有一个槽不是由该槽的预设写的（补长借了别的槽的值），整键删去，交给缺键处理。
        int columns = m.TryGetValue(ConfigTables.FilamentExtruderVariant, out ConfigValue? fev) ? Elements(fev).Count : n;
        foreach (string key in created)
        {
            if (m.ContainsKey(key) && (!written.TryGetValue(key, out HashSet<int>? slots) || slots.Count < n))
            {
                m.Remove(key);
                diagnostics.AddMessage("W-CFG-ASSUMED.filament_kept_missing", "S-CFG-001 3.6.2", key, "preset:" + filaments[^1].Name, -1, null,
                    new Messages.MessageArg("option", key), new Messages.MessageArg("filament_preset", filaments[^1].Name));
            }
        }

        if (m.ContainsKey(ConfigTables.FilamentExtruderVariant))
        {
            int total = 0;
            foreach (int c in newCount)
            {
                total += c;
            }

            if (total != columns)
            {
                return Num(total) + " / " + Num(columns);
            }

            var rebuilt = new List<string>(total);
            for (int i = 0; i < n; i++)
            {
                for (int j = 0; j < newCount[i]; j++)
                {
                    rebuilt.Add(Num(i + 1));
                }
            }

            m[ConfigTables.FilamentSelfIndex] = ConfigValue.Vector(rebuilt);
        }

        return null;
    }

    /// <summary>
    /// The two bookkeeping columns of one preset: a system preset gives two empty strings; a user preset
    /// gives <c>cli_different_settings</c> against its <c>inherits</c> parent and the parent's name.
    /// </summary>
    private static (string Diff, string Parent) Bookkeeping(ResolvedPreset preset, Dictionary<string, ConfigValue> loaded, PresetTree tree, string type)
    {
        string from = preset.FileMeta("from") ?? string.Empty;
        if (from is not ("User" or "user"))
        {
            return (string.Empty, string.Empty);
        }

        string parentName = preset.FileMeta("inherits") ?? string.Empty;
        return (DifferentSettingsOf(loaded, parentName, preset.Category, type, tree), parentName);
    }

    /// <summary>
    /// <c>cli_different_settings</c>: keys both configurations hold whose values differ (<c>DynamicConfig::diff</c>, key order),
    /// without the preset metadata keys,
    /// joined by ';' (<c>escape_strings_cstyle</c>). Empty when the parent is not in the tree.
    /// </summary>
    private static string DifferentSettingsOf(Dictionary<string, ConfigValue> resolved, string parentName, PresetCategory category, string type, PresetTree tree)
    {
        if (parentName.Length == 0 || tree.Find(category, parentName) is not { } parent)
        {
            return string.Empty;
        }

        Dictionary<string, ConfigValue> parentConfig = PresetCombiner.Loaded(parent, type, new ConfigDiagnostics());
        var keys = new List<string>();
        foreach (KeyValuePair<string, ConfigValue> kv in Sorted(resolved))
        {
            if (Array.IndexOf(NotDifferences, kv.Key) < 0 && parentConfig.TryGetValue(kv.Key, out ConfigValue? pv) && !ProjectPresetLoad.Same(kv.Key, kv.Value, pv))
            {
                keys.Add(kv.Key);
            }
        }

        return string.Join(';', keys);
    }

    /// <summary><c>update_full_config(update_all = true)</c>: every key of the preset replaces the project's, except the skipped ones.</summary>
    private static void Overlay(Dictionary<string, ConfigValue> m, Dictionary<string, ConfigValue> preset)
    {
        foreach (KeyValuePair<string, ConfigValue> kv in preset)
        {
            if (Array.IndexOf(SkippedByOverlay, kv.Key) < 0)
            {
                m[kv.Key] = kv.Value;
            }
        }
    }

    /// <summary>
    /// <c>normalize_filament_values_to_variants</c>: a filament variant key holding one value, or one value
    /// per filament, is laid out one value per column by <c>filament_self_index</c>.
    /// </summary>
    private static void NormalizeToVariants(Dictionary<string, ConfigValue> m)
    {
        List<string>? self = Get(m, ConfigTables.FilamentSelfIndex);
        if (self is null || self.Count == 0)
        {
            return;
        }

        int count = 0;
        foreach (string s in self)
        {
            count = Math.Max(count, IntOf(s));
        }

        if (count <= 0 || count >= self.Count)
        {
            return;
        }

        foreach (string key in FilamentVariantKeys())
        {
            if (!m.TryGetValue(key, out ConfigValue? v) || (Elements(v).Count != count && Elements(v).Count != 1))
            {
                continue;
            }

            IReadOnlyList<string> perFilament = Elements(v);
            var laid = new List<string>(self.Count);
            foreach (string s in self)
            {
                int j = IntOf(s) - 1;
                laid.Add(j >= 0 && j < perFilament.Count ? perFilament[j] : perFilament[0]); // get_at：越界取首值
            }

            m[key] = ConfigValue.Vector(laid);
        }
    }

    /// <summary>
    /// <c>set_with_restore_2(rhs, restore, start, len, skip_error = true)</c>: the <paramref name="len"/> values from <paramref
    /// name="start"/> are replaced by one value per
    /// restore entry: the old value at the entry's index when it is not −1 and in range, else <paramref name="rhs"/>'s value (padded
    /// by its first value).
    /// False when <paramref name="start"/> is past the end (the original throws; the key is left as it was).
    /// </summary>
    private static bool SetWithRestore2(List<string> values, List<string> rhs, int[] restore, int start, int len)
    {
        if (values.Count < start || rhs.Count == 0)
        {
            return false;
        }

        var backup = new List<string>(values);
        if (values.Count < start + len)
        {
            len = values.Count - start;
        }

        if (len > 0)
        {
            values.RemoveRange(start, len);
        }

        while (rhs.Count < restore.Length)
        {
            rhs.Add(rhs[0]);
        }

        for (int i = 0; i < restore.Length; i++)
        {
            values.Insert(start + i, restore[i] != -1 && restore[i] < backup.Count ? backup[restore[i]] : rhs[i]);
        }

        return true;
    }

    /// <summary><c>ConfigOptionVector::set_at</c>: extended by its first value up to <paramref name="i"/>, then element i set.</summary>
    private static void SetAt(List<string> values, string value, int i)
    {
        if (values.Count == 0)
        {
            values.Add(value);
        }

        while (values.Count <= i)
        {
            values.Add(values[0]);
        }

        values[i] = value;
    }

    /// <summary>
    /// <c>filament_settings_id</c> / <c>filament_ids</c>: created at the definition default when missing, padded to <paramref
    /// name="n"/> (<c>resize</c>: an empty vector by
    /// <paramref name="value"/>, else by its first value), then element i set.
    /// </summary>
    private static void SetSlot(Dictionary<string, ConfigValue> m, string key, string value, int n, int i)
    {
        List<string> v = m.TryGetValue(key, out ConfigValue? cur) ? [.. Elements(cur)] : LixDefaults.DefaultValue(key) is { } d ? [.. Elements(d)] : [];
        if (v.Count < n)
        {
            string pad = v.Count == 0 ? value : v[0];
            while (v.Count < n)
            {
                v.Add(pad);
            }
        }

        SetAt(v, value, i);
        m[key] = ConfigValue.Vector(v);
    }

    /// <summary>An expression group: created with <paramref name="size"/> empty strings when empty, then element i set.</summary>
    private static void SetGroup(Dictionary<string, ConfigValue> m, string key, string value, int size, int i)
    {
        List<string> v = m.TryGetValue(key, out ConfigValue? cur) ? [.. Elements(cur)] : [];
        if (v.Count == 0)
        {
            v.AddRange(Repeat(string.Empty, size));
        }

        SetAt(v, value, i);
        m[key] = ConfigValue.Vector(v);
    }

    /// <summary><c>option(key, true)</c>: a missing key is created at its definition default; without one it starts empty and is recorded.</summary>
    private static void Ensure(Dictionary<string, ConfigValue> m, string key, HashSet<string> created)
    {
        if (m.ContainsKey(key))
        {
            return;
        }

        if (!LixDefaults.IsSafetyKey(key) && LixDefaults.DefaultValue(key) is { } d)
        {
            m[key] = d.Shape == ValueShape.Vector ? d : ConfigValue.Vector([d.Text]);
        }
        else
        {
            m[key] = ConfigValue.Vector([]);
            created.Add(key);
        }
    }

    private static IEnumerable<string> FilamentVariantKeys()
    {
        foreach (string key in LixDefaults.AllKeys())
        {
            if (IsFilamentVariant(key))
            {
                yield return key;
            }
        }
    }

    private static bool IsFilamentVariant(string key) => LixDefaults.TryGet(key, out LixDefaults.Entry e) && e.Load.Variant == "filament";

    /// <summary>Vector by the original's option type; a key the original does not define by the value's shape.</summary>
    private static bool IsVector(string key, ConfigValue v) =>
        LixDefaults.TryGet(key, out LixDefaults.Entry e) ? e.Type.EndsWith('s') : v.Shape == ValueShape.Vector;

    private static List<string>? Get(Dictionary<string, ConfigValue> m, string key) => m.TryGetValue(key, out ConfigValue? v) ? [.. Elements(v)] : null;

    /// <summary><c>resize(n, default)</c>: truncated, or extended (an empty vector by <paramref name="pad"/>, else by its first value).</summary>
    private static List<string> Resized(List<string>? v, int n, string pad)
    {
        v ??= [];
        if (v.Count > n)
        {
            v.RemoveRange(n, v.Count - n);
        }

        string fill = v.Count == 0 ? pad : v[0];
        while (v.Count < n)
        {
            v.Add(fill);
        }

        return v;
    }

    private static Outcome Fail(string id, params (string Name, string Value)[] args)
    {
        var a = new Messages.MessageArg[args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            a[i] = new Messages.MessageArg(args[i].Name, args[i].Value);
        }

        return new Outcome(null, id, a);
    }

    private static KeyValuePair<string, ConfigValue>[] Sorted(Dictionary<string, ConfigValue> d)
    {
        var a = new KeyValuePair<string, ConfigValue>[d.Count];
        ((ICollection<KeyValuePair<string, ConfigValue>>)d).CopyTo(a, 0);
        StableSort.Sort(a.AsSpan(), Comparer<KeyValuePair<string, ConfigValue>>.Create((x, y) => string.CompareOrdinal(x.Key, y.Key)));
        return a;
    }

    private static List<string> Repeat(string s, int n)
    {
        var l = new List<string>(n);
        for (int i = 0; i < n; i++)
        {
            l.Add(s);
        }

        return l;
    }

    private static IReadOnlyList<string> Elements(ConfigValue v) => v.Shape == ValueShape.Vector ? v.Elements : [v.Text];

    private static int IntOf(string s) => int.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int v) ? v : 0;

    private static string Num(int v) => v.ToString(CultureInfo.InvariantCulture);
}
