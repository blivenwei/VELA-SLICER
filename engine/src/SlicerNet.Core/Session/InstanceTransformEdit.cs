using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Text.Json;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Session;

/// <summary>set-instance-transforms 的落床方式（S-WRK-001）。</summary>
public enum TransformDrop
{
    Move,
    Rotate,
    None,
}

/// <summary>
/// set-instance-transforms（S-WRK-001）：以新的完整矩阵替换实例或部件的变换，再按原版规则落床〔RC2 model_edit.inc〕。矩阵行主序 4×4、各值有限且 |v| ≤ 1e6、末行恰为 0 0 0 1、|det| &gt;
/// 1e-12；
/// 落床对全部 auto-drop 实例：move 时最低点高于下沉阈值（−0.001）的落到 Z = 0，rotate 时编辑前未下沉的也落，none 不落。动到锁定盘（编辑前或编辑后，含仅因落床而动的实例）时拒绝。下标、数量与 ID 不变。只建候选，不发布。
/// </summary>
public static class InstanceTransformEdit
{
    /// <summary>原版 SINKING_Z_THRESHOLD（Model.hpp）。</summary>
    private const double SinkingZThreshold = -0.001;

    /// <summary>锁定盘的拒绝文本（与应用 EditorSession.PlateLocks 同文）。</summary>
    public const string LockedPlateMessage = "Objects on a locked plate cannot be selected or edited.";

    /// <summary>一条编辑：对象下标、实例或部件下标、新的完整矩阵。</summary>
    internal readonly record struct Edit(int Object, int Index, Affine34 Matrix);

    /// <summary>按原版的解码次序（顶层键按字节序）检查并应用 <paramref name="request"/>；<paramref name="ownedPath"/> 为请求里规范化后的 owned 路径（仅做形状检查）。失败时错误码为
    /// ImportFailed（无模型）或 InvalidArgument，消息为原版固定文本。</summary>
    public static SessionOutcome Apply(DocumentState current, JsonElement request, out string? ownedPath)
    {
        ArgumentNullException.ThrowIfNull(current);
        ownedPath = null;
        if (current.Objects.IsEmpty)
        {
            return SessionOutcome.Fail("ImportFailed", "Import a model before editing it");
        }

        if (request.ValueKind != JsonValueKind.Object)
        {
            return Invalid("Transform request must be a JSON object");
        }

        var fields = new SortedDictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (JsonProperty p in request.EnumerateObject())
        {
            fields[p.Name] = p.Value;
        }

        List<Edit> instances = [];
        List<Edit> volumes = [];
        TransformDrop drop = TransformDrop.Move;
        bool assemble = false;
        foreach (KeyValuePair<string, JsonElement> kv in fields)
        {
            string? error = kv.Key switch
            {
                "instances" => Entries(current, kv.Value, false, instances),
                "volumes" => Entries(current, kv.Value, true, volumes),
                "drop" => ParseDrop(kv.Value, out drop),
                "ownedPath" => CheckOwnedPath(kv.Value, out ownedPath),
                "assemble" => ParseAssemble(kv.Value, out assemble),
                _ => "Unknown transform request field: " + kv.Key,
            };
            if (error is not null)
            {
                return Invalid(error);
            }
        }

        if (instances.Count == 0 && volumes.Count == 0)
        {
            return Invalid("Transform request has no instances or volumes");
        }

        // 派生零件只读：零件变换由贴花决定；实例变换照常。
        if (DecalGuards.TouchesDerived(current.Objects, volumes))
        {
            return Invalid(DecalGuards.DerivedPartMessage);
        }

        // 装配视图里的移动、旋转：只改装配矩阵，不落床、不看盘锁，打印位置不变〔Bambu Studio GLCanvas3D.cpp〕。
        if (assemble)
        {
            return drop == TransformDrop.None
                ? SessionOutcome.Ok(current with { Objects = ApplyAssemble(current.Objects, instances, volumes) })
                : Invalid(AssembleDropMessage);
        }

        // 盘锁〔RC2 model_edit.inc〕：编辑前所在盘锁定的实例不得编辑；部件编辑波及该对象的全部实例。
        PlateLayout? layout = PlateLayout.TryCreate(current.Config, current.Plates.Length);
        int?[][] before = Membership(current.Objects, layout);
        var editedObjects = new SortedSet<int>();
        foreach (Edit e in instances)
        {
            if (IsLocked(current, layout, before[e.Object][e.Index]))
            {
                return Invalid(LockedPlateMessage);
            }
        }

        foreach (Edit e in volumes)
        {
            editedObjects.Add(e.Object);
            foreach (int? plate in before[e.Object])
            {
                if (IsLocked(current, layout, plate))
                {
                    return Invalid(LockedPlateMessage);
                }
            }
        }

        ImmutableArray<DocumentObject> next = ApplyTransforms(current.Objects, instances, volumes, drop);
        int?[][] after = Membership(next, layout);
        for (int o = 0; o < next.Length; o++)
        {
            for (int i = 0; i < next[o].Instances.Length; i++)
            {
                // 落床也会动到请求未列的实例：在发布与写文件之前一并保护。
                bool changed = editedObjects.Contains(o) || next[o].Instances[i].Transform != current.Objects[o].Instances[i].Transform;
                if (changed && (IsLocked(current, layout, before[o][i]) || IsLocked(current, layout, after[o][i])))
                {
                    return Invalid(LockedPlateMessage);
                }
            }
        }

        return SessionOutcome.Ok(current with { Objects = next });
    }

    private static SessionOutcome Invalid(string message) => SessionOutcome.Fail("InvalidArgument", message);

    /// <summary><c>assemble: true</c> 时 <c>drop</c> 须为 none 的拒绝文字。</summary>
    public const string AssembleDropMessage = "Assembly transforms take drop none";

    private static string? ParseAssemble(JsonElement value, out bool assemble)
    {
        assemble = value.ValueKind == JsonValueKind.True;
        return value.ValueKind is JsonValueKind.True or JsonValueKind.False ? null : "assemble must be a boolean";
    }

    /// <summary>装配矩阵整体替换：实例条目记为已记录的装配矩阵，零件条目记为零件的装配矩阵；打印变换、落床、盘成员不变。实例的缩放仍随打印变换（<see cref="AssemblePose.Instance"/>）。</summary>
    internal static ImmutableArray<DocumentObject> ApplyAssemble(ImmutableArray<DocumentObject> objects, List<Edit> instances, List<Edit> volumes)
    {
        ImmutableArray<DocumentObject>.Builder b = objects.ToBuilder();
        foreach (Edit e in instances)
        {
            DocumentObject o = b[e.Object];
            b[e.Object] = o with { Instances = o.Instances.SetItem(e.Index, o.Instances[e.Index] with { Assemble = e.Matrix, AssembleInitialized = true }) };
        }

        foreach (Edit e in volumes)
        {
            DocumentObject o = b[e.Object];
            b[e.Object] = o with { Volumes = o.Volumes.SetItem(e.Index, o.Volumes[e.Index] with { Assemble = e.Matrix }) };
        }

        return b.ToImmutable();
    }

    private static string? Entries(DocumentState s, JsonElement list, bool volume, List<Edit> target)
    {
        string indexKey = volume ? "volume" : "instance";
        if (list.ValueKind != JsonValueKind.Array)
        {
            return (volume ? "volumes" : "instances") + " must be an array";
        }

        var seen = new SortedSet<(int, int)>();
        foreach (JsonElement item in list.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || CountProperties(item) != 3
                || !item.TryGetProperty("object", out JsonElement o) || !item.TryGetProperty(indexKey, out JsonElement i)
                || !item.TryGetProperty("transform", out JsonElement t))
            {
                return "Each entry takes object, " + indexKey + " and transform";
            }

            if (!TryUnsigned(o, out ulong objectIndex) || !TryUnsigned(i, out ulong index))
            {
                return "object and index must be unsigned integers";
            }

            if (objectIndex >= (ulong)s.Objects.Length)
            {
                return "object index out of range";
            }

            DocumentObject obj = s.Objects[(int)objectIndex];
            int count = volume ? obj.Volumes.Length : obj.Instances.Length;
            if (index >= (ulong)count)
            {
                return indexKey + " index out of range";
            }

            if (!seen.Add(((int)objectIndex, (int)index)))
            {
                return "Duplicate " + indexKey + " entry";
            }

            if (t.ValueKind != JsonValueKind.Array || t.GetArrayLength() != 16)
            {
                return "transform must be 16 numbers (row-major 4x4)";
            }

            double[] m = new double[16];
            int k = 0;
            foreach (JsonElement v in t.EnumerateArray())
            {
                if (v.ValueKind != JsonValueKind.Number || !v.TryGetDouble(out double d) || !double.IsFinite(d) || Math.Abs(d) > 1e6)
                {
                    return "transform values must be finite";
                }

                m[k++] = d;
            }

            if (m[12] != 0 || m[13] != 0 || m[14] != 0 || m[15] != 1)
            {
                return "transform must be affine (last row 0 0 0 1)";
            }

            double det = (m[0] * ((m[5] * m[10]) - (m[6] * m[9]))) - (m[1] * ((m[4] * m[10]) - (m[6] * m[8]))) + (m[2] * ((m[4] * m[9]) - (m[5] * m[8])));
            if (!(Math.Abs(det) > 1e-12))
            {
                return "transform must be invertible";
            }

            target.Add(new Edit((int)objectIndex, (int)index, new Affine34(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11])));
        }

        return null;
    }

    private static string? ParseDrop(JsonElement value, out TransformDrop drop)
    {
        drop = TransformDrop.Move;
        string? text = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        switch (text)
        {
            case "move":
                return null;
            case "rotate":
                drop = TransformDrop.Rotate;
                return null;
            case "none":
                drop = TransformDrop.None;
                return null;
            default:
                return "drop must be \"move\", \"rotate\" or \"none\"";
        }
    }

    /// <summary>owned 路径的形状（原版 decode_transform_request）：扩展名 .3mf（不分大小写）、父目录存在、文件尚不存在。</summary>
    private static string? CheckOwnedPath(JsonElement value, out string? path)
    {
        path = null;
        if (value.ValueKind != JsonValueKind.String)
        {
            return "ownedPath must be a UTF-8 path";
        }

        return CheckOwnedPath(value.GetString()!, out path);
    }

    /// <summary>同上，取路径文本（import 的 ownedPath 也用，原版 orca_bridge.cpp 同一规则）。</summary>
    public static string? CheckOwnedPath(string text, out string? path)
    {
        path = null;
        const string Shape = "Owned 3MF path must be a new .3mf file in an existing directory";
        string full;
        try
        {
            full = Path.GetFullPath(text);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            return Shape;
        }

        string? parent = Path.GetDirectoryName(full);
        if (!string.Equals(Path.GetExtension(full), ".3mf", StringComparison.OrdinalIgnoreCase) || parent is null || !Directory.Exists(parent)
            || File.Exists(full) || Directory.Exists(full))
        {
            return Shape;
        }

        path = full;
        return null;
    }

    /// <summary>替换矩阵后落床〔RC2 model_edit.inc〕：最低点只算模型部件；无模型部件的实例不动（原版此时最低点为 DBL_MAX，会把实例平移到无穷远，属缺陷，不照搬）。<paramref name="dropScope"/> 为 null
    /// 时落床对全部实例（模型模式），否则只对它认可的实例（工程模式）。</summary>
    internal static ImmutableArray<DocumentObject> ApplyTransforms(ImmutableArray<DocumentObject> objects, List<Edit> instances, List<Edit> volumes, TransformDrop drop,
        Func<int, int, bool>? dropScope = null)
    {
        var minBefore = new double?[objects.Length][];
        for (int o = 0; o < objects.Length; o++)
        {
            minBefore[o] = new double?[objects[o].Instances.Length];
            for (int i = 0; i < objects[o].Instances.Length; i++)
            {
                minBefore[o][i] = PlateLayout.WorldBounds(objects[o], objects[o].Instances[i])?.MinZ;
            }
        }

        ImmutableArray<DocumentObject>.Builder b = objects.ToBuilder();
        foreach (Edit e in instances)
        {
            DocumentObject obj = b[e.Object];
            b[e.Object] = obj with { Instances = obj.Instances.SetItem(e.Index, obj.Instances[e.Index] with { Transform = e.Matrix }) };
        }

        foreach (Edit e in volumes)
        {
            DocumentObject obj = b[e.Object];
            b[e.Object] = obj with { Volumes = obj.Volumes.SetItem(e.Index, obj.Volumes[e.Index] with { Transform = e.Matrix }) };
        }

        if (drop == TransformDrop.None)
        {
            return b.ToImmutable();
        }

        for (int o = 0; o < b.Count; o++)
        {
            DocumentObject obj = b[o];
            ImmutableArray<DocumentInstance>.Builder insts = obj.Instances.ToBuilder();
            bool moved = false;
            for (int i = 0; i < insts.Count; i++)
            {
                if (!insts[i].AutoDrop || (dropScope is not null && !dropScope(o, i)) || PlateLayout.WorldBounds(obj, insts[i]) is not { } w)
                {
                    continue;
                }

                double shift = w.MinZ;
                bool fall = shift > SinkingZThreshold
                    || (drop == TransformDrop.Rotate && minBefore[o][i] is double was && was >= SinkingZThreshold);
                if (fall && shift != 0)
                {
                    Affine34 t = insts[i].Transform;
                    insts[i] = insts[i] with { Transform = t with { A23 = t.A23 - shift } };
                    moved = true;
                }
            }

            if (moved)
            {
                b[o] = obj with { Instances = insts.ToImmutable() };
            }
        }

        return b.ToImmutable();
    }

    internal static int?[][] Membership(ImmutableArray<DocumentObject> objects, PlateLayout? layout)
    {
        var result = new int?[objects.Length][];
        for (int o = 0; o < objects.Length; o++)
        {
            result[o] = new int?[objects[o].Instances.Length];
            for (int i = 0; i < objects[o].Instances.Length; i++)
            {
                result[o][i] = layout?.PlateOf(objects[o], objects[o].Instances[i]);
            }
        }

        return result;
    }

    /// <summary>盘记录标了锁定的盘（无记录的盘不锁）。</summary>
    internal static bool IsLocked(DocumentState s, PlateLayout? layout, int? plate) =>
        layout is not null && plate is int k && k < layout.PlateCount && k < s.Plates.Length && s.Plates[k].Locked;

    private static int CountProperties(JsonElement o)
    {
        int n = 0;
        foreach (JsonProperty _ in o.EnumerateObject())
        {
            n++;
        }

        return n;
    }

    /// <summary>原版 is_number_unsigned：JSON 整数字面量且非负（无小数点、指数与负号）。</summary>
    private static bool TryUnsigned(JsonElement v, out ulong value)
    {
        value = 0;
        if (v.ValueKind != JsonValueKind.Number)
        {
            return false;
        }

        string raw = v.GetRawText();
        foreach (char c in raw)
        {
            if (c < '0' || c > '9')
            {
                return false;
            }
        }

        return v.TryGetUInt64(out value) && value <= int.MaxValue;
    }
}
