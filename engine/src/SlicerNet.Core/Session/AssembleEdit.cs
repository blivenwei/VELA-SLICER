using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Mdl.ThreeMf;
using SlicerNet.Core.Mdl.ThreeMf.Write;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Session;

/// <summary>合并的一个目标：对象行（<see cref="InstanceIndex"/> 为 −1）或实例行（场景摘要下标）。</summary>
public readonly record struct AssembleTarget(int ObjectIndex, int InstanceIndex);

/// <summary>model-assemble 的一次请求（已过形状检查）。</summary>
public sealed record AssembleRequest(ImmutableArray<AssembleTarget> Targets, string Name, string OwnedPath);

/// <summary>
/// 合并为一个多零件对象（右键多选菜单 Assemble），照官方 Snapmaker Orca 2.4.1 <c>ObjectList::merge(true)</c>：
/// 没有实例项时按目标次序取对象（多实例对象只用第一个实例）；有实例项时选了全部实例的先拆成独立对象（<see cref="InstanceSplitEdit"/>），
/// 选了部分实例的先拆出一个对象，原对象在前、拆出的在后。新对象：零件矩阵 = 第一个实例的矩阵 × 原零件矩阵，零件整份复制（新 ID），
/// 零件配置没有 <c>extruder</c> 时取原对象的，对象配置与高度范围先到先得。最后落床（按最低点整体沿 Z 平移，合并前沉床或悬空时高度会变），
/// 零件居中到原点、实例平移补回，删掉被合并的对象，新对象在列表末尾。
/// 本库的不同：对象配置的原文 <c>Exact</c> 与 <c>Config</c> 按键成对取；单零件对象的 <c>extruder</c> 写到从它复制来的零件上（原版写到排序后最后一个零件）；
/// 不记合并分组号；贴花对象、锁定盘拒绝；切割对象拒绝同原版。只建候选，不发布。
/// </summary>
public static class AssembleEdit
{
    public const string Command = "model-assemble";

    public const string ProjectCommand = "project-assemble";

    public const string ShapeMessage = "model-assemble takes targets [{object, instance}] (2..4096), name and ownedPath.";

    public const string ProjectShapeMessage = "project-assemble takes targets [{objectId, instanceId}] (2..4096, instanceId 0 for the object) and name.";

    public const string PathMessage = "model-assemble requires a new absolute owned .3mf path.";

    public const string OutsideMessage = "Assemble target outside model";

    public const string TooFewMessage = "Assemble needs at least two objects or instances.";

    public const string CutMessage = "Cut objects cannot be assembled.";

    public const string LockedResultMessage = "Result enters a locked plate";

    public const int MaxTargets = 4096;

    public const int MaxName = 1024;

    private const int MaxPayloadBytes = 1024 * 1024;

    private const string ExtruderKey = "extruder";

    private static readonly string[] Fields = ["targets", "name", "ownedPath"];

    private static readonly string[] TargetFields = ["object", "instance"];

    private static readonly string[] ProjectTargetFields = ["objectId", "instanceId"];

    /// <summary>施行的结果：候选、新对象下标（末尾），以及第一个参与合并的对象的第一个实例原来是哪个（工程模式放盘用）。</summary>
    internal sealed record Built(DocumentState State, (ulong Object, ulong Instance) FirstOrigin);

    // ---- 模型模式 ----

    /// <summary>载荷：恰为 targets（2..4096 个 {object ≥ 0, instance ≥ −1}）、name（1..1024 字符的字符串）、ownedPath。</summary>
    public static AssembleRequest? Parse(JsonElement payload, out string? error)
    {
        error = ShapeMessage;
        if (!InstanceSplitEdit.ExactFields(payload, Fields) || Encoding.UTF8.GetByteCount(payload.GetRawText()) > MaxPayloadBytes
            || payload.GetProperty("targets") is not { ValueKind: JsonValueKind.Array } list || list.GetArrayLength() is < 2 or > MaxTargets
            || payload.GetProperty("name") is not { ValueKind: JsonValueKind.String } nameElement || nameElement.GetString() is not { Length: > 0 and <= MaxName } name
            || payload.GetProperty("ownedPath") is not { ValueKind: JsonValueKind.String } owned)
        {
            return null;
        }

        var targets = ImmutableArray.CreateBuilder<AssembleTarget>(list.GetArrayLength());
        foreach (JsonElement t in list.EnumerateArray())
        {
            if (!InstanceSplitEdit.ExactFields(t, TargetFields) || !Int(t, "object", 0, out int o) || !Int(t, "instance", -1, out int i))
            {
                return null;
            }

            targets.Add(new AssembleTarget(o, i));
        }

        string text = owned.GetString()!;
        error = PathMessage;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 32768 || text.Contains('\0', StringComparison.Ordinal) || !Path.IsPathFullyQualified(text)
            || InstanceTransformEdit.CheckOwnedPath(text, out string? full) is not null)
        {
            return null;
        }

        error = null;
        return new AssembleRequest(targets.MoveToImmutable(), name, full!);
    }

    /// <summary>模型模式：盘成员按位置算；消失的实例在锁定盘上、或新对象落在锁定盘上时拒绝。</summary>
    public static SessionOutcome Apply(DocumentState current, IReadOnlyList<AssembleTarget> targets, string name)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(name);
        if (Build(current, targets, name, out Built? built) is { } refused)
        {
            return refused;
        }

        PlateLayout? layout = PlateLayout.TryCreate(current.Config, current.Plates.Length);
        int?[][] membership = InstanceTransformEdit.Membership(current.Objects, layout);
        HashSet<(ulong, ulong)> remaining = Pairs(built!.State);
        for (int o = 0; o < current.Objects.Length; o++)
        {
            DocumentObject obj = current.Objects[o];
            for (int i = 0; i < obj.Instances.Length; i++)
            {
                if (!remaining.Contains((obj.Id, obj.Instances[i].Id)) && InstanceTransformEdit.IsLocked(current, layout, membership[o][i]))
                {
                    return SessionOutcome.Fail("InvalidArgument", InstanceTransformEdit.LockedPlateMessage);
                }
            }
        }

        DocumentState candidate = built.State;
        int last = candidate.Objects.Length - 1;
        int?[][] after = InstanceTransformEdit.Membership(candidate.Objects, PlateLayout.TryCreate(candidate.Config, candidate.Plates.Length));
        if (InstanceTransformEdit.IsLocked(candidate, layout, after[last][0]))
        {
            return SessionOutcome.Fail("InvalidArgument", LockedResultMessage);
        }

        return SessionOutcome.Ok(candidate);
    }

    // ---- 工程模式 ----

    /// <summary>
    /// 工程模式（<c>project-assemble</c>）：<paramref name="targets"/> 为 [{objectId, instanceId}]（instanceId 为 0 指对象行）。消失的实例的盘取存储的成员表（须唯一），
    /// 锁定时拒绝；新对象放进"第一个参与合并的对象的第一个实例"原来所在的盘；最后做各盘设置校验。
    /// </summary>
    public static ProjectGeomOutcome Project(DocumentState state, ProjectFacts facts, JsonElement targets, JsonElement name)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        if (!facts.MembershipVerified || !facts.ConfigurationSupported)
        {
            return ProjectGeomOutcome.Fail("Unsupported", ProjectGeomEdit.Unsupported);
        }

        if (targets.ValueKind != JsonValueKind.Array || targets.GetArrayLength() is < 2 or > MaxTargets
            || name.ValueKind != JsonValueKind.String || name.GetString() is not { Length: > 0 and <= MaxName } text)
        {
            return ProjectGeomOutcome.Fail("InvalidArgument", ProjectShapeMessage);
        }

        var list = new List<AssembleTarget>(targets.GetArrayLength());
        foreach (JsonElement t in targets.EnumerateArray())
        {
            if (!InstanceSplitEdit.ExactFields(t, ProjectTargetFields) || !InstanceSplitEdit.UInt(t.GetProperty("objectId"), out ulong objectId) || objectId == 0
                || !InstanceSplitEdit.UInt(t.GetProperty("instanceId"), out ulong instanceId))
            {
                return ProjectGeomOutcome.Fail("InvalidArgument", ProjectShapeMessage);
            }

            int o = InstanceSplitEdit.IndexOf(state, objectId);
            int i = -1;
            if (o >= 0 && instanceId != 0)
            {
                ImmutableArray<DocumentInstance> instances = state.Objects[o].Instances;
                i = instances.Length - 1;
                while (i >= 0 && instances[i].Id != instanceId)
                {
                    i--;
                }

                o = i < 0 ? -1 : o;
            }

            if (o < 0)
            {
                return ProjectGeomOutcome.Fail("InvalidArgument", ProjectGeomEdit.UnknownIdentity);
            }

            list.Add(new AssembleTarget(o, i));
        }

        if (Build(state, list, text, out Built? built) is { } refused)
        {
            return ProjectGeomOutcome.Fail(refused);
        }

        HashSet<(ulong, ulong)> remaining = Pairs(built!.State);
        foreach (DocumentObject obj in state.Objects)
        {
            foreach (DocumentInstance inst in obj.Instances)
            {
                if (remaining.Contains((obj.Id, inst.Id)))
                {
                    continue;
                }

                if (ProjectGeomEdit.MemberPlate(state, obj.Id, inst.Id, out string? memberError) is not { } plate)
                {
                    return ProjectGeomOutcome.Fail("InvalidArgument", memberError);
                }

                if (plate.Locked)
                {
                    return ProjectGeomOutcome.Fail("InvalidArgument", InstanceTransformEdit.LockedPlateMessage);
                }
            }
        }

        DocumentPlate? destination = ProjectGeomEdit.MemberPlate(state, built.FirstOrigin.Object, built.FirstOrigin.Instance, out string? destinationError);
        if (destination is null)
        {
            return ProjectGeomOutcome.Fail("InvalidArgument", destinationError);
        }

        DocumentState candidate = built.State;
        DocumentObject merged = candidate.Objects[^1];
        ImmutableArray<DocumentPlate>.Builder plates = candidate.Plates.ToBuilder();
        for (int k = 0; k < plates.Count; k++)
        {
            var members = ImmutableArray.CreateBuilder<(ulong, ulong)>();
            foreach ((ulong, ulong) m in plates[k].Members ?? [])
            {
                if (remaining.Contains(m))
                {
                    members.Add(m);
                }
            }

            if (plates[k].EntityId == destination.EntityId)
            {
                members.Add((merged.Id, merged.Instances[0].Id));
            }

            plates[k] = plates[k] with { Members = members.ToImmutable() };
        }

        candidate = candidate with { Plates = plates.ToImmutable() };
        return ProjectGeomEdit.ValidatePlates(candidate, facts, "ConfigurationInvalid") is { } invalid ? invalid : ProjectGeomOutcome.Ok(candidate);
    }

    // ---------------------------------------------------------------- 施行

    internal static SessionOutcome? Build(DocumentState current, IReadOnlyList<AssembleTarget> targets, string name, out Built? built)
    {
        built = null;
        List<AssembleTarget> distinct = [.. targets.Distinct()];
        foreach (AssembleTarget t in distinct)
        {
            if (t.ObjectIndex < 0 || t.ObjectIndex >= current.Objects.Length || t.InstanceIndex < -1 || t.InstanceIndex >= current.Objects[t.ObjectIndex].Instances.Length)
            {
                return SessionOutcome.Fail("InvalidArgument", OutsideMessage);
            }
        }

        if (distinct.Count < 2)
        {
            return SessionOutcome.Fail("InvalidArgument", TooFewMessage);
        }

        foreach (int o in distinct.Select(t => t.ObjectIndex).Distinct())
        {
            DocumentObject obj = current.Objects[o];
            if (CutInfo.Of(current, obj, out bool unreadable) is not null)
            {
                return SessionOutcome.Fail("InvalidArgument", CutMessage); // 选区里有切割对象时不可用（同原版）
            }

            if (unreadable)
            {
                return SessionOutcome.Fail("IoError", CutInfo.UnreadableMessage);
            }

            if (DecalGuards.RefuseStructural(obj) is { } decals)
            {
                return decals;
            }
        }

        ulong next = current.NextId;
        ImmutableArray<DocumentObject> working = current.Objects;
        var moved = new Dictionary<(ulong, ulong), (ulong, ulong)>();
        List<int> participants = [];
        if (!distinct.Any(t => t.InstanceIndex >= 0))
        {
            participants.AddRange(distinct.Select(t => t.ObjectIndex).Distinct());
        }
        else
        {
            var selected = new SortedDictionary<int, SortedSet<int>>();
            foreach (AssembleTarget t in distinct)
            {
                if (!selected.TryGetValue(t.ObjectIndex, out SortedSet<int>? set))
                {
                    selected[t.ObjectIndex] = set = [];
                }

                int count = current.Objects[t.ObjectIndex].Instances.Length;
                if (t.InstanceIndex >= 0)
                {
                    set.Add(t.InstanceIndex);
                }
                else if (count > 1)
                {
                    set.UnionWith(Enumerable.Range(0, count));
                }
            }

            int added = 0;
            foreach ((int o, SortedSet<int> set) in selected)
            {
                int count = working[o].Instances.Length;
                if (set.Count == 0)
                {
                    participants.Add(o);
                    continue;
                }

                if (set.Count == count)
                {
                    // 全部实例：拆成独立对象，原对象（留第 1 个实例）留在原位，其余追加到末尾。
                    if (count > 1)
                    {
                        working = InstanceSplitEdit.Split(working, o, set, ref next, moved);
                    }

                    participants.Add(o);
                    added += count - 1;
                    continue;
                }

                // 部分实例：拆出一个对象；选了不止一个时再把它按实例拆开。
                working = InstanceSplitEdit.Split(working, o, set, ref next, moved);
                if (set.Count > 1)
                {
                    int last = working.Length - 1;
                    working = InstanceSplitEdit.Split(working, last, [.. Enumerable.Range(0, set.Count)], ref next, moved);
                }

                added += set.Count;
            }

            participants.AddRange(Enumerable.Range(working.Length - added, added));
        }

        var origin = new Dictionary<(ulong, ulong), (ulong, ulong)>();
        foreach (KeyValuePair<(ulong, ulong), (ulong, ulong)> kv in moved)
        {
            origin[kv.Value] = kv.Key;
        }

        DocumentObject first = working[participants[0]];
        (ulong, ulong) firstOrigin = (first.Id, first.Instances[0].Id);
        while (origin.TryGetValue(firstOrigin, out (ulong, ulong) earlier))
        {
            firstOrigin = earlier;
        }

        if (Merge(current, participants.Select(p => working[p]).ToList(), name, ref next, out DocumentObject? merged, out Dictionary<ulong, Affine34> world) is { } unreadableRanges)
        {
            return unreadableRanges;
        }

        var gone = participants.ToHashSet();
        ImmutableArray<DocumentObject>.Builder result = ImmutableArray.CreateBuilder<DocumentObject>(working.Length - gone.Count + 1);
        for (int o = 0; o < working.Length; o++)
        {
            if (!gone.Contains(o))
            {
                result.Add(working[o]);
            }
        }

        result.Add(AssemblePose.Merged(result.ToImmutable(), merged!, world));
        built = new Built(current with { Objects = result.MoveToImmutable(), NextId = next }, firstOrigin);
        return null;
    }

    internal static SessionOutcome? Merge(DocumentState state, IReadOnlyList<DocumentObject> parts, string name, ref ulong next, out DocumentObject? merged)
        => Merge(state, parts, name, ref next, out merged, out _);

    /// <summary>同上；<paramref name="world"/> 为各新零件 ID → 原装配视图里的世界矩阵（原 实例装配 · 零件装配）。</summary>
    internal static SessionOutcome? Merge(DocumentState state, IReadOnlyList<DocumentObject> parts, string name, ref ulong next, out DocumentObject? merged,
        out Dictionary<ulong, Affine34> world)
    {
        merged = null;
        world = [];
        var volumes = new List<DocumentVolume>();
        ImmutableSortedDictionary<string, string> config = DocumentState.EmptySettings, exact = DocumentState.EmptySettings;
        var ranges = new List<DocumentLayerRange>();
        foreach (DocumentObject p in parts)
        {
            Affine34 t = p.Instances[0].Transform;
            bool hasExtruder = p.Config.TryGetValue(ExtruderKey, out string? objectExtruder);
            ulong own = 0;
            foreach (DocumentVolume v in p.Volumes)
            {
                DocumentVolume copy = v with { Id = next++, Transform = t.Then(v.Transform) };
                world[copy.Id] = AssemblePose.Instance(p.Instances[0]).Then(AssemblePose.Volume(v));
                if (hasExtruder && !copy.Config.ContainsKey(ExtruderKey))
                {
                    copy = WithExtruder(copy, p, objectExtruder!);
                }

                own = copy.Id;
                volumes.Add(copy);
            }

            DecalDerivation.SortVolumes(volumes);

            // 对象配置先到先得；本库原文与值按键成对取。
            foreach (KeyValuePair<string, string> kv in p.Config)
            {
                if (!config.ContainsKey(kv.Key))
                {
                    config = config.Add(kv.Key, kv.Value);
                    if (p.Exact.TryGetValue(kv.Key, out string? original))
                    {
                        exact = exact.SetItem(kv.Key, original);
                    }
                }
            }

            if (p.Volumes.Length == 1 && hasExtruder)
            {
                int k = volumes.FindIndex(x => x.Id == own);
                volumes[k] = WithExtruder(volumes[k], p, objectExtruder!);
            }

            ImmutableArray<DocumentLayerRange> objectRanges;
            if (p.LayerRanges is { } session)
            {
                objectRanges = session;
            }
            else
            {
                objectRanges = SourceRanges(state, p, out bool unreadable);
                if (unreadable)
                {
                    return SessionOutcome.Fail("IoError", CutInfo.UnreadableMessage);
                }
            }

            foreach (DocumentLayerRange r in objectRanges)
            {
                if (!ranges.Any(x => x.MinZ.CompareTo(r.MinZ) == 0 && x.MaxZ.CompareTo(r.MaxZ) == 0))
                {
                    ranges.Add(r);
                }
            }
        }

        ulong oid = next++, iid = next++;
        var obj = new DocumentObject(oid, name, config, [], [.. volumes], [new DocumentInstance(iid, Affine34.Identity, true, true) { LoadedId = iid }])
        {
            Exact = exact,
            LayerRanges = [.. ranges.OrderBy(r => r.MinZ).ThenBy(r => r.MaxZ)], // t_layer_config_ranges 是按 (min, max) 排序的 map
        };

        obj = VolumeReloadEdit.EnsureOnBed(obj);
        if (PlateLayout.WorldBounds(obj, obj.Instances[0] with { Transform = Affine34.Identity }, modelPartsOnly: false) is { } b)
        {
            double cx = (b.MinX + b.MaxX) / 2, cy = (b.MinY + b.MaxY) / 2, cz = (b.MinZ + b.MaxZ) / 2;
            obj = obj with
            {
                Volumes = [.. obj.Volumes.Select(v => v with { Transform = v.Transform with { A03 = v.Transform.A03 - cx, A13 = v.Transform.A13 - cy, A23 = v.Transform.A23 - cz } })],
            };
            obj = DocumentImport.Translate(obj, cx, cy, cz);
        }

        merged = obj;
        return null;
    }

    private static DocumentVolume WithExtruder(DocumentVolume v, DocumentObject from, string value) => v with
    {
        Config = v.Config.SetItem(ExtruderKey, value),
        Exact = from.Exact.TryGetValue(ExtruderKey, out string? original) ? v.Exact.SetItem(ExtruderKey, original) : v.Exact.Remove(ExtruderKey),
    };

    /// <summary>未解析（null）的高度范围：源包里本对象的段，读法同读入器（<see cref="LayerConfigRanges"/>）。没有为空表；源包读不出或段读不成时 <paramref name="unreadable"/>。</summary>
    internal static ImmutableArray<DocumentLayerRange> SourceRanges(DocumentState s, DocumentObject o, out bool unreadable)
    {
        unreadable = false;
        if (o.SourceObject <= 0 || s.Source is not { } src)
        {
            return [];
        }

        try
        {
            if (!SourcePackage.Open(src).TryRead(ProjectArtefactParts.LayerRangesEntry, out byte[] bytes)
                || ProjectArtefactParts.RemapXml(bytes, new Dictionary<int, int> { [o.SourceObject] = 1 }) is not { } xml)
            {
                return [];
            }

            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(xml), writable: false);
            LayerConfigRanges.Result read = LayerConfigRanges.Read(stream, LayerConfigRanges.EntryName, ProjectArtefactParts.MaxXmlChars, 1, new Mdl.ImportReport());
            if (!read.ByObject.TryGetValue(0, out List<Mdl.HeightRange>? list))
            {
                return [];
            }

            var b = ImmutableArray.CreateBuilder<DocumentLayerRange>(list.Count);
            foreach (Mdl.HeightRange r in list)
            {
                (double min, double max, IReadOnlyList<KeyValuePair<string, string>> settings) = r.Raw ?? (r.MinNm / 1e6, r.MaxNm / 1e6, r.Settings);
                var config = ImmutableSortedDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
                foreach (KeyValuePair<string, string> kv in settings)
                {
                    config[kv.Key] = kv.Value;
                }

                b.Add(new DocumentLayerRange(min, max, config.ToImmutable()));
            }

            return b.MoveToImmutable();
        }
        catch (Exception e) when (e is ThreeMfWriteException or IOException or UnauthorizedAccessException or Mdl.ImportException)
        {
            unreadable = true;
            return [];
        }
    }

    private static HashSet<(ulong, ulong)> Pairs(DocumentState s)
    {
        var set = new HashSet<(ulong, ulong)>();
        foreach (DocumentObject o in s.Objects)
        {
            foreach (DocumentInstance i in o.Instances)
            {
                set.Add((o.Id, i.Id));
            }
        }

        return set;
    }

    private static bool Int(JsonElement value, string key, int min, out int n)
    {
        n = 0;
        JsonElement v = value.GetProperty(key);
        return v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out n) && n >= min;
    }
}
