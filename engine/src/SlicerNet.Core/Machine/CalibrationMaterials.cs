using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using SlicerNet.Core.Messages;
using SlicerNet.Core.Session;
using SlicerNet.Core.ToolChange.Report;

namespace SlicerNet.Core.Machine;

/// <summary>标定表 materials 块不合（拒收、配置不变）：<see cref="Text"/> 为 S-MSG-001 的文本。</summary>
public sealed class CalibrationMaterialsException : Exception
{
    public CalibrationMaterialsException(MessageText text)
        : base(text?.Text)
    {
        Text = text ?? throw new ArgumentNullException(nameof(text));
    }

    public MessageText Text { get; }
}

/// <summary>
/// U1-TCO 标定表的 materials 块：解析与核对、按耗材指纹核对绑定、作业中的生效值（S1 停放温度与保温阈值）与 PRINT_SUMMARY 的 <c>materials_applied</c> 回执。
/// 照 Core <c>U1TCO/Materials.cpp</c> 翻译，指纹复用 <see cref="FilamentSettingsFingerprint"/>；失败文本照原版措辞，经 S-MSG-001 <c>E-TCO-MATERIALS.*</c> 输出。
/// </summary>
public static class CalibrationMaterials
{
    public const int MaterialsVersion = 1;

    public const string FamiliesSchema = "tco.material_families/1";

    /// <summary>本库的材料族注册表版本。</summary>
    public const string FamiliesVersion = "2026.10.13-draft";

    private const string Code = "E-TCO-MATERIALS.";

    /// <summary>材料族注册表：族 id、所收 <c>filament_type</c>、塔组。</summary>
    internal static readonly (string Id, string Type, string TowerGroup)[] Families =
    [
        ("PLA", "PLA", "pla"), ("PETG", "PETG", "petg"), ("PET", "PET", "petg"), ("PCTG", "PCTG", "petg"),
        ("ABS", "ABS", "abs"), ("ASA", "ASA", "abs"), ("TPU", "TPU", "tpu"), ("PEBA", "PEBA", "peba"),
        ("PC", "PC", "pc"), ("PA", "PA", "pa"), ("PVA", "PVA", "pva"), ("BVOH", "BVOH", "bvoh"),
        ("HIPS", "HIPS", "hips"),
    ];

    private static readonly string[] Sources = ["measured", "derived", "estimate", "config", "firmware_source"];

    public sealed record SourcedNumber(double Value, string Source, string SourceRef);

    /// <summary>没有的条件不约束。</summary>
    public sealed record DripConditions(double? NozzleDiameterMm, string? NozzleType, string? HotendRevision, double? AmbientTemperatureC, string? FilamentBatch, string? DryState)
    {
        public int Count => (NozzleDiameterMm.HasValue ? 1 : 0) + (NozzleType is null ? 0 : 1) + (HotendRevision is null ? 0 : 1)
            + (AmbientTemperatureC.HasValue ? 1 : 0) + (FilamentBatch is null ? 0 : 1) + (DryState is null ? 0 : 1);
    }

    public sealed record DripObservation(double RateMm3PerS, double AtTemperatureC, string Source, string SourceRef, double? MeasurementWindowS, DripConditions Conditions, bool UpperBoundOnly);

    public sealed record Entry(
        string MaterialKey, string PresetName, string Vendor, string EffectiveProfileSha256, string? FamilyId, string FamilySource, string FamilySourceRef,
        SourcedNumber? ParkedTemperatureC, SourcedNumber? HoldThresholdS, IReadOnlyList<DripObservation> DripObservations);

    /// <summary>绑定按耗材号升序（原版 std::map）。</summary>
    public sealed record Block(string RegistryVersion, IReadOnlyList<Entry> Entries, IReadOnlyList<KeyValuePair<int, int>> Bindings);

    /// <summary>按耗材的生效值：没有块时为 null。</summary>
    public sealed record Effects(IReadOnlyList<double?> ParkedTemperatureC, IReadOnlyList<double?> HoldThresholdS);

    /// <summary>族 id：注册表不收的类型为 null。</summary>
    public static string? FamilyOf(string filamentType)
    {
        foreach ((string id, string type, _) in Families)
        {
            if (string.Equals(filamentType, type, StringComparison.Ordinal))
            {
                return id;
            }
        }

        return null;
    }

    /// <summary>温度取整（同 std::lround：四舍五入，.5 离零），停放温度写入 G-code 时用。</summary>
    internal static int LRound(double v) => (int)(v < 0 ? -Math.Floor(-v + 0.5) : Math.Floor(v + 0.5));

    /// <summary>标定表中是否有 materials 块（不核对）。</summary>
    public static bool HasBlock(JsonElement calibration) => calibration.ValueKind == JsonValueKind.Object && calibration.TryGetProperty("materials", out _);

    /// <summary>
    /// 标定表的 materials 块；表中没有块时 null，任何不合抛 <see cref="CalibrationMaterialsException"/>。
    /// 给了 <paramref name="input"/>（求指纹所用的那份作业输入配置）时另按它核对绑定：耗材存在、指纹相同、族不与 <c>filament_type</c> 矛盾、停放温度不高于温度上限与最低打印温度。
    /// </summary>
    public static Block? Parse(JsonElement calibration, SessionConfig? input)
    {
        if (!calibration.TryGetProperty("materials", out JsonElement m))
        {
            return null;
        }

        OnlyKeys(m, string.Empty, ["materials_version", "family_registry", "registry_version", "entries", "bindings"]);
        JsonElement version = Required(m, string.Empty, "materials_version");
        if (!IsInteger(version) || !version.TryGetInt64(out long v) || v != MaterialsVersion)
        {
            throw Fail("version");
        }

        if (StringOf(Required(m, string.Empty, "family_registry"), ".family_registry", true) != FamiliesSchema)
        {
            throw Fail("registry");
        }

        string registry = StringOf(Required(m, string.Empty, "registry_version"), ".registry_version", true);
        if (registry != FamiliesVersion)
        {
            throw Fail("registry_version", ("version", registry), ("build", FamiliesVersion));
        }

        JsonElement entries = Required(m, string.Empty, "entries");
        if (entries.ValueKind != JsonValueKind.Array)
        {
            throw Fail("array", ("at", ".entries"));
        }

        var list = new List<Entry>();
        var byKey = new Dictionary<string, int>(StringComparer.Ordinal);
        int i = 0;
        foreach (JsonElement e in entries.EnumerateArray())
        {
            string w = ".entries[" + I(i) + "]";
            OnlyKeys(e, w, ["material_key", "profile_identity", "family_id", "parked_temperature_c", "hold_threshold_s", "drip_observations"]);
            string key = StringOf(Required(e, w, "material_key"), w + ".material_key", true);
            if (!byKey.TryAdd(key, list.Count))
            {
                throw Fail("duplicate", ("at", w + ".material_key"), ("key", key));
            }

            JsonElement id = Required(e, w, "profile_identity");
            OnlyKeys(id, w + ".profile_identity", ["preset_name", "vendor", "effective_profile_sha256"]);
            string preset = StringOf(Required(id, w, "preset_name"), w + ".profile_identity.preset_name", true);
            string vendor = StringOf(Required(id, w, "vendor"), w + ".profile_identity.vendor", false);
            string sha = StringOf(Required(id, w, "effective_profile_sha256"), w + ".profile_identity.effective_profile_sha256", true);
            if (!IsSha256Hex(sha))
            {
                throw Fail("sha", ("at", w + ".profile_identity.effective_profile_sha256"));
            }

            string? family = null;
            string familySource = string.Empty, familyRef = string.Empty;
            if (e.TryGetProperty("family_id", out JsonElement f))
            {
                string wf = w + ".family_id";
                OnlyKeys(f, wf, ["value", "source", "source_ref"]);
                family = StringOf(Required(f, wf, "value"), wf + ".value", true);
                if (!Families.Any(x => x.Id == family))
                {
                    throw Fail("family", ("at", wf + ".value"), ("family", family), ("version", registry));
                }

                familySource = SourceOf(f, wf);
                familyRef = StringOf(Required(f, wf, "source_ref"), wf + ".source_ref", true);
            }

            SourcedNumber? parked = e.TryGetProperty("parked_temperature_c", out JsonElement p) ? Sourced(p, w + ".parked_temperature_c") : null;
            SourcedNumber? hold = e.TryGetProperty("hold_threshold_s", out JsonElement h) ? Sourced(h, w + ".hold_threshold_s") : null;
            var drips = new List<DripObservation>();
            if (e.TryGetProperty("drip_observations", out JsonElement d))
            {
                if (d.ValueKind != JsonValueKind.Array)
                {
                    throw Fail("array", ("at", w + ".drip_observations"));
                }

                int k = 0;
                foreach (JsonElement o in d.EnumerateArray())
                {
                    drips.Add(Drip(o, w + ".drip_observations[" + I(k) + "]"));
                    k++;
                }
            }

            list.Add(new Entry(key, preset, vendor, sha, family, familySource, familyRef, parked, hold, drips));
            i++;
        }

        JsonElement bindings = Required(m, string.Empty, "bindings");
        if (bindings.ValueKind != JsonValueKind.Array)
        {
            throw Fail("array", ("at", ".bindings"));
        }

        var bound = new SortedDictionary<int, int>();
        i = 0;
        foreach (JsonElement b in bindings.EnumerateArray())
        {
            string w = ".bindings[" + I(i) + "]";
            OnlyKeys(b, w, ["filament", "material_key"]);
            JsonElement fil = Required(b, w, "filament");
            if (!IsInteger(fil) || !fil.TryGetInt64(out long fv) || fv < 0 || fv > 1000)
            {
                throw Fail("filament_index", ("at", w + ".filament"));
            }

            int filament = (int)fv;
            string key = StringOf(Required(b, w, "material_key"), w + ".material_key", true);
            if (!byKey.TryGetValue(key, out int entry))
            {
                throw Fail("no_entry", ("at", w + ".material_key"), ("key", key));
            }

            if (!bound.TryAdd(filament, entry))
            {
                throw Fail("bound_twice", ("at", w + ".filament"), ("filament", I(filament)));
            }

            i++;
        }

        if (input is not null)
        {
            CheckAgainst(input, list, bound);
        }

        return new Block(registry, list, [.. bound]);
    }

    private static void CheckAgainst(SessionConfig input, List<Entry> entries, SortedDictionary<int, int> bound)
    {
        int filaments = FilamentSettingsFingerprint.FilamentCount(input);
        string[] types = Items(input, "filament_type");
        foreach ((int filament, int index) in bound)
        {
            Entry e = entries[index];
            string fs = I(filament);
            if (filament >= filaments)
            {
                throw Fail("no_filament", ("filament", fs));
            }

            string sha;
            try
            {
                sha = FilamentSettingsFingerprint.Sha256(FilamentSettingsFingerprint.Canonical(input, filament));
            }
            catch (FilamentSettingsException ex)
            {
                // 原版指纹求值的 invalid_argument 在收表处同样转为 TCO_E_SCHEMA，文本为指纹自己的。
                throw new CalibrationMaterialsException(MessageTable.Text(ex.Code, [.. ex.Args.Select(a => new MessageArg(a.Name, a.Value))]));
            }

            if (sha != e.EffectiveProfileSha256)
            {
                throw Fail("stale", ("filament", fs), ("key", e.MaterialKey));
            }

            if (e.FamilyId is { } family && filament < types.Length && FamilyOf(types[filament]) is { } own && own != family)
            {
                throw Fail("contradicts", ("filament", fs), ("family", family), ("type", types[filament]));
            }

            if (e.ParkedTemperatureC is { } parked)
            {
                int high = 0;
                foreach (int t in FilamentInts(input, "nozzle_temperature_range_high", filament))
                {
                    if (t > 0 && (high == 0 || t < high))
                    {
                        high = t;
                    }
                }

                int print = 0;
                foreach (string key in (ReadOnlySpan<string>)["nozzle_temperature", "nozzle_temperature_initial_layer"])
                {
                    foreach (int t in FilamentInts(input, key, filament))
                    {
                        if (t > 0 && (print == 0 || t < print))
                        {
                            print = t;
                        }
                    }
                }

                if (high > 0 && parked.Value > high)
                {
                    throw Fail("parked_range", ("filament", fs), ("limit", I(high)));
                }

                if (print > 0 && parked.Value > print)
                {
                    throw Fail("parked_print", ("filament", fs), ("limit", I(print)));
                }
            }
        }
    }

    /// <summary>观测的选取：温度差 ≤ 5 °C 且所述条件都已知且相等；多条时按来源（measured、derived、estimate、其余）、温度最近、条件最多、确切值先于上限、速率较高、数组靠前。</summary>
    internal static int? SelectDrip(IReadOnlyList<DripObservation> observations, double temperatureC, double? nozzleDiameterMm, string? nozzleType)
    {
        bool Applies(DripObservation d)
        {
            if (Math.Abs(d.AtTemperatureC - temperatureC) > 5)
            {
                return false;
            }

            DripConditions c = d.Conditions;
            if (c.NozzleDiameterMm is double nd && (nozzleDiameterMm is not double ctx || Math.Abs(nd - ctx) > 1e-6))
            {
                return false;
            }

            if (c.NozzleType is { } nt && (nozzleType is null || nt != nozzleType))
            {
                return false;
            }

            // 切片器不知道的头的情况从不匹配。
            return c.HotendRevision is null && c.AmbientTemperatureC is null && c.FilamentBatch is null && c.DryState is null;
        }

        bool Better(DripObservation a, DripObservation b)
        {
            if (SourceRank(a.Source) != SourceRank(b.Source))
            {
                return SourceRank(a.Source) < SourceRank(b.Source);
            }

            double da = Math.Abs(a.AtTemperatureC - temperatureC), db = Math.Abs(b.AtTemperatureC - temperatureC);
            if (da != db)
            {
                return da < db;
            }

            if (a.Conditions.Count != b.Conditions.Count)
            {
                return a.Conditions.Count > b.Conditions.Count;
            }

            if (a.UpperBoundOnly != b.UpperBoundOnly)
            {
                return !a.UpperBoundOnly;
            }

            return a.RateMm3PerS > b.RateMm3PerS;
        }

        int? best = null;
        for (int i = 0; i < observations.Count; i++)
        {
            if (Applies(observations[i]) && (best is not int x || Better(observations[i], observations[x])))
            {
                best = i;
            }
        }

        return best;
    }

    private enum Status
    {
        Applied,
        NotApplicable,
        Unsupported,
        NoConsumer,
        Inactive,
    }

    private static string StatusCode(Status s) => s switch
    {
        Status.Applied => "applied",
        Status.NotApplicable => "not_applicable",
        Status.Unsupported => "unsupported",
        Status.NoConsumer => "no_consumer",
        _ => "inactive",
    };

    /// <summary>
    /// 作业配置（Print::apply 之后）的读法：耗材键按耗材所在头取每耗材一个元素（<see cref="Config.ExpandedConfig.FilamentView"/>），其余键取生效值的各元素。
    /// </summary>
    public static Func<string, string[]> PrintElements(Config.ExpandedConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return key =>
        {
            if (config.FilamentView(key) is { } view)
            {
                var o = new string[view.Count];
                for (int i = 0; i < o.Length; i++)
                {
                    o[i] = view[i]?.Text ?? string.Empty;
                }

                return o;
            }

            return config.Effective.Get(key) is { IsUnparsed: false } v ? Pipeline.Stages.SupportRuleEval.Elements(v.LineText()) : [];
        };
    }

    /// <summary>作业配置的读法：键 → 元素（见 <see cref="PrintElements"/>）。</summary>
    private sealed class PrintView(Func<string, string[]> elements)
    {
        public string[] Elements(string key) => elements(key);

        public bool Flag(string key) => elements(key) is [var t, ..] && t.Trim() is "1" or "true";

        public double Number(string key) => elements(key) is [var t, ..] && Config.ConfigNumber.TryParseDouble(t.Trim(), out double v) ? v : 0;

        /// <summary>越界取第 0 个（同 ConfigOptionVector::get_at）；空表为 0。</summary>
        public double At(string key, int i)
        {
            string[] e = Elements(key);
            if (e.Length == 0)
            {
                return 0;
            }

            return Config.ConfigNumber.TryParseDouble(e[i >= 0 && i < e.Length ? i : 0].Trim(), out double v) ? v : 0;
        }
    }

    private static (Status Status, string Reason) ParkedVerdict(PrintView c, int filament)
    {
        if (c.Flag("single_extruder_multi_material"))
        {
            return (Status.Unsupported, "one heater for every filament");
        }

        if (!c.Flag(GCode.HeaterPlanner.SwitchKey))
        {
            return (Status.Inactive, "u1tco_heater_planner off");
        }

        if (!c.Flag("ooze_prevention"))
        {
            return (Status.Inactive, "ooze_prevention off: parked heads are not cooled");
        }

        if ((int)c.At("nozzle_temperature_range_high", filament) <= 0)
        {
            return (Status.NotApplicable, "no nozzle_temperature_range_high");
        }

        return (Status.Applied, string.Empty);
    }

    /// <summary>
    /// 作业中的生效值：S1 停放温度（降温目标）与保温阈值，按耗材（耗材数取 <c>nozzle_temperature</c> 的元素个数）。
    /// <paramref name="elements"/> 为作业配置的键 → 元素（<see cref="PrintElements"/>）。
    /// </summary>
    public static Effects EffectsOf(Block block, Func<string, string[]> elements)
    {
        ArgumentNullException.ThrowIfNull(block);
        ArgumentNullException.ThrowIfNull(elements);
        var c = new PrintView(elements);
        int filaments = c.Elements("nozzle_temperature").Length;
        var parked = new double?[filaments];
        var hold = new double?[filaments];
        bool planner = c.Flag(GCode.HeaterPlanner.SwitchKey);
        foreach ((int filament, int index) in block.Bindings)
        {
            if (filament >= filaments)
            {
                continue;
            }

            Entry e = block.Entries[index];
            if (e.ParkedTemperatureC is { } p && ParkedVerdict(c, filament).Status == Status.Applied)
            {
                parked[filament] = p.Value;
            }

            if (e.HoldThresholdS is { } h && planner)
            {
                hold[filament] = h.Value;
            }
        }

        return new Effects(parked, hold);
    }

    /// <summary>
    /// PRINT_SUMMARY 的 <c>materials_applied</c>（nlohmann <c>dump(-1)</c> 写法）；没有块时 <c>null</c>。
    /// <paramref name="filamentMaps"/> 为各耗材所用的挤出头（1 起）。
    /// </summary>
    public static string ReceiptJson(Block? block, Func<string, string[]> elements, IReadOnlyList<int> filamentMaps)
    {
        ArgumentNullException.ThrowIfNull(elements);
        ArgumentNullException.ThrowIfNull(filamentMaps);
        if (block is null)
        {
            return "null";
        }

        var c = new PrintView(elements);
        static JobJson Field(Status s, JobJson requested, JobJson effective, string? reason)
        {
            var f = new JobJson.Obj().Add("status", StatusCode(s)).Add("requested", requested).Add("effective", effective);
            if (!string.IsNullOrEmpty(reason))
            {
                f.Add("reason", reason);
            }

            return f;
        }

        int filaments = c.Elements("nozzle_temperature").Length;
        double delta = c.Number("standby_temperature_delta");
        var native = new double[filaments];
        for (int i = 0; i < filaments; i++)
        {
            int idle = (int)c.At("idle_temperature", i);
            native[i] = idle > 0 ? idle : delta != 0 ? Math.Max(0, (int)c.At("nozzle_temperature", i) + delta) : 0;
        }

        bool ooze = c.Flag("ooze_prevention");
        bool planner = c.Flag(GCode.HeaterPlanner.SwitchKey);
        string[] nozzleDiameter = c.Elements("nozzle_diameter");
        string[] nozzleType = c.Elements("nozzle_type");
        var bindings = new JobJson.Arr();
        var bound = new bool[block.Entries.Count];
        var unboundFilaments = new JobJson.Arr();
        var boundSet = new HashSet<int>(block.Bindings.Select(b => b.Key));
        for (int f = 0; f < filaments; f++)
        {
            if (!boundSet.Contains(f))
            {
                unboundFilaments.Add(JobJson.Int(f));
            }
        }

        foreach ((int filament, int index) in block.Bindings)
        {
            Entry e = block.Entries[index];
            bound[index] = true;
            var b = new JobJson.Obj().Add("filament", (long)filament).Add("material_key", e.MaterialKey).Add("effective_profile_sha256", e.EffectiveProfileSha256);
            if (filament >= filaments)
            {
                b.Add("extruder", JobJson.Null).Add("status", "not_applicable").Add("reason", "the print has no such filament");
                bindings.Add(b);
                continue;
            }

            int extruder = filament < filamentMaps.Count ? filamentMaps[filament] : 0;
            b.Add("extruder", extruder > 0 ? JobJson.Int(extruder) : JobJson.Null);
            var fields = new JobJson.Obj();
            if (e.FamilyId is { } family)
            {
                fields.Add("family_id", Field(Status.NoConsumer, JobJson.Str(family), JobJson.Str(family), "no consumer yet (S14)"));
            }

            double nat = native[filament];
            (Status Status, string Reason) verdict = ParkedVerdict(c, filament);
            if (e.ParkedTemperatureC is { } parked)
            {
                // effective：头降到的目标；不生效时为原版规则的值（不开防渗漏时没有）。
                JobJson effective = verdict.Status == Status.Applied ? JobJson.Num(parked.Value) : ooze && nat > 0 ? JobJson.Num(nat) : JobJson.Null;
                fields.Add("parked_temperature_c", Field(verdict.Status, JobJson.Num(parked.Value), effective, verdict.Reason));
            }

            if (e.HoldThresholdS is { } hold)
            {
                fields.Add("hold_threshold_s", Field(planner ? Status.Applied : Status.Inactive, JobJson.Num(hold.Value),
                    planner ? JobJson.Num(hold.Value) : JobJson.Null, planner ? string.Empty : "u1tco_heater_planner off"));
            }

            if (e.DripObservations.Count > 0)
            {
                double at = e.ParkedTemperatureC is { } pt && verdict.Status == Status.Applied ? pt.Value : nat;
                double? diameter = null;
                string? type = null;
                if (extruder > 0)
                {
                    int x = extruder - 1;
                    if (x < nozzleDiameter.Length && Config.ConfigNumber.TryParseDouble(nozzleDiameter[x].Trim(), out double nd))
                    {
                        diameter = nd;
                    }

                    if (x < nozzleType.Length && nozzleType[x].Trim() is { Length: > 0 } nt && nt != "nil")
                    {
                        type = nt;
                    }
                }

                int? pick = SelectDrip(e.DripObservations, at, diameter, type);
                var f = new JobJson.Obj().Add("status", StatusCode(pick is null ? Status.NotApplicable : Status.NoConsumer))
                    .Add("reason", pick is null ? "no observation applies at the parked temperature" : "no consumer yet (S2 drip model)")
                    .Add("matched_at_c", JobJson.Num(at))
                    .Add("selected", pick is int s ? JobJson.Int(s) : JobJson.Null);
                if (pick is int sel)
                {
                    f.Add("upper_bound_only", e.DripObservations[sel].UpperBoundOnly);
                }

                fields.Add("drip_observations", f);
            }

            b.Add("fields", fields);
            bindings.Add(b);
        }

        var unboundEntries = new JobJson.Arr();
        for (int i = 0; i < block.Entries.Count; i++)
        {
            if (!bound[i])
            {
                unboundEntries.Add(JobJson.Str(block.Entries[i].MaterialKey));
            }
        }

        return new JobJson.Obj()
            .Add("materials_version", (long)MaterialsVersion)
            .Add("family_registry", FamiliesSchema)
            .Add("registry_version", block.RegistryVersion)
            .Add("bindings", bindings)
            .Add("unbound_entries", unboundEntries)
            .Add("unbound_filaments", unboundFilaments)
            .ToString();
    }

    // ---- 解析助手 ----

    private static CalibrationMaterialsException Fail(string variant, params MessageArg[] args) => new(MessageTable.Text(Code + variant, args));

    private static string I(int v) => v.ToString(CultureInfo.InvariantCulture);

    /// <summary>nlohmann 的 is_number_integer：JSON 数字的原文不含小数点与指数。</summary>
    private static bool IsInteger(JsonElement v) => v.ValueKind == JsonValueKind.Number && v.GetRawText().AsSpan().IndexOfAny(".eE") < 0;

    /// <summary>须为对象；第一个不认识的键按字节序报（nlohmann 对象为 std::map）。</summary>
    private static void OnlyKeys(JsonElement obj, string where, string[] allowed)
    {
        if (obj.ValueKind != JsonValueKind.Object)
        {
            throw Fail("object", ("at", where));
        }

        string? first = null;
        foreach (JsonProperty p in obj.EnumerateObject())
        {
            if (Array.IndexOf(allowed, p.Name) < 0 && (first is null || string.CompareOrdinal(p.Name, first) < 0))
            {
                first = p.Name;
            }
        }

        if (first is not null)
        {
            throw Fail("unknown_field", ("at", where), ("field", first));
        }
    }

    private static JsonElement Required(JsonElement obj, string where, string key) =>
        obj.TryGetProperty(key, out JsonElement v) ? v : throw Fail("missing", ("at", where), ("field", key));

    private static string StringOf(JsonElement v, string where, bool nonEmpty)
    {
        if (v.ValueKind != JsonValueKind.String)
        {
            throw Fail("string", ("at", where));
        }

        string s = v.GetString()!;
        if (nonEmpty && s.Length == 0)
        {
            throw Fail("empty", ("at", where));
        }

        return s;
    }

    private static double NonNegative(JsonElement v, string where)
    {
        if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out double d) || !double.IsFinite(d) || d < 0)
        {
            throw Fail("number", ("at", where));
        }

        return d;
    }

    private static string SourceOf(JsonElement obj, string where)
    {
        string s = StringOf(Required(obj, where, "source"), where + ".source", true);
        if (Array.IndexOf(Sources, s) < 0)
        {
            throw Fail("source", ("at", where + ".source"), ("source", s));
        }

        return s;
    }

    private static SourcedNumber Sourced(JsonElement v, string where)
    {
        OnlyKeys(v, where, ["value", "source", "source_ref"]);
        double value = NonNegative(Required(v, where, "value"), where + ".value");
        string source = SourceOf(v, where);
        return new SourcedNumber(value, source, StringOf(Required(v, where, "source_ref"), where + ".source_ref", true));
    }

    private static DripObservation Drip(JsonElement v, string where)
    {
        OnlyKeys(v, where, ["drip_rate_mm3_per_s", "at_temperature_c", "source", "source_ref", "measurement_window_s", "conditions", "upper_bound_only"]);
        double rate = NonNegative(Required(v, where, "drip_rate_mm3_per_s"), where + ".drip_rate_mm3_per_s");
        double at = NonNegative(Required(v, where, "at_temperature_c"), where + ".at_temperature_c");
        string source = SourceOf(v, where);
        string sourceRef = StringOf(Required(v, where, "source_ref"), where + ".source_ref", true);
        double? window = null;
        if (v.TryGetProperty("measurement_window_s", out JsonElement mw))
        {
            window = NonNegative(mw, where + ".measurement_window_s");
            if (window <= 0)
            {
                throw Fail("positive", ("at", where + ".measurement_window_s"));
            }
        }

        if (source == "measured" && window is null)
        {
            throw Fail("window", ("at", where));
        }

        bool upper = false;
        if (v.TryGetProperty("upper_bound_only", out JsonElement ub))
        {
            if (ub.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                throw Fail("boolean", ("at", where + ".upper_bound_only"));
            }

            upper = ub.ValueKind == JsonValueKind.True;
        }

        double? nozzleDiameter = null, ambient = null;
        string? nozzleType = null, hotend = null, batch = null, dry = null;
        if (v.TryGetProperty("conditions", out JsonElement cond))
        {
            string w = where + ".conditions";
            OnlyKeys(cond, w, ["nozzle_diameter_mm", "nozzle_type", "hotend_revision", "ambient_temperature_c", "filament_batch", "dry_state"]);
            // 原版按键的字节序逐项读（std::map）。
            foreach (JsonProperty f in cond.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                string wf = w + "." + f.Name;
                switch (f.Name)
                {
                    case "nozzle_diameter_mm":
                        nozzleDiameter = NonNegative(f.Value, wf);
                        if (nozzleDiameter <= 0)
                        {
                            throw Fail("positive", ("at", wf));
                        }

                        break;
                    case "ambient_temperature_c":
                        ambient = NonNegative(f.Value, wf);
                        break;
                    case "nozzle_type":
                        nozzleType = StringOf(f.Value, wf, true);
                        break;
                    case "hotend_revision":
                        hotend = StringOf(f.Value, wf, true);
                        break;
                    case "filament_batch":
                        batch = StringOf(f.Value, wf, true);
                        break;
                    default:
                        dry = StringOf(f.Value, wf, true);
                        break;
                }
            }
        }

        return new DripObservation(rate, at, source, sourceRef, window, new DripConditions(nozzleDiameter, nozzleType, hotend, ambient, batch, dry), upper);
    }

    private static bool IsSha256Hex(string s) => s.Length == 64 && s.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    private static int SourceRank(string s) => s switch
    {
        "measured" => 0,
        "derived" => 1,
        "estimate" => 2,
        _ => 3,
    };

    /// <summary>输入配置中一个键的元素（读不成为空）。</summary>
    private static string[] Items(SessionConfig config, string key) =>
        config.TryGetExact(key, out string text) && NativeOptionCodec.TryGetSpec(key, out NativeOptionSpec spec) && NativeOptionCodec.TryParseItems(spec, text, out string[] items)
            ? items : [];

    /// <summary>整数键中本耗材的各列：按变体布局、按耗材或单值。</summary>
    private static List<int> FilamentInts(SessionConfig config, string key, int filament)
    {
        var o = new List<int>();
        if (!config.TryGetExact(key, out string text) || !NativeOptionCodec.TryGetSpec(key, out NativeOptionSpec spec) || spec.Kind != NativeKind.Ints
            || !NativeOptionCodec.TryParseItems(spec, text, out string[] items))
        {
            return o;
        }

        static int Int(string s) => int.TryParse(s.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int v) ? v : 0;
        int n = items.Length, filaments = FilamentSettingsFingerprint.FilamentCount(config);
        string[] self = Items(config, "filament_self_index");
        if (string.Equals(spec.Load.Variant, "filament", StringComparison.Ordinal) && n == self.Length && n != 0)
        {
            for (int c = 0; c < n; c++)
            {
                if (Int(self[c]) == filament + 1)
                {
                    o.Add(Int(items[c]));
                }
            }
        }
        else if (n == filaments)
        {
            o.Add(Int(items[filament]));
        }
        else if (n == 1)
        {
            o.Add(Int(items[0]));
        }

        return o;
    }
}
