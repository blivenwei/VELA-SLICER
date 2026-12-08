using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Paint;

namespace SlicerNet.Core.Session;

/// <summary>装配模型编辑的结果：候选状态、装配撤销基线是否失效（原版 <c>m_assemble_undo_baseline_dirty</c>）、快照号。</summary>
public sealed record AssemblyEditOutcome(SessionOutcome Outcome, bool BaselineReset = false, string? Token = null)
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

    /// <summary>按 <c>op</c> 分派：<c>enter</c>、<c>leave</c>、<c>transforms</c>、<c>extruder</c>、<c>snapshot</c>、<c>restore</c>。形状不合回
    /// InvalidArgument。</summary>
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
                return new(SessionOutcome.Ok(Leave(state)));
            case "transforms" when Only(edit, "op", "instances", "volumes"):
                return Transforms(state, edit);
            case "extruder" when Only(edit, "op", "volumes", "extruder"):
                return Extruder(state, edit);
            case "snapshot" when Only(edit, "op"):
                return state.Assembly is { } a ? new(SessionOutcome.Ok(state), Token: AssemblySnapshots.Add(a)) : Invalid(NoModel);
            case "restore" when Only(edit, "op", "token"):
                return edit.GetProperty("token") is { ValueKind: JsonValueKind.String } t && AssemblySnapshots.Find(t.GetString()!) is { } snap
                    ? new(SessionOutcome.Ok(state with { Assembly = snap }))
                    : Invalid("Unknown assembly snapshot.");
            default:
                return Invalid("Unknown assembly edit op or fields.");
        }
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

    // ---- 进入：派生与同步 ----

    /// <summary>
    /// 进入装配视图：未派生或"需要重派生"时派生；然后进入时同步。基线失效时 <see cref="AssemblyEditOutcome.BaselineReset"/> 为真（应用清空装配撤销栈）。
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
        return new(SessionOutcome.Ok(state with { Objects = prepare, Assembly = assembly, NextId = nextId, AssemblyStale = false }), reset || changed);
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

    /// <summary>装配 → 准备：只有一个模型零件的对象把耗材号写到对象上并删零件覆盖（耗材号不同或零件带覆盖时），否则写零件；涂色不同就拷贝。</summary>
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
                if (parts == 1)
                {
                    int objExtruder = po.Config.TryGetValue("extruder", out string? oe) && DocumentImport.Atoi(oe) != 0 ? DocumentImport.Atoi(oe) : 1;
                    bool overrideOnVolume = pv.Config.ContainsKey("extruder");
                    if (objExtruder != from || overrideOnVolume)
                    {
                        nextObject = nextObject with { Config = nextObject.Config.SetItem("extruder", Text(from)) };
                        nextVolume = nextVolume with { Config = nextVolume.Config.Remove("extruder") };
                    }
                }
                else if (ExtruderId(po, pv) != from)
                {
                    nextVolume = nextVolume with { Config = nextVolume.Config.SetItem("extruder", Text(from)) };
                }

                if (!SamePaint(av, nextVolume))
                {
                    nextVolume = nextVolume with { PaintColor = av.PaintColor, BasePaintColor = av.BasePaintColor };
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

    /// <summary>原版 <c>sync_assemble_mesh_from_prepare</c>（23562–23604）：准备零件换了网格的，装配零件改用新网格。</summary>
    internal static (ImmutableArray<DocumentObject>, bool) PullMeshes(ImmutableArray<DocumentObject> prepare, ImmutableArray<DocumentObject> assembly)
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
                    vols[vi] = av with { Mesh = s.Volume.Mesh, PaintColor = s.Volume.PaintColor, BasePaintColor = s.Volume.BasePaintColor, OtherPaint = s.Volume.OtherPaint };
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

    /// <summary>离开装配视图或在视图里存工程：颜色与涂色写回准备模型，<see cref="DocumentState.AssemblyJson"/> 换成装配模型的序列化。未派生时原样。</summary>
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

/// <summary>装配撤销栈的快照：引擎按快照号留装配模型（不可变，共用网格，存一份引用很便宜）；进程内有效，至多留 512 份（先存的先丢）。</summary>
public static class AssemblySnapshots
{
    private const int Capacity = 512;
    private static readonly object Gate = new();
    private static readonly Dictionary<string, ImmutableArray<DocumentObject>> Store = new(StringComparer.Ordinal);
    private static readonly Queue<string> Order = new();

    public static string Add(ImmutableArray<DocumentObject> assembly)
    {
        string token = Guid.NewGuid().ToString("N");
        lock (Gate)
        {
            Store[token] = assembly;
            Order.Enqueue(token);
            while (Order.Count > Capacity)
            {
                Store.Remove(Order.Dequeue());
            }
        }

        return token;
    }

    public static ImmutableArray<DocumentObject>? Find(string token)
    {
        lock (Gate)
        {
            return Store.TryGetValue(token, out ImmutableArray<DocumentObject> a) ? a : null;
        }
    }
}
