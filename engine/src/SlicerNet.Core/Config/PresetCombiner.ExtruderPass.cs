using System;
using System.Collections.Generic;
using System.Globalization;

namespace SlicerNet.Core.Config;

/// <summary>A selection needs the original's per-head composition (PerHeadProcess), which SliceCore does not do yet.</summary>
public sealed class PerHeadCompositionException(string message) : Exception(message);

public static partial class PresetCombiner
{
    /// <summary>Vector types the original's column pass rewrites〔Lix `PrintConfig.cpp`〕; other types are left alone.</summary>
    private static readonly string[] NarrowedTypes = ["coStrings", "coInts", "coFloats", "coPercents", "coFloatsOrPercents", "coBools", "coEnums"];

    /// <summary><c>NozzleVolumeType</c> names by value〔Lix `PrintConfig.hpp`, `PrintConfig.cpp`〕; 4 is reserved.</summary>
    private static readonly string?[] VolumeTypeNames = ["Standard", "High Flow", "Hybrid", "TPU High Flow", null, "E3D High Flow", "Extra High Flow"];

    private const string Hybrid = "Hybrid";
    private const string Standard = "Standard";

    /// <summary>Name of nozzle volume type <paramref name="value"/>, or null outside the original's range.</summary>
    public static string? VolumeTypeName(int value) => value >= 0 && value < VolumeTypeNames.Length ? VolumeTypeNames[value] : null;

    /// <summary>The apply_extruder = true column pass〔Lix `PresetBundle.cpp`, `PrintConfig.cpp`〕.</summary>
    private sealed class ExtruderPass(IReadOnlyList<int> filamentMaps, IReadOnlyList<int> volumeMaps, IReadOnlyDictionary<string, ConfigValue> project)
    {
        /// <summary>The project layer (Lix <c>project_config</c>): project options it holds replace their definition defaults.</summary>
        public IReadOnlyDictionary<string, ConfigValue> Project => project;

        /// <summary>Keys replaced in the loaded printer preset (<c>printerOverrides</c>).</summary>
        public IReadOnlyDictionary<string, ConfigValue>? PrinterOverrides { get; init; }

        /// <summary>Keys replaced in the loaded process preset (<c>processOverrides</c>).</summary>
        public IReadOnlyDictionary<string, ConfigValue>? ProcessOverrides { get; init; }

        /// <summary>Keys replaced in each slot's loaded filament preset (a reopened project's filament edits); null entries change nothing.</summary>
        public IReadOnlyList<IReadOnlyDictionary<string, ConfigValue>?>? FilamentOverrides { get; init; }

        /// <summary>
        /// false：不做列遍历（原版 <c>full_fff_config(apply_extruder = false, maps, volumes, for_print = true)</c>〔Lix PresetBundle.cpp〕，
        /// 逐头工艺组合在这份未展开的配置上做）。只设 <c>filament_volume_map</c>，打印机、工艺、耗材的变体列都不收窄，耗材按 apply_extruder = false 拼接。
        /// </summary>
        public bool Expand { get; init; } = true;

        private int extruders = 1;
        private bool different;
        private int volumeCount = 1;
        private List<string>[] volumeTypes = [];

        /// <summary>The request's maps padded to <paramref name="n"/> slots (1 / Standard), as the original resizes them.</summary>
        public List<string> FilamentMaps(int n)
        {
            var maps = new List<string>(n);
            for (int i = 0; i < n; i++)
            {
                maps.Add((i < filamentMaps.Count ? filamentMaps[i] : 1).ToString(CultureInfo.InvariantCulture));
            }

            return maps;
        }

        private int VolumeMap(int slot) => slot < volumeMaps.Count ? volumeMaps[slot] : 0;

        /// <summary>The printer and process variant keys of <paramref name="out_"/> narrowed to the heads.</summary>
        public void NarrowMachine(Dictionary<string, ConfigValue> out_, int filaments)
        {
            var volumes = new List<string>(filaments);
            for (int i = 0; i < filaments; i++)
            {
                volumes.Add(VolumeMap(i).ToString(CultureInfo.InvariantCulture));
            }

            out_["filament_volume_map"] = ConfigValue.Vector(volumes);
            if (!Expand)
            {
                return;
            }

            different = SupportsDifferentExtruders(out_, out extruders);
            volumeCount = NozzleVolumeCount(out_, extruders, out volumeTypes);
            if (extruders > 1 || different)
            {
                // Lix keeps variant_1 before variant_2: the variant_2 slots are resolved on the id / variant lists the first pass rewrote.
                Narrow(out_, out_, "printer", "printer_extruder_id", "printer_extruder_variant", 1, 0, Standard);
                Narrow(out_, out_, "printer2", "printer_extruder_id", "printer_extruder_variant", 2, 0, Standard);
                Narrow(out_, out_, "print", "print_extruder_id", "print_extruder_variant", 1, 0, Standard);
            }
        }

        /// <summary>Filament <paramref name="slot"/> narrowed to the column of the head it maps to.</summary>
        public void NarrowFilament(Dictionary<string, ConfigValue> filament, Dictionary<string, ConfigValue> printer, int slot)
        {
            if (!Expand)
            {
                return;
            }

            bool multiVariant = filament.TryGetValue(ConfigTables.FilamentExtruderVariant, out ConfigValue? fv) && filament.TryGetValue("filament_diameter", out ConfigValue? fd)
                && Elements(fv).Count > Elements(fd).Count;
            if (extruders > 1 || different || multiVariant)
            {
                int head = slot < filamentMaps.Count ? filamentMaps[slot] : 1;
                Narrow(filament, printer, "filament", string.Empty, ConfigTables.FilamentExtruderVariant, 1, head, VolumeTypeName(VolumeMap(slot)) ?? Standard);
            }
        }

        /// <summary>`support_different_extruders`: more than one distinct entry over the heads' variant lists.</summary>
        private static bool SupportsDifferentExtruders(Dictionary<string, ConfigValue> config, out int extruders)
        {
            extruders = 1;
            if (!config.TryGetValue("nozzle_diameter", out ConfigValue? nd))
            {
                return false;
            }

            extruders = Elements(nd).Count;
            var set = new SortedSet<string>(StringComparer.Ordinal);
            if (config.TryGetValue("extruder_variant_list", out ConfigValue? list))
            {
                for (int i = 0; i < extruders; i++)
                {
                    foreach (string v in CompressedSplit(At(Elements(list), i)))
                    {
                        set.Add(v);
                    }
                }
            }

            return set.Count > 1;
        }

        /// <summary>`get_extruder_nozzle_volume_count`. Per-head nozzle statistics (several sub-nozzles per head) are not composed
        /// here: a configuration that carries any is a per-head composition.</summary>
        private static int NozzleVolumeCount(Dictionary<string, ConfigValue> config, int extruders, out List<string>[] types)
        {
            types = new List<string>[extruders];
            for (int i = 0; i < extruders; i++)
            {
                types[i] = [];
            }

            if (config.TryGetValue("extruder_nozzle_stats", out ConfigValue? stats) && Elements(stats).Count == extruders)
            {
                foreach (string s in Elements(stats))
                {
                    if (s.Length > 0)
                    {
                        throw new PerHeadCompositionException("Tool heads with several nozzles are not supported by SliceCore yet.");
                    }
                }

                return 0;
            }

            return extruders;
        }

        /// <summary>`update_values_to_printer_extruders`: the keys of variant set <paramref name="set"/> reduced to one column per
        /// head, or to the column of head <paramref name="extruderId"/>.</summary>
        private void Narrow(Dictionary<string, ConfigValue> config, Dictionary<string, ConfigValue> printer, string set, string idName, string variantName,
            int stride, int extruderId, string filamentVolume)
        {
            if (!printer.TryGetValue("extruder_type", out ConfigValue? et) || !printer.TryGetValue("nozzle_volume_type", out ConfigValue? nvt))
            {
                return;
            }

            IReadOnlyList<string> types = Elements(et);
            IReadOnlyList<string> volumes = Elements(nvt);
            var index = new List<int>();
            var slotExtruders = new List<int>();
            var slotVariants = new List<string?>();
            if (extruderId > 0 && extruderId <= extruders)
            {
                string type = At(types, extruderId - 1);
                string volume = At(volumes, extruderId - 1);
                if (volume == Hybrid)
                {
                    volume = filamentVolume;
                }

                // A miss reads the first column (get_at of a negative index), as the original does for single-column presets.
                index.Add(IndexForExtruder(config, extruderId, idName, type, volume, variantName));
            }
            else
            {
                if (idName == "print_extruder_id")
                {
                    EnsureProcessVariantColumns(config, printer);
                }

                for (int e = 0; e < extruders; e++)
                {
                    string type = At(types, e);
                    string volume = At(volumes, e);
                    bool perType = volumeCount > extruders || volume == Hybrid;
                    int count = perType ? volumeTypes[e].Count : 1;
                    for (int k = 0; k < count; k++)
                    {
                        if (perType)
                        {
                            volume = volumeTypes[e][k];
                        }

                        int slot = IndexForExtruder(config, e + 1, idName, type, volume, variantName);
                        slotExtruders.Add(slot < 0 ? 0 : e + 1);
                        string? slotVariant = null;
                        if (idName == "printer_extruder_id" && slot >= 0 && volume != Hybrid && config.TryGetValue(variantName, out ConfigValue? vv)
                            && slot < Elements(vv).Count && Elements(vv)[slot] != VariantString(type, volume))
                        {
                            slotVariant = VariantString(type, volume);
                        }

                        slotVariants.Add(slotVariant);
                        if (slot < 0)
                        {
                            if (idName == "print_extruder_id" && IsPerHeadLayout(config))
                            {
                                throw new PerHeadCompositionException("Per-head process layouts are not supported by SliceCore yet.");
                            }

                            slot = 0;
                        }

                        index.Add(slot);
                    }
                }
            }

            foreach (string key in LixDefaults.AllKeys())
            {
                if (!LixDefaults.TryGet(key, out LixDefaults.Entry e) || e.Load.Variant != set || Array.IndexOf(NarrowedTypes, e.Type) < 0
                    || !config.TryGetValue(key, out ConfigValue? v))
                {
                    continue;
                }

                IReadOnlyList<string> el = Elements(v);
                if (el.Count == 0)
                {
                    continue;
                }

                var items = new List<string>(index.Count * stride);
                foreach (int column in index)
                {
                    for (int i = 0; i < stride; i++)
                    {
                        int at = (column * stride) + i;
                        items.Add(at >= 0 && at < el.Count ? el[at] : el[0]);
                    }
                }

                config[key] = ConfigValue.Vector(items);
            }

            if (slotExtruders.Count > 0 && InSet(idName, set) && config.TryGetValue(idName, out ConfigValue? ids) && Elements(ids).Count == slotExtruders.Count)
            {
                var rewritten = new List<string>(Elements(ids));
                for (int s = 0; s < slotExtruders.Count; s++)
                {
                    if (slotExtruders[s] > 0)
                    {
                        rewritten[s] = slotExtruders[s].ToString(CultureInfo.InvariantCulture);
                    }
                }

                config[idName] = ConfigValue.Vector(rewritten);
            }

            if (InSet(variantName, set) && config.TryGetValue(variantName, out ConfigValue? variants) && Elements(variants).Count == slotVariants.Count)
            {
                var renamed = new List<string>(Elements(variants));
                for (int s = 0; s < slotVariants.Count; s++)
                {
                    if (slotVariants[s] is { } name)
                    {
                        renamed[s] = name;
                    }
                }

                config[variantName] = ConfigValue.Vector(renamed);
            }
        }

        private static bool InSet(string key, string set) => key.Length > 0 && LixDefaults.TryGet(key, out LixDefaults.Entry e) && e.Load.Variant == set;

        /// <summary>`get_index_for_extruder`: the column of head <paramref name="id"/> (1-based) for its variant; -1 when none.</summary>
        internal static int IndexForExtruder(Dictionary<string, ConfigValue> config, int id, string idName, string type, string volume, string variantName)
        {
            int ret = -1;
            if (config.TryGetValue(variantName, out ConfigValue? vv))
            {
                IReadOnlyList<string> variants = Elements(vv);
                IReadOnlyList<string>? ids = idName.Length > 0 && config.TryGetValue(idName, out ConfigValue? iv) ? Elements(iv) : null;
                bool complete = ids is not null && ids.Count >= variants.Count;
                if (volume == Hybrid)
                {
                    volume = Standard;
                }

                string wanted = VariantString(type, volume);
                for (int i = 0; i < variants.Count; i++)
                {
                    if (wanted != variants[i])
                    {
                        continue;
                    }

                    if (ids is null || (complete ? IntAt(ids, i) : GeneratedId(config, i)) == id)
                    {
                        ret = i;
                        break;
                    }
                }

                // Flow-only process columns (all ids equal, all variants distinct): each head reads the column of its flow.
                if (ret < 0 && idName == "print_extruder_id" && complete && variants.Count > 1)
                {
                    bool flowOnly = true;
                    for (int i = 1; i < variants.Count && flowOnly; i++)
                    {
                        flowOnly = IntAt(ids!, i) == IntAt(ids!, 0);
                        for (int o = 0; o < i && flowOnly; o++)
                        {
                            flowOnly = variants[i] != variants[o];
                        }
                    }

                    if (flowOnly)
                    {
                        ret = IndexOf(variants, wanted);
                    }
                }
            }

            // A printer table without a column for the head's flow reads the head's Standard column.
            if (ret < 0 && idName == "printer_extruder_id" && volume != Standard)
            {
                ret = IndexForExtruder(config, id, idName, type, Standard, variantName);
            }

            return ret;
        }

        /// <summary>The 1-based head of variant entry <paramref name="target"/> counted over <c>extruder_variant_list</c>; 0 when none.</summary>
        private static int GeneratedId(Dictionary<string, ConfigValue> config, int target)
        {
            if (!config.TryGetValue("extruder_variant_list", out ConfigValue? list))
            {
                return 0;
            }

            int n = 0;
            IReadOnlyList<string> heads = Elements(list);
            for (int h = 0; h < heads.Count; h++)
            {
                foreach (string raw in CompressedSplit(heads[h]))
                {
                    if (raw.Trim().Length == 0)
                    {
                        continue;
                    }

                    if (n == target)
                    {
                        return h + 1;
                    }

                    n++;
                }
            }

            return 0;
        }

        /// <summary>`ensure_process_variant_columns`: a one-column process table spread over the printer's variant list.</summary>
        private static void EnsureProcessVariantColumns(Dictionary<string, ConfigValue> config, Dictionary<string, ConfigValue> printer)
        {
            if (!config.TryGetValue("print_extruder_id", out ConfigValue? id) || !config.TryGetValue("print_extruder_variant", out ConfigValue? variant)
                || !printer.TryGetValue("extruder_variant_list", out ConfigValue? list) || Elements(id).Count != 1 || Elements(variant).Count != 1)
            {
                return;
            }

            var ids = new List<string>();
            var variants = new List<string>();
            IReadOnlyList<string> heads = Elements(list);
            for (int h = 0; h < heads.Count; h++)
            {
                foreach (string raw in CompressedSplit(heads[h]))
                {
                    string token = raw.Trim();
                    if (token.Length > 0)
                    {
                        ids.Add((h + 1).ToString(CultureInfo.InvariantCulture));
                        variants.Add(token);
                    }
                }
            }

            if (ids.Count > 1)
            {
                config["print_extruder_id"] = ConfigValue.Vector(ids);
                config["print_extruder_variant"] = ConfigValue.Vector(variants);
            }
        }

        /// <summary>A process table with per-head columns (PerHeadProcess `is_wide`): any per-head override marker set.</summary>
        private static bool IsPerHeadLayout(Dictionary<string, ConfigValue> config)
        {
            if (config.TryGetValue("print_extruder_override", out ConfigValue? o))
            {
                foreach (string s in Elements(o))
                {
                    if (s.Length > 0)
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static string VariantString(string type, string volume) => type + " " + volume;

        /// <summary>boost::split on ',' with token_compress_on: adjacent separators count once; a leading or trailing one gives an empty token.</summary>
        private static List<string> CompressedSplit(string s)
        {
            string[] parts = s.Split(',');
            var tokens = new List<string> { parts[0] };
            for (int i = 1; i < parts.Length; i++)
            {
                if (parts[i].Length > 0 || i == parts.Length - 1)
                {
                    tokens.Add(parts[i]);
                }
            }

            return tokens;
        }

        private static string At(IReadOnlyList<string> el, int i) => i < el.Count ? el[i] : el.Count > 0 ? el[0] : string.Empty;

        private static int IntAt(IReadOnlyList<string> el, int i) =>
            int.TryParse(At(el, i), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : 0;

        private static int IndexOf(IReadOnlyList<string> el, string s)
        {
            for (int i = 0; i < el.Count; i++)
            {
                if (el[i] == s)
                {
                    return i;
                }
            }

            return -1;
        }
    }

    /// <summary>The apply_extruder = true join〔Lix `PresetBundle.cpp`〕: a scalar takes the first filament's value, a vector one value
    /// per filament (its first, after the column pass); <c>filament_self_index</c> is not renumbered.</summary>
    private static void JoinFirstValues(Dictionary<string, ConfigValue> out_, List<Dictionary<string, ConfigValue>> full, IReadOnlyList<ResolvedPreset> filaments, ConfigDiagnostics diagnostics)
    {
        foreach (string key in LixDefaults.KeysOfPresetType(Filament))
        {
            if (key is "compatible_prints" or "compatible_printers" || !LixDefaults.TryGet(key, out LixDefaults.Entry e))
            {
                continue;
            }

            if (!IsVector(e))
            {
                if (full[0].TryGetValue(key, out ConfigValue? first))
                {
                    out_[key] = first;
                }

                continue;
            }

            var items = new List<string>(full.Count);
            string? missingIn = null;
            for (int i = 0; i < full.Count; i++)
            {
                if (!full[i].TryGetValue(key, out ConfigValue? v) || Elements(v).Count == 0)
                {
                    missingIn = filaments[i].Name;
                    break;
                }

                items.Add(Elements(v)[0]);
            }

            if (missingIn is not null)
            {
                out_.Remove(key);
                diagnostics.AddMessage("W-CFG-ASSUMED.filament_kept_missing", "S-CFG-001 3.6.2", key, "preset:" + missingIn, -1, null, new Messages.MessageArg("option", key), new Messages.MessageArg("filament_preset", missingIn));
                continue;
            }

            out_[key] = ConfigValue.Vector(items);
        }
    }
}
