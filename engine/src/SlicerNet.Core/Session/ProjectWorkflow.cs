using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Session;

/// <summary>工程模式的整工程工作流：project-append、project-arrange。照原生（RC2 project_workflow.inc、Lix ArrangeJob.cpp）：在盘局部坐标中做、用该盘的有效配置；复用模型模式的 <see
/// cref="DocumentAppend"/> / <see cref="ModelArrangeEdit"/>。只有工作流可以改盘的拓扑（排布可新建盘；盘网格变了时所有盘带着其物体移到新格，盘实体 ID
/// 不变）。成功时另给工作流报告（键按字节序）。</summary>
public static class ProjectWorkflow
{
    private const string MembershipUnsupported = "Project membership/configuration reconstruction unsupported";

    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private sealed class WorkflowUnsupportedException(string message) : Exception(message);

    /// <summary>
    /// project-append：把 <paramref name="path"/>（应用自有的普通绝对路径）中的全部对象加到盘 <paramref name="plateId"/> 上：在该盘局部坐标中摆放
    /// （盘空时在床中心，否则避开盘上已有的实例），新实例加到该盘成员表末尾；该盘的切片产物作废。进度 0、5、25、85（98 由调用方在提交前报）。
    /// <paramref name="filamentMap"/> 为源 → 目标耗材映射（按目标盘的有效配置校验）。
    /// </summary>
    public static ProjectGeomOutcome Append(DocumentState state, ProjectFacts facts, string path, ulong plateId, Action<int> progress, CancellationToken cancel, string? sourceFile = null,
        IReadOnlyList<(int ObjectIndex, int InstanceIndex)>? pasted = null, IReadOnlyList<int>? filamentMap = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(progress);
        if (!facts.MembershipVerified || !facts.ConfigurationSupported)
        {
            return ProjectGeomOutcome.Fail("Unsupported", MembershipUnsupported);
        }

        progress(0);
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) || new FileInfo(path).LinkTarget is not null)
        {
            return Invalid("Owned ordinary absolute input required");
        }

        int target = PlateIndex(state, plateId);
        if (target < 0)
        {
            return Invalid("Unknown project plate ID");
        }

        DocumentPlate plate = state.Plates[target];
        if (plate.Locked)
        {
            return Invalid("Target plate is locked");
        }

        if (ProjectLoad.PlateConfiguration(state, facts, plateId, out string code, out string? message) is not { } config)
        {
            return ProjectGeomOutcome.Fail(code, message);
        }

        if (Canonical(state) is { } notCanonical)
        {
            return ProjectGeomOutcome.Fail("Unsupported", notCanonical);
        }

        // 盘局部坐标：目标盘上已有的实例为障碍，摆好的件平移回该盘原点（照原版 workflow_localize / place_appended_objects）。
        ProjectPlatePlan? plan = facts.Plates.GetValueOrDefault(plateId);
        double ox = plan?.OriginX ?? 0, oy = plan?.OriginY ?? 0;
        var fixedItems = new List<(DocumentObject, DocumentInstance)>();
        foreach ((ulong objectId, ulong instanceId) in plate.Members ?? [])
        {
            if (ProjectGeomEdit.Locate(state, objectId, instanceId) is { } at)
            {
                fixedItems.Add((state.Objects[at.Object], state.Objects[at.Object].Instances[at.Instance]));
            }
        }

        var appendPlan = new DocumentAppend.AppendPlan(config, PlateLayout.TryCreate(config, 1), fixedItems, ox, oy, Centre: true, plan?.FileIndex ?? target, Project: true);
        SessionOutcome built = DocumentAppend.Build(state, new AppendRequest(path, 0, pasted) { SourceFile = sourceFile, FilamentMap = filamentMap }, appendPlan, progress, cancel, out ImmutableArray<DocumentObject> placed,
            out string? importReport);
        if (!built.Succeeded)
        {
            return ProjectGeomOutcome.Fail(built);
        }

        cancel.ThrowIfCancellationRequested();
        var members = (plate.Members ?? []).ToBuilder();
        foreach (DocumentObject o in placed)
        {
            foreach (DocumentInstance i in o.Instances)
            {
                members.Add((o.Id, i.Id));
            }
        }

        DocumentState candidate = state with
        {
            Objects = state.Objects.AddRange(placed),
            Plates = state.Plates.SetItem(target, plate with { Members = members.ToImmutable() }),
            NextId = built.State!.NextId,
            DetachedDecalEntries = built.State.DetachedDecalEntries, // 追加文件里挂不上的贴花条目
        };
        ProjectFacts nextFacts = Dirty(facts, [plateId]);
        if (Validate(candidate, nextFacts) is { } invalid)
        {
            return invalid;
        }

        string report = Wrap("append", "importReport", JsonNode.Parse(importReport!)!, state.Revision + 1);
        return ProjectGeomOutcome.Ok(candidate, nextFacts, report);
    }

    /// <summary>
    /// project-plate-add：在末尾加一块空盘（照原版 Plater::add_plate → PartPlateList::create_plate，OrcaSlicer 2.5.2 PartPlate.cpp 6581–6660）：盘满 36 块时拒绝；
    /// 新盘无名、未锁、无盘设置、无成员，载入计划用全局的组合结果（同载入时没有自己耗材映射的盘），切片产物为空。
    /// 盘网格列数随盘数变时所有盘带着其成员移到新格（原版 update_all_plates_pos_and_size，成员先按位置重建；本库按存储的成员表，盘内坐标与盘实体 ID 不变）。
    /// 塔位向量 <c>wipe_tower_x</c> / <c>wipe_tower_y</c> 照原版补到新盘数（补首项，<c>set_default_wipe_tower_pos_for_plate</c> 的 resize）；新盘那一项不再按机型缺省位置改写（已知差异
    /// K-MPL-05）。当前盘不变（与模型模式加盘相同；原版选中新盘，已知差异）。
    /// </summary>
    public static ProjectGeomOutcome AddPlate(DocumentState state, ProjectFacts facts, Action<int> progress, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(progress);
        if (!facts.MembershipVerified || !facts.ConfigurationSupported)
        {
            return ProjectGeomOutcome.Fail("Unsupported", MembershipUnsupported);
        }

        progress(0);
        int initial = state.Plates.Length;
        if (initial >= PlateLayout.MaxPlates)
        {
            return Invalid("The project has the most plates (36)");
        }

        int count = initial + 1;
        if (PlateLayout.TryCreate(state.Config, count, out string? layoutError) is not { } grid)
        {
            return ProjectGeomOutcome.Fail("ConfigurationInvalid", layoutError ?? "Invalid project build volume");
        }

        cancel.ThrowIfCancellationRequested();
        var plates = state.Plates.ToBuilder();
        var plans = facts.Plates.ToBuilder();
        var created = new DocumentPlate(ProjectAuthorities.NextPlateEntity(), string.Empty, false, DocumentState.EmptySettings) { Members = [] };
        plates.Add(created);
        // 新盘没有盘设置：用全局的组合结果（载入时没有自己映射的盘也是它，ProjectLoad）。不沿用第一块盘的：第一块盘有自己的耗材映射时那是按它的映射另组的，
        // 新盘带着它会与重开后的不同（保存前的重开核对拒绝）。
        plans[created.EntityId] = new ProjectPlatePlan(initial, 0, 0, state.Config, state.Presets?.ResolvedJson, null, string.Empty, string.Empty);

        // 盘网格：各盘新原点；原点变了的盘，其成员随盘平移（盘内坐标不变）。
        var shift = new Dictionary<(ulong, ulong), (double X, double Y)>();
        for (int k = 0; k < count; k++)
        {
            (double x, double y, _) = grid.Origin(k);
            // 没有载入计划的盘（不应出现）按加盘前的网格原点算。
            ProjectPlatePlan p = plans.GetValueOrDefault(plates[k].EntityId)
                ?? (PlateLayout.TryCreate(state.Config, Math.Max(1, initial)) is { } before && k < initial
                    ? new ProjectPlatePlan(k, before.Origin(k).X, before.Origin(k).Y, null, null, null, string.Empty, string.Empty)
                    : new ProjectPlatePlan(k, x, y, null, null, null, string.Empty, string.Empty));
            if (k < initial && (p.OriginX != x || p.OriginY != y))
            {
                foreach ((ulong, ulong) m in plates[k].Members ?? [])
                {
                    shift.TryAdd(m, (x - p.OriginX, y - p.OriginY));
                }
            }

            plans[plates[k].EntityId] = p with { OriginX = x, OriginY = y };
        }

        ImmutableArray<DocumentObject> objects = state.Objects;
        if (shift.Count > 0)
        {
            ImmutableArray<DocumentObject>.Builder moved = objects.ToBuilder();
            for (int o = 0; o < moved.Count; o++)
            {
                DocumentObject obj = moved[o];
                ImmutableArray<DocumentInstance>.Builder insts = obj.Instances.ToBuilder();
                bool changed = false;
                for (int i = 0; i < insts.Count; i++)
                {
                    if (shift.TryGetValue((obj.Id, insts[i].Id), out (double X, double Y) d))
                    {
                        Affine34 t = insts[i].Transform;
                        insts[i] = insts[i] with { Transform = t with { A03 = t.A03 + d.X, A13 = t.A13 + d.Y } };
                        changed = true;
                    }
                }

                if (changed)
                {
                    moved[o] = obj with { Instances = insts.ToImmutable() };
                }
            }

            objects = moved.ToImmutable();
        }

        // 塔位向量补到新盘数（补首项）：各盘取值不变，保存时每盘一项。
        SessionConfig global = state.Config;
        ImmutableSortedDictionary<string, string> fileConfig = facts.GlobalConfig, layer = facts.GlobalOverrides;
        PadTower(ref global, ref fileConfig, ref layer, plans, count);
        DocumentState candidate = state with { Objects = objects, Plates = plates.ToImmutable(), Config = global };
        ProjectFacts nextFacts = facts with { Plates = plans.ToImmutable(), GlobalConfig = fileConfig, GlobalOverrides = layer };
        progress(85);
        // 只查新盘的有效配置能否组合（原有各盘不变，不因它们的设置拒绝加盘）。
        if (ProjectLoad.PlateConfiguration(candidate, nextFacts, created.EntityId, out string code, out string? message) is null)
        {
            return ProjectGeomOutcome.Fail(code, message);
        }

        var details = new JsonObject
        {
            ["plate"] = initial,
            ["plateCount"] = count,
            ["plateId"] = created.EntityId,
        };
        return ProjectGeomOutcome.Ok(candidate, nextFacts, Wrap("plate-add", "plateReport", details, state.Revision + 1));
    }

    /// <summary>
    /// project-arrange：逐盘（<paramref name="scope"/> 为 "plate" 时只排 <paramref name="plateId"/>）把盘上成员移到盘局部坐标，按该盘的有效配置排布（复用 <see
    /// cref="ModelArrangeEdit.ArrangeScene"/>）；跳过锁定或空的盘。排不下的实例留在原盘原处。
    /// <paramref name="createPlates"/> 时溢出的件放到新盘（复制源盘的盘设置，未锁、无名），盘总数不超过 36；之后按新盘数重排盘网格，各盘带着其物体移过去，盘成员表按对象 / 实例次序重建。进度 0、5..85。
    /// </summary>
    public static ProjectGeomOutcome Arrange(DocumentState state, ProjectFacts facts, string scope, ulong? plateId, double spacing, bool rotation, bool multiMaterials,
        bool? alignToYAxis, bool createPlates, Action<int> progress, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(progress);
        if (!facts.MembershipVerified || !facts.ConfigurationSupported)
        {
            return ProjectGeomOutcome.Fail("Unsupported", MembershipUnsupported);
        }

        progress(0);
        bool one = scope == "plate";
        if (scope != "all" && !one)
        {
            return Invalid("scope requires plate or all");
        }

        int requested = 0;
        if (one)
        {
            requested = plateId is { } id ? PlateIndex(state, id) : -1;
            if (requested < 0)
            {
                return plateId is null ? Invalid("Plate scope requires plateId") : Invalid("Unknown project plate ID");
            }
        }
        else if (plateId is not null)
        {
            return Invalid("All scope must not specify plateId");
        }

        if (one && state.Plates[requested].Locked)
        {
            return Invalid("Target plate is locked");
        }

        if (Canonical(state) is { } notCanonical)
        {
            return ProjectGeomOutcome.Fail("Unsupported", notCanonical);
        }

        // 排布全部盘：不在任何盘上的实例照原版也参加（原版 arrange_all 把它们放到盘上），本库归入第一块未锁的盘再逐盘排（D-MPL-004）。
        if (!one)
        {
            state = AdoptUnassigned(state);
        }

        try
        {
            return ArrangePlates(state, facts, scope, one, requested, spacing, rotation, multiMaterials, alignToYAxis, createPlates, progress, cancel);
        }
        catch (WorkflowUnsupportedException e)
        {
            return ProjectGeomOutcome.Fail("Unsupported", e.Message);
        }
        catch (ModelArrangeEdit.ArrangeRefusedException e)
        {
            return Invalid(e.Message);
        }
        catch (Exception e) when (e is ArgumentException or DivideByZeroException or ArithmeticException)
        {
            // 同模型模式（照原版 ArrangeJob::finalize）：libnest2d 的几何异常。
            return ProjectGeomOutcome.Fail("ImportFailed", "Arrange failed. Found some exceptions when processing object geometries.");
        }
    }

    private static ProjectGeomOutcome ArrangePlates(DocumentState state, ProjectFacts facts, string scope, bool one, int requested, double spacing, bool rotation,
        bool multiMaterials, bool? alignToYAxis, bool createPlates, Action<int> progress, CancellationToken cancel)
    {
        int initial = state.Plates.Length;
        var plates = state.Plates.ToBuilder();
        var plans = facts.Plates.ToBuilder();
        SessionConfig global = state.Config;
        ImmutableSortedDictionary<string, string> fileConfig = facts.GlobalConfig, layer = facts.GlobalOverrides;
        var oldOrigins = new (double X, double Y)[initial];
        for (int k = 0; k < initial; k++)
        {
            ProjectPlatePlan? p = facts.Plates.GetValueOrDefault(plates[k].EntityId);
            oldOrigins[k] = (p?.OriginX ?? 0, p?.OriginY ?? 0);
        }

        // 每个原有实例的目的盘（缺省为原盘，含超大 / 盘外的）与编辑后的盘局部变换。
        Dictionary<(ulong, ulong), int> oldPlate = PlateOfMembers(state);
        var destinations = new Dictionary<(ulong, ulong), int>(oldPlate);
        var edited = new Dictionary<(ulong, ulong), Affine34>();
        var items = new JsonArray();
        var reports = new JsonArray();
        var obstacles = new JsonArray();
        var dirty = new List<int>(); // 原版逐源盘作废（每盘内目的盘去重、升序），告警随之逐条追加
        int selected = 0, placed = 0, notPlaced = 0;
        int visits = one ? 1 : initial;
        var request = new ArrangeModelRequest("plate", spacing, rotation, multiMaterials, alignToYAxis, 0, createPlates, string.Empty);
        for (int visit = 0; visit < visits; visit++)
        {
            int source = one ? requested : visit;
            progress(5 + (visit * 80 / Math.Max(1, visits)));
            cancel.ThrowIfCancellationRequested();
            DocumentPlate sourcePlate = plates[source];
            if (sourcePlate.Locked || (sourcePlate.Members ?? []).IsEmpty)
            {
                continue;
            }

            if (ProjectLoad.PlateConfiguration(state with { Plates = plates.ToImmutable(), Config = global },
                    facts with { Plates = plans.ToImmutable(), GlobalOverrides = layer }, sourcePlate.EntityId, out string code, out string? message) is not { } config)
            {
                return ProjectGeomOutcome.Fail(code, message);
            }

            // 盘局部的模型：只含该盘成员，减去盘原点；塔取该盘的那一项（本地操作用床零点，照 Lix 盘局部的擦拭塔）。
            (double ox, double oy) = oldOrigins[source];
            var localObjects = ImmutableArray.CreateBuilder<DocumentObject>();
            var map = new List<(int Object, int[] Instances)>();
            var keep = new HashSet<(ulong, ulong)>(sourcePlate.Members!.Value);
            for (int o = 0; o < state.Objects.Length; o++)
            {
                DocumentObject obj = state.Objects[o];
                var insts = ImmutableArray.CreateBuilder<DocumentInstance>();
                var indices = new List<int>();
                for (int i = 0; i < obj.Instances.Length; i++)
                {
                    if (keep.Contains((obj.Id, obj.Instances[i].Id)))
                    {
                        Affine34 t = obj.Instances[i].Transform;
                        insts.Add(obj.Instances[i] with { Transform = t with { A03 = t.A03 - ox, A13 = t.A13 - oy } });
                        indices.Add(i);
                    }
                }

                if (insts.Count > 0)
                {
                    localObjects.Add(obj with { Instances = insts.ToImmutable() });
                    map.Add((o, [.. indices]));
                }
            }

            SessionConfig localConfig = config.Overlay(TowerAt(config, source));
            PlateLayout layout = PlateLayout.TryCreate(localConfig, 1, out string? layoutError)
                ?? throw new ModelArrangeEdit.ArrangeRefusedException(layoutError ?? "Invalid project build volume");
            DocumentState local = state with
            {
                Objects = localObjects.ToImmutable(),
                Plates = [new DocumentPlate(0, string.Empty, false, DocumentState.EmptySettings)],
                Config = localConfig,
            };
            int v = visit;
            (ImmutableArray<DocumentObject> arranged, string localReport, int localCount) = ModelArrangeEdit.ArrangeScene(local, request, layout, [false],
                (done, _) => progress(5 + (((v * 80) + (Math.Clamp(done, 0, 98) * 80 / 100)) / Math.Max(1, visits))),
                // 原生给 arrange_scene 传全 0 的成员表：本盘存储的成员都参加，盘外的也算。
                [.. local.Objects.Select(o => new int?[o.Instances.Length].Select(_ => (int?)0).ToArray())]);
            cancel.ThrowIfCancellationRequested();
            JsonObject report = JsonNode.Parse(localReport)!.AsObject();
            JsonArray localItems = report["items"]!.AsArray();

            var usedBeds = new SortedSet<int> { 0 };
            foreach (JsonNode? item in localItems)
            {
                if ((string?)item!["status"] == "placed")
                {
                    usedBeds.Add((int)item["plate"]!);
                }
            }

            if (plates.Count + usedBeds.Count - 1 > PlateLayout.MaxPlates)
            {
                throw new WorkflowUnsupportedException("Arrangement exceeds the 36-plate limit; source project is unchanged");
            }

            var targetIndices = new int[Math.Max(1, localCount)];
            Array.Fill(targetIndices, source);
            ProjectPlatePlan? sourcePlan = plans.GetValueOrDefault(sourcePlate.EntityId);
            foreach (int bed in usedBeds)
            {
                if (bed == 0)
                {
                    continue;
                }

                // 新盘：复制源盘的盘设置，未锁、无名，新实体 ID；塔位置沿用源盘的。
                int next = plates.Count;
                var created = new DocumentPlate(ProjectAuthorities.NextPlateEntity(), string.Empty, false, sourcePlate.Config) { Members = [] };
                plates.Add(created);
                plans[created.EntityId] = (sourcePlan ?? new ProjectPlatePlan(next, 0, 0, null, null, null, string.Empty, string.Empty)) with
                {
                    FileIndex = next,
                    GcodePath = string.Empty,
                    ThumbnailPath = string.Empty,
                };
                if (bed < targetIndices.Length)
                {
                    targetIndices[bed] = next;
                }

                InheritTower(ref global, ref fileConfig, ref layer, plans, config, source, next);
            }

            PlateLayout? resultLayout = PlateLayout.TryCreate(config, Math.Max(1, localCount));
            foreach (JsonNode? node in localItems)
            {
                JsonObject item = node!.AsObject();
                int lo = (int)item["object"]!, li = (int)item["instance"]!;
                (int o, int[] instances) = map[lo];
                int i = instances[li];
                DocumentObject obj = state.Objects[o];
                DocumentInstance inst = obj.Instances[i];
                int bed = (int)item["plate"]!;
                if (bed < 0 || bed >= targetIndices.Length)
                {
                    bed = 0;
                }

                // 排不下、超大或不可打印的实例留在原盘原处并报警（D4）。
                bool fitted = (string?)item["status"] == "placed";
                if (!fitted)
                {
                    bed = 0;
                }

                int destination = targetIndices[bed];
                destinations[(obj.Id, inst.Id)] = destination;
                Affine34 localTransform;
                if (fitted)
                {
                    Affine34 t = arranged[lo].Instances[li].Transform;
                    (double rx, double ry, _) = resultLayout?.Origin(bed) ?? (0, 0, 0);
                    localTransform = t with { A03 = t.A03 - rx, A13 = t.A13 - ry };
                }
                else
                {
                    localTransform = inst.Transform with { A03 = inst.Transform.A03 - ox, A13 = inst.Transform.A13 - oy };
                }

                edited[(obj.Id, inst.Id)] = localTransform;
                item["object"] = o;
                item["instance"] = i;
                item["objectId"] = obj.Id;
                item["instanceId"] = inst.Id;
                item["plate"] = destination;
                item["plateId"] = plates[destination].EntityId;
                JsonObject copy = item.DeepClone().AsObject();
                copy["beforeX"] = (double)item["beforeX"]! + ox;
                copy["beforeY"] = (double)item["beforeY"]! + oy;
                items.Add((JsonNode)copy);
            }

            selected += (int)report["selected"]!;
            placed += (int)report["placed"]!;
            notPlaced += (int)report["notPlaced"]!;
            report["sourcePlateId"] = sourcePlate.EntityId;
            foreach (JsonNode? obstacle in report["obstacles"]!.AsArray())
            {
                JsonObject copy = obstacle!.DeepClone().AsObject();
                copy["plateId"] = sourcePlate.EntityId;
                obstacles.Add((JsonNode)copy);
            }

            reports.Add((JsonNode)report);
            dirty.AddRange(new SortedSet<int>(targetIndices));
        }

        // 盘网格（列数随盘数变）：所有盘带着其物体移到新格，局部位姿与盘实体 ID 不变。
        int count = plates.Count;
        PlateLayout? grid = PlateLayout.TryCreate(global, count);
        var newOrigins = new (double X, double Y)[count];
        for (int k = 0; k < count; k++)
        {
            (double x, double y, _) = grid?.Origin(k) ?? (0, 0, 0);
            newOrigins[k] = (x, y);
            ProjectPlatePlan p = plans[plates[k].EntityId];
            plans[plates[k].EntityId] = p with { OriginX = x, OriginY = y };
        }

        var memberLists = new ImmutableArray<(ulong, ulong)>.Builder[count];
        for (int k = 0; k < count; k++)
        {
            memberLists[k] = ImmutableArray.CreateBuilder<(ulong, ulong)>();
        }

        ImmutableArray<DocumentObject>.Builder objects = state.Objects.ToBuilder();
        var finalOffset = new Dictionary<(ulong, ulong), (double X, double Y)>();
        for (int o = 0; o < objects.Count; o++)
        {
            DocumentObject obj = objects[o];
            ImmutableArray<DocumentInstance>.Builder insts = obj.Instances.ToBuilder();
            for (int i = 0; i < insts.Count; i++)
            {
                (ulong, ulong) key = (obj.Id, insts[i].Id);
                if (!destinations.TryGetValue(key, out int destination))
                {
                    continue; // 不在任何盘上（只排一块盘时）：位置不变、仍不在盘上
                }

                Affine34 local;
                if (edited.TryGetValue(key, out Affine34 e))
                {
                    local = e;
                }
                else
                {
                    Affine34 t = insts[i].Transform;
                    (double ox, double oy) = oldOrigins[oldPlate[key]];
                    local = t with { A03 = t.A03 - ox, A13 = t.A13 - oy };
                }

                Affine34 placedTransform = local with { A03 = local.A03 + newOrigins[destination].X, A13 = local.A13 + newOrigins[destination].Y };
                insts[i] = insts[i] with { Transform = placedTransform };
                finalOffset[key] = (placedTransform.A03, placedTransform.A13);
                memberLists[destination].Add(key);
            }

            objects[o] = obj with { Instances = insts.ToImmutable() };
        }

        for (int k = 0; k < count; k++)
        {
            plates[k] = plates[k] with { Members = memberLists[k].ToImmutable() };
        }

        foreach (JsonNode? node in items)
        {
            (double x, double y) = finalOffset[((ulong)node!["objectId"]!, (ulong)node["instanceId"]!)];
            node["afterX"] = x;
            node["afterY"] = y;
        }

        var summary = new JsonObject
        {
            ["scope"] = scope,
            ["strategy"] = "perPlateEffectiveConfig",
            ["spacing"] = spacing,
            ["rotation"] = rotation,
            ["multiMaterials"] = multiMaterials,
            ["selected"] = selected,
            ["placed"] = placed,
            ["notPlaced"] = notPlaced,
            ["plates"] = count,
            ["createdPlates"] = count - initial,
            ["targetPlate"] = one ? requested : -1,
            ["obstacles"] = obstacles,
            ["items"] = items,
            ["plateReports"] = reports,
        };
        if (alignToYAxis is { } align)
        {
            summary["alignToYAxis"] = align;
        }

        DocumentState candidate = state with { Objects = objects.ToImmutable(), Plates = plates.ToImmutable(), Config = global };
        ProjectFacts nextFacts = facts with { Plates = plans.ToImmutable(), GlobalConfig = fileConfig, GlobalOverrides = layer };
        nextFacts = Dirty(nextFacts, dirty.Select(k => plates[k].EntityId));
        progress(85);
        if (Validate(candidate, nextFacts) is { } invalid)
        {
            return invalid;
        }

        return ProjectGeomOutcome.Ok(candidate, nextFacts, Wrap("arrange", "arrangeReport", summary, state.Revision + 1));
    }

    // ---------------------------------------------------------------- 共用

    private static ProjectGeomOutcome Invalid(string message) => ProjectGeomOutcome.Fail("InvalidArgument", message);

    private static int PlateIndex(DocumentState state, ulong plateId)
    {
        for (int k = 0; k < state.Plates.Length; k++)
        {
            if (state.Plates[k].EntityId == plateId)
            {
                return k;
            }
        }

        return -1;
    }

    /// <summary>
    /// 成员表规范（照原版 <c>workflow_membership</c>）：每个实例至多在一块盘上；成员指向不存在的实例或重复时 "Project membership is not canonical"
    /// （Unsupported）；规范时 null。不在任何盘上的实例允许（D-MPL-004）。
    /// </summary>
    private static string? Canonical(DocumentState state)
    {
        var all = new HashSet<(ulong, ulong)>();
        foreach (DocumentObject o in state.Objects)
        {
            foreach (DocumentInstance i in o.Instances)
            {
                all.Add((o.Id, i.Id));
            }
        }

        var seen = new HashSet<(ulong, ulong)>();
        foreach (DocumentPlate p in state.Plates)
        {
            foreach ((ulong, ulong) m in p.Members ?? [])
            {
                if (!all.Contains(m) || !seen.Add(m))
                {
                    return "Project membership is not canonical";
                }
            }
        }

        // 不在任何盘上的实例（拖到盘外，原版的"不可打印盘"）照原版不妨碍追加与排布（D-MPL-004）。
        return null;
    }

    /// <summary>不在任何盘上的实例按（对象、实例）次序加到第一块未锁的盘成员表末尾；没有未锁的盘或没有这样的实例时原样返回。</summary>
    private static DocumentState AdoptUnassigned(DocumentState state)
    {
        int target = -1;
        for (int k = 0; k < state.Plates.Length; k++)
        {
            if (!state.Plates[k].Locked)
            {
                target = k;
                break;
            }
        }

        if (target < 0)
        {
            return state;
        }

        Dictionary<(ulong, ulong), int> assigned = PlateOfMembers(state);
        ImmutableArray<(ulong, ulong)>.Builder members = (state.Plates[target].Members ?? []).ToBuilder();
        int before = members.Count;
        foreach (DocumentObject o in state.Objects)
        {
            foreach (DocumentInstance i in o.Instances)
            {
                if (!assigned.ContainsKey((o.Id, i.Id)))
                {
                    members.Add((o.Id, i.Id));
                }
            }
        }

        return members.Count == before ? state : state with { Plates = state.Plates.SetItem(target, state.Plates[target] with { Members = members.ToImmutable() }) };
    }

    private static Dictionary<(ulong, ulong), int> PlateOfMembers(DocumentState state)
    {
        var result = new Dictionary<(ulong, ulong), int>();
        for (int k = 0; k < state.Plates.Length; k++)
        {
            foreach ((ulong, ulong) m in state.Plates[k].Members ?? [])
            {
                result[m] = k;
            }
        }

        return result;
    }

    /// <summary>提交前的检查（照原版 <c>workflow_validate</c>）：成员表规范、各盘设置校验（InvalidArgument）。原生另按各盘打印体积算实例的 <c>print_volume_state</c>（会话不承载）。</summary>
    private static ProjectGeomOutcome? Validate(DocumentState candidate, ProjectFacts facts)
    {
        if (Canonical(candidate) is { } notCanonical)
        {
            return ProjectGeomOutcome.Fail("Unsupported", notCanonical);
        }

        return ProjectGeomEdit.ValidatePlates(candidate, facts, "InvalidArgument");
    }

    /// <summary>
    /// 盘的切片 / 渲染产物作废：摘要 <c>artifactState</c> 的 G-code 与缩略图路径清空；盘名、锁定、盘设置与耗材映射不变。
    /// 每作废一次（同一盘重复也照记）在工程告警末尾追加 <c>{"kind":"projectWorkflowEdit","plateId":…,"requiresFreshRender":true}</c>。
    /// </summary>
    private static ProjectFacts Dirty(ProjectFacts facts, IEnumerable<ulong> plateIds)
    {
        ImmutableDictionary<ulong, ProjectPlatePlan>.Builder plans = facts.Plates.ToBuilder();
        ImmutableArray<string>.Builder warnings = facts.ImportWarnings.ToBuilder();
        foreach (ulong id in plateIds)
        {
            if (plans.TryGetValue(id, out ProjectPlatePlan? p))
            {
                plans[id] = p with { GcodePath = string.Empty, ThumbnailPath = string.Empty };
            }

            warnings.Add(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{{\"kind\":\"projectWorkflowEdit\",\"plateId\":{id},\"requiresFreshRender\":true}}"));
        }

        return facts with { Plates = plans.ToImmutable(), ImportWarnings = warnings.ToImmutable() };
    }

    /// <summary>盘局部排布用的塔位置：<c>wipe_tower_x</c> / <c>wipe_tower_y</c> 只留盘 <paramref name="plate"/> 的那一项（越界取第 0 项）。</summary>
    internal static List<KeyValuePair<string, string>> TowerAt(SessionConfig config, int plate)
    {
        var pairs = new List<KeyValuePair<string, string>>();
        foreach (string key in (ReadOnlySpan<string>)["wipe_tower_x", "wipe_tower_y"])
        {
            if (config.TryGet(key, out string text) && NativeOptionCodec.TryGetItems(key, text, out string[] values) && values.Length > 0)
            {
                pairs.Add(new(key, NativeOptionCodec.BuildVector(key, [values[plate < values.Length ? plate : 0]])));
            }
        }

        return pairs;
    }

    /// <summary>新盘沿用源盘的塔位置：全局配置与文件工程配置（各盘组合结果随之）的 <c>wipe_tower_x</c> / <c>wipe_tower_y</c> 补到第 <paramref name="destination"/>
    /// 项（中间缺的取首项），该项取源盘有效配置的第 <paramref name="source"/> 项。全局编辑层 <paramref name="layer"/> 里有这个键时（拖过塔）同样补，否则它较短的向量会盖住新盘那一项。</summary>
    private static void InheritTower(ref SessionConfig global, ref ImmutableSortedDictionary<string, string> fileConfig, ref ImmutableSortedDictionary<string, string> layer,
        ImmutableDictionary<ulong, ProjectPlatePlan>.Builder plans, SessionConfig effective, int source, int destination)
    {
        foreach (string key in (ReadOnlySpan<string>)["wipe_tower_x", "wipe_tower_y"])
        {
            if (!effective.TryGet(key, out string fromText) || !NativeOptionCodec.TryGetItems(key, fromText, out string[] from) || from.Length == 0)
            {
                throw new WorkflowUnsupportedException("Project wipe tower coordinates unavailable");
            }

            string value = from[source < from.Length ? source : 0];
            string Extend(string? old)
            {
                string[] values = old is not null && NativeOptionCodec.TryGetItems(key, old, out string[] items) && items.Length > 0 ? items : from;
                var list = new List<string>(values);
                while (list.Count < destination + 1)
                {
                    list.Add(values[0]);
                }

                list[destination] = value;
                return NativeOptionCodec.BuildVector(key, list);
            }

            SessionConfig oldGlobal = global;
            global = global.Overlay([new(key, Extend(global.TryGet(key, out string g) ? g : null))]);
            fileConfig = fileConfig.SetItem(key, Extend(fileConfig.GetValueOrDefault(key)));
            if (layer.TryGetValue(key, out string? edited))
            {
                layer = layer.SetItem(key, Extend(edited));
            }

            foreach (ulong id in plans.Keys.ToList())
            {
                ProjectPlatePlan p = plans[id];
                if (p.Composed is null)
                {
                    continue;
                }

                SessionConfig composed = ReferenceEquals(p.Composed, oldGlobal)
                    ? global
                    : p.Composed.Overlay([new(key, Extend(p.Composed.TryGet(key, out string c) ? c : null))]);
                plans[id] = p with { Composed = composed };
            }
        }
    }

    /// <summary>
    /// 加盘后塔位向量的长度：<c>wipe_tower_x</c> / <c>wipe_tower_y</c> 在全局配置、文件工程配置、全局编辑层与各盘组合结果里凡有这个键的，都补到 <paramref name="count"/> 项，
    /// 补的是各自的首项（原版 <c>PartPlateList::set_default_wipe_tower_pos_for_plate</c>：<c>values.resize(m_plate_list.size(), values.front())</c>，官方 2.4.1 PartPlate.cpp
    /// 4086–4087，上游 OrcaSlicer 2.5 PartPlate.cpp 6336–6337 同）。越界本来就取首项，所以各盘读到的值不变；已够长或没有这个键的不动。
    /// </summary>
    private static void PadTower(ref SessionConfig global, ref ImmutableSortedDictionary<string, string> fileConfig, ref ImmutableSortedDictionary<string, string> layer,
        ImmutableDictionary<ulong, ProjectPlatePlan>.Builder plans, int count)
    {
        foreach (string key in (ReadOnlySpan<string>)["wipe_tower_x", "wipe_tower_y"])
        {
            string? Pad(string? old) => old is not null && PadPlateVector(key, old, count) is { } padded ? padded : null;

            SessionConfig oldGlobal = global;
            if (Pad(global.TryGet(key, out string g) ? g : null) is { } nextGlobal)
            {
                global = global.Overlay([new(key, nextGlobal)]);
            }

            if (Pad(fileConfig.GetValueOrDefault(key)) is { } nextFile)
            {
                fileConfig = fileConfig.SetItem(key, nextFile);
            }

            if (Pad(layer.GetValueOrDefault(key)) is { } nextLayer)
            {
                layer = layer.SetItem(key, nextLayer);
            }

            foreach (ulong id in plans.Keys.ToList())
            {
                ProjectPlatePlan p = plans[id];
                if (p.Composed is null)
                {
                    continue;
                }

                if (ReferenceEquals(p.Composed, oldGlobal))
                {
                    plans[id] = p with { Composed = global };
                }
                else if (Pad(p.Composed.TryGet(key, out string c) ? c : null) is { } nextComposed)
                {
                    plans[id] = p with { Composed = p.Composed.Overlay([new(key, nextComposed)]) };
                }
            }
        }
    }

    /// <summary>盘向量 <paramref name="text"/> 补到 <paramref name="count"/> 项（补首项）；读不出、为空或已够长时 null（不用改）。</summary>
    internal static string? PadPlateVector(string key, string text, int count)
    {
        if (!NativeOptionCodec.TryGetItems(key, text, out string[] items) || items.Length == 0 || items.Length >= count)
        {
            return null;
        }

        var list = new List<string>(items);
        while (list.Count < count)
        {
            list.Add(items[0]);
        }

        return NativeOptionCodec.BuildVector(key, list);
    }

    /// <summary>工作流报告（键按字节序，同 nlohmann）：<c>{&lt;detailsKey&gt;: details, operation, revision}</c>。</summary>
    private static string Wrap(string operation, string detailsKey, JsonNode details, ulong revision)
    {
        var report = new JsonObject
        {
            [detailsKey] = details,
            ["operation"] = operation,
            ["revision"] = revision,
        };
        var buffer = new ArrayBufferWriter<byte>(4096);
        using (var w = new Utf8JsonWriter(buffer, WriterOptions))
        {
            WriteSorted(w, report, sort: true);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>写 JSON 树；<paramref name="sort"/> 时对象键按字节序（原生整份报告由 nlohmann 写出，importReport 也先 parse 成 json 再写）。</summary>
    private static void WriteSorted(Utf8JsonWriter w, JsonNode? node, bool sort)
    {
        switch (node)
        {
            case JsonObject o:
                w.WriteStartObject();
                IEnumerable<KeyValuePair<string, JsonNode?>> props = sort ? o.OrderBy(kv => kv.Key, StringComparer.Ordinal) : o;
                foreach (KeyValuePair<string, JsonNode?> kv in props)
                {
                    w.WritePropertyName(kv.Key);
                    WriteSorted(w, kv.Value, sort);
                }

                w.WriteEndObject();
                break;
            case JsonArray a:
                w.WriteStartArray();
                foreach (JsonNode? x in a)
                {
                    WriteSorted(w, x, sort);
                }

                w.WriteEndArray();
                break;
            case null:
                w.WriteNullValue();
                break;
            default:
                node.WriteTo(w);
                break;
        }
    }
}
