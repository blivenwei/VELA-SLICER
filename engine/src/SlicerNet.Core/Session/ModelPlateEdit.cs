using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Orientation;

namespace SlicerNet.Core.Session;

/// <summary>
/// model-plate-op 的一个请求（已过 Worker 与原版两层检查）。<see cref="Plate"/>、<see cref="Target"/> 没给时为 -1；
/// <see cref="Instances"/> 为不带 plate 的 orient 所列实例（按 (对象, 实例) 升序、不重复）。
/// </summary>
public sealed record PlateOpRequest(
    string Op,
    int Plate,
    int Target,
    bool? Locked,
    string? Name,
    JsonElement? Config,
    IReadOnlyList<(int Object, int Instance)>? Instances,
    string OwnedPath)
{
    /// <summary>lock 与 rename 不改切片输入（不释放作业、不作废预览）。</summary>
    public bool ChangesSliceInput => Op is not ("lock" or "rename");

    public bool IsOrient => Op == "orient";
}

/// <summary>
/// model-plate-op：模型模式场景的盘编辑（add / delete / move / lock / rename / settings / orient）。只建候选，不发布；由调用方写 owned 3MF 后 CAS 换入。照译〔RC2
/// model_plate_ops.inc、model_plates.inc、plate_settings.inc〕，规则出自〔Lix PartPlate.cpp、OrientJob.cpp、Orient.cpp〕。add 至多 36 块盘；delete
/// 只删空盘（本产品的决定，Lix 允许删有物体的盘），最后一块不能删；lock / rename 只改盘记录，不改切片输入；orient 把盘上（或所列）可打印实例按"最小支撑面积"转到最优朝向并落床，锁定的盘不转。原版另有"增盘时复用已写的 owned
/// 包"的捷径（只是写得快）；这里总是整包重写，报告 <c>archiveReused</c> 恒为 false。原版在删盘、换盘时把逐盘的逐层自定义 G 代码一并改号；会话不保存逐层自定义 G 代码，无此一步。
/// </summary>
public static class ModelPlateEdit
{
    public const string Command = "model-plate-op";

    /// <summary>Worker 一层的形状不合。</summary>
    public const string ShapeMessage = "model-plate-op takes op, plate, locked, name and ownedPath.";

    /// <summary>ownedPath 不合。</summary>
    public const string OwnedMessage = "model-plate-op ownedPath must be a new owned .3mf path.";

    private const int MaxNameBytes = 255;
    private const int MaxOrientInstances = 4096;

    private static readonly string[] Fields = ["op", "plate", "locked", "name", "target", "ownedPath", "config", "instances"];

    /// <summary>盘层可改的键。</summary>
    private static readonly string[] PlateKeys = ["curr_bed_type", "print_sequence", "spiral_mode", "first_layer_print_sequence", "other_layers_print_sequence", "other_layers_print_sequence_nums"];

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>载荷的 op 是 "orient"（应用 Worker 把它作为受理后后台运行的长操作）。</summary>
    public static bool IsOrient(JsonElement payload) =>
        payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("op", out JsonElement op) && op.ValueKind == JsonValueKind.String && op.ValueEquals("orient");

    /// <summary>
    /// 解析请求。先照应用 Worker 查形状（不合回 <see cref="ShapeMessage"/> / <see cref="OwnedMessage"/>），再照原版 decode_plate_op_request 查。失败时返回
    /// InvalidArgument。
    /// </summary>
    public static SessionOutcome Parse(JsonElement payload, out PlateOpRequest? request)
    {
        request = null;
        if (!ShapeOk(payload, out string? op, out int plate, out int target, out bool? locked, out string? name, out JsonElement? config, out List<(int, int)>? instances))
        {
            return Invalid(ShapeMessage);
        }

        if (!payload.TryGetProperty("ownedPath", out JsonElement owned) || owned.ValueKind != JsonValueKind.String || !TryText(owned, out string? ownedText) || !ValidPath(ownedText))
        {
            return Invalid(OwnedMessage);
        }

        // 原版：ownedPath 的形状在逐键循环里查（先于下面各条）。
        if (InstanceTransformEdit.CheckOwnedPath(ownedText!, out string? full) is { } shape)
        {
            return Invalid(shape);
        }

        bool explicitInstances = instances is not null;
        if (op != "add" && !explicitInstances && plate < 0)
        {
            return Invalid("plate is required for " + op);
        }

        if (op == "move" && target < 0)
        {
            return Invalid("target is required for move");
        }

        if (op == "move" && target == plate)
        {
            return Invalid("Move requires different plate indices");
        }

        if (op == "lock" && locked is null)
        {
            return Invalid("locked is required for lock");
        }

        if (op == "rename" && name is null)
        {
            return Invalid("name is required for rename");
        }

        if (op == "settings" && config is null)
        {
            return Invalid("config is required for settings");
        }

        if (op != "settings" && config is not null)
        {
            return Invalid("config is only accepted for settings");
        }

        (int, int)[]? ordered = null;
        if (instances is not null)
        {
            ordered = [.. instances];
            StableSort.Sort<(int, int)>(ordered); // 原版 std::set 按 (对象, 实例) 升序
        }

        request = new PlateOpRequest(op!, plate, target, locked, name, config, ordered, full!);
        return new SessionOutcome(SessionOutcome.Success, null);
    }

    /// <summary>
    /// 对 <paramref name="current"/> 施行 <paramref name="request"/>。成功时 <see cref="SessionOutcome.State"/> 为候选状态，
    /// <see cref="SessionOutcome.ReportJson"/> 为报告。orient 时 <paramref name="progress"/> 收 0..85 的百分比；<paramref name="cancel"/> 生效时回
    /// Cancelled。
    /// </summary>
    public static SessionOutcome Run(DocumentState current, PlateOpRequest request, Action<int>? progress, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(request);
        PlateLayout? layout = PlateLayout.TryCreate(current.Config, current.Plates.Length, out string? layoutError);
        if (layout is null)
        {
            return SessionOutcome.Fail("ConfigurationInvalid", layoutError!);
        }

        int count = layout.PlateCount;
        bool explicitInstances = request.Instances is not null;
        if (request.Op != "add" && !explicitInstances && request.Plate >= count)
        {
            return Invalid("Plate index outside the scene's plates");
        }

        if (request.Op == "move" && request.Target >= count)
        {
            return Invalid("Target plate index outside the scene's plates");
        }

        ImmutableArray<DocumentObject> objects = current.Objects;
        int?[][] plateOf = ModelPlates.Membership(objects, layout);
        ulong nextId = current.NextId;
        ImmutableArray<DocumentPlate>.Builder set = ModelPlates.PlateSet(current, count, ref nextId);
        int reportPlate = request.Plate;
        int reportCount = count;
        int k = Math.Max(0, request.Plate);
        Action<Utf8JsonWriter>? extra = null;
        string? extraBefore = null;
        switch (request.Op)
        {
            case "add":
            {
                if (count >= ModelPlates.MaxPlates)
                {
                    return Invalid("The project has the most plates (36)");
                }

                PlateLayout grown = PlateLayout.TryCreate(current.Config, count + 1)!;
                objects = ModelPlates.MoveWithPlates(objects, plateOf, layout, grown, p => p);
                set.Add(ModelPlates.EmptyPlate(ref nextId));
                reportPlate = count;
                reportCount = count + 1;
                break;
            }

            case "delete":
            {
                if (count <= 1)
                {
                    return Invalid("Only one plate left, it cannot be deleted");
                }

                foreach (int?[] instances in plateOf)
                {
                    foreach (int? p in instances)
                    {
                        if (p == k)
                        {
                            return Invalid("Only an empty plate can be deleted");
                        }
                    }
                }

                PlateLayout shrunk = PlateLayout.TryCreate(current.Config, count - 1)!;
                objects = ModelPlates.MoveWithPlates(objects, plateOf, layout, shrunk, p => p < k ? p : p - 1);
                set.RemoveAt(k);
                reportCount = count - 1;
                break;
            }

            case "move":
            {
                int source = request.Plate, target = request.Target;
                objects = ModelPlates.MoveWithPlates(objects, plateOf, layout, layout, p =>
                {
                    if (p == source)
                    {
                        return target;
                    }

                    if (source < target && p > source && p <= target)
                    {
                        return p - 1;
                    }

                    if (source > target && p >= target && p < source)
                    {
                        return p + 1;
                    }

                    return p;
                });
                DocumentPlate moved = set[k];
                set.RemoveAt(k);
                set.Insert(target, moved);
                reportPlate = target;
                extra = w => w.WriteNumber("target", target);
                break;
            }

            case "lock":
            {
                bool locked = request.Locked!.Value;
                set[k] = set[k] with { Locked = locked };
                extraBefore = "locked";
                break;
            }

            case "rename":
            {
                set[k] = set[k] with { Name = request.Name! };
                extraBefore = "name";
                break;
            }

            case "settings":
            {
                SessionOutcome? failed = Settings(current, request, plateOf, set, k, ref objects);
                if (failed is not null)
                {
                    return failed;
                }

                break;
            }

            default:
            {
                SessionOutcome? failed = Orient(current, request, plateOf, set, k, progress, cancel, ref objects, out string? items, out int oriented);
                if (failed is not null)
                {
                    return failed;
                }

                extraBefore = "orient";
                extra = w =>
                {
                    w.WritePropertyName("items");
                    w.WriteRawValue(items!);
                    w.WriteString("op", request.Op);
                    w.WriteNumber("oriented", oriented);
                };
                break;
            }
        }

        // 报告：nlohmann 对象按键名字节序输出（archiveReused, items, locked, name, op, oriented, plate, plateCount, target）。
        string report = ModelPlates.Report(w =>
        {
            w.WriteStartObject();
            w.WriteBoolean("archiveReused", false);
            if (extraBefore == "orient")
            {
                extra!(w);
            }
            else
            {
                if (extraBefore == "locked")
                {
                    w.WriteBoolean("locked", request.Locked!.Value);
                }
                else if (extraBefore == "name")
                {
                    w.WriteString("name", request.Name);
                }

                w.WriteString("op", request.Op);
            }

            w.WriteNumber("plate", reportPlate);
            w.WriteNumber("plateCount", reportCount);
            if (extraBefore != "orient")
            {
                extra?.Invoke(w);
            }

            w.WriteEndObject();
        });

        DocumentState next = current with { Objects = objects, Plates = set.ToImmutable(), NextId = nextId };
        return SessionOutcome.Ok(next) with { ReportJson = report, ChangesSliceInput = request.ChangesSliceInput };
    }

    private static SessionOutcome? Settings(DocumentState current, PlateOpRequest request, int?[][] plateOf, ImmutableArray<DocumentPlate>.Builder set, int k, ref ImmutableArray<DocumentObject> objects)
    {
        JsonElement patch = request.Config!.Value;
        ImmutableSortedDictionary<string, string>.Builder layer = set[k].Config.ToBuilder();
        bool wasSpiral = layer.TryGetValue("spiral_mode", out string? previous) && previous == "1";
        bool enabling = !wasSpiral && patch.ValueKind == JsonValueKind.Object && patch.TryGetProperty("spiral_mode", out JsonElement sm)
            && sm.ValueKind == JsonValueKind.String && sm.ValueEquals("1");
        if (PatchPlateSettings(layer, patch, current.Config) is { } patchError)
        {
            return SessionOutcome.Fail("ConfigurationInvalid", patchError);
        }

        DocumentPlate plate = set[k] with { Config = layer.ToImmutable() };
        if (request.Name is not null)
        {
            plate = plate with { Name = request.Name };
        }

        set[k] = plate;
        var selected = new SortedSet<int>();
        for (int o = 0; o < plateOf.Length; o++)
        {
            bool on = false, other = false;
            foreach (int? p in plateOf[o])
            {
                on |= p == k;
                other |= p != k;
            }

            if (enabling && on && other)
            {
                return Invalid("Spiral vase cannot change an object shared with another plate");
            }

            if (on)
            {
                selected.Add(o);
            }
        }

        if (enabling)
        {
            objects = SpiralOverrides(objects, selected);
        }

        // 生效配置 = 会话配置 + 盘层；开了螺旋花瓶时先查 validate(false)，再逐物体（叠物体设置）查 validate(true)。
        ImmutableSortedDictionary<string, string>.Builder effective = current.Config.ExactMap.ToBuilder();
        foreach (KeyValuePair<string, string> kv in plate.Config)
        {
            effective[kv.Key] = kv.Value;
        }

        string? problem = ValidatePlateSettings(effective, objects, selected);
        return problem is null ? null : SessionOutcome.Fail("ConfigurationInvalid", problem);
    }

    /// <summary>
    /// validate_plate_settings：<paramref name="effective"/> 为盘的生效配置（原值）；开了螺旋花瓶时先查 validate(false)，再对 <paramref name="selected"/> 的各物体
    /// 叠上物体设置查 validate(true)，否则 validate(true)。返回第一条问题或 null（工程模式共用）。
    /// </summary>
    internal static string? ValidatePlateSettings(ImmutableSortedDictionary<string, string>.Builder effective, ImmutableArray<DocumentObject> objects, IEnumerable<int> selected)
    {
        string? problem;
        if (effective.TryGetValue("spiral_mode", out string? spiral) && spiral == "1")
        {
            problem = SessionConfigValidation.FirstProblem(effective, underCli: false);
            if (problem is null)
            {
                foreach (int o in selected)
                {
                    ImmutableSortedDictionary<string, string>.Builder actual = effective.ToImmutable().ToBuilder();
                    foreach (KeyValuePair<string, string> kv in objects[o].ExactConfig)
                    {
                        if (NativeOptionCodec.TryCanonicalize(kv.Key, kv.Value, out _, out _))
                        {
                            actual[kv.Key] = kv.Value;
                        }
                    }

                    problem = SessionConfigValidation.FirstProblem(actual);
                    if (problem is not null)
                    {
                        break;
                    }
                }
            }
        }
        else
        {
            problem = SessionConfigValidation.FirstProblem(effective);
        }

        return problem;
    }

    /// <summary>补丁写进盘层；不合时返回原版的消息。</summary>
    internal static string? PatchPlateSettings(ImmutableSortedDictionary<string, string>.Builder layer, JsonElement patch, SessionConfig baseConfig)
    {
        if (patch.ValueKind != JsonValueKind.Object)
        {
            return "config must be an object of at most six plate settings";
        }

        var sorted = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (JsonProperty p in patch.EnumerateObject())
        {
            sorted[p.Name] = p.Value;
        }

        if (sorted.Count > 6)
        {
            return "config must be an object of at most six plate settings";
        }

        foreach (KeyValuePair<string, JsonElement> kv in sorted)
        {
            string key = kv.Key;
            if (Array.IndexOf(PlateKeys, key) < 0)
            {
                return "Unsupported plate setting: " + key;
            }

            if (kv.Value.ValueKind == JsonValueKind.Null)
            {
                layer.Remove(key);
                continue;
            }

            if (kv.Value.ValueKind != JsonValueKind.String || !TryText(kv.Value, out string? text))
            {
                return "Plate values must be serialized strings or null";
            }

            if (Encoding.UTF8.GetByteCount(text!) > 65536 || text!.Contains('\0', StringComparison.Ordinal))
            {
                return "Plate option exceeds string budget or contains NUL";
            }

            if (key == "spiral_mode" && text != "0" && text != "1")
            {
                return "spiral_mode must be 0 or 1";
            }

            if (key is "curr_bed_type" or "print_sequence"
                && (!NativeOptionCodec.TryGetSpec(key, out NativeOptionSpec spec) || spec.EnumNames is null || !spec.EnumNames.Contains(text)))
            {
                return "Unknown enum value for " + key;
            }

            if (!NativeOptionCodec.TryCanonicalize(key, text, out string canonical, out _))
            {
                return "Invalid value provided for parameter " + key + ": " + text;
            }

            layer[key] = canonical;
            if (key == "curr_bed_type" && text == "Default Plate")
            {
                layer.Remove(key);
            }
        }

        int slots = baseConfig.DeclaredSlots;
        if (layer.TryGetValue("first_layer_print_sequence", out string? first))
        {
            int[] values = Ints("first_layer_print_sequence", first);
            if (CheckOrder(values, 0, values.Length, slots) is { } e)
            {
                return e;
            }
        }

        bool hasSequences = layer.TryGetValue("other_layers_print_sequence", out string? sequences);
        bool hasCount = layer.TryGetValue("other_layers_print_sequence_nums", out string? countText);
        if (hasSequences != hasCount)
        {
            return "Both other-layer sequence options must be present or removed together";
        }

        if (hasSequences)
        {
            int[] values = Ints("other_layers_print_sequence", sequences!);
            int[] nums = Ints("other_layers_print_sequence_nums", countText!);
            int rows = nums.Length > 0 ? nums[0] : 0;
            if (rows < 1 || rows > 1024 || values.Length % rows != 0)
            {
                return "Invalid other-layer sequence count";
            }

            int width = values.Length / rows;
            if (width < 3)
            {
                return "Other-layer sequences need begin,end and filament order";
            }

            var ranges = new List<(int Begin, int End)>();
            for (int i = 0; i < values.Length; i += width)
            {
                if (values[i] < 2 || values[i + 1] < values[i] || values[i + 1] > 2147483646)
                {
                    return "Other-layer range must be 2..2147483646 with begin <= end";
                }

                if (CheckOrder(values, i + 2, i + width, slots) is { } e)
                {
                    return e;
                }

                ranges.Add((values[i], values[i + 1]));
            }

            (int Begin, int End)[] ordered = [.. ranges];
            StableSort.Sort<(int Begin, int End)>(ordered);
            for (int i = 1; i < ordered.Length; i++)
            {
                if (ordered[i].Begin <= ordered[i - 1].End)
                {
                    return "Other-layer ranges must not overlap";
                }
            }
        }

        return null;
    }

    private static string? CheckOrder(int[] values, int begin, int end, int slots)
    {
        if (begin == end)
        {
            return "Filament order must not be empty";
        }

        var seen = new SortedSet<int>();
        for (int i = begin; i < end; i++)
        {
            if (values[i] < 1 || values[i] > slots || !seen.Add(values[i]))
            {
                return "Filament order must reference current slots without duplicates";
            }
        }

        return null;
    }

    private static int[] Ints(string key, string canonical)
    {
        if (!NativeOptionCodec.TryGetItems(key, canonical, out string[] items))
        {
            return [];
        }

        var values = new int[items.Length];
        for (int i = 0; i < items.Length; i++)
        {
            values[i] = int.TryParse(items[i], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int v) ? v : 0;
        }

        return values;
    }

    /// <summary>螺旋花瓶要求的物体覆盖。</summary>
    internal static ImmutableArray<DocumentObject> SpiralOverrides(ImmutableArray<DocumentObject> objects, SortedSet<int> selected)
    {
        (string Key, string Value)[] overrides =
        [
            ("wall_loops", "1"), ("top_shell_layers", "0"), ("sparse_infill_density", "0%"), ("enable_support", "0"),
            ("enforce_support_layers", "0"), ("detect_thin_wall", "0"), ("timelapse_type", "0"), ("overhang_reverse", "0"),
        ];
        ImmutableArray<DocumentObject>.Builder b = objects.ToBuilder();
        foreach (int o in selected)
        {
            DocumentObject obj = b[o];
            ImmutableSortedDictionary<string, string>.Builder config = obj.Config.ToBuilder();
            ImmutableSortedDictionary<string, string>.Builder exact = obj.Exact.ToBuilder();
            foreach ((string key, string value) in overrides)
            {
                config[key] = NativeOptionCodec.TryCanonicalize(key, value, out string canonical, out _) ? canonical : value;
                exact.Remove(key);
            }

            b[o] = obj with { Config = config.ToImmutable(), Exact = exact.ToImmutable() };
        }

        return b.ToImmutable();
    }

    /// <summary>
    /// 每个所选实例的网格是其对象的全部实例在世界坐标下合起来的网格（原版 ModelObject::mesh()），转动左乘到实例的旋转上（平移不变），带 auto-drop 的实例再按其模型部件的最低点落床（RC2：只落所选实例）。
    /// </summary>
    private static SessionOutcome? Orient(DocumentState current, PlateOpRequest request, int?[][] plateOf, ImmutableArray<DocumentPlate>.Builder set, int k,
        Action<int>? progress, CancellationToken cancel, ref ImmutableArray<DocumentObject> objects, out string? items, out int oriented)
    {
        items = null;
        oriented = 0;
        bool explicitInstances = request.Instances is not null;
        if (!explicitInstances && set[k].Locked)
        {
            return Invalid("This plate is locked.\nCannot auto-orient on this plate.");
        }

        var chosen = new SortedSet<(int, int)>();
        foreach ((int o, int i) in request.Instances ?? [])
        {
            if (o >= objects.Length || i >= objects[o].Instances.Length)
            {
                return Invalid("Unknown orient instance");
            }

            if (plateOf[o][i] is not int p || set[p].Locked)
            {
                return Invalid("Objects outside verified plates or on locked plates cannot be auto-oriented.");
            }

            chosen.Add((o, i));
        }

        SessionConfig config = current.Config;
        var targets = new List<(int Object, int Instance)>();
        for (int o = 0; o < objects.Length; o++)
        {
            for (int i = 0; i < objects[o].Instances.Length; i++)
            {
                bool wanted = explicitInstances ? chosen.Contains((o, i)) : plateOf[o][i] == k;
                if (wanted && objects[o].Instances[i].Printable)
                {
                    targets.Add((o, i));
                }
            }
        }

        if (targets.Count == 0)
        {
            return Invalid(explicitInstances ? "No printable objects to auto-orient." : "No printable objects on this plate");
        }

        List<(int Object, int Instance, OrientMesh Mesh)>? reportItems = OrientInstances(ref objects, targets, _ => config, progress, cancel);
        if (reportItems is null)
        {
            return SessionOutcome.Fail("Cancelled", "Orient cancelled");
        }

        ImmutableArray<DocumentObject> result = objects;
        oriented = reportItems.Count;
        string names = ModelPlates.Report(w =>
        {
            w.WriteStartArray();
            foreach ((int o, int i, OrientMesh m) in reportItems)
            {
                w.WriteStartObject();
                w.WriteNumber("angle", m.Angle);
                w.WriteStartArray("axis");
                w.WriteNumberValue(m.Axis.X);
                w.WriteNumberValue(m.Axis.Y);
                w.WriteNumberValue(m.Axis.Z);
                w.WriteEndArray();
                w.WriteNumber("instance", i);
                w.WriteString("name", result[o].Name);
                w.WriteNumber("object", o);
                w.WriteEndObject();
            }

            w.WriteEndArray();
        });
        items = names;
        return null;
    }

    /// <summary>
    /// 自动朝向的共用核心（model-plate-op 的 orient 与 project-orient）：<paramref name="targets"/> 为（对象下标、实例下标），按升序、不重复；
    /// <paramref name="configOf"/>给第 n 个目标的有效配置（模型模式为会话配置，工程模式为该实例所在盘的有效配置）。进度 0、各网格开始时 0..85。成功时 <paramref name="objects"/> 换成转后的对象并
    /// 返回各目标与其网格（报告用）；取消时返回 null、<paramref name="objects"/> 不变。
    /// </summary>
    internal static List<(int Object, int Instance, OrientMesh Mesh)>? OrientInstances(ref ImmutableArray<DocumentObject> objects,
        IReadOnlyList<(int Object, int Instance)> targets, Func<int, SessionConfig> configOf, Action<int>? progress, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(configOf);

        // 同一对象的各实例网格相同（对象全部实例合起来），支撑阈值角与冷却风向也相同时朝向结果相同：每组只算一次
        // （原版每个目标一份网格；结果相同）。组按首个目标的次序排，目标升序时即按对象下标升序。
        var groupOf = new Dictionary<(int, double, (double, double, double), bool), int>();
        var meshes = new List<OrientMesh>();
        var meshItem = new List<int>();
        int[] targetMesh = new int[targets.Count];
        for (int n = 0; n < targets.Count; n++)
        {
            int o = targets[n].Object;
            (double overhang, (double, double, double) cooling, bool fan) = OrientSettings(objects[o], configOf(n));
            var key = (o, overhang, cooling, fan);
            if (!groupOf.TryGetValue(key, out int g))
            {
                g = meshes.Count;
                groupOf[key] = g;
                meshes.Add(MeshOf(objects[o], overhang, cooling, fan));
                meshItem.Add(n);
            }

            targetMesh[n] = g;
        }

        int total = targets.Count;
        object progressGate = new();
        try
        {
            progress?.Invoke(0);
            cancel.ThrowIfCancellationRequested();
            AutoOrienter.Orient(meshes, OrientParams.MinimalSupportArea(), m =>
            {
                lock (progressGate)
                {
                    progress?.Invoke(Math.Min(meshItem[m], total) * 85 / Math.Max(1, total));
                }
            }, cancel);
            cancel.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            return null;
        }

        ImmutableArray<DocumentObject>.Builder b = objects.ToBuilder();
        var applied = new List<(int Object, int Instance, OrientMesh Mesh)>(targets.Count);
        for (int n = 0; n < targets.Count; n++)
        {
            (int o, int i) = targets[n];
            OrientMesh m = meshes[targetMesh[n]];
            DocumentObject obj = b[o];
            DocumentInstance inst = obj.Instances[i];
            Affine34 t = Rotate(Rotate(inst.Transform, m.Rotation), m.RotationVertical);
            inst = inst with { Transform = t };
            if (inst.AutoDrop && PlateLayout.WorldBounds(obj, inst) is { } bounds)
            {
                inst = inst with { Transform = t with { A23 = t.A23 - bounds.MinZ } };
            }

            b[o] = obj with { Instances = obj.Instances.SetItem(i, inst) };
            applied.Add((o, i, m));
        }

        objects = b.ToImmutable();
        return applied;
    }

    /// <summary>对象全部实例的模型部件网格（世界坐标，单精度；原版先乘部件矩阵、再乘实例矩阵，各取一次单精度），支撑阈值角（对象自身的，否则全局的），打印机的冷却风向。</summary>
    private static OrientMesh MeshOf(DocumentObject obj, double overhang, (double, double, double) cooling, bool fan)
    {
        var vertices = new List<float>();
        var triangles = new List<int>();
        foreach (DocumentInstance inst in obj.Instances)
        {
            foreach (DocumentVolume v in obj.Volumes)
            {
                if (v.Type != DocumentVolumeType.ModelPart)
                {
                    continue;
                }

                double[] c = v.Mesh.CoordinatesMm;
                int baseIndex = vertices.Count / 3;
                for (int p = 0; p + 2 < c.Length; p += 3)
                {
                    (double x, double y, double z) = v.Transform.Apply(c[p], c[p + 1], c[p + 2]);
                    (double wx, double wy, double wz) = inst.Transform.Apply((float)x, (float)y, (float)z);
                    vertices.Add((float)wx);
                    vertices.Add((float)wy);
                    vertices.Add((float)wz);
                }

                // 镜像矩阵下三角形次序不翻：原版 raw_mesh / transform_mesh 调 TriangleMesh::transform 时 fix_left_handed = false，照原版。
                foreach (int t in v.Mesh.Triangles)
                {
                    triangles.Add(baseIndex + t);
                }
            }
        }

        return new OrientMesh([.. vertices], [.. triangles]) { Name = obj.Name, OverhangAngle = overhang, CoolingDirection = cooling, HasCoolingFan = fan };
    }

    /// <summary>朝向网格的设置：支撑阈值角（对象自身的，否则全局的），打印机的冷却风向。</summary>
    private static (double Overhang, (double, double, double) Cooling, bool Fan) OrientSettings(DocumentObject obj, SessionConfig config)
    {
        double overhang = 30;
        if (obj.Config.TryGetValue("support_threshold_angle", out string? own) && TryInt(own, out int ownAngle))
        {
            overhang = ownAngle;
        }
        else if (config.TryGet("support_threshold_angle", out string global) && TryInt(global, out int globalAngle))
        {
            overhang = globalAngle;
        }

        (double, double, double) cooling = (0, 0, 0);
        bool fan = false;
        if (config.TryGet("fan_direction", out string direction) && config.TryGet("auxiliary_fan", out string auxiliary))
        {
            if (direction == "undefine" || auxiliary != "1")
            {
                cooling = (0, 0, 0);
            }
            else if (direction == "right")
            {
                cooling = (1, 0, 0);
                fan = true;
            }
            else
            {
                cooling = (-1, 0, 0);
                fan = true;
            }
        }

        return (overhang, cooling, fan);
    }

    /// <summary>ModelInstance::rotate(Matrix3d)：新线性部分 = R · 原线性部分，平移不变（原版经欧拉角来回一次，数学上相同）。</summary>
    private static Affine34 Rotate(Affine34 t, double[] r) => new(
        (r[0] * t.A00) + (r[1] * t.A10) + (r[2] * t.A20), (r[0] * t.A01) + (r[1] * t.A11) + (r[2] * t.A21), (r[0] * t.A02) + (r[1] * t.A12) + (r[2] * t.A22), t.A03,
        (r[3] * t.A00) + (r[4] * t.A10) + (r[5] * t.A20), (r[3] * t.A01) + (r[4] * t.A11) + (r[5] * t.A21), (r[3] * t.A02) + (r[4] * t.A12) + (r[5] * t.A22), t.A13,
        (r[6] * t.A00) + (r[7] * t.A10) + (r[8] * t.A20), (r[6] * t.A01) + (r[7] * t.A11) + (r[8] * t.A21), (r[6] * t.A02) + (r[7] * t.A12) + (r[8] * t.A22), t.A23);

    private static bool TryInt(string text, out int value) => int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);

    private static SessionOutcome Invalid(string message) => SessionOutcome.Fail("InvalidArgument", message);

    /// <summary>
    /// 应用 Worker 的形状检查：只收八个键；op 为七者之一；plate / target 为 0..35 的整数；locked 为布尔；instances 只配不带 plate 的 orient；config 为合格补丁；name 为不含 NUL、至
    /// 多 255 字节的串。
    /// </summary>
    private static bool ShapeOk(JsonElement p, out string? op, out int plate, out int target, out bool? locked, out string? name, out JsonElement? config, out List<(int, int)>? instances)
    {
        op = null;
        plate = -1;
        target = -1;
        locked = null;
        name = null;
        config = null;
        instances = null;
        if (p.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        foreach (JsonProperty x in p.EnumerateObject())
        {
            if (Array.IndexOf(Fields, x.Name) < 0)
            {
                return false;
            }
        }

        if (!p.TryGetProperty("op", out JsonElement opElement) || opElement.ValueKind != JsonValueKind.String || !TryText(opElement, out op)
            || op is not ("add" or "delete" or "lock" or "rename" or "orient" or "move" or "settings"))
        {
            return false;
        }

        if (p.TryGetProperty("plate", out JsonElement pe) && !PlateIndex(pe, out plate))
        {
            return false;
        }

        if (p.TryGetProperty("locked", out JsonElement le))
        {
            if (le.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            {
                return false;
            }

            locked = le.ValueKind == JsonValueKind.True;
        }

        if (p.TryGetProperty("target", out JsonElement te) && !PlateIndex(te, out target))
        {
            return false;
        }

        if (p.TryGetProperty("instances", out JsonElement ie))
        {
            if (op != "orient" || p.TryGetProperty("plate", out _) || !ValidInstances(ie, out instances))
            {
                return false;
            }
        }

        if (p.TryGetProperty("config", out JsonElement ce))
        {
            if (!ValidPatch(ce))
            {
                return false;
            }

            config = ce.Clone();
        }

        if (p.TryGetProperty("name", out JsonElement ne))
        {
            if (ne.ValueKind != JsonValueKind.String || !TryText(ne, out name) || name!.Contains('\0', StringComparison.Ordinal) || !TryUtf8Bytes(name, out int bytes) || bytes > MaxNameBytes)
            {
                return false;
            }
        }

        return true;
    }

    private static bool PlateIndex(JsonElement e, out int index)
    {
        index = -1;
        if (e.ValueKind != JsonValueKind.Number || !e.TryGetInt32(out int v) || v < 0 || v >= ModelPlates.MaxPlates)
        {
            return false;
        }

        index = v;
        return true;
    }

    /// <summary>1..4096 项，每项恰为 {object, instance} 两个非负整数（≤ int.MaxValue），不重复。</summary>
    private static bool ValidInstances(JsonElement entries, out List<(int, int)>? list)
    {
        list = null;
        if (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() is < 1 or > MaxOrientInstances)
        {
            return false;
        }

        var seen = new SortedSet<(int, int)>();
        var result = new List<(int, int)>();
        foreach (JsonElement x in entries.EnumerateArray())
        {
            if (x.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            int fields = 0;
            foreach (JsonProperty f in x.EnumerateObject())
            {
                if (f.Name is not ("object" or "instance"))
                {
                    return false;
                }

                fields++;
            }

            if (fields != 2 || !x.TryGetProperty("object", out JsonElement oe) || !x.TryGetProperty("instance", out JsonElement ie)
                || oe.ValueKind != JsonValueKind.Number || !oe.TryGetUInt64(out ulong o) || ie.ValueKind != JsonValueKind.Number || !ie.TryGetUInt64(out ulong i)
                || o > int.MaxValue || i > int.MaxValue || !seen.Add(((int)o, (int)i)))
            {
                return false;
            }

            result.Add(((int)o, (int)i));
        }

        list = result;
        return true;
    }

    /// <summary>对象，键不重复且在六个盘键之中，值为 null 或不含 NUL、至多 65536 个字符的串。</summary>
    private static bool ValidPatch(JsonElement patch)
    {
        if (patch.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var names = new SortedSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty x in patch.EnumerateObject())
        {
            if (!names.Add(x.Name) || Array.IndexOf(PlateKeys, x.Name) < 0)
            {
                return false;
            }

            if (x.Value.ValueKind == JsonValueKind.Null)
            {
                continue;
            }

            if (x.Value.ValueKind != JsonValueKind.String || !TryText(x.Value, out string? s) || s!.Length > 65536 || s.Contains('\0', StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>非空白、至多 32768 个字符、不含 NUL、能严格编码为 UTF-8。</summary>
    private static bool ValidPath(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 32768 && !value.Contains('\0', StringComparison.Ordinal) && TryUtf8Bytes(value, out _);

    private static bool TryUtf8Bytes(string value, out int bytes)
    {
        try
        {
            bytes = StrictUtf8.GetByteCount(value);
            return true;
        }
        catch (EncoderFallbackException)
        {
            bytes = 0;
            return false;
        }
    }

    /// <summary>取 JSON 串；含孤立代理项（读不出）时 false。</summary>
    private static bool TryText(JsonElement e, out string? text)
    {
        try
        {
            text = e.GetString();
            return text is not null;
        }
        catch (InvalidOperationException)
        {
            text = null;
            return false;
        }
    }
}
