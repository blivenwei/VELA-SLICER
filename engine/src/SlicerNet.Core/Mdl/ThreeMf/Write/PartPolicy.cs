using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using SlicerNet.Core.Mdl.Zip;
using SlicerNet.Core.Session;

namespace SlicerNet.Core.Mdl.ThreeMf.Write;

/// <summary>
/// 部件策略：认领包内一组条目，并在写出时生成它们的字节（连同各自的关系与内容类型登记）。
/// 被认领的源条目一律不再拷贝（策略不生成即删除）；没有任何策略认领的源条目由写出器逐字节拷贝。
/// <c>[Content_Types].xml</c> 与各 <c>_rels/*.rels</c> 由写出器最后汇总生成，策略不得认领或生成。
/// </summary>
public interface IPartPolicy
{
    /// <summary>策略名（诊断用）。</summary>
    public string Name { get; }

    public bool Claims(string entryName);

    public void Write(PackageWriteContext context);
}

/// <summary>部件策略表：按登记次序生成条目（条目在包中也按此次序）。</summary>
public sealed class PartPolicyTable
{
    private readonly List<IPartPolicy> policies = [];

    public IReadOnlyList<IPartPolicy> Policies => policies;

    public PartPolicyTable Add(IPartPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        policies.Add(policy);
        return this;
    }

    /// <summary>
    /// 几何层：<see cref="GeometryParts"/>、<see cref="ModelSettingsParts"/>（只含对象、部件、盘三段）、浮雕 SVG 条目（<see
    /// cref="EmbossFileParts"/>）、层高曲线（<see cref="LayerHeightProfileParts"/>）、
    /// 按对象序号存的条目（<see cref="ObjectIndexedParts"/>）、逐层自定义 G-code（<see cref="CustomGcodeParts"/>，按会话配置）、贴花条目（<see cref="DecalParts"/>）、
    /// 独立装配模型（<see cref="AssemblyModelParts"/>）与分组爆炸的方案（<see cref="ExplosionPlanParts"/>）。
    /// </summary>
    public static PartPolicyTable Geometry() => new PartPolicyTable().Add(new GeometryParts()).Add(new ModelSettingsParts()).Add(new EmbossFileParts()).Add(new LayerHeightProfileParts()).Add(new ObjectIndexedParts())
        .Add(new CustomGcodeParts()).Add(new DecalParts()).Add(new AssemblyModelParts()).Add(new ExplosionPlanParts());

    internal IPartPolicy? Claimant(string entryName)
    {
        foreach (IPartPolicy p in policies)
        {
            if (p.Claims(entryName))
            {
                return p;
            }
        }

        return null;
    }
}

/// <summary>一个实例在盘上的成员记录：对象下标、实例下标（都从 0 起）。</summary>
public readonly record struct PlateMember(int ObjectIndex, int InstanceIndex);

/// <summary>
/// 3MF 中对象与部件的编号，照原版：对象的各部件依次取号，对象本身取其后一个号，下一个对象接着编
/// 〔Lix bbs_3mf.cpp：volume_id 从 object_id 起递增，object_id = 最后的 volume_id + 1，再 +1 进入下一对象〕。每个对象的网格放在自己的子模型文件中。
/// 引擎自读的包（<see cref="PackageUse.EngineOnly"/>，D-PERF-010 4.1）部件编号取部件自身的会话 ID（<see cref="DocumentVolume.Id"/>），子模型的字节于是与物体在场景中的位置无关：
/// 删掉别的物体、换序后再写出，内容不变。编号仍须全包唯一：原版读入按整数编号（不分子模型）查共享网格，子模型里编号相同的部件会被当成同一网格
/// 〔Snapmaker Orca 2.4.1 bbs_3mf.cpp 4767–4783、4836–4841〕；原版自己的备份保存也按物体自身的不变量编号（<c>volume_count &lt;&lt; 16 | backup_id</c>，6749–6750）。
/// 部件 ID 不全在 1..int.MaxValue 内或有重复时，整包退回原版的全局编号（<see cref="StableIds"/> 为 false）。对象编号总照原版。
/// 引擎自读的包另照原版备份保存的共用网格（<c>SaveStrategy::ShareMesh</c>，Snapmaker Orca 2.4.1 Plater.cpp 17768）：部件的网格与前面某个部件是同一个对象、
/// 各种逐三角形涂色也相同时，不再写网格，组件指向那个部件所在的子模型与编号（<see cref="SharedOwner"/>）〔bbs_3mf.cpp 6730–6748、6895–6901、7626–7627〕。
/// D-PERF-010 第 3 期：克隆、粘贴出的物体与原物体共用网格对象，写出只写一份。
/// </summary>
public sealed class ObjectNumbering
{
    internal ObjectNumbering(ImmutableArray<DocumentObject> objects, bool stableIds = false)
    {
        var objectIds = new int[objects.Length];
        var volumeIds = new int[objects.Length][];
        var paths = new string[objects.Length];
        bool stable = stableIds && EntityIdsUsable(objects);
        var owners = new int[objects.Length][];
        var firstOf = stable ? new Dictionary<DocumentMesh, List<(int Object, int Volume)>>(ReferenceEqualityComparer.Instance) : null;
        int next = 1;
        for (int i = 0; i < objects.Length; i++)
        {
            int[] v = new int[objects[i].Volumes.Length];
            int[] owner = new int[v.Length];
            for (int k = 0; k < v.Length; k++)
            {
                v[k] = stable ? (int)objects[i].Volumes[k].Id : next;
                owner[k] = -1;
                next++;
                if (firstOf is null)
                {
                    continue;
                }

                // 原版按网格指针找先写过的部件，四种涂色都相等才共用〔bbs_3mf.cpp 6731–6745〕；同一物体内的部件不互相共用（组件路径须指向别的子模型）。
                DocumentVolume vol = objects[i].Volumes[k];
                if (firstOf.TryGetValue(vol.Mesh, out List<(int Object, int Volume)>? seen))
                {
                    foreach ((int o, int q) in seen)
                    {
                        if (o != i && SamePaint(objects[o].Volumes[q], vol))
                        {
                            owner[k] = o;
                            v[k] = volumeIds[o][q];
                            break;
                        }
                    }
                }

                if (owner[k] < 0)
                {
                    if (seen is null)
                    {
                        firstOf[vol.Mesh] = seen = [];
                    }

                    seen.Add((i, k));
                }
            }

            volumeIds[i] = v;
            owners[i] = owner;
            objectIds[i] = next++;
            paths[i] = "3D/Objects/object_" + XmlText.Number(i + 1) + ".model";
        }

        ObjectIds = objectIds;
        VolumeIds = volumeIds;
        SubModelPaths = paths;
        StableIds = stable;
        SharedOwner = owners;
    }

    /// <summary>
    /// 部件 (i, k) 共用网格时为网格所在物体的下标（编号 <see cref="VolumeIds"/>[i][k] 即该物体那个部件的编号，组件路径为其子模型），否则 −1。
    /// 只在 <see cref="StableIds"/> 时出现；导出包不共用（原版工程保存不带 ShareMesh）。
    /// </summary>
    public IReadOnlyList<int[]> SharedOwner { get; }

    /// <summary>物体 i 有部件共用别的物体的网格（原版其对象 UUID 换后缀，bbs_3mf.cpp 6888）。</summary>
    public bool SharesMesh(int i) => Array.Exists(SharedOwner[i], o => o >= 0);

    private static bool SamePaint(DocumentVolume a, DocumentVolume b)
    {
        if (!SameStates(a.PaintColor, b.PaintColor) || a.OtherPaint.Count != b.OtherPaint.Count)
        {
            return false;
        }

        foreach (KeyValuePair<string, ImmutableArray<string?>> kv in a.OtherPaint)
        {
            if (!b.OtherPaint.TryGetValue(kv.Key, out ImmutableArray<string?> other) || !SameStates(kv.Value, other))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameStates(ImmutableArray<string?> a, ImmutableArray<string?> b)
    {
        if (a.IsDefaultOrEmpty || b.IsDefaultOrEmpty)
        {
            return a.IsDefaultOrEmpty && b.IsDefaultOrEmpty;
        }

        return a == b || a.AsSpan().SequenceEqual(b.AsSpan());
    }

    /// <summary>部件编号取部件自身的 ID（引擎自读的包），与物体位置无关。</summary>
    public bool StableIds { get; }

    public IReadOnlyList<int> ObjectIds { get; }

    public IReadOnlyList<int[]> VolumeIds { get; }

    /// <summary>对象 i 的子模型条目名（不带前导 /）。</summary>
    public IReadOnlyList<string> SubModelPaths { get; }

    private static bool EntityIdsUsable(ImmutableArray<DocumentObject> objects)
    {
        var seen = new HashSet<ulong>();
        foreach (DocumentObject o in objects)
        {
            foreach (DocumentVolume v in o.Volumes)
            {
                if (v.Id is 0 or > int.MaxValue || !seen.Add(v.Id))
                {
                    return false;
                }
            }
        }

        return true;
    }
}

/// <summary>一次写出的上下文：输入状态、生成程序身份、编号与盘成员（各策略共用），源包只读访问，以及条目、关系、内容类型的登记。"改过"的判断：与 <see cref="DocumentState.Origin"/> 中同 ID 的项按引用比较；配置看
/// <see cref="ConfigChanged"/>。</summary>
public sealed class PackageWriteContext
{
    private readonly SourcePackage? source;
    private readonly List<ProducedEntry> entries = [];
    private readonly List<PackageRelationship> relationships = [];
    private readonly List<KeyValuePair<string, string>> defaults = [];
    private readonly List<KeyValuePair<string, string>> overrides = [];
    private readonly Dictionary<ulong, object> originById = [];
    private ObjectNumbering? numbering;
    private IReadOnlyList<IReadOnlyList<PlateMember>>? plateMembers;
    private FinalEntry? finalEntry;

    internal PackageWriteContext(DocumentState state, GeneratorIdentity generator, SourcePackage? source)
    {
        State = state;
        Generator = generator;
        this.source = source;
        if (state.Origin is { } origin)
        {
            foreach (DocumentObject o in origin.Objects)
            {
                originById[o.Id] = o;
                foreach (DocumentVolume v in o.Volumes)
                {
                    originById[v.Id] = v;
                }

                foreach (DocumentInstance i in o.Instances)
                {
                    originById[i.Id] = i;
                }
            }

            foreach (DocumentPlate p in origin.Plates)
            {
                originById[p.EntityId] = p;
            }
        }
    }

    public DocumentState State { get; }

    public GeneratorIdentity Generator { get; }

    /// <summary>写出的取消令牌（owned 文件写出中途可取消）；条目写出过程中按物体 / 部件检查。</summary>
    public System.Threading.CancellationToken Cancel { get; init; }

    /// <summary>包的用途：给别的程序读（工程保存、导出）还是只给本引擎读（owned 文件、切片暂存）。决定部件编号与子模型缓存。</summary>
    public PackageUse Use { get; init; }

    /// <summary>条目的压缩级别（子模型缓存键的一部分）。</summary>
    public System.IO.Compression.CompressionLevel Compression { get; init; } = System.IO.Compression.CompressionLevel.Optimal;

    public ObjectNumbering Numbering => numbering ??= new ObjectNumbering(State.Objects, stableIds: Use == PackageUse.EngineOnly);

    /// <summary>
    /// 各盘的成员（盘下标从 0 起；盘数 = max(1, 盘记录数)）。按位置归盘（<see cref="PlateLayout.PlateOf"/>，同原版）；
    /// 不在任何盘上的实例不进成员表。床形无效时全部归第 0 块盘。工程模式（盘记录带存储的成员表）照存储的表（<see cref="StoredPlateMembers"/>）。
    /// </summary>
    public IReadOnlyList<IReadOnlyList<PlateMember>> PlateMembers => plateMembers ??= ComputePlateMembers();

    /// <summary>配置或预设选择相对 Origin 换过（无 Origin 视为换过）。</summary>
    public bool ConfigChanged => State.Origin is not { } o || !ReferenceEquals(State.Config, o.Config) || !ReferenceEquals(State.Presets, o.Presets);

    public bool IsChanged(DocumentObject o) => !originById.TryGetValue(o.Id, out object? x) || !ReferenceEquals(x, o);

    public bool IsChanged(DocumentVolume v) => !originById.TryGetValue(v.Id, out object? x) || !ReferenceEquals(x, v);

    public bool IsChanged(DocumentInstance i) => !originById.TryGetValue(i.Id, out object? x) || !ReferenceEquals(x, i);

    public bool IsChanged(DocumentPlate p) => !originById.TryGetValue(p.EntityId, out object? x) || !ReferenceEquals(x, p);

    /// <summary>源包的条目名（中央目录序，不含目录条目）；没有源包时为空。</summary>
    public IReadOnlyList<string> SourceEntryNames => source?.Names ?? [];

    public bool TryReadSourceEntry(string name, out byte[] bytes)
    {
        bytes = [];
        return source is not null && source.TryRead(name, out bytes);
    }

    /// <summary>登记一个条目（内容已在内存）。</summary>
    public void AddEntry(string path, byte[] content)
    {
        ArgumentNullException.ThrowIfNull(content);
        AddEntry(path, s => s.Write(content), () => content.LongLength, null);
    }

    public void AddEntry(string path, Action<Stream> write) => AddEntry(path, write, null, null);

    /// <summary>
    /// 登记一个条目，另给未压缩大小的估计 <paramref name="sizeHint"/>（写出时才算；可能超过 4 GiB 时引擎自读的包为它预留 Zip64）与子模型缓存键 <paramref name="cacheKey"/>
    /// （只在 <see cref="PackageUse.EngineOnly"/> 时有效：写出器先查缓存，命中则原样写入压缩字节，否则写出时记入）。
    /// </summary>
    internal void AddEntry(string path, Action<Stream> write, Func<long>? sizeHint, SubModelCache.Key? cacheKey)
    {
        ArgumentNullException.ThrowIfNull(write);
        string name = CheckPartName(path);
        if (ThreeMfPackageWriter.IsWriterOwned(name))
        {
            throw new InvalidOperationException("[Content_Types].xml and .rels entries are generated by the writer: " + name);
        }

        CheckNotProduced(name);
        entries.Add(new ProducedEntry(name, write, sizeHint, cacheKey));
    }

    /// <summary>
    /// 登记最终条目（包封印）：写出器在其余全部条目（生成的、原样拷贝的、内容类型与关系）都写完之后调用 <paramref name="produce"/>，
    /// 传入已写条目的（名字、未压缩字节的 SHA-256）表（按写出次序），把返回的字节写成本条目，排在包的最后。每次写出至多一个。
    /// </summary>
    public void SetFinalEntry(string path, Func<IReadOnlyList<(string Name, byte[] Sha256)>, byte[]> produce)
    {
        ArgumentNullException.ThrowIfNull(produce);
        string name = CheckPartName(path);
        if (ThreeMfPackageWriter.IsWriterOwned(name))
        {
            throw new InvalidOperationException("[Content_Types].xml and .rels entries are generated by the writer: " + name);
        }

        if (finalEntry is not null)
        {
            throw new InvalidOperationException("final entry registered twice: " + name);
        }

        CheckNotProduced(name);
        finalEntry = new FinalEntry(name, produce);
    }

    private void CheckNotProduced(string name)
    {
        string folded = PartNames.FoldAscii(name);
        foreach (ProducedEntry e in entries)
        {
            if (PartNames.FoldAscii(e.Name) == folded)
            {
                throw new InvalidOperationException("entry produced twice: " + name);
            }
        }

        if (finalEntry is not null && PartNames.FoldAscii(finalEntry.Name) == folded)
        {
            throw new InvalidOperationException("entry produced twice: " + name);
        }
    }

    public void AddRelationship(string? sourcePart, string target, string type, string? id = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(type);
        relationships.Add(new PackageRelationship(sourcePart is null ? null : CheckPartName(sourcePart), "/" + CheckPartName(target), type, id, Carried: false));
    }

    /// <summary>登记按扩展名的内容类型（扩展名不带点）。</summary>
    public void AddContentTypeDefault(string extension, string contentType)
    {
        ArgumentException.ThrowIfNullOrEmpty(extension);
        ArgumentException.ThrowIfNullOrEmpty(contentType);
        defaults.Add(new(extension, contentType));
    }

    /// <summary>登记单个部件的内容类型。</summary>
    public void AddContentTypeOverride(string partName, string contentType)
    {
        ArgumentException.ThrowIfNullOrEmpty(contentType);
        overrides.Add(new("/" + CheckPartName(partName), contentType));
    }

    internal List<ProducedEntry> Entries => entries;

    internal FinalEntry? Final => finalEntry;

    internal List<PackageRelationship> Relationships => relationships;

    internal List<KeyValuePair<string, string>> Defaults => defaults;

    internal List<KeyValuePair<string, string>> Overrides => overrides;

    private static string CheckPartName(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        string name = path.TrimStart('/');
        if (!PartNames.IsValidZipName(name, false))
        {
            throw new ArgumentException("not a valid package part name: " + path, nameof(path));
        }

        return name;
    }

    private List<IReadOnlyList<PlateMember>> ComputePlateMembers()
    {
        if (StoredPlateMembers() is { } stored)
        {
            return stored;
        }

        int count = Math.Max(1, State.Plates.Length);
        PlateLayout? layout = PlateLayout.TryCreate(State.Config, State.Plates.Length);
        if (layout is not null)
        {
            count = Math.Min(count, layout.PlateCount);
        }

        var lists = new List<PlateMember>[count];
        for (int k = 0; k < count; k++)
        {
            lists[k] = [];
        }

        for (int oi = 0; oi < State.Objects.Length; oi++)
        {
            DocumentObject o = State.Objects[oi];
            for (int ii = 0; ii < o.Instances.Length; ii++)
            {
                // 只有一块盘时全部实例记在这块盘上（含移出床外的），多盘时按位置归盘〔RC2 model_plates.inc〕。
                // 停放格里的除外：删盘删到只剩一块时，留下的物体不属于任何盘（D-MPL-005），记进去的话重开后就成了这块盘的成员。
                int? plate = layout is null || (count == 1 && !Parked(layout, o, o.Instances[ii])) ? 0 : layout.PlateOf(o, o.Instances[ii]);
                if (plate is int k && k < count)
                {
                    lists[k].Add(new PlateMember(oi, ii));
                }
            }
        }

        var result = new List<IReadOnlyList<PlateMember>>(count);
        foreach (List<PlateMember> l in lists)
        {
            result.Add(l);
        }

        return result;
    }

    /// <summary>有盘记录的场景里，实例在停放格而不在任何盘上。</summary>
    private bool Parked(PlateLayout layout, DocumentObject o, DocumentInstance i) =>
        State.Plates.Length > 0 && layout.InParking(o, i) && layout.PlateOf(o, i) is null;

    /// <summary>工程模式（每块盘都有存储的成员表）：盘与成员照存储的表，次序同盘记录与表内次序，不按位置重算〔RC2 project_save.inc：<c>objects_and_instances</c>
    /// 换成应用持有的成员表再写〕。会话里找不到的成员跳过。模型模式（成员表为 null）返回 null。</summary>
    private List<IReadOnlyList<PlateMember>>? StoredPlateMembers()
    {
        if (State.Plates.IsEmpty)
        {
            return null;
        }

        foreach (DocumentPlate p in State.Plates)
        {
            if (p.Members is null)
            {
                return null;
            }
        }

        var index = new Dictionary<(ulong, ulong), PlateMember>();
        for (int oi = 0; oi < State.Objects.Length; oi++)
        {
            DocumentObject o = State.Objects[oi];
            for (int ii = 0; ii < o.Instances.Length; ii++)
            {
                index[(o.Id, o.Instances[ii].Id)] = new PlateMember(oi, ii);
            }
        }

        var result = new List<IReadOnlyList<PlateMember>>(State.Plates.Length);
        foreach (DocumentPlate p in State.Plates)
        {
            var list = new List<PlateMember>();
            foreach ((ulong ObjectId, ulong InstanceId) m in p.Members!.Value)
            {
                if (index.TryGetValue(m, out PlateMember member))
                {
                    list.Add(member);
                }
            }

            result.Add(list);
        }

        return result;
    }
}

/// <summary>策略生成的一个条目（未压缩大小的估计与子模型缓存键可缺）。</summary>
internal sealed record ProducedEntry(string Name, Action<Stream> Write, Func<long>? SizeHint = null, SubModelCache.Key? CacheKey = null);

/// <summary>
/// 写出的包给谁读。<see cref="Export"/>：工程保存、导出等给别的程序（官方 Orca 等）打开的包，照原版的全局编号，由 <see cref="System.IO.Compression.ZipArchive"/> 写。
/// <see cref="EngineOnly"/>：本引擎写给自己读回的包（owned 文件、切片与检查的暂存；owned 文件原版也须能读，S-WRK-001 G4），部件编号取部件自身的 ID，
/// 由本库的 zip 写出器写，子模型经压缩字节缓存（D-PERF-010）。
/// </summary>
public enum PackageUse
{
    Export,
    EngineOnly,
}

internal sealed record FinalEntry(string Name, Func<IReadOnlyList<(string Name, byte[] Sha256)>, byte[]> Produce);

/// <summary>一条待写的关系。<see cref="Target"/> 为关系文件中的原样目标串。</summary>
internal sealed record PackageRelationship(string? SourcePart, string Target, string Type, string? Id, bool Carried);
