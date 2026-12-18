using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Session;

/// <summary>
/// 贴花派生刷新：<see cref="Refresh"/> 为纯函数、不抛异常，所有提交与写出入口在换入 / 写出前调用。
/// 记忆化（状态 → 刷新结果；对象 → 输入哈希与一致性；部件 → 内容哈希）只省时间，正确性不依赖它：同一输入算两次得到相同结果。
/// </summary>
public static class DecalDerivation
{
    private static readonly ConditionalWeakTable<DocumentState, DocumentState> StateMemo = new();
    private static readonly ConditionalWeakTable<DocumentObject, ObjectMemo> ObjectMemos = new();
    private static readonly ConditionalWeakTable<DocumentVolume, VolumeHashes> VolumeMemos = new();
    private static readonly ConditionalWeakTable<DocumentVolume, DocumentVolume> NormalMemo = new();
    private static readonly ConditionalWeakTable<DocumentObject, DecalPainter.PaintResult> PaintMemo = new();
    private static readonly ConditionalWeakTable<DocumentObject, SolidMemo> SolidMemos = new();
    private static long derivations;
    private static long restores;

    /// <summary>调试日志（兜底复原等）：测试挂上它，把"派生零件被直接修改"当失败。</summary>
    internal static Action<string>? DebugLog { get; set; }

    /// <summary>生产中跑体积贴花自检：Worker 在环境变量 <c>SLICECORE_DECAL_SELF_CHECK=1</c> 时打开（应用在 debug 首选项打开时设）。</summary>
    public static bool SelfChecks { get => DecalSolid.SelfChecks; set => DecalSolid.SelfChecks = value; }

    /// <summary>体积贴花走旧的全宿主扫描：Worker 在环境变量 <c>SLICECORE_DECAL_FULL_SCAN=1</c> 时打开；缺省走局部计算，结果逐面相同。</summary>
    public static bool FullScan { get => DecalSolid.FullScan; set => DecalSolid.FullScan = value; }

    /// <summary>刻槽 / 嵌色走旧的薄壁限深：Worker 在环境变量 <c>SLICECORE_DECAL_WALL_CLAMP=1</c> 时打开；缺省关，深度不限（同 Bambu Studio）。</summary>
    public static bool WallClamp { get => DecalSolid.WallClamp; set => DecalSolid.WallClamp = value; }

    /// <summary>调用派生器的次数（记忆化测试用）。</summary>
    internal static long DerivationCount => Interlocked.Read(ref derivations);

    /// <summary>兜底复原的次数。</summary>
    internal static long RestoreCount => Interlocked.Read(ref restores);

    // ---- 刷新 ----

    public static DocumentState Refresh(DocumentState s) => RefreshCancellable(s, CancellationToken.None);

    /// <summary>同上，可取消：取消抛 <see cref="OperationCanceledException"/>；各记忆只在完整算完后写入，取消不留半个结果。</summary>
    public static DocumentState RefreshCancellable(DocumentState s, CancellationToken cancel)
    {
        ArgumentNullException.ThrowIfNull(s);
        if (StateMemo.TryGetValue(s, out DocumentState? memo))
        {
            return memo;
        }

        ulong next = s.NextId;
        ImmutableArray<DocumentObject>.Builder? b = null;
        for (int i = 0; i < s.Objects.Length; i++)
        {
            DocumentObject o = s.Objects[i];
            DocumentObject n = RefreshObject(o, ref next, cancel);
            if (!ReferenceEquals(n, o))
            {
                b ??= s.Objects.ToBuilder();
                b[i] = n;
            }
        }

        DocumentState result = b is null && next == s.NextId ? s : s with { Objects = b?.ToImmutable() ?? s.Objects, NextId = next };
        StateMemo.AddOrUpdate(s, result);
        if (!ReferenceEquals(result, s))
        {
            StateMemo.AddOrUpdate(result, result);
        }

        return result;
    }

    private static DocumentObject RefreshObject(DocumentObject o, ref ulong next, CancellationToken cancel)
    {
        if (o.Decals.IsDefaultOrEmpty && o.Manifest is null)
        {
            return o; // 没有贴花也没有清单，开销为零
        }

        o = NormalizePlainParts(o);
        string h = InputHash(o);
        DecalManifest? m = o.Manifest;
        if (m is { Status: DecalStatus.NeedsConfirmation })
        {
            // 待确认只更新输入哈希，不派生、不删除任何零件（贴花删光也一样，NeedsConfirmation 优先）。
            return m.InputHash == h ? o : Remember(o with { Manifest = m with { InputHash = h } }, h);
        }

        if (o.Decals.IsDefaultOrEmpty)
        {
            return o with { Volumes = RestoreBasePaint(Plain(o.Volumes)), Manifest = null };
        }

        bool consistent = Consistent(o);
        if (consistent && m is not null && m.InputHash == h)
        {
            return o; // 命中，Ok 与 Failed 都原样（同一输入的失败不重试）
        }

        if (!consistent)
        {
            // 兜底复原：某个入口漏拦，派生零件被直接改过；按输入重新生成（派生零件可完全复现，不丢用户数据）。
            Interlocked.Increment(ref restores);
            DebugLog?.Invoke("Decal parts of object '" + o.Name + "' were modified directly; regenerating them.");
        }

        var produced = new List<(DocumentDecal Decal, List<DerivedVolume> Parts)>(o.Decals.Length);
        DocumentDecal? current = null;
        DecalPainter.PaintResult? painted = null;
        DecalSolid.Result?[] solids = new DecalSolid.Result?[o.Decals.Length];
        ImmutableArray<DecalWarning> warnings = [];
        try
        {
            DeriveSolids(o, solids, ref current, cancel);
            bool projected = false;
            var overrides = new Dictionary<Guid, List<Paint.PolygonMask2D>>();
            for (int k = 0; k < o.Decals.Length; k++)
            {
                DocumentDecal d = o.Decals[k];
                current = d;
                if (solids[k] is { } solid)
                {
                    produced.Add((d, solid.Parts));
                    if (d.Placement.Kind == DecalPlacementKind.Projection && DecalGroups.HasPaint(d))
                    {
                        projected = true;
                        overrides[d.Key] = DecalSolid.PaintMasks(d);
                    }

                    continue;
                }

                if (d.Placement.Kind == DecalPlacementKind.Projection)
                {
                    projected = true;
                    continue; // 投影贴花由着色器一次处理
                }

                DecalSolid.Checkpoint("deriver", cancel);
                Interlocked.Increment(ref derivations);
                produced.Add((d, DecalDeriver.Derive(d)));
            }

            if (projected)
            {
                current = null;
                Interlocked.Increment(ref derivations);
                painted = DecalPainter.Paint(o, overrides.Count == 0 ? null : overrides, cancel);
            }

            warnings = Warnings(o, solids);
        }
        catch (DecalDeriveException e)
        {
            Guid key = e.Decal ?? current?.Key ?? FirstProjection(o);
            if (!consistent)
            {
                // 兜底复原时派生又失败 → 待确认（Failed 要求零件与 LastGood 一致）：现有零件全部按普通零件保留，基础涂色全部清空、有效涂色按普通涂色保留。
                // 原派生零件变成普通零件，进了输入哈希：按变换后的对象重算。
                DocumentObject plain = o with { Volumes = ClearBasePaint(Plain(o.Volumes, keepVolumes: true)) };
                string hp = InputHash(plain);
                return Remember(plain with { Manifest = new DecalManifest(DecalDeriver.Version, hp, DecalStatus.NeedsConfirmation, null, e.Message, m?.LastGood) }, hp);
            }

            DecalManifest failed = m is null
                ? new DecalManifest(DecalDeriver.Version, h, DecalStatus.Failed, key, e.Message, null)
                : m with { DeriverVersion = DecalDeriver.Version, InputHash = h, Status = DecalStatus.Failed, FailedDecal = key, Message = e.Message };
            return Remember(o with { Manifest = failed }, h);
        }

        DocumentObject rebuilt = Rebuild(o, produced, painted, h, warnings, ref next);
        if (painted is not null)
        {
            PaintMemo.AddOrUpdate(rebuilt, painted);
        }

        SolidMemos.AddOrUpdate(rebuilt, new SolidMemo(solids));
        return Remember(rebuilt, h);
    }

    /// <summary>体积贴花的派生结果（decal-edit 判"未落到表面"与被裁面积用）：与 <see cref="DocumentObject.Decals"/> 同序，非体积贴花为 null。</summary>
    private sealed record SolidMemo(DecalSolid.Result?[] Results);

    private static void DeriveSolids(DocumentObject o, DecalSolid.Result?[] slots, ref DocumentDecal? current, CancellationToken cancel)
    {
        var todo = new List<int>();
        for (int k = 0; k < o.Decals.Length; k++)
        {
            if (DecalSolid.NeedsSolid(o.Decals[k]))
            {
                todo.Add(k);
            }
        }

        if (todo.Count == 0)
        {
            return;
        }

        var failures = new DecalDeriveException?[o.Decals.Length];
        void Run(int i)
        {
            int k = todo[i];
            try
            {
                slots[k] = DecalSolidCache.Derive(o, o.Decals[k], () => Interlocked.Increment(ref derivations), cancel);
            }
            catch (DecalDeriveException e)
            {
                failures[k] = e;
            }
        }

        if (DecalSolid.Serial || todo.Count == 1)
        {
            for (int i = 0; i < todo.Count; i++)
            {
                Run(i);
            }
        }
        else
        {
            try
            {
                System.Threading.Tasks.Parallel.For(0, todo.Count, new System.Threading.Tasks.ParallelOptions { CancellationToken = cancel }, Run);
            }
            catch (AggregateException) when (cancel.IsCancellationRequested)
            {
                // 某个贴花在检查点停下：下面统一抛取消。
            }

            cancel.ThrowIfCancellationRequested();
        }

        foreach (int k in todo)
        {
            if (failures[k] is { } e)
            {
                current = o.Decals[k];
                throw new DecalDeriveException(e.Message, e.Decal ?? o.Decals[k].Key);
            }
        }
    }

    /// <summary>
    /// 提示（D-DCL-003 3.5）：各体积贴花的提示，按（贴花次序, Code）排序。贴花间不检查相交（0.19，4.9）。
    /// </summary>
    private static ImmutableArray<DecalWarning> Warnings(DocumentObject o, DecalSolid.Result?[] solids)
    {
        int n = o.Decals.Length;
        ImmutableArray<DecalWarning>.Builder list = ImmutableArray.CreateBuilder<DecalWarning>();
        for (int k = 0; k < n; k++)
        {
            var codes = new SortedDictionary<string, int>(StringComparer.Ordinal);
            if (solids[k] is { } s)
            {
                foreach (KeyValuePair<string, int> kv in s.Warnings)
                {
                    codes[kv.Key] = kv.Value;
                }
            }

            foreach (KeyValuePair<string, int> kv in codes)
            {
                list.Add(new DecalWarning(o.Decals[k].Key, kv.Key, kv.Value));
            }
        }

        return list.ToImmutable();
    }

    /// <summary>体积贴花被裁掉的面积占比（%，0–100）。</summary>
    public static double ClippedPercent(DocumentObject o, Guid key) => SolidLanding(o, key).ClippedPercent;

    /// <summary>体积贴花的覆盖三角形数与被裁面积占比（%）；该贴花不是体积贴花或没有记录时按同一输入重算；派生失败为 (0, 0)。</summary>
    internal static (long Covered, double ClippedPercent) SolidLanding(DocumentObject o, Guid key)
    {
        ArgumentNullException.ThrowIfNull(o);
        for (int k = 0; k < o.Decals.Length; k++)
        {
            if (o.Decals[k].Key != key)
            {
                continue;
            }

            if (SolidMemos.TryGetValue(o, out SolidMemo? memo) && k < memo.Results.Length && memo.Results[k] is { } r)
            {
                return (r.Covered, r.ClippedPercent);
            }

            if (!DecalSolid.NeedsSolid(o.Decals[k]))
            {
                return (0, 0);
            }

            try
            {
                DecalSolid.Result again = DecalSolidCache.Derive(o, o.Decals[k], null, CancellationToken.None);
                return (again.Covered, again.ClippedPercent);
            }
            catch (DecalDeriveException)
            {
                return (0, 0);
            }
        }

        return (0, 0);
    }

    /// <summary>贴花在该物体上一次成功派生时的着色叶数（只供 decal-edit 判"未落到表面"）：取派生时记下的计数；没有记录时按同一输入重算。</summary>
    internal static long LandedLeaves(DocumentObject o, Guid key)
    {
        ArgumentNullException.ThrowIfNull(o);
        if (!PaintMemo.TryGetValue(o, out DecalPainter.PaintResult? result))
        {
            try
            {
                result = DecalPainter.Paint(o);
            }
            catch (DecalDeriveException)
            {
                return 0;
            }
        }

        return result.Landed.GetValueOrDefault(key);
    }

    private static Guid FirstProjection(DocumentObject o)
    {
        foreach (DocumentDecal d in o.Decals)
        {
            if (d.Placement.Kind == DecalPlacementKind.Projection)
            {
                return d.Key;
            }
        }

        return o.Decals[0].Key;
    }

    /// <summary>着色过的零件（BasePaintColor 非空）还原：有效涂色 ← 基础涂色（全 null 标记 → 空数组），基础涂色清空；其余零件原样。</summary>
    private static ImmutableArray<DocumentVolume> RestoreBasePaint(ImmutableArray<DocumentVolume> volumes)
    {
        ImmutableArray<DocumentVolume>.Builder? b = null;
        for (int i = 0; i < volumes.Length; i++)
        {
            DocumentVolume v = volumes[i];
            if (!v.BasePaintColor.IsDefaultOrEmpty)
            {
                b ??= volumes.ToBuilder();
                b[i] = v with { PaintColor = AllBlank(v.BasePaintColor) ? [] : v.BasePaintColor, BasePaintColor = [] };
            }
        }

        return b?.MoveToImmutable() ?? volumes;
    }

    /// <summary>清空全部基础涂色，有效涂色（含贴花颜色）按普通涂色保留（进入待确认时）。</summary>
    internal static ImmutableArray<DocumentVolume> ClearBasePaint(ImmutableArray<DocumentVolume> volumes)
    {
        ImmutableArray<DocumentVolume>.Builder? b = null;
        for (int i = 0; i < volumes.Length; i++)
        {
            if (!volumes[i].BasePaintColor.IsDefaultOrEmpty)
            {
                b ??= volumes.ToBuilder();
                b[i] = volumes[i] with { BasePaintColor = [] };
            }
        }

        return b?.MoveToImmutable() ?? volumes;
    }

    /// <summary>
    /// 整体重派生。旧派生零件的配置按（Key, Seq）原样保留，ID 按（Key, Seq）复用清单里的 VolumeId，新出现的从计数起依次取。
    /// 宿主零件：有效串 e_h 与基础串 b_h 不同 → <c>BasePaintColor = b_h</c>（全空时为全 null 标记）、<c>PaintColor = e_h</c>；否则基础涂色清空、<c>PaintColor = b_h</c>。
    /// </summary>
    private static DocumentObject Rebuild(
        DocumentObject o, List<(DocumentDecal Decal, List<DerivedVolume> Parts)> produced, DecalPainter.PaintResult? painted, string h, ImmutableArray<DecalWarning> warnings,
        ref ulong next)
    {
        var oldParts = new Dictionary<DecalOrigin, DocumentVolume>();
        var plainIds = new HashSet<ulong>();
        var effective = new Dictionary<int, DecalPainter.HostPaint>();
        foreach (DecalPainter.HostPaint hp in painted?.Hosts ?? [])
        {
            effective[hp.Volume] = hp;
        }

        ImmutableArray<DocumentVolume>.Builder volumes = ImmutableArray.CreateBuilder<DocumentVolume>();
        for (int vi = 0; vi < o.Volumes.Length; vi++)
        {
            DocumentVolume v = o.Volumes[vi];
            if (v.Derived is { } origin)
            {
                oldParts.TryAdd(origin, v);
            }
            else
            {
                plainIds.Add(v.Id);
                volumes.Add(effective.TryGetValue(vi, out DecalPainter.HostPaint hp) ? WithPaint(v, hp.Base, hp.Effective) : Restored(v));
            }
        }

        var lastIds = new Dictionary<DecalOrigin, ulong>();
        foreach (DerivedPartEntry e in o.Manifest?.LastGood?.Parts ?? [])
        {
            lastIds.TryAdd(new DecalOrigin(e.DecalKey, e.Seq), e.VolumeId);
        }

        int total = volumes.Count;
        foreach ((DocumentDecal _, List<DerivedVolume> parts) in produced)
        {
            total += parts.Count;
        }

        var entries = ImmutableArray.CreateBuilder<DerivedPartEntry>();
        foreach ((DocumentDecal decal, List<DerivedVolume> parts) in produced)
        {
            foreach (DerivedVolume p in parts)
            {
                var origin = new DecalOrigin(decal.Key, p.Seq); // Seq 按角色编码，不是输出下标
                ulong id;
                if (lastIds.TryGetValue(origin, out ulong last) && last != 0 && !plainIds.Contains(last))
                {
                    id = last;
                }
                else if (oldParts.TryGetValue(origin, out DocumentVolume? prior) && !plainIds.Contains(prior.Id))
                {
                    id = prior.Id;
                }
                else
                {
                    id = next++;
                }

                plainIds.Add(id);

                // 配置是用户数据：旧零件的配置原样保留；新零件取初始配置——单零件对象的耗材在对象配置里（由 decal-edit 写），零件上不放。
                ImmutableSortedDictionary<string, string> config;
                ImmutableSortedDictionary<string, string> exact = DecalGuards.EmptyMap;
                if (oldParts.TryGetValue(origin, out DocumentVolume? old))
                {
                    config = old.Config;
                    exact = old.Exact;
                }
                else
                {
                    config = total == 1 ? p.InitialConfig.Remove("extruder") : p.InitialConfig;
                }

                var volume = new DocumentVolume(id, p.Name, p.Type, p.Mesh, p.Transform, config, [])
                {
                    Exact = exact,
                    SourceCleared = true,
                    Derived = origin,
                };
                volumes.Add(volume);
                entries.Add(Entry(volume));
            }
        }

        // 有体积贴花的物体，整个零件列表按 Orca 全排序（sort_volumes(true)）——派生零件按贴花次序 × Seq 接在同类普通零件之后。
        if (HasVolumeDecal(o))
        {
            SortVolumes(volumes);
        }

        var paint = ImmutableArray.CreateBuilder<PaintEntry>();
        for (int vi = 0; vi < volumes.Count; vi++)
        {
            if (!volumes[vi].BasePaintColor.IsDefaultOrEmpty)
            {
                paint.Add(new PaintEntry(vi, volumes[vi].Id, Hashes(volumes[vi]).Paint));
            }
        }

        return o with
        {
            Volumes = volumes.ToImmutable(),
            Manifest = new DecalManifest(DecalDeriver.Version, h, DecalStatus.Ok, null, null, new DerivedResult(h, entries.ToImmutable(), paint.ToImmutable()) { Warnings = warnings }),
        };
    }

    /// <summary>物体有带体积组的贴花。</summary>
    internal static bool HasVolumeDecal(DocumentObject o)
    {
        foreach (DocumentDecal d in o.Decals.IsDefault ? [] : o.Decals)
        {
            if (DecalGroups.HasVolume(d))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Orca <c>ModelObject::sort_volumes(true)</c>：按类型稳定排序（模型零件、负体积、修饰体、支撑阻断、支撑强制）；
    /// 精确接缝辅助体之间只分强（中心 / 左 / 右）在前、弱在后，组内保持原次序。
    /// </summary>
    internal static int SortKey(DocumentVolumeType t) => t switch
    {
        < DocumentVolumeType.PreciseSeamCenter => (int)t,
        <= DocumentVolumeType.PreciseSeamRight => (int)DocumentVolumeType.PreciseSeamCenter,
        _ => (int)DocumentVolumeType.PreciseSeamEnforced,
    };

    internal static void SortVolumes(IList<DocumentVolume> volumes)
    {
        var order = new List<(int Key, int Index, DocumentVolume V)>(volumes.Count);
        for (int i = 0; i < volumes.Count; i++)
        {
            order.Add((SortKey(volumes[i].Type), i, volumes[i]));
        }

        Collections.StableSort.Sort(order, Comparer<(int Key, int Index, DocumentVolume V)>.Create((a, b) => a.Key != b.Key ? a.Key.CompareTo(b.Key) : a.Index.CompareTo(b.Index)));
        for (int i = 0; i < order.Count; i++)
        {
            volumes[i] = order[i].V;
        }
    }

    private static DocumentVolume WithPaint(DocumentVolume v, ImmutableArray<string?> b, ImmutableArray<string?> e)
    {
        if (PaintEdit.SameStrings(e, b))
        {
            return Restored(v);
        }

        ImmutableArray<string?> marker = b.IsEmpty ? [.. new string?[v.Mesh.TriangleCount]] : b;
        if (PaintEdit.SameStrings(v.PaintColor, e) && !v.BasePaintColor.IsDefaultOrEmpty && PaintEdit.SameStrings(v.BasePaintColor, marker))
        {
            return v;
        }

        return v with { BasePaintColor = marker, PaintColor = e };
    }

    // 不被着色的零件：有基础涂色时还原（有效涂色 ← 基础涂色），否则原样。
    private static DocumentVolume Restored(DocumentVolume v) =>
        v.BasePaintColor.IsDefaultOrEmpty ? v : v with { PaintColor = AllBlank(v.BasePaintColor) ? [] : v.BasePaintColor, BasePaintColor = [] };

    /// <summary>去掉派生零件（<paramref name="keepVolumes"/> 时保留零件、只清 <see cref="DocumentVolume.Derived"/> 标记）。</summary>
    private static ImmutableArray<DocumentVolume> Plain(ImmutableArray<DocumentVolume> volumes, bool keepVolumes = false)
    {
        ImmutableArray<DocumentVolume>.Builder b = ImmutableArray.CreateBuilder<DocumentVolume>(volumes.Length);
        foreach (DocumentVolume v in volumes)
        {
            if (v.Derived is null)
            {
                b.Add(v);
            }
            else if (keepVolumes)
            {
                b.Add(v with { Derived = null });
            }
        }

        return b.ToImmutable();
    }

    // ---- 普通零件归一到读入不动点 ----

    /// <summary>
    /// 带贴花或清单的对象：把全部普通零件改写成读入的不动点，使读入规整（<c>Compact</c>、<c>CenterVolumeGeometry</c>、<c>SingleVolumeOffsetToInstances</c>、
    /// <c>NameVolumes</c>）对它们什么都不做：网格归一、平移补进零件变换；单零件对象的零件偏移移进实例；空名改名；各通道全空的涂色数组改为空数组。
    /// <c>BasePaintColor</c> 不规整（全 null 是贴花着色的标记）；耗材不在此列。世界坐标不变（只有单精度舍入级的差别）；没有可改的时返回同一引用。
    /// </summary>
    internal static DocumentObject NormalizePlainParts(DocumentObject o)
    {
        ImmutableArray<DocumentVolume>.Builder? b = null;
        for (int v = 0; v < o.Volumes.Length; v++)
        {
            DocumentVolume vol = o.Volumes[v];
            if (vol.Derived is not null)
            {
                continue;
            }

            if (!NormalMemo.TryGetValue(vol, out DocumentVolume? n))
            {
                n = NormalizePlainPart(vol);
                NormalMemo.AddOrUpdate(vol, n);
                NormalMemo.AddOrUpdate(n, n); // 归一是幂等的
            }

            if (!ReferenceEquals(n, vol))
            {
                b ??= o.Volumes.ToBuilder();
                b[v] = n;
            }
        }

        DocumentObject result = b is null ? o : o with { Volumes = b.ToImmutable() };

        // 物体有体积贴花时，普通零件先按同一稳定排序（在输入哈希之前）；派生零件留在原位。排序幂等，已排好时同一引用。
        if (HasVolumeDecal(result))
        {
            result = SortPlain(result);
        }

        // 只对普通零件：派生零件已预先归一（偏移为零），被直接改过的派生零件留给兜底复原，不能被挪进实例而掩盖。
        if (result.Volumes is [{ Derived: null } only])
        {
            Affine34 before = only.Transform;
            DocumentObject moved = DocumentImport.SingleVolumeOffsetToInstances(result);
            if (!ReferenceEquals(moved, result))
            {
                moved = moved with { Decals = ShiftProjections(moved.Decals, before.A03, before.A13, before.A23) };
            }

            result = moved;
        }

        return DocumentImport.NameVolumes(result);
    }

    private static DocumentObject SortPlain(DocumentObject o)
    {
        var slots = new List<int>();
        var plain = new List<DocumentVolume>();
        for (int i = 0; i < o.Volumes.Length; i++)
        {
            if (o.Volumes[i].Derived is null)
            {
                slots.Add(i);
                plain.Add(o.Volumes[i]);
            }
        }

        bool sorted = true;
        for (int i = 1; i < plain.Count && sorted; i++)
        {
            sorted = SortKey(plain[i - 1].Type) <= SortKey(plain[i].Type);
        }

        if (sorted)
        {
            return o;
        }

        SortVolumes(plain);
        ImmutableArray<DocumentVolume>.Builder b = o.Volumes.ToBuilder();
        for (int i = 0; i < slots.Count; i++)
        {
            b[slots[i]] = plain[i];
        }

        return o with { Volumes = b.ToImmutable() };
    }

    private static ImmutableArray<DocumentDecal> ShiftProjections(ImmutableArray<DocumentDecal> decals, double tx, double ty, double tz)
    {
        if (decals.IsDefaultOrEmpty)
        {
            return decals;
        }

        ImmutableArray<DocumentDecal>.Builder b = decals.ToBuilder();
        for (int k = 0; k < b.Count; k++)
        {
            if (b[k].Placement.Projection is { } p)
            {
                DecalVec c = (p.Centre - new DecalVec(tx, ty, tz)).PositiveZeros;
                b[k] = b[k] with { Placement = b[k].Placement with { Projection = p with { Centre = c } } };
            }
        }

        return b.MoveToImmutable();
    }

    private static DocumentVolume NormalizePlainPart(DocumentVolume v)
    {
        DocumentVolume n = v;
        bool centre = !BambuTextEdit.IsText(v.Emboss); // Bambu 文字零件读入不居中，归一也只重编号（DocumentImport.CenterVolumeGeometry）
        if (!DocumentImport.IsImportFixedPoint(v.Mesh, centre))
        {
            (DocumentMesh mesh, double x, double y, double z) = DocumentImport.NormalizeToFixedPoint(v.Mesh.CoordinatesMm, v.Mesh.Triangles, centre);
            n = n with
            {
                Mesh = mesh,
                Transform = DocumentImport.ShiftOffset(v.Transform, x, y, z),
                SourceOffset = v.SourceOffset is { } s ? s.Plus(new MeshOffset(x, y, z)) : null,
            };
        }

        if (!n.PaintColor.IsDefault && n.PaintColor.Length != 0 && AllBlank(n.PaintColor))
        {
            n = n with { PaintColor = [] };
        }

        ImmutableSortedDictionary<string, ImmutableArray<string?>> other = n.OtherPaint;
        foreach (KeyValuePair<string, ImmutableArray<string?>> kv in n.OtherPaint)
        {
            if (AllBlank(kv.Value))
            {
                other = other.Remove(kv.Key);
            }
        }

        return ReferenceEquals(other, n.OtherPaint) ? n : n with { OtherPaint = other };
    }

    /// <summary>逐三角形串全部为 null 或空串（含空数组）：写出时不写任何属性，读回为空数组或没有该键。</summary>
    internal static bool AllBlank(ImmutableArray<string?> strings)
    {
        foreach (string? s in strings.IsDefault ? [] : strings)
        {
            if (!string.IsNullOrEmpty(s))
            {
                return false;
            }
        }

        return true;
    }

    private static DocumentObject Remember(DocumentObject o, string h)
    {
        ObjectMemos.AddOrUpdate(o, new ObjectMemo(h, Compute(o)));
        return o;
    }

    // ---- 一致性 ----

    /// <summary>
    /// 对象里的派生零件与清单逐项一致：Ok / Failed 时与 <see cref="DecalManifest.LastGood"/> 的零件按（Key, Seq）一一对应，ID、类型、名称、矩阵、
    /// 网格与涂色的规范哈希都相同；待确认或没有清单时须没有派生零件。不比较配置（用户数据）。
    /// </summary>
    internal static bool Consistent(DocumentObject o)
    {
        if (ObjectMemos.TryGetValue(o, out ObjectMemo? memo) && memo.Consistent is bool known)
        {
            return known;
        }

        bool result = Compute(o);
        if (memo is not null)
        {
            ObjectMemos.AddOrUpdate(o, memo with { Consistent = result });
        }

        return result;
    }

    private static bool Compute(DocumentObject o)
    {
        int derived = 0;
        foreach (DocumentVolume v in o.Volumes)
        {
            derived += v.Derived is null ? 0 : 1;
        }

        DecalManifest? m = o.Manifest;
        if (m is null || m.Status == DecalStatus.NeedsConfirmation)
        {
            return derived == 0 && !AnyBasePaint(o);
        }

        if (!SamePaint(o, m.LastGood?.Paint ?? []))
        {
            return false;
        }

        ImmutableArray<DerivedPartEntry> parts = m.LastGood?.Parts ?? [];
        if (parts.Length != derived)
        {
            return false;
        }

        var byOrigin = new Dictionary<DecalOrigin, DerivedPartEntry>();
        foreach (DerivedPartEntry e in parts)
        {
            if (!byOrigin.TryAdd(new DecalOrigin(e.DecalKey, e.Seq), e))
            {
                return false;
            }
        }

        foreach (DocumentVolume v in o.Volumes)
        {
            if (v.Derived is { } origin && (!byOrigin.Remove(origin, out DerivedPartEntry? e) || e.VolumeId != v.Id || !SameContent(e, v)))
            {
                return false;
            }
        }

        return byOrigin.Count == 0;
    }

    /// <summary>有零件带基础涂色（被贴花着色）。</summary>
    internal static bool AnyBasePaint(DocumentObject o)
    {
        foreach (DocumentVolume v in o.Volumes)
        {
            if (!v.BasePaintColor.IsDefaultOrEmpty)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 着色宿主与 <c>LastGood.Paint</c> 一致：<c>BasePaintColor</c> 非空的零件与条目按 <c>VolumeId</c> 一一对应、<c>PaintColor</c> 规范哈希相同；
    /// 条目的 <c>VolumeId</c> 在物体里已不存在的忽略（零件被删）。
    /// </summary>
    private static bool SamePaint(DocumentObject o, ImmutableArray<PaintEntry> paint)
    {
        var byId = new Dictionary<ulong, PaintEntry>();
        foreach (PaintEntry e in paint)
        {
            if (!byId.TryAdd(e.VolumeId, e))
            {
                return false;
            }
        }

        foreach (DocumentVolume v in o.Volumes)
        {
            bool painted = !v.BasePaintColor.IsDefaultOrEmpty;
            bool listed = byId.Remove(v.Id, out PaintEntry? e);
            if (painted != listed || (painted && e!.Hash != Hashes(v).Paint))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>LastGood 的一项与部件的内容（类型、名称、矩阵、网格、涂色）相同。</summary>
    internal static bool SameContent(DerivedPartEntry e, DocumentVolume v)
    {
        VolumeHashes h = Hashes(v);
        return e.Type == v.Type && e.Name == v.Name && e.Matrix == h.Matrix && e.Mesh == h.Mesh && e.Paint == h.Paint && e.OtherPaint == h.OtherPaint;
    }

    /// <summary>派生零件的清单项。</summary>
    internal static DerivedPartEntry Entry(DocumentVolume v)
    {
        VolumeHashes h = Hashes(v);
        return new DerivedPartEntry(v.Derived!.Value.DecalKey, v.Derived.Value.Seq, v.Id, v.Type, v.Name, h.Matrix, h.Mesh, h.Paint, h.OtherPaint);
    }

    /// <summary>
    /// 写出不变量：每个带贴花或清单的对象，按当前状态重算的输入哈希等于清单的 <see cref="DecalManifest.InputHash"/>；Ok / Failed 时派生零件与 LastGood 一致
    /// （Ok 时 LastGood 的输入哈希就是当前输入哈希）；待确认时没有派生零件；没有清单的对象不得有派生零件。都满足时 null，否则为内部错误说明。
    /// </summary>
    public static string? CheckInvariants(DocumentState s)
    {
        ArgumentNullException.ThrowIfNull(s);
        foreach (DocumentObject o in s.Objects)
        {
            if (o.Manifest is not { } m)
            {
                foreach (DocumentVolume v in o.Volumes)
                {
                    if (v.Derived is not null)
                    {
                        return "object '" + o.Name + "' has decal parts without a manifest";
                    }
                }

                if (!o.Decals.IsDefaultOrEmpty)
                {
                    return "object '" + o.Name + "' has decals without a manifest";
                }

                if (AnyBasePaint(o))
                {
                    return "object '" + o.Name + "' has decal base paint without a manifest";
                }

                continue;
            }

            if (InputHash(o) != m.InputHash)
            {
                return "object '" + o.Name + "' decal manifest does not match its input";
            }

            if (!Consistent(o))
            {
                return "object '" + o.Name + "' decal parts do not match the manifest";
            }

            if (m.Status == DecalStatus.Ok && m.LastGood?.InputHash != m.InputHash)
            {
                return "object '" + o.Name + "' decal manifest is Ok without a current result";
            }
        }

        return null;
    }

    // ---- 切片 ----

    /// <summary>正式切片与兼容导出的拒绝：第一个派生失败的对象（指明贴花与原因）；没有为 null。</summary>
    public static string? SliceError(DocumentState s)
    {
        ArgumentNullException.ThrowIfNull(s);
        foreach (DocumentObject o in s.Objects)
        {
            if (o.Manifest is { Status: DecalStatus.Failed } m)
            {
                return FailedMessage(o, m);
            }
        }

        return null;
    }

    internal static string FailedMessage(DocumentObject o, DecalManifest m)
    {
        int index = -1;
        for (int k = 0; k < o.Decals.Length; k++)
        {
            if (o.Decals[k].Key == m.FailedDecal)
            {
                index = k;
                break;
            }
        }

        string which = index >= 0 ? " decal " + (index + 1).ToString(CultureInfo.InvariantCulture) : " a decal";
        return "Object '" + o.Name + "'" + which + " could not be generated: " + (m.Message ?? "unknown reason");
    }

    /// <summary>
    /// 不再产生、也不再对外输出的提示代码（<c>overlap</c>）。旧文件的 <c>LastGood</c> 可能还带着它（待确认或重派生失败时 LastGood 不更新），
    /// 照存照比较，但场景校验、<c>decal-list</c> 与 <c>decal-edit</c> 结果都跳过。
    /// </summary>
    public static bool IsRetiredWarning(string code) => code == "overlap";

    /// <summary>场景校验要给警告的派生提示：自检提示（只在应用 debug 打开时显示）与已停用的代码不算。</summary>
    internal static bool HasSceneWarnings(DocumentObject o)
    {
        if (o.Manifest?.LastGood?.Warnings is not { IsDefaultOrEmpty: false } warnings)
        {
            return false;
        }

        foreach (DecalWarning x in warnings)
        {
            if (x.Code != DecalSolid.SelfCheckCode && !IsRetiredWarning(x.Code))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>派生提示的警告文字：按贴花次序列出代码与计数（不含自检提示）。</summary>
    internal static string WarningMessage(DocumentObject o)
    {
        var sb = new StringBuilder("Decals of object '" + o.Name + "' have warnings:");
        foreach (DecalWarning x in o.Manifest?.LastGood?.Warnings ?? [])
        {
            if (x.Code == DecalSolid.SelfCheckCode || IsRetiredWarning(x.Code))
            {
                continue;
            }

            int index = -1;
            for (int k = 0; k < o.Decals.Length; k++)
            {
                if (o.Decals[k].Key == x.DecalKey)
                {
                    index = k;
                    break;
                }
            }

            sb.Append(' ').Append(index >= 0 ? "decal " + (index + 1).ToString(CultureInfo.InvariantCulture) : "a removed decal").Append(' ')
                .Append(x.Code).Append(" (").Append(x.Count.ToString(CultureInfo.InvariantCulture)).Append(");");
        }

        return sb.ToString();
    }

    /// <summary>待确认的警告文字。</summary>
    internal static string PendingMessage(DocumentObject o) => "Decals of object '" + o.Name + "' are awaiting confirmation and are not applied.";

    // ---- 输入哈希 ----

    /// <summary>
    /// 输入哈希（SHA-256，规范流照 <c>ProjectFullSave.SourceInvariant</c>）：派生器版本；非派生部件的类型、坐标与三角形原始字节、变换的 binary64 位、涂色
    /// （<see cref="DocumentVolume.BasePaintColor"/> 非空时取它）；贴花的序号与 Key、编译后图形、效果、参数、放置（不含会话 ID 与耗材）；全部实例变换的线性部分。
    /// </summary>
    internal static string InputHash(DocumentObject o)
    {
        if (ObjectMemos.TryGetValue(o, out ObjectMemo? memo))
        {
            return memo.InputHash;
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var w = new HashWriter(hash);
        bool projected = false;
        w.Text("u1-decal-input-v1");
        w.Int(DecalDeriver.Version);
        foreach (DocumentVolume v in o.Volumes)
        {
            if (v.Derived is not null)
            {
                continue;
            }

            w.Text("v");
            w.Int((int)v.Type);
            w.Int(v.Mesh.CoordinatesMm.Length);
            hash.AppendData(MemoryMarshal.AsBytes(PositiveZeros(v.Mesh.CoordinatesMm).AsSpan()));
            w.Int(v.Mesh.Triangles.Length);
            hash.AppendData(MemoryMarshal.AsBytes(v.Mesh.Triangles.AsSpan()));
            w.Matrix(v.Transform);
            w.Paint(v.BasePaintColor.IsDefaultOrEmpty ? v.PaintColor : v.BasePaintColor);
        }

        for (int k = 0; k < o.Decals.Length; k++)
        {
            DocumentDecal d = o.Decals[k];
            w.Text("d");
            w.Int(k);
            w.Text(d.Key.ToString("D"));
            w.Int((int)d.Placement.Kind);
            w.Int(d.Groups.IsDefault ? 0 : d.Groups.Length);
            foreach (DecalGroup g in d.Groups.IsDefault ? [] : d.Groups)
            {
                w.Double(g.Scale);
                w.Text(g.Effect);
                if (g.Effect == "paint")
                {
                    w.Int(g.Filament); // 涂色组的耗材就是涂色状态
                }
                w.Int(g.Polygons.IsDefault ? 0 : g.Polygons.Length);
                foreach (DecalPolygon p in g.Polygons.IsDefault ? [] : g.Polygons)
                {
                    w.Ring(p.Contour);
                    w.Int(p.Holes.IsDefault ? 0 : p.Holes.Length);
                    foreach (ImmutableArray<Point2> hole in p.Holes.IsDefault ? [] : p.Holes)
                    {
                        w.Ring(hole);
                    }
                }
            }

            w.Int(d.Params.Count);
            foreach (KeyValuePair<string, string> kv in d.Params)
            {
                w.Text(kv.Key);
                w.Text(kv.Value);
            }

            if (d.Placement.Kind == DecalPlacementKind.Projection)
            {
                // 投影放置的 16 个双精度（−0 记 +0）与平行 / 透视。
                projected = true;
                w.Text("proj");
                DecalProjection? p = d.Placement.Projection;
                if (p is null)
                {
                    w.Int(-1);
                }
                else
                {
                    foreach (double x in (ReadOnlySpan<double>)[p.Centre.X, p.Centre.Y, p.Centre.Z, p.Dir.X, p.Dir.Y, p.Dir.Z, p.Up.X, p.Up.Y, p.Up.Z, p.EyeDistance,
                        p.L00, p.L01, p.L10, p.L11, p.OffX, p.OffY])
                    {
                        w.Double(x);
                    }

                    w.Int(p.Perspective ? 1 : 0);
                }
            }
        }

        w.Int(o.Instances.Length);
        foreach (DocumentInstance i in o.Instances)
        {
            Affine34 t = i.Transform;
            foreach (double x in (ReadOnlySpan<double>)[t.A00, t.A01, t.A02, t.A10, t.A11, t.A12, t.A20, t.A21, t.A22])
            {
                w.Double(x);
            }
        }

        // 有体积派生的物体追加体积派生器版本与每组 GroupKey（只改组身份也使缓存失效）；早先步骤的哈希逐字节不变。
        bool solid = false;
        foreach (DocumentDecal d in o.Decals.IsDefault ? [] : o.Decals)
        {
            solid |= DecalSolid.NeedsSolid(d);
        }

        if (solid)
        {
            w.Text("vol-v1");
            w.Int(DecalSolid.EffectiveVersion);
            foreach (DocumentDecal d in o.Decals)
            {
                for (int g = 0; g < d.Groups.Length; g++)
                {
                    w.Int(DecalGroups.KeyOf(d, g));
                }
            }

            // 来源原文（派生零件的名字取自它；只加空白时编译图形不变而名字变了，不写则命中旧名字的结果）。
            foreach (DocumentDecal d in o.Decals)
            {
                w.Int((int)d.Source.Kind);
                w.Text(d.Source.Content);
            }
        }

        if (projected)
        {
            w.Text("paint-v1");
            w.Int(DecalPainter.Version);
        }

        string result = Convert.ToHexStringLower(hash.GetHashAndReset());
        ObjectMemos.AddOrUpdate(o, new ObjectMemo(result, null));
        return result;
    }

    /// <summary>−0 记为 +0（3MF 写出不保留负号，读回为 +0）；没有 −0 时返回原数组。</summary>
    private static double[] PositiveZeros(double[] c)
    {
        double[]? copy = null;
        for (int i = 0; i < c.Length; i++)
        {
            if (c[i] == 0 && double.IsNegative(c[i]))
            {
                copy ??= (double[])c.Clone();
                copy[i] = 0;
            }
        }

        return copy ?? c;
    }

    // ---- 部件规范哈希 ----

    /// <summary>部件的规范哈希：矩阵位、物体坐标网格（顶点经零件变换后量化到 1e-6 mm，按三角形次序）、<c>PaintColor</c> 与其余涂色（照 <c>ProjectSummary.AnnotationKey</c>）。</summary>
    internal static VolumeHashes Hashes(DocumentVolume v)
    {
        if (VolumeMemos.TryGetValue(v, out VolumeHashes? memo))
        {
            return memo;
        }

        var h = new VolumeHashes(MatrixBits(v.Transform), MeshHash(v), PaintHash(v), OtherPaintHash(v));
        VolumeMemos.AddOrUpdate(v, h);
        return h;
    }

    /// <summary>12 个 binary64 的位（按行），十六进制小写；−0 记为 +0。</summary>
    internal static string MatrixBits(Affine34 a)
    {
        var sb = new StringBuilder(12 * 16);
        foreach (double x in (ReadOnlySpan<double>)[a.A00, a.A01, a.A02, a.A03, a.A10, a.A11, a.A12, a.A13, a.A20, a.A21, a.A22, a.A23])
        {
            sb.Append(BitConverter.DoubleToInt64Bits(x == 0 ? 0 : x).ToString("x16", CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    private static string MeshHash(DocumentVolume v)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        double[] c = v.Mesh.CoordinatesMm;
        int[] t = v.Mesh.Triangles;
        Span<byte> buffer = stackalloc byte[24];
        for (int k = 0; k < t.Length; k++)
        {
            int i = t[k] * 3;
            (double x, double y, double z) = v.Transform.Apply(c[i], c[i + 1], c[i + 2]);
            BinaryPrimitives.WriteInt64LittleEndian(buffer, Quantize(x));
            BinaryPrimitives.WriteInt64LittleEndian(buffer[8..], Quantize(y));
            BinaryPrimitives.WriteInt64LittleEndian(buffer[16..], Quantize(z));
            hash.AppendData(buffer);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());

        static long Quantize(double x) => (long)Math.Floor((x * 1e6) + 0.5); // 四舍五入到 1e-6 mm
    }

    private static readonly ImmutableSortedDictionary<string, ImmutableArray<string?>> NoOtherPaint =
        ImmutableSortedDictionary.Create<string, ImmutableArray<string?>>(StringComparer.Ordinal);

    private static string PaintHash(DocumentVolume v) => ProjectSummary.AnnotationKey(v with { OtherPaint = NoOtherPaint });

    private static string OtherPaintHash(DocumentVolume v)
    {
        // AnnotationKey 只认三个通道；其余键（读入器认得的其他逐三角形属性）另按键名与串追加。
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var w = new HashWriter(hash);
        w.Text(ProjectSummary.AnnotationKey(v with { PaintColor = [] }));
        foreach (KeyValuePair<string, ImmutableArray<string?>> kv in v.OtherPaint)
        {
            if (kv.Key is not ("paint_supports" or "paint_seam" or "paint_fuzzy_skin") && !AllBlank(kv.Value)) // 全空通道与缺键同值
            {
                w.Text(kv.Key);
                w.Strings(kv.Value);
            }
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal sealed record VolumeHashes(string Matrix, string Mesh, string Paint, string OtherPaint);

    private sealed record ObjectMemo(string InputHash, bool? Consistent);

    /// <summary>规范流的写法：整数 8 字节小端、浮点按位、文本为 UTF-8 字节数 + 字节。</summary>
    private readonly struct HashWriter(IncrementalHash hash)
    {
        public void Int(long value)
        {
            Span<byte> b = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(b, value);
            hash.AppendData(b);
        }

        // −0 与 +0 同写（摆放等由角度重建矩阵时会出现 −0，值相同不应使缓存失效）。
        public void Double(double value) => Int(BitConverter.DoubleToInt64Bits(value == 0 ? 0 : value));

        public void Text(string? s)
        {
            if (s is null)
            {
                Int(-1);
                return;
            }

            byte[] bytes = Encoding.UTF8.GetBytes(s);
            Int(bytes.Length);
            hash.AppendData(bytes);
        }

        public void Matrix(Affine34 a)
        {
            foreach (double x in (ReadOnlySpan<double>)[a.A00, a.A01, a.A02, a.A03, a.A10, a.A11, a.A12, a.A13, a.A20, a.A21, a.A22, a.A23])
            {
                Double(x);
            }
        }

        /// <summary>逐三角形涂色：全 null / 空串的数组与空数组同值。</summary>
        public void Paint(ImmutableArray<string?> strings) => Strings(AllBlank(strings) ? [] : strings);

        public void Strings(ImmutableArray<string?> strings)
        {
            ImmutableArray<string?> a = strings.IsDefault ? [] : strings;
            Int(a.Length);
            foreach (string? s in a)
            {
                Text(s);
            }
        }

        public void Ring(ImmutableArray<Point2> ring)
        {
            ImmutableArray<Point2> r = ring.IsDefault ? [] : ring;
            Int(r.Length);
            foreach (Point2 p in r)
            {
                Int(p.X);
                Int(p.Y);
            }
        }
    }
}
