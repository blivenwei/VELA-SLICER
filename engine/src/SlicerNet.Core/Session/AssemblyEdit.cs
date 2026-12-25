using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Paint;

namespace SlicerNet.Core.Session;

/// <summary>
/// 装配模型编辑的结果：候选状态、装配撤销基线是否失效（原版 <c>m_assemble_undo_baseline_dirty</c>）、快照号、这一步有没有改动工程。
/// <see cref="ProjectChanged"/> 为假：这一步只有引擎派生或同步出来的数据（进入视图、拍快照、没有写回的离开、换回当前的快照），应用不把工程标成未保存
/// （原版进入、离开都不标已修改，Plater.cpp 23899–23944；D-UI-024 第 10 节）。缺省为真：没有说明的一步按改动算。
/// </summary>
public sealed record AssemblyEditOutcome(SessionOutcome Outcome, bool BaselineReset = false, string? Token = null, bool ProjectChanged = true)
{
    public bool Succeeded => Outcome.Succeeded;

    public DocumentState? State => Outcome.State;
}

/// <summary>独立装配模型的派生、同步与编辑，照 Bambu Studio Plater.cpp。只建候选，不发布。两种文档模式共用。</summary>
public static class AssemblyEdit
{
    /// <summary>编辑请求 <c>edit</c> 的取值上限（条目数）。</summary>
    public const int MaxEntries = 4096;

    private const string NoModel = "No assembly model; enter the assembly view first.";

    // ---- 请求分派 ----

    /// <summary>按 <c>op</c> 分派：<c>enter</c>、<c>leave</c>、<c>transforms</c>、<c>extruder</c>、<c>explosion_plan</c>、<c>snapshot</c>、<c>restore</c>。
    /// 形状不合回 InvalidArgument。快照连同爆炸方案一起存、一起放回；另记着拍它时各准备零件的打印变换（<see cref="AssemblySnapshots"/>），
    /// 换回时给 <see cref="MeshShift"/> 对证用。</summary>
    public static AssemblyEditOutcome Apply(DocumentState state, JsonElement edit)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (edit.ValueKind != JsonValueKind.Object || !edit.TryGetProperty("op", out JsonElement op) || op.ValueKind != JsonValueKind.String)
        {
            return Invalid("Assembly edit takes an op.");
        }

        switch (op.GetString())
        {
            case "enter" when Only(edit, "op"):
                return Enter(state);
            case "leave" when Only(edit, "op"):
                DocumentState left = Leave(state);
                // 写回了耗材号才算改动（PushRenderState 没有东西要写时返回原数组；涂色不写回）；assembly_model.json 的文本换成序列化不算。
                return new(SessionOutcome.Ok(left), ProjectChanged: left.Objects != state.Objects);
            case "transforms" when Only(edit, "op", "instances", "volumes"):
                return Transforms(state, edit);
            case "extruder" when Only(edit, "op", "volumes", "extruder"):
                return Extruder(state, edit);
            case "explosion_plan" when Only(edit, "op", "plan"):
                return Plan(state, edit);
            case "snapshot" when Only(edit, "op"):
                return state.Assembly is { } a ? new(SessionOutcome.Ok(state), Token: AssemblySnapshots.Add(a, state.ExplosionPlan, state.Objects), ProjectChanged: false) : Invalid(NoModel);
            case "restore" when Only(edit, "op", "token"):
                return Restore(state, edit);
            default:
                return Invalid("Unknown assembly edit op or fields.");
        }
    }

    /// <summary>
    /// 换回一张快照。快照里有两样：装配模型和爆炸方案，一起放回。换回的与当前的是同一批对象、方案原文也相同时不算改动（准备视图撤销 / 重做之后
    /// 应用先发 restore 再发 enter）；只要方案不同（装配视图里撤销、重做"设置方案"）就算改动。方案按原文逐字符比：写法不同而内容
    /// 相同的两份按不同算，偏保守。
    /// 快照可能比准备零件现在的网格早（替换为 STL 之后换回较早的快照；模型模式重新读过文件）：零件改用当前的网格，网格在零件坐标系里
    /// 挪过位的把位置补上（<see cref="PullMeshes"/>，D-UI-024 13.3 第 4 条）；快照记着的准备零件打印变换一并交过去，同形状、
    /// 在文件里换了位置的替换靠它认（13.8.3）。有零件改了网格时基线失效，下一次进入回 baselineReset
    /// （与改前"进入时发现网格换了"的结果相同）。准备模型不动。
    /// </summary>
    private static AssemblyEditOutcome Restore(DocumentState state, JsonElement edit)
    {
        if (edit.GetProperty("token") is not { ValueKind: JsonValueKind.String } t || AssemblySnapshots.Find(t.GetString()!) is not { } snap)
        {
            return Invalid("Unknown assembly snapshot.");
        }

        (ImmutableArray<DocumentObject> restored, bool rebound) = PullMeshes(state.Objects, snap.Assembly, seen: snap.Transforms);
        return new(SessionOutcome.Ok(state with { Assembly = restored, ExplosionPlan = snap.Plan, AssemblyStale = state.AssemblyStale || rebound }),
            ProjectChanged: !(state.Assembly is { } live && SameObjects(live, restored) && string.Equals(state.ExplosionPlan, snap.Plan, StringComparison.Ordinal)));
    }

    private static bool Only(JsonElement e, params string[] keys)
    {
        foreach (JsonProperty p in e.EnumerateObject())
        {
            if (Array.IndexOf(keys, p.Name) < 0)
            {
                return false;
            }
        }

        return true;
    }

    private static AssemblyEditOutcome Invalid(string message) => new(SessionOutcome.Fail("InvalidArgument", message));

    /// <summary>
    /// 两份装配模型是不是同一批对象：同一个数组，或逐个是同一个对象。<c>enter</c> 每次都重建外层数组、没变的对象原样放回，所以准备视图
    /// 改过又撤销之后，引擎回到的旧状态与应用手里的当前快照往往只是数组不同。对象不可变，引用相同内容就相同；内容相同但重建过的对象
    /// 按不同算（偏保守，D-UI-024 10.5 第 2 条）。
    /// </summary>
    internal static bool SameObjects(ImmutableArray<DocumentObject> a, ImmutableArray<DocumentObject> b)
    {
        if (a == b)
        {
            return true;
        }

        if (a.IsDefault || b.IsDefault || a.Length != b.Length)
        {
            return false;
        }

        for (int i = 0; i < a.Length; i++)
        {
            if (!ReferenceEquals(a[i], b[i]))
            {
                return false;
            }
        }

        return true;
    }

    // ---- 进入：派生与同步 ----

    /// <summary>
    /// 进入装配视图：未派生或"需要重派生"时派生；然后进入时同步。基线失效时 <see cref="AssemblyEditOutcome.BaselineReset"/> 为真（应用清空装配撤销栈）。
    /// 派生、同步出来的数据不算改动工程（<see cref="AssemblyEditOutcome.ProjectChanged"/> 为假）。
    /// </summary>
    public static AssemblyEditOutcome Enter(DocumentState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        ImmutableArray<DocumentObject> prepare = AssemblyModel.EnsurePartGuids(state.Objects);
        ulong nextId = state.NextId;
        bool reset = state.AssemblyStale;
        ImmutableArray<DocumentObject> assembly;
        if (state.Assembly is not { } live || NeedsRederive(prepare, live, state.AssemblyJson))
        {
            assembly = AssemblyModel.Derive(state.AssemblyJson, prepare, ref nextId);
            reset = true; // 新派生的装配模型没有对应的撤销历史
        }
        else
        {
            assembly = live;
        }

        (prepare, assembly, bool changed) = SyncOnEnter(prepare, assembly, ref nextId);
        return new(SessionOutcome.Ok(state with { Objects = prepare, Assembly = assembly, NextId = nextId, AssemblyStale = false }), reset || changed, ProjectChanged: false);
    }

    /// <summary>
    /// 原版 <c>assemble_model_needs_rederive_from_prepare</c>：准备模型不空而装配模型空了；或准备模型有模型零件不在装配模型里、
    /// 而 JSON 原文提到它的 GUID（准备视图删除后撤销留下的缺口）。
    /// </summary>
    internal static bool NeedsRederive(ImmutableArray<DocumentObject> prepare, ImmutableArray<DocumentObject> assembly, string? json)
    {
        if (prepare.IsEmpty)
        {
            return false;
        }

        if (assembly.IsEmpty)
        {
            return true;
        }

        if (string.IsNullOrEmpty(json))
        {
            return false;
        }

        HashSet<string> referenced = Referenced(assembly);
        foreach (DocumentObject o in prepare)
        {
            foreach (DocumentVolume v in o.Volumes)
            {
                if (v.Type == DocumentVolumeType.ModelPart && !string.IsNullOrEmpty(v.PartGuid) && !referenced.Contains(v.PartGuid)
                    && json.Contains(v.PartGuid, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static HashSet<string> Referenced(ImmutableArray<DocumentObject> assembly)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (DocumentObject o in assembly)
        {
            foreach (DocumentVolume v in o.Volumes)
            {
                if (!string.IsNullOrEmpty(v.AssemblySource))
                {
                    set.Add(v.AssemblySource);
                }
            }
        }

        return set;
    }

    /// <summary>准备零件按 GUID（先到者）：所在对象与零件。只收模型零件。</summary>
    private static Dictionary<string, (DocumentObject Object, DocumentVolume Volume)> PrepareByGuid(ImmutableArray<DocumentObject> prepare)
    {
        var map = new Dictionary<string, (DocumentObject, DocumentVolume)>(StringComparer.Ordinal);
        foreach (DocumentObject o in prepare)
        {
            foreach (DocumentVolume v in o.Volumes)
            {
                if (v.Type == DocumentVolumeType.ModelPart && !string.IsNullOrEmpty(v.PartGuid))
                {
                    map.TryAdd(v.PartGuid, (o, v));
                }
            }
        }

        return map;
    }

    /// <summary>
    /// 原版 <c>sync_assemble_model_on_enter</c>：颜色与涂色、网格、缩放从准备拉到装配；准备模型新出现的对象 / 零件追加；孤零件与空对象删掉。
    /// 返回改过的准备模型（新对象的装配位置镜像回准备实例）、装配模型与"结构变了"（基线失效）。
    /// </summary>
    internal static (ImmutableArray<DocumentObject> Prepare, ImmutableArray<DocumentObject> Assembly, bool Changed) SyncOnEnter(
        ImmutableArray<DocumentObject> prepare, ImmutableArray<DocumentObject> assembly, ref ulong nextId)
    {
        bool changed = false;
        assembly = PullRenderState(prepare, assembly);
        (assembly, bool remeshed) = PullMeshes(prepare, assembly);
        changed |= remeshed;
        (assembly, bool rescaled) = PullScale(prepare, assembly);
        changed |= rescaled;

        // GUID → 装配对象下标（23121–23131）。
        var byGuid = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int ai = 0; ai < assembly.Length; ai++)
        {
            foreach (DocumentVolume v in assembly[ai].Volumes)
            {
                if (!string.IsNullOrEmpty(v.AssemblySource))
                {
                    byGuid.TryAdd(v.AssemblySource, ai);
                }
            }
        }

        ImmutableArray<DocumentObject>.Builder a = assembly.ToBuilder();
        ImmutableArray<DocumentObject>.Builder p = prepare.ToBuilder();
        for (int pi = 0; pi < p.Count; pi++)
        {
            DocumentObject po = p[pi];
            int mapped = -1;
            foreach (DocumentVolume v in po.Volumes)
            {
                if (v.Type == DocumentVolumeType.ModelPart && v.PartGuid is { } g && byGuid.TryGetValue(g, out int ai))
                {
                    mapped = ai;
                    break;
                }
            }

            if (mapped < 0)
            {
                // 整对象没有代表：克隆追加（23185–23216）；准备实例从没记录过装配位置时照 set_assembly_pos 摆。
                DocumentObject ao = CloneObject(po, ref nextId);
                a.Add(ao);
                bool initialized = po.Instances.Any(i => i.AssembleInitialized && !i.AssembleDeferred);
                if (!initialized && AssemblePose.SetAssemblyPos(a.ToImmutable(), a.Count - 1) is { } placed)
                {
                    a[^1] = ao = placed;
                }

                // 准备实例镜像装配位置的平移（23217–23218：set_assemble_offset）。
                var insts = po.Instances.ToBuilder();
                for (int i = 0; i < insts.Count && i < ao.Instances.Length; i++)
                {
                    Affine34 raw = insts[i].Assemble ?? Affine34.Identity;
                    Affine34 src = ao.Instances[i].Assemble ?? Affine34.Identity;
                    insts[i] = insts[i] with { Assemble = raw with { A03 = src.A03, A13 = src.A13, A23 = src.A23 }, AssembleInitialized = true, AssembleDeferred = false };
                }

                p[pi] = po with { Instances = insts.ToImmutable() };
                foreach (DocumentVolume v in ao.Volumes)
                {
                    if (!string.IsNullOrEmpty(v.AssemblySource))
                    {
                        byGuid.TryAdd(v.AssemblySource, a.Count - 1);
                    }
                }

                changed = true;
                continue;
            }

            // 已有代表：未被引用的模型零件追加进该装配对象（23224–23239）。
            foreach (DocumentVolume v in po.Volumes)
            {
                if (v.Type != DocumentVolumeType.ModelPart || v.PartGuid is not { } g || byGuid.ContainsKey(g))
                {
                    continue;
                }

                DocumentObject target = a[mapped];
                a[mapped] = target with { Volumes = target.Volumes.Add(v with { Id = nextId++, AssemblySource = g }) };
                byGuid.Add(g, mapped);
                changed = true;
            }
        }

        (ImmutableArray<DocumentObject> pruned, bool removed) = Prune(p.ToImmutable(), a.ToImmutable());
        return (p.ToImmutable(), pruned, changed || removed);
    }

    private static DocumentObject CloneObject(DocumentObject po, ref ulong nextId)
    {
        var volumes = ImmutableArray.CreateBuilder<DocumentVolume>(po.Volumes.Length);
        foreach (DocumentVolume v in po.Volumes)
        {
            volumes.Add(v with { Id = nextId++, AssemblySource = v.PartGuid });
        }

        var instances = ImmutableArray.CreateBuilder<DocumentInstance>(po.Instances.Length);
        foreach (DocumentInstance i in po.Instances)
        {
            instances.Add(i with { Id = nextId++ });
        }

        return po with { Id = nextId++, Volumes = volumes.MoveToImmutable(), Instances = instances.MoveToImmutable() };
    }

    internal static (ImmutableArray<DocumentObject> Assembly, bool Changed) Prune(ImmutableArray<DocumentObject> prepare, ImmutableArray<DocumentObject> assembly)
    {
        var guids = new HashSet<string>(StringComparer.Ordinal);
        foreach (DocumentObject o in prepare)
        {
            foreach (DocumentVolume v in o.Volumes)
            {
                if (v.Type == DocumentVolumeType.ModelPart && !string.IsNullOrEmpty(v.PartGuid))
                {
                    guids.Add(v.PartGuid);
                }
            }
        }

        bool changed = false;
        var result = ImmutableArray.CreateBuilder<DocumentObject>(assembly.Length);
        foreach (DocumentObject ao in assembly)
        {
            ImmutableArray<DocumentVolume> kept = [.. ao.Volumes.Where(v => string.IsNullOrEmpty(v.AssemblySource) || guids.Contains(v.AssemblySource))];
            if (kept.Length != ao.Volumes.Length)
            {
                changed = true;
            }

            if (kept.IsEmpty)
            {
                changed = true;
                continue;
            }

            result.Add(kept.Length == ao.Volumes.Length ? ao : ao with { Volumes = kept });
        }

        return (changed ? result.ToImmutable() : assembly, changed);
    }

    internal static int ExtruderId(DocumentObject o, DocumentVolume v)
    {
        if (v.Config.TryGetValue("extruder", out string? e) && DocumentImport.Atoi(e) != 0)
        {
            return DocumentImport.Atoi(e);
        }

        return o.Config.TryGetValue("extruder", out string? oe) ? DocumentImport.Atoi(oe) : 1;
    }

    private static string Text(int n) => n.ToString(CultureInfo.InvariantCulture);

    private static bool SamePaint(DocumentVolume a, DocumentVolume b) =>
        a.PaintColor.AsSpan().SequenceEqual(b.PaintColor.AsSpan()) && a.BasePaintColor.AsSpan().SequenceEqual(b.BasePaintColor.AsSpan());

    /// <summary>准备 → 装配：耗材号按解析后的值，MMU 涂色整份比较、不同就拷贝。</summary>
    internal static ImmutableArray<DocumentObject> PullRenderState(ImmutableArray<DocumentObject> prepare, ImmutableArray<DocumentObject> assembly)
    {
        Dictionary<string, (DocumentObject Object, DocumentVolume Volume)> src = PrepareByGuid(prepare);
        ImmutableArray<DocumentObject>.Builder? b = null;
        for (int oi = 0; oi < assembly.Length; oi++)
        {
            DocumentObject ao = assembly[oi];
            ImmutableArray<DocumentVolume>.Builder? vols = null;
            for (int vi = 0; vi < ao.Volumes.Length; vi++)
            {
                DocumentVolume av = ao.Volumes[vi];
                if (string.IsNullOrEmpty(av.AssemblySource) || !src.TryGetValue(av.AssemblySource, out (DocumentObject Object, DocumentVolume Volume) s))
                {
                    continue;
                }

                DocumentVolume next = av;
                int from = ExtruderId(s.Object, s.Volume);
                if (ExtruderId(ao, av) != from)
                {
                    next = next with { Config = next.Config.SetItem("extruder", Text(from)) };
                }

                if (!SamePaint(s.Volume, av))
                {
                    next = next with { PaintColor = s.Volume.PaintColor, BasePaintColor = s.Volume.BasePaintColor };
                }

                if (!ReferenceEquals(next, av))
                {
                    vols ??= ao.Volumes.ToBuilder();
                    vols[vi] = next;
                }
            }

            if (vols is not null)
            {
                b ??= assembly.ToBuilder();
                b[oi] = ao with { Volumes = vols.ToImmutable() };
            }
        }

        return b?.ToImmutable() ?? assembly;
    }

    /// <summary>
    /// 装配 → 准备：零件在装配侧解析出的耗材号与准备侧不同才写：只有一个模型零件的对象写到对象上并删零件覆盖，否则写零件。
    /// 没有东西要写时返回 <paramref name="prepare"/> 本身（<c>leave</c> 据此判断这一步有没有改动工程）。
    /// 涂色不写回（D-UI-024 12.1 丁）：本库没有给装配零件涂色的操作，视图里的涂色画在源准备零件上，装配零件带的只是 <c>enter</c> 时从准备
    /// 零件拉来的一份（<see cref="PullRenderState"/>、<see cref="PullMeshes"/>）。视图自己的撤销 / 重做放回较早的快照时这一份是旧的，
    /// 写回去会把之后涂的盖掉。原版的涂色画在装配模型上，离开时写回（Plater.cpp 23403–23409）。
    /// 本库差异（D-UI-024 10.5 第 1 条）：原版对只有一个模型零件的对象在耗材号相同时也把零件上的覆盖挪到对象上（Plater.cpp 23386–23393），
    /// 只进出装配视图就改了准备模型；本库此时不写。
    /// </summary>
    internal static ImmutableArray<DocumentObject> PushRenderState(ImmutableArray<DocumentObject> prepare, ImmutableArray<DocumentObject> assembly)
    {
        ImmutableArray<DocumentObject>.Builder p = prepare.ToBuilder();
        var where = new Dictionary<string, (int O, int V)>(StringComparer.Ordinal);
        for (int o = 0; o < p.Count; o++)
        {
            for (int v = 0; v < p[o].Volumes.Length; v++)
            {
                DocumentVolume pv = p[o].Volumes[v];
                if (pv.Type == DocumentVolumeType.ModelPart && !string.IsNullOrEmpty(pv.PartGuid))
                {
                    where.TryAdd(pv.PartGuid, (o, v));
                }
            }
        }

        bool changed = false;
        foreach (DocumentObject ao in assembly)
        {
            foreach (DocumentVolume av in ao.Volumes)
            {
                if (string.IsNullOrEmpty(av.AssemblySource) || !where.TryGetValue(av.AssemblySource, out (int O, int V) at))
                {
                    continue;
                }

                DocumentObject po = p[at.O];
                DocumentVolume pv = po.Volumes[at.V];
                int from = ExtruderId(ao, av);
                int parts = po.Volumes.Count(v => v.Type == DocumentVolumeType.ModelPart);
                DocumentObject nextObject = po;
                DocumentVolume nextVolume = pv;
                // 两侧解析出的耗材号相同（视图里没有改过这个零件的耗材）：不写。
                if (ExtruderId(po, pv) != from)
                {
                    if (parts != 1)
                    {
                        nextVolume = nextVolume with { Config = nextVolume.Config.SetItem("extruder", Text(from)) };
                    }
                    else
                    {
                        int objExtruder = po.Config.TryGetValue("extruder", out string? oe) && DocumentImport.Atoi(oe) != 0 ? DocumentImport.Atoi(oe) : 1;
                        if (objExtruder != from || pv.Config.ContainsKey("extruder"))
                        {
                            nextObject = nextObject with { Config = nextObject.Config.SetItem("extruder", Text(from)) };
                            nextVolume = nextVolume with { Config = nextVolume.Config.Remove("extruder") };
                        }
                    }
                }

                if (!ReferenceEquals(nextVolume, pv) || !ReferenceEquals(nextObject, po))
                {
                    p[at.O] = nextObject with { Volumes = nextObject.Volumes.SetItem(at.V, nextVolume) };
                    changed = true;
                }
            }
        }

        return changed ? p.ToImmutable() : prepare;
    }

    /// <summary>
    /// 原版 <c>sync_assemble_mesh_from_prepare</c>（23562–23604）：准备零件换了网格的，装配零件改用新网格（连同涂色与来源记录）。
    /// 原版这一步不动位置。这里网格在零件坐标系里挪过位的（替换为 STL、归一到读入不动点：打印变换补上了网格中心的位移），
    /// 装配位置补同样多，零件在装配视图里原地不动（D-UI-024 13.3 第 3 条）。位移有两个来路：换网格的那一步自己知道的
    /// （<paramref name="known"/>：零件 GUID → 位移，零表示不补）；不知道的从两边的来源记录认（<see cref="MeshShift"/>）。
    /// 进入视图、换回快照、准备视图换网格之后的当场传播共用。<paramref name="seen"/> 只有换回快照时给：拍快照时各准备零件的
    /// 打印变换（零件 GUID → 变换）。
    /// </summary>
    internal static (ImmutableArray<DocumentObject>, bool) PullMeshes(
        ImmutableArray<DocumentObject> prepare, ImmutableArray<DocumentObject> assembly, IReadOnlyDictionary<string, MeshOffset>? known = null,
        IReadOnlyDictionary<string, Affine34>? seen = null)
    {
        Dictionary<string, (DocumentObject Object, DocumentVolume Volume)> src = PrepareByGuid(prepare);
        ImmutableArray<DocumentObject>.Builder? b = null;
        for (int oi = 0; oi < assembly.Length; oi++)
        {
            DocumentObject ao = assembly[oi];
            ImmutableArray<DocumentVolume>.Builder? vols = null;
            for (int vi = 0; vi < ao.Volumes.Length; vi++)
            {
                DocumentVolume av = ao.Volumes[vi];
                if (!string.IsNullOrEmpty(av.AssemblySource) && src.TryGetValue(av.AssemblySource, out (DocumentObject Object, DocumentVolume Volume) s)
                    && !ReferenceEquals(av.Mesh, s.Volume.Mesh))
                {
                    vols ??= ao.Volumes.ToBuilder();
                    vols[vi] = Rebound(av, s.Volume, known is not null && known.TryGetValue(av.AssemblySource, out MeshOffset k)
                        ? k
                        : MeshShift(av, s.Volume, seen is not null && seen.TryGetValue(av.AssemblySource, out Affine34 t) ? t : null));
                }
            }

            if (vols is not null)
            {
                b ??= assembly.ToBuilder();
                b[oi] = ao with { Volumes = vols.ToImmutable() };
            }
        }

        return b is null ? (assembly, false) : (b.ToImmutable(), true);
    }

    /// <summary>装配零件改用准备零件的网格：网格、涂色、来源记录取准备零件的（来源记录里的源偏移说的是这份网格的位置，要跟着网格走，
    /// 之后拍的快照才对得上）；网格挪过位（<paramref name="shift"/> 非零）时位置补上。</summary>
    private static DocumentVolume Rebound(DocumentVolume av, DocumentVolume pv, MeshOffset? shift)
    {
        DocumentVolume bound = av with
        {
            Mesh = pv.Mesh,
            PaintColor = pv.PaintColor,
            BasePaintColor = pv.BasePaintColor,
            OtherPaint = pv.OtherPaint,
            SourceCleared = pv.SourceCleared,
            SourceFile = pv.SourceFile,
            SourceOffset = pv.SourceOffset,
            SourceObjectIndex = pv.SourceObjectIndex,
            SourceVolumeIndex = pv.SourceVolumeIndex,
            SourceInInches = pv.SourceInInches,
            SourceInMeters = pv.SourceInMeters,
        };
        return shift is { } d && !(d.X == 0 && d.Y == 0 && d.Z == 0) ? bound with { Assemble = AssemblePose.Shifted(AssemblePose.Volume(av), d.X, d.Y, d.Z) } : bound;
    }

    /// <summary>
    /// 准备零件的网格相对装配零件带的那一份，在零件坐标系里挪了多少：两边源偏移之差（"源坐标 = 网格坐标 + 源偏移"；替换为 STL 时
    /// 打印变换补的就是新旧零件的源偏移之差，<see cref="VolumeReloadEdit"/>）。只在换回快照、进入视图时用：那时只有两份零件可比，
    /// 换网格的那一步已经过去。没挪或认不出来时 null，位置不动（改前的行为）。认不出来的有三种，都是"源偏移变了而网格没挪"：
    /// <list type="bullet">
    /// <item>任一边换算过单位：换算把源偏移清掉、零件偏移另有规则。</item>
    /// <item>任一边的源偏移不能比（<see cref="Recorded"/>）。</item>
    /// <item>两份网格形状相同、还在同一个位置（<see cref="SamePlace"/>）：模型模式重新读过文件、单位换算过去又换算回来。</item>
    /// </list>
    /// 第三种里混着另一种情形：换上去的是同一个形状、只是在文件里的位置不同（或换成别的形状之后又重新加载回原来的形状：重新加载
    /// 保留旧的源偏移）。那时替换给打印变换补了这个差，零件在对象里挪了，装配位置也要补。只看两份零件分不出来，要在打印变换里
    /// 找凭据（D-UI-024 13.8.3）：<paramref name="seen"/> 是装配零件那一份位置所对的准备状态里这个零件的打印变换（换回快照时
    /// 由快照给；进入视图、替换之前的对齐没有，为 null）。准备零件现在的打印变换等于它再平移这个差（与替换那一步同一个算式），
    /// 而且不等于它本身，才按这个差补；否则不补。
    /// </summary>
    internal static MeshOffset? MeshShift(DocumentVolume av, DocumentVolume pv, Affine34? seen = null)
    {
        if (av.SourceInInches || av.SourceInMeters || pv.SourceInInches || pv.SourceInMeters || Recorded(av) is not { } a || Recorded(pv) is not { } p)
        {
            return null;
        }

        MeshOffset d = p.Minus(a);
        if (d.X == 0 && d.Y == 0 && d.Z == 0)
        {
            return null;
        }

        if (!SamePlace(av.Mesh, pv.Mesh))
        {
            return d;
        }

        return seen is { } then && SameTransform(pv.Transform, AssemblePose.Shifted(then, d.X, d.Y, d.Z)) && !SameTransform(pv.Transform, then) ? d : null;
    }

    /// <summary>两个变换相同：平移各分量相差不到 0.001 mm（同 <see cref="SamePlace"/> 比坐标的容差），线性部分各元素相差不到 1e-6。</summary>
    private static bool SameTransform(Affine34 a, Affine34 b) =>
        Math.Abs(a.A03 - b.A03) < 1e-3 && Math.Abs(a.A13 - b.A13) < 1e-3 && Math.Abs(a.A23 - b.A23) < 1e-3
        && Math.Abs(a.A00 - b.A00) < 1e-6 && Math.Abs(a.A01 - b.A01) < 1e-6 && Math.Abs(a.A02 - b.A02) < 1e-6
        && Math.Abs(a.A10 - b.A10) < 1e-6 && Math.Abs(a.A11 - b.A11) < 1e-6 && Math.Abs(a.A12 - b.A12) < 1e-6
        && Math.Abs(a.A20 - b.A20) < 1e-6 && Math.Abs(a.A21 - b.A21) < 1e-6 && Math.Abs(a.A22 - b.A22) < 1e-6;

    /// <summary>各准备零件的打印变换（模型零件，按 GUID，同 GUID 先到者）：拍快照时记下，见 <see cref="AssemblySnapshots"/>。</summary>
    internal static Dictionary<string, Affine34> PartTransforms(ImmutableArray<DocumentObject> prepare)
    {
        var map = new Dictionary<string, Affine34>(StringComparer.Ordinal);
        if (prepare.IsDefault)
        {
            return map;
        }

        foreach (DocumentObject o in prepare)
        {
            foreach (DocumentVolume v in o.Volumes)
            {
                if (v.Type == DocumentVolumeType.ModelPart && !string.IsNullOrEmpty(v.PartGuid))
                {
                    map.TryAdd(v.PartGuid, v.Transform);
                }
            }
        }

        return map;
    }

    /// <summary>
    /// 能拿来比的源偏移：没记的按零（写文件时也是零，读回来还是零）。来源已清空而内存里还记着非零偏移的不能比，返回 null：
    /// 这是基本体（居中量只记在内存里，<see cref="VolumeEdit.Primitive"/>），文件里不写，重新读入后变成零，拿它比会把没挪过的零件挪走。
    /// </summary>
    private static MeshOffset? Recorded(DocumentVolume v) =>
        v.SourceOffset is not { } o ? default(MeshOffset) : v.SourceCleared && !(o.X == 0 && o.Y == 0 && o.Z == 0) ? null : o;

    /// <summary>两份网格是同一个形状、在同一个位置：顶点数、三角形数相同，坐标逐个相差不到 0.001 mm（单精度换算一个来回的误差远小于它）。</summary>
    private static bool SamePlace(DocumentMesh a, DocumentMesh b)
    {
        double[] x = a.CoordinatesMm, y = b.CoordinatesMm;
        if (x.Length != y.Length || a.Triangles.Length != b.Triangles.Length)
        {
            return false;
        }

        for (int k = 0; k < x.Length; k++)
        {
            if (!(Math.Abs(x[k] - y[k]) < 1e-3))
            {
                return false;
            }
        }

        return true;
    }

    private static (double X, double Y, double Z) Scale(Affine34 m) => PaintLinAlg.ScalingFactor(m);

    internal static Affine34 WithScale(Affine34 m, (double X, double Y, double Z) s)
    {
        if (AssemblePose.Rotation(m) is not { } r)
        {
            return m;
        }

        return new Affine34(
            r[0] * s.X, r[1] * s.Y, r[2] * s.Z, m.A03,
            r[3] * s.X, r[4] * s.Y, r[5] * s.Z, m.A13,
            r[6] * s.X, r[7] * s.Y, r[8] * s.Z, m.A23);
    }

    /// <summary>
    /// 原版 <c>sync_assemble_scale_from_prepare</c>：装配零件的大小 = 准备实例缩放 ⊙ 准备零件缩放 ÷ 装配实例缩放；
    /// 全部零件按同一倍数缩放时零件与实例的装配位置一起绕地面中心缩放，否则按准备对象分组，组内同一倍数的照此处理。
    /// </summary>
    internal static (ImmutableArray<DocumentObject>, bool) PullScale(ImmutableArray<DocumentObject> prepare, ImmutableArray<DocumentObject> assembly)
    {
        Dictionary<string, (DocumentObject Object, DocumentVolume Volume)> src = PrepareByGuid(prepare);
        var pending = new List<(int O, int V, (double X, double Y, double Z) Target)>();
        var matched = new List<(int O, int V, DocumentObject Prepare, double Ratio, bool Uniform)>();
        bool uniformAll = true;
        double uniformRatio = 0;
        for (int oi = 0; oi < assembly.Length; oi++)
        {
            DocumentObject ao = assembly[oi];
            (double X, double Y, double Z) asmInst = ao.Instances.IsEmpty ? (1, 1, 1) : Scale(AssemblePose.Instance(ao.Instances[0]));
            for (int vi = 0; vi < ao.Volumes.Length; vi++)
            {
                DocumentVolume av = ao.Volumes[vi];
                if (av.Type != DocumentVolumeType.ModelPart)
                {
                    continue;
                }

                if (string.IsNullOrEmpty(av.AssemblySource) || !src.TryGetValue(av.AssemblySource, out (DocumentObject Object, DocumentVolume Volume) s))
                {
                    uniformAll = false;
                    continue;
                }

                (double X, double Y, double Z) pInst = s.Object.Instances.IsEmpty ? (1, 1, 1) : Scale(s.Object.Instances[0].Transform);
                (double X, double Y, double Z) pVol = Scale(s.Volume.Transform);
                (double X, double Y, double Z) target = (pInst.X * pVol.X / asmInst.X, pInst.Y * pVol.Y / asmInst.Y, pInst.Z * pVol.Z / asmInst.Z);
                (double X, double Y, double Z) current = Scale(AssemblePose.Volume(av));
                if (Math.Max(Math.Abs(current.X - target.X), Math.Max(Math.Abs(current.Y - target.Y), Math.Abs(current.Z - target.Z))) > 1e-6)
                {
                    pending.Add((oi, vi, target));
                }

                bool axes = false;
                double ratio = 0;
                if (Math.Min(Math.Abs(current.X), Math.Min(Math.Abs(current.Y), Math.Abs(current.Z))) >= 1e-4) // EPSILON
                {
                    (double rx, double ry, double rz) = (target.X / current.X, target.Y / current.Y, target.Z / current.Z);
                    if (Math.Max(rx, Math.Max(ry, rz)) - Math.Min(rx, Math.Min(ry, rz)) <= 1e-6)
                    {
                        axes = true;
                        ratio = rx;
                    }
                }

                matched.Add((oi, vi, s.Object, ratio, axes));
                if (!uniformAll || !axes)
                {
                    uniformAll = false;
                    continue;
                }

                if (uniformRatio == 0)
                {
                    uniformRatio = ratio;
                }
                else if (Math.Abs(ratio - uniformRatio) > 1e-6)
                {
                    uniformAll = false;
                }
            }
        }

        if (pending.Count == 0)
        {
            return (assembly, false);
        }

        var volumeRatios = new Dictionary<(int, int), double>();
        var instanceRescales = new Dictionary<int, (double Ratio, (double X, double Y, double Z) Pivot)>();
        if (uniformAll && uniformRatio > 0 && Math.Abs(uniformRatio - 1) > 1e-6)
        {
            (double, double, double) pivot = GroundPivot(assembly, matched.Select(m => (m.O, m.V)));
            foreach ((int o, int v, _) in pending)
            {
                volumeRatios[(o, v)] = uniformRatio;
            }

            for (int oi = 0; oi < assembly.Length; oi++)
            {
                instanceRescales[oi] = (uniformRatio, pivot);
            }
        }
        else
        {
            foreach (IGrouping<DocumentObject, (int O, int V, DocumentObject Prepare, double Ratio, bool Uniform)> group in matched.GroupBy(m => m.Prepare, ReferenceEqualityComparer.Instance as IEqualityComparer<DocumentObject>))
            {
                bool ok = true;
                double r = 0;
                foreach ((int O, int V, DocumentObject Prepare, double Ratio, bool Uniform) m in group)
                {
                    if (!m.Uniform)
                    {
                        ok = false;
                        break;
                    }

                    if (r == 0)
                    {
                        r = m.Ratio;
                    }
                    else if (Math.Abs(m.Ratio - r) > 1e-6)
                    {
                        ok = false;
                        break;
                    }
                }

                if (!ok || r <= 0 || Math.Abs(r - 1) <= 1e-6)
                {
                    continue;
                }

                (double, double, double) pivot = GroundPivot(assembly, group.Select(m => (m.O, m.V)));
                foreach ((int O, int V, DocumentObject Prepare, double Ratio, bool Uniform) m in group)
                {
                    volumeRatios[(m.O, m.V)] = r;
                    instanceRescales.TryAdd(m.O, (r, pivot)); // std::map::emplace：先到者
                }
            }
        }

        ImmutableArray<DocumentObject>.Builder b = assembly.ToBuilder();
        foreach ((int o, int v, (double X, double Y, double Z) target) in pending)
        {
            DocumentVolume av = b[o].Volumes[v];
            Affine34 t = WithScale(AssemblePose.Volume(av), target);
            if (volumeRatios.TryGetValue((o, v), out double ratio))
            {
                t = t with { A03 = t.A03 * ratio, A13 = t.A13 * ratio, A23 = t.A23 * ratio };
            }

            b[o] = b[o] with { Volumes = b[o].Volumes.SetItem(v, av with { Assemble = t }) };
        }

        foreach ((int o, (double ratio, (double X, double Y, double Z) pivot)) in instanceRescales)
        {
            var insts = b[o].Instances.ToBuilder();
            for (int i = 0; i < insts.Count; i++)
            {
                Affine34 t = AssemblePose.Instance(insts[i]);
                t = t with
                {
                    A03 = pivot.X + (ratio * (t.A03 - pivot.X)),
                    A13 = pivot.Y + (ratio * (t.A13 - pivot.Y)),
                    A23 = pivot.Z + (ratio * (t.A23 - pivot.Z)),
                };
                insts[i] = insts[i] with { Assemble = t, AssembleInitialized = true };
            }

            b[o] = b[o] with { Instances = insts.ToImmutable() };
        }

        return (b.ToImmutable(), true);
    }

    /// <summary>所给装配零件（按第一个实例的装配矩阵 · 零件装配矩阵）网格包围盒的地面中心（x、y 取中、z 取最低）；没有时原点。</summary>
    private static (double X, double Y, double Z) GroundPivot(ImmutableArray<DocumentObject> assembly, IEnumerable<(int O, int V)> volumes)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        bool any = false;
        foreach ((int o, int v) in volumes)
        {
            DocumentObject ao = assembly[o];
            if (ao.Instances.IsEmpty || v >= ao.Volumes.Length || ao.Volumes[v].Type != DocumentVolumeType.ModelPart)
            {
                continue;
            }

            Affine34 m = AssemblePose.Instance(ao.Instances[0]).Then(AssemblePose.Volume(ao.Volumes[v]));
            double[] c = ao.Volumes[v].Mesh.CoordinatesMm;
            if (c.Length == 0)
            {
                continue;
            }

            double bx0 = double.PositiveInfinity, by0 = double.PositiveInfinity, bz0 = double.PositiveInfinity;
            double bx1 = double.NegativeInfinity, by1 = double.NegativeInfinity, bz1 = double.NegativeInfinity;
            for (int k = 0; k + 2 < c.Length; k += 3)
            {
                bx0 = Math.Min(bx0, c[k]);
                by0 = Math.Min(by0, c[k + 1]);
                bz0 = Math.Min(bz0, c[k + 2]);
                bx1 = Math.Max(bx1, c[k]);
                by1 = Math.Max(by1, c[k + 1]);
                bz1 = Math.Max(bz1, c[k + 2]);
            }

            for (int corner = 0; corner < 8; corner++)
            {
                (double x, double y, double z) = m.Apply((corner & 1) == 0 ? bx0 : bx1, (corner & 2) == 0 ? by0 : by1, (corner & 4) == 0 ? bz0 : bz1);
                (minX, minY, minZ, maxX, maxY) = (Math.Min(minX, x), Math.Min(minY, y), Math.Min(minZ, z), Math.Max(maxX, x), Math.Max(maxY, y));
                any = true;
            }
        }

        return any ? ((minX + maxX) / 2, (minY + maxY) / 2, minZ) : (0, 0, 0);
    }

    // ---- 离开、删除传播、改名 ----

    /// <summary>离开装配视图或在视图里存工程：视图里改过的耗材号写回准备模型（涂色不写回，见 <see cref="PushRenderState"/>），
    /// <see cref="DocumentState.AssemblyJson"/> 换成装配模型的序列化。未派生时原样。</summary>
    public static DocumentState Leave(DocumentState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Assembly is not { } assembly)
        {
            return state;
        }

        return state with { Objects = PushRenderState(state.Objects, assembly), AssemblyJson = AssemblyModel.ToJson(assembly) };
    }

    /// <summary>
    /// 准备视图删对象的传播：引用被删对象任一模型零件 GUID 的装配对象整个删掉。<paramref name="before"/> 为删除前的准备模型，
    /// <paramref name="after"/> 为删除后的候选状态。拆分、合并等内部删除不调用这里。
    /// </summary>
    public static DocumentState PropagateObjectDelete(ImmutableArray<DocumentObject> before, DocumentState after)
    {
        ArgumentNullException.ThrowIfNull(after);
        if (after.Assembly is not { } assembly)
        {
            return after;
        }

        HashSet<ulong> remaining = [.. after.Objects.Select(o => o.Id)];
        var deleted = new HashSet<string>(StringComparer.Ordinal);
        foreach (DocumentObject o in before)
        {
            if (!remaining.Contains(o.Id))
            {
                foreach (DocumentVolume v in o.Volumes)
                {
                    if (v.Type == DocumentVolumeType.ModelPart && !string.IsNullOrEmpty(v.PartGuid))
                    {
                        deleted.Add(v.PartGuid);
                    }
                }
            }
        }

        if (deleted.Count == 0)
        {
            return after;
        }

        ImmutableArray<DocumentObject> kept = [.. assembly.Where(ao => !ao.Volumes.Any(v => v.AssemblySource is { } g && deleted.Contains(g)))];
        return kept.Length == assembly.Length ? after : after with { Assembly = kept, AssemblyStale = true };
    }

    /// <summary>准备视图删零件的传播：只删引用这些 GUID 的装配零件，空了的对象一并删。<paramref name="guids"/> 为被删模型零件的 GUID。</summary>
    public static DocumentState PropagateVolumeDelete(IReadOnlyCollection<string> guids, DocumentState after)
    {
        ArgumentNullException.ThrowIfNull(guids);
        ArgumentNullException.ThrowIfNull(after);
        if (after.Assembly is not { } assembly || guids.Count == 0)
        {
            return after;
        }

        var set = new HashSet<string>(guids, StringComparer.Ordinal);
        bool changed = false;
        var result = ImmutableArray.CreateBuilder<DocumentObject>(assembly.Length);
        foreach (DocumentObject ao in assembly)
        {
            ImmutableArray<DocumentVolume> kept = [.. ao.Volumes.Where(v => v.AssemblySource is not { } g || !set.Contains(g))];
            if (kept.Length == ao.Volumes.Length)
            {
                result.Add(ao);
                continue;
            }

            changed = true;
            if (!kept.IsEmpty)
            {
                result.Add(ao with { Volumes = kept });
            }
        }

        return changed ? after with { Assembly = result.ToImmutable(), AssemblyStale = true } : after;
    }

    /// <summary>
    /// 准备视图换了零件网格（替换为 STL、从磁盘重新加载）的传播：零件还是原来的 GUID，装配模型里指着它的零件当场改用新网格，
    /// 位置补上这一步给打印变换补的同一个位移（<paramref name="shifts"/>：零件 GUID → 位移，零表示不补）；基线失效。
    /// 先把装配模型对齐到这一步之前的网格（中间有过不传播的换网格：简化、修复、局部拉伸），已知的位移才是相对装配零件手里那份网格的。
    /// 当场做而不等到进入视图：不进视图直接存盘时写出的装配文本也要是补过的位置，文本里没有网格中心，写错了事后认不出来
    /// （D-UI-024 13.3 第 2 条）。未派生或没有零件换网格时原样返回。
    /// </summary>
    public static DocumentState PropagateMeshes(DocumentState before, DocumentState after, IReadOnlyDictionary<string, MeshOffset> shifts)
    {
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(after);
        ArgumentNullException.ThrowIfNull(shifts);
        if (after.Assembly is not { } assembly)
        {
            return after;
        }

        (assembly, bool synced) = PullMeshes(before.Objects, assembly);
        (assembly, bool pulled) = PullMeshes(after.Objects, assembly, shifts);
        return synced || pulled ? after with { Assembly = assembly, AssemblyStale = true } : after;
    }

    /// <summary>准备视图改零件名的同步（原版 <c>sync_assemble_volume_name</c>，23497–23523）：引用该 GUID 的第一个装配零件改同名。</summary>
    public static DocumentState PropagateVolumeName(string? partGuid, string name, DocumentState after)
    {
        ArgumentNullException.ThrowIfNull(after);
        if (after.Assembly is not { } assembly || string.IsNullOrEmpty(partGuid))
        {
            return after;
        }

        for (int o = 0; o < assembly.Length; o++)
        {
            for (int v = 0; v < assembly[o].Volumes.Length; v++)
            {
                if (assembly[o].Volumes[v].AssemblySource == partGuid)
                {
                    DocumentObject ao = assembly[o];
                    return after with { Assembly = assembly.SetItem(o, ao with { Volumes = ao.Volumes.SetItem(v, ao.Volumes[v] with { Name = name }) }) };
                }
            }
        }

        return after;
    }

    // ---- 视图里的编辑 ----

    private static bool Find(ImmutableArray<DocumentObject> assembly, ulong objectId, out int index)
    {
        for (index = 0; index < assembly.Length; index++)
        {
            if (assembly[index].Id == objectId)
            {
                return true;
            }
        }

        return false;
    }

    private static bool PositiveId(JsonElement e, string key, out ulong value)
    {
        value = 0;
        return e.TryGetProperty(key, out JsonElement x) && x.ValueKind == JsonValueKind.Number && x.TryGetUInt64(out value) && value != 0;
    }

    /// <summary>16 个有限数、|v| ≤ 1e6、末行 0 0 0 1、线性部分 |det| &gt; 1e-12（同 set-instance-transforms 的矩阵检查）。</summary>
    private static Affine34? Matrix(JsonElement e)
    {
        if (!e.TryGetProperty("transform", out JsonElement t) || t.ValueKind != JsonValueKind.Array || t.GetArrayLength() != 16)
        {
            return null;
        }

        double[] m = new double[16];
        int k = 0;
        foreach (JsonElement item in t.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetDouble(out double n) || !double.IsFinite(n) || Math.Abs(n) > 1e6)
            {
                return null;
            }

            m[k++] = n;
        }

        double det = (m[0] * ((m[5] * m[10]) - (m[6] * m[9]))) - (m[1] * ((m[4] * m[10]) - (m[6] * m[8]))) + (m[2] * ((m[4] * m[9]) - (m[5] * m[8])));
        if (m[12] != 0 || m[13] != 0 || m[14] != 0 || m[15] != 1 || !double.IsFinite(det) || Math.Abs(det) <= 1e-12)
        {
            return null;
        }

        return new Affine34(m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8], m[9], m[10], m[11]);
    }

    /// <summary>
    /// 装配视图里的移动、旋转、组合（只写装配矩阵）：<c>instances</c> 条目 <c>{objectId, instanceId, transform}</c> 替换实例装配矩阵（记为已记录），
    /// <c>volumes</c> 条目 <c>{objectId, volumeId, transform}</c> 替换零件装配矩阵。ID 为装配模型的实体 ID。
    /// </summary>
    public static AssemblyEditOutcome Transforms(DocumentState state, JsonElement edit)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Assembly is not { } assembly)
        {
            return Invalid(NoModel);
        }

        const string Shape = "Assembly transforms take instances [{objectId, instanceId, transform}] and volumes [{objectId, volumeId, transform}].";
        ImmutableArray<DocumentObject>.Builder b = assembly.ToBuilder();
        int count = 0;
        foreach ((string list, string key, bool volume) in new[] { ("instances", "instanceId", false), ("volumes", "volumeId", true) })
        {
            if (!edit.TryGetProperty(list, out JsonElement entries))
            {
                continue;
            }

            if (entries.ValueKind != JsonValueKind.Array)
            {
                return Invalid(Shape);
            }

            foreach (JsonElement e in entries.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object || !Only(e, "objectId", key, "transform") || !PositiveId(e, "objectId", out ulong oid)
                    || !PositiveId(e, key, out ulong id) || Matrix(e) is not { } m || ++count > MaxEntries)
                {
                    return Invalid(Shape);
                }

                if (!Find(b.ToImmutable(), oid, out int o))
                {
                    return Invalid("Unknown assembly object, instance or part.");
                }

                DocumentObject ao = b[o];
                int i = volume ? ao.Volumes.IndexOf(ao.Volumes.FirstOrDefault(v => v.Id == id)!) : ao.Instances.IndexOf(ao.Instances.FirstOrDefault(x => x.Id == id)!);
                if (i < 0)
                {
                    return Invalid("Unknown assembly object, instance or part.");
                }

                b[o] = volume
                    ? ao with { Volumes = ao.Volumes.SetItem(i, ao.Volumes[i] with { Assemble = m }) }
                    : ao with { Instances = ao.Instances.SetItem(i, ao.Instances[i] with { Assemble = m, AssembleInitialized = true }) };
            }
        }

        return count == 0 ? Invalid(Shape) : new(SessionOutcome.Ok(state with { Assembly = b.ToImmutable() }));
    }

    /// <summary>装配视图里换耗材：<c>volumes</c> 为 <c>{objectId, volumeId}</c>，只改模型零件与参数修改器；<c>extruder</c> 0 删掉零件覆盖，否则写零件覆盖。</summary>
    public static AssemblyEditOutcome Extruder(DocumentState state, JsonElement edit)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Assembly is not { } assembly)
        {
            return Invalid(NoModel);
        }

        const string Shape = "Assembly extruder takes volumes [{objectId, volumeId}] and extruder (0..64).";
        if (!edit.TryGetProperty("extruder", out JsonElement x) || x.ValueKind != JsonValueKind.Number || !x.TryGetInt32(out int extruder) || extruder is < 0 or > 64
            || !edit.TryGetProperty("volumes", out JsonElement entries) || entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() is 0 or > MaxEntries)
        {
            return Invalid(Shape);
        }

        ImmutableArray<DocumentObject>.Builder b = assembly.ToBuilder();
        foreach (JsonElement e in entries.EnumerateArray())
        {
            if (e.ValueKind != JsonValueKind.Object || !Only(e, "objectId", "volumeId") || !PositiveId(e, "objectId", out ulong oid) || !PositiveId(e, "volumeId", out ulong vid))
            {
                return Invalid(Shape);
            }

            if (!Find(b.ToImmutable(), oid, out int o) || b[o].Volumes.FirstOrDefault(v => v.Id == vid) is not { } av)
            {
                return Invalid("Unknown assembly object, instance or part.");
            }

            if (av.Type is not (DocumentVolumeType.ModelPart or DocumentVolumeType.ParameterModifier))
            {
                continue;
            }

            DocumentVolume next = extruder == 0 ? av with { Config = av.Config.Remove("extruder") } : av with { Config = av.Config.SetItem("extruder", Text(extruder)) };
            b[o] = b[o] with { Volumes = b[o].Volumes.Replace(av, next) };
        }

        return new(SessionOutcome.Ok(state with { Assembly = b.ToImmutable() }));
    }

    /// <summary>
    /// 设置或清除分组爆炸的方案（D-UI-024 第 11 节）：<c>plan</c> 为一个 JSON 对象（照原文存，不解读，UTF-8 不超过
    /// <see cref="ExplosionPlanEntry.MaxBytes"/>）或 <c>null</c>（清除）。与装配视图里的移动同一条路：进装配快照，不动准备模型。
    /// </summary>
    public static AssemblyEditOutcome Plan(DocumentState state, JsonElement edit)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Assembly is null)
        {
            return Invalid(NoModel);
        }

        const string Shape = "Assembly explosion plan takes plan: a JSON object of at most 256 KiB, or null to clear it.";
        if (!edit.TryGetProperty("plan", out JsonElement plan))
        {
            return Invalid(Shape);
        }

        if (plan.ValueKind == JsonValueKind.Null)
        {
            return new(SessionOutcome.Ok(state with { ExplosionPlan = null }));
        }

        string text = plan.GetRawText();
        return plan.ValueKind == JsonValueKind.Object && ExplosionPlanEntry.Acceptable(text)
            ? new(SessionOutcome.Ok(state with { ExplosionPlan = text }))
            : Invalid(Shape);
    }

    /// <summary>
    /// 装配零件是否可打印（原版 <c>sync_assemble_printable_from_prepare</c>，23255–23299）：源准备对象与其各实例都可打印；没有源时可打印。
    /// </summary>
    public static bool Printable(ImmutableArray<DocumentObject> prepare, DocumentVolume assemblyVolume)
    {
        ArgumentNullException.ThrowIfNull(assemblyVolume);
        if (string.IsNullOrEmpty(assemblyVolume.AssemblySource))
        {
            return true;
        }

        bool printable = true; // 同 GUID 的后到者胜（prepare_printable_by_guid[guid] = …）
        foreach (DocumentObject o in prepare)
        {
            foreach (DocumentVolume v in o.Volumes)
            {
                if (v.Type == DocumentVolumeType.ModelPart && v.PartGuid == assemblyVolume.AssemblySource)
                {
                    printable = o.Instances.All(i => i.Printable);
                }
            }
        }

        return printable;
    }
}

/// <summary>装配撤销栈的快照：引擎按快照号留装配模型（不可变，共用网格，存一份引用很便宜）和当时的爆炸方案原文；进程内有效，至多留 512 份（先存的先丢）。
/// 另记着拍快照时各准备零件的打印变换（零件 GUID → 变换）：快照里的位置是对着那时的准备状态摆的，换回到另一个准备状态上时
/// 靠它认"同形状、在文件里换了位置的替换"（<see cref="AssemblyEdit.MeshShift"/>，D-UI-024 13.8.3）。只在内存里，不写文件。</summary>
public static class AssemblySnapshots
{
    private const int Capacity = 512;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, (ImmutableArray<DocumentObject> Assembly, string? Plan, IReadOnlyDictionary<string, Affine34> Transforms)> Store = new(StringComparer.Ordinal);
    private static readonly Queue<string> Order = new();

    // 上一张快照所对的准备对象与它们的变换表：视图里每一步拍一张，准备模型没变时共用同一张表。
    private static ImmutableArray<DocumentObject> lastPrepare;
    private static IReadOnlyDictionary<string, Affine34>? lastTransforms;

    /// <param name="assembly">装配模型。</param>
    /// <param name="plan">爆炸方案原文。</param>
    /// <param name="prepare">拍快照时的准备模型：只取各模型零件的打印变换。</param>
    public static string Add(ImmutableArray<DocumentObject> assembly, string? plan, ImmutableArray<DocumentObject> prepare)
    {
        string token = Guid.NewGuid().ToString("N");
        lock (Gate)
        {
            if (lastTransforms is null || !AssemblyEdit.SameObjects(prepare, lastPrepare))
            {
                lastPrepare = prepare;
                lastTransforms = AssemblyEdit.PartTransforms(prepare);
            }

            Store[token] = (assembly, plan, lastTransforms);
            Order.Enqueue(token);
            while (Order.Count > Capacity)
            {
                Store.Remove(Order.Dequeue());
            }
        }

        return token;
    }

    public static (ImmutableArray<DocumentObject> Assembly, string? Plan, IReadOnlyDictionary<string, Affine34> Transforms)? Find(string token)
    {
        lock (Gate)
        {
            return Store.TryGetValue(token, out (ImmutableArray<DocumentObject> Assembly, string? Plan, IReadOnlyDictionary<string, Affine34> Transforms) s) ? s : null;
        }
    }
}
