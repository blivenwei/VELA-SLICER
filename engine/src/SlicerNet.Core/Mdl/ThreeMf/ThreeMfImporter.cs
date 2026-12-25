using System;
using System.Collections.Generic;
using System.Linq;
using SlicerNet.Core.Mdl.Xml;
using SlicerNet.Core.Mdl.Zip;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Mdl.ThreeMf;

/// <summary>读入上限。<paramref name="MaxTriangles"/> 缺省不设上限（long.MaxValue）：原版不按三角形数拒绝，负责人 2026-12-18 选甲撤掉原来的 5000 万
/// （原为本库的资源防护）；内存不够时报 "Not enough memory"（SlicerNet.Core.MemoryCheck），单个部件超出数组容量时分配本身抛 OutOfMemoryException，同样报内存不够。</summary>
public sealed record ImportOptions(int MaxEntries = 20_000, int MaxParts = 100_000, long MaxTriangles = long.MaxValue, int MaxObjects = 100_000)
{
    public ZipLimits Zip { get; init; } = ZipLimits.Default;

    public XmlLimits Xml { get; init; } = XmlLimits.Default;

    public long MaxAsciiStlBytes { get; init; } = 16L << 30;

    public int MaxStlLineBytes { get; init; } = 64 * 1024;

    public int MaxObjLineBytes { get; init; } = 65_536;

    public static ImportOptions Default { get; } = new();
}

/// <summary>本路径尚未实现的输入（风格 B、AMF、STL、OBJ）：CLI 返回 3（回退候选）。</summary>
public sealed class ImportNotSupportedException(string message) : Exception(message);

/// <summary>
/// 3MF 导入。次序：容器结构检查 → 按中央目录序把每个条目完整解压校验一次（CRC、上限）→ 关系与模型部件解析 → 风格 A → 展开。
/// 单线程；结果与调用次数无关。
/// </summary>
public static class ThreeMfImporter
{
    private const string ModelSettings = "metadata/model_settings.config";
    private const string SliceInfo = "metadata/slice_info.config";
    private const string LbModelConfig = "metadata/slic3r_pe_model.config";
    private const string ExtruderSettingKey = "extruder";

    /// <summary>导入边界：内部错误异常在此转换为 <see cref="ImportError"/>；成功时 <paramref name="error"/> 为 null。</summary>
    /// <param name="displayName">输入文件名（第三方 3MF 只有一个物体时物体改名为其主干名）；null 时不改名。</param>
    public static Scene? TryImport(IPackageSource source, out ImportError? error, ImportOptions? options = null, string? displayName = null)
    {
        try
        {
            error = null;
            return Import(source, options, displayName);
        }
        catch (ImportException e)
        {
            error = e.Error;
            return null;
        }
    }

    internal static Scene Import(IPackageSource source, ImportOptions? options = null, string? displayName = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ImportOptions opt = options ?? ImportOptions.Default;
        var report = new ImportReport();
        ZipDirectory dir = ZipDirectory.Read(source, opt.MaxEntries);
        foreach (string w in dir.Warnings)
        {
            report.Warn(w, string.Empty);
        }

        // 每个条目完整解压一次（按中央目录序，总量按声明的解压大小累计）。各条目的校验只取决于条目本身与其前缀总量，
        // 并行校验后按中央目录序取第一个失败抛出，与逐个校验的结果相同。
        var byName = new Dictionary<string, ZipEntry>(StringComparer.Ordinal);
        var prefix = new Dictionary<int, long>();
        var before = new long[dir.Entries.Count];
        long total = 0;
        for (int i = 0; i < dir.Entries.Count; i++)
        {
            ZipEntry e = dir.Entries[i];
            prefix[e.Index] = total;
            before[i] = total;
            total += e.UncompressedSize;
        }

        VerifyAll(source, dir.Entries, before, opt.Zip);
        foreach (ZipEntry e in dir.Entries)
        {
            if (!e.IsDirectory)
            {
                byName[PartNames.FoldAscii(e.Name)] = e;
            }
        }

        var ctx = new Context(source, opt, report, byName, prefix);
        if (!byName.TryGetValue("_rels/.rels", out ZipEntry? rootRels))
        {
            throw new ImportException(MdlCodes.FmtUnknown, "zip package is neither 3MF nor compressed AMF");
        }

        List<Relationship> rels = Opc.ReadRels(ctx.Open(rootRels), rootRels.Name, ctx.MaxChars(rootRels));
        ZipEntry? start = null;
        foreach (Relationship rel in rels)
        {
            string? target = Opc.Resolve(null, rel.Target);
            ZipEntry? te = target is null ? null : ctx.Find(target);
            if (te is null)
            {
                report.Warn(MdlCodes.WarnOpcDangling, rootRels.Name);
                continue;
            }

            if (start is null && rel.Type == Opc.ModelRelType)
            {
                start = te;
            }
        }

        if (start is null)
        {
            throw new ImportException(MdlCodes.OpcNoStart, "no 3D model StartPart relationship with an existing target", rootRels.Name);
        }

        long tris = 0, verts = 0, comps = 0;
        var objectCounter = new ModelPartReader.Counter { Limit = opt.MaxObjects };
        ModelPart root = ModelPartReader.Read(ctx.OpenGuarded(start), start.Name, isRoot: true, ctx.MaxChars(start), report, ref tris, ref verts, ref comps, objectCounter);

        // 子模型：经 p:path 定位；也承认根模型的关系部件（缺少关系条目给 W-OPC-NORELS）。
        var relTargets = new HashSet<string>(StringComparer.Ordinal);
        string relsPath = RelsPathFor(start.Name);
        if (ctx.Find(relsPath) is ZipEntry rootModelRels)
        {
            foreach (Relationship rel in Opc.ReadRels(ctx.Open(rootModelRels), rootModelRels.Name, ctx.MaxChars(rootModelRels)))
            {
                string? t = Opc.Resolve(start.Name, rel.Target);
                if (t is null || ctx.Find(t) is null)
                {
                    report.Warn(MdlCodes.WarnOpcDangling, rootModelRels.Name);
                }
                else
                {
                    relTargets.Add(PartNames.FoldAscii(t));
                }
            }
        }

        var parts = new List<ModelPart> { root };
        var parsedNames = new HashSet<string>(StringComparer.Ordinal) { PartNames.FoldAscii(start.Name) };
        if (!TryReadSubPartsParallel(ctx, start, root, relTargets, report, parts, parsedNames, ref tris, ref verts, ref comps, objectCounter))
        {
            ReadSubPartsSerial(ctx, start, root, relTargets, report, parts, parsedNames, ref tris, ref verts, ref comps, objectCounter);
        }

        // 各模型部件的 unit 可以不同：每个部件的顶点按自己的单位换算，变换按毫米〔Lix：bbs_3mf.cpp 逐部件设单位系数〕。

        // 风格 B：原版应用打开 3MF 时先判 PrusaSlicer 工程，是则走 load_3mf，不再看本家条目〔Lix Model.cpp〕。
        if (StyleB.IsPrusa(root, n => ctx.Find(n) is not null))
        {
            return ImportStyleB(ctx, source, opt, root, parts, dir, parsedNames, relsPath, prefix, report, displayName);
        }

        ProjectStyle style;
        StyleAConfig? styleA = null;
        if (root.HasLa1 || ctx.Find(ModelSettings) is not null)
        {
            style = ProjectStyle.StyleA;
            if (ctx.Find(ModelSettings) is ZipEntry ms)
            {
                ZipEntryStream.ReserveText(ms.UncompressedSize);
                styleA = StyleAConfig.Read(ctx.OpenGuarded(ms), ms.Name, ctx.MaxChars(ms), ctx.EmbossFile);
                if (ctx.Find(SliceInfo) is ZipEntry si)
                {
                    styleA.MergeSliceInfo(ctx.OpenGuarded(si), ctx.MaxChars(si));
                }
            }
        }
        else
        {
            style = ProjectStyle.Core;
        }

        var layout = new List<(ZipEntry, Xml.XElem?, long)>();
        Dictionary<string, ModelPart> partIndex = PartIndex(parts);
        foreach (ZipEntry e in dir.Entries)
        {
            if (e.IsDirectory)
            {
                continue;
            }

            ModelPart? mp = partIndex.TryGetValue(PartNames.FoldAscii(e.Name), out ModelPart? found) ? found : null;
            layout.Add((e, mp?.Root, prefix[e.Index]));
        }

        Expander.Result built = new Expander(root, parts, styleA, opt, report, style, start.Name).Build();

        if (ctx.Find(LayerConfigRanges.EntryName) is ZipEntry lcr)
        {
            LayerConfigRanges.Result ranges = LayerConfigRanges.Read(ctx.OpenGuarded(lcr), lcr.Name, ctx.MaxChars(lcr), built.Objects.Count, report);
            foreach ((int o, List<HeightRange> list) in ranges.ByObject)
            {
                ModelObject obj = built.Objects[o];
                built.Objects[o] = new ModelObject(obj.Id, obj.Name, obj.Parts, obj.Instances, obj.Settings, list);
            }
        }

        List<string> profileUnusable = [];
        if (ctx.Find(LayerHeightsProfile.EntryName) is ZipEntry lhp)
        {
            ZipEntryStream.ReserveText(lhp.UncompressedSize);
            LayerHeightsProfile.Result profiles = LayerHeightsProfile.Read(ctx.Open(lhp), built.Objects);
            profileUnusable = profiles.Unusable;
            foreach ((int o, long[] profile) in profiles.ByObject)
            {
                ModelObject obj = built.Objects[o];
                built.Objects[o] = new ModelObject(obj.Id, obj.Name, obj.Parts, obj.Instances, obj.Settings, obj.HeightRanges, profile);
            }
        }

        // 手绘 brim 耳朵点条目：按物体序号（从 1 起）挂到物体上；条目本身照常原样保留。
        if (ctx.Find(BrimEarPoints.EntryName) is ZipEntry bep)
        {
            ZipEntryStream.ReserveText(bep.UncompressedSize);
            foreach ((int o, BrimPoint[] points) in BrimEarPoints.Read(ctx.Open(bep), built.Objects.Count))
            {
                ModelObject obj = built.Objects[o];
                built.Objects[o] = new ModelObject(obj.Id, obj.Name, obj.Parts, obj.Instances, obj.Settings, obj.HeightRanges, obj.LayerHeightProfile, points);
            }
        }

        List<Plate> plates = built.Plates;
        bool splitInstances = false;
        if (!IsHomeProject(root.Application, root.OrcaSlicerTag) && root.OrcaPublished != "1")
        {
            splitInstances = true;
            // 原版在读完模型 XML 时（拆分之前）把唯一物体改名为文件主干名，拆出的新物体带着这个名字；原物体随后由条目或资源名覆盖〔bbs_3mf.cpp〕。
            string newName = built.Objects.Count == 1 && displayName is not null ? FileStem(displayName) : string.Empty;
            plates = SplitInstances(built.Objects, built.ObjectKeys, plates, built.Bare, newName);
        }

        // 单零件物体的零件级 extruder 照原版读入后删去，按物体级（没有或为 0 即耗材 1）〔Lix 3bd21e04：bbs_3mf.cpp〕。
        // 物体级 / 多零件的 0 与超出耗材数的取值由耗材解析照原版收（PartFilaments）。
        for (int o = 0; o < built.Objects.Count; o++)
        {
            ModelObject obj = built.Objects[o];
            if (obj.Parts.Count == 1 && obj.Parts[0].Settings.Any(kv => kv.Key == ExtruderSettingKey))
            {
                built.Objects[o] = obj.With([obj.Parts[0].WithSettings([.. obj.Parts[0].Settings.Where(kv => kv.Key != ExtruderSettingKey)])], obj.Settings);
            }
        }

        Dictionary<int, CustomGcodeInfo> customGcodes = ctx.Find(CustomGcodePerLayer.EntryName) is ZipEntry cgl
            ? CustomGcodePerLayer.Read(ctx.OpenGuarded(cgl), cgl.Name, ctx.MaxChars(cgl))
            : [];

        ModelFeatures features = FeatureScan.Scan(dir.Entries, parsedNames, PartNames.FoldAscii(relsPath), parts, built.Objects, profileUnusable);
        (string? explosionPlan, string? explosionPlanNotice) = splitInstances || styleA is null ? (null, null) : ExplosionPlanText(ctx);
        return new Scene(style, built.Objects, plates, report, features, built.PlateSettings, new PackageLayout(source, opt.Zip, layout))
        {
            GeneratorApplication = root.Application,
            GeneratorOrcaSlicer = root.OrcaSlicerTag,
            CustomGcodes = customGcodes,
            EmbossNotices = styleA?.Notices ?? [],
            AssembleItems = splitInstances ? [] : (IReadOnlyList<StyleAAssembleItem>?)styleA?.Assemble ?? [],
            // 独立装配模型：原文照收，读工程时重建〔Bambu Studio bbs_3mf.cpp〕。
            AssemblyModelJson = splitInstances || styleA is null ? null : ctx.Text(Session.AssemblyModel.EntryName),
            // 分组爆炸的方案：原文照收，内容由应用解读（D-UI-024 第 11 节）。
            ExplosionPlanJson = explosionPlan,
            ExplosionPlanNotice = explosionPlanNotice,
        };
    }

    /// <summary>爆炸方案条目的原文；条目超过上限（按目录里声明的大小，不读）或不是 JSON 对象时不收，回一句提示。</summary>
    private static (string? Text, string? Notice) ExplosionPlanText(Context ctx)
    {
        if (ctx.Find(Session.ExplosionPlanEntry.Name) is not ZipEntry entry || entry.IsDirectory)
        {
            return (null, null);
        }

        if (entry.UncompressedSize > Session.ExplosionPlanEntry.MaxBytes)
        {
            return (null, Session.ExplosionPlanEntry.TooLarge);
        }

        string? text = ctx.Text(Session.ExplosionPlanEntry.Name);
        return Session.ExplosionPlanEntry.Acceptable(text) ? (text, null) : (null, Session.ExplosionPlanEntry.NotAnObject);
    }

    internal static bool ForceSerial { get; set; }

    /// <summary>只供基准：并行线程数（null 取缺省）。</summary>
    internal static int? WorkersOverride { get; set; }

    /// <summary>并行读取与校验的线程数上限（最大的部件决定耗时，再多线程只增加同时占用的内存）。</summary>
#pragma warning disable RS0030 // 只决定并行读入的线程数（调度），读入结果与失败照逐个读入，不随它变化（同 PipelineRun.TryStartEarly 的口径）。
    private static int Workers => WorkersOverride ?? Math.Clamp(Environment.ProcessorCount, 1, 8);

    internal static int ReadWorkers => ForceSerial ? 1 : Workers;
#pragma warning restore RS0030

    /// <summary>
    /// 按中央目录序校验全部条目（<see cref="ZipEntryStream.Verify"/>）：各条目互不相干，并行进行，失败时抛中央目录序第一个失败条目的异常，同逐个校验在该条目停下。
    /// </summary>
    private static void VerifyAll(IPackageSource source, IReadOnlyList<ZipEntry> entries, long[] before, ZipLimits limits)
    {
        if (ForceSerial || entries.Count < 2)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                ZipEntryStream.Verify(source, entries[i], limits, before[i], IsModel(entries[i].Name));
            }

            return;
        }

        var failures = new System.Runtime.ExceptionServices.ExceptionDispatchInfo?[entries.Count];
        int[] order = BySizeDescending(entries.Count, i => entries[i].CompressedSize);
        System.Threading.Tasks.Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(order, System.Collections.Concurrent.EnumerablePartitionerOptions.NoBuffering), new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Workers }, i =>
        {
            try
            {
                ZipEntryStream.Verify(source, entries[i], limits, before[i], IsModel(entries[i].Name));
            }
#pragma warning disable CA1031 // 失败按中央目录序原样重抛（下方）
            catch (Exception e)
#pragma warning restore CA1031
            {
                failures[i] = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e);
            }
        });
        // 读入被取消（可取消的输入，D-PERF-010 第 5 期）时先抛取消：取消不是导入错误，不能被排在前面的条目错误盖掉。
        foreach (System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure in failures)
        {
            if (failure?.SourceException is OperationCanceledException)
            {
                failure.Throw();
            }
        }

        foreach (System.Runtime.ExceptionServices.ExceptionDispatchInfo? failure in failures)
        {
            failure?.Throw();
        }
    }

    private static int[] BySizeDescending(int count, Func<int, long> size)
    {
        var order = new int[count];
        for (int i = 0; i < count; i++)
        {
            order[i] = i;
        }

        Collections.StableSort.Sort(order, Comparer<int>.Create((a, b) => size(b).CompareTo(size(a))));
        return order;
    }

    /// <summary>子模型部件（经 <c>p:path</c> 定位，按首次出现的次序）逐个读入：任何拒绝在此照原样抛出。</summary>
    private static void ReadSubPartsSerial(Context ctx, ZipEntry start, ModelPart root, HashSet<string> relTargets, ImportReport report, List<ModelPart> parts,
        HashSet<string> parsedNames, ref long tris, ref long verts, ref long comps, ModelPartReader.Counter objectCounter)
    {
        foreach (string pp in ReferencedPaths(root))
        {
            string? t = Opc.Resolve(start.Name, pp);
            ZipEntry? e = t is null ? null : ctx.Find(t);
            if (e is null || !IsModel(e.Name))
            {
                throw new ImportException(MdlCodes.OpcMissing, "p:path does not resolve to a model part in the package", start.Name);
            }

            if (parsedNames.Contains(PartNames.FoldAscii(e.Name)))
            {
                continue;
            }

            parsedNames.Add(PartNames.FoldAscii(e.Name));

            if (!relTargets.Contains(PartNames.FoldAscii(e.Name)))
            {
                report.Warn(MdlCodes.WarnOpcNoRels, e.Name);
            }

            parts.Add(ModelPartReader.Read(ctx.OpenGuarded(e), e.Name, isRoot: false, ctx.MaxChars(e), report, ref tris, ref verts, ref comps, objectCounter));
        }
    }

    /// <summary>子模型部件并行读入：全部成功且累计计数不越上限时按 <see cref="ReadSubPartsSerial"/> 的次序并入，结果与逐个读入相同；有部件定位不到、读入被拒或累计越限时什么都不改、返回
    /// false，由调用方逐个重读，拒绝的码、文字与部件照原次序得出。</summary>
    private static bool TryReadSubPartsParallel(Context ctx, ZipEntry start, ModelPart root, HashSet<string> relTargets, ImportReport report, List<ModelPart> parts,
        HashSet<string> parsedNames, ref long tris, ref long verts, ref long comps, ModelPartReader.Counter objectCounter)
    {
        if (ForceSerial)
        {
            return false;
        }

        var entries = new List<ZipEntry>();
        var names = new HashSet<string>(parsedNames, StringComparer.Ordinal);
        foreach (string pp in ReferencedPaths(root))
        {
            string? t = Opc.Resolve(start.Name, pp);
            ZipEntry? e = t is null ? null : ctx.Find(t);
            if (e is null || !IsModel(e.Name))
            {
                return false;
            }

            if (names.Add(PartNames.FoldAscii(e.Name)))
            {
                entries.Add(e);
            }
        }

        if (entries.Count < 2)
        {
            return false;
        }

        var read = new (ModelPart? Part, ImportReport Report, long Tris, long Verts, long Comps, long Objects)[entries.Count];
        int failed = 0;
        int[] order = BySizeDescending(entries.Count, i => entries[i].UncompressedSize);
        System.Threading.Tasks.Parallel.ForEach(System.Collections.Concurrent.Partitioner.Create(order, System.Collections.Concurrent.EnumerablePartitionerOptions.NoBuffering), new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Workers }, (i, state) =>
        {
            ZipEntry e = entries[i];
            var local = new ImportReport();
            long t = 0, v = 0, c = 0;
            var objects = new ModelPartReader.Counter { Limit = long.MaxValue };
            try
            {
                ModelPart part = ModelPartReader.Read(ctx.OpenGuarded(e), e.Name, isRoot: false, ctx.MaxChars(e), local, ref t, ref v, ref c, objects);
                read[i] = (part, local, t, v, c, objects.Value);
            }
#pragma warning disable CA1031 // 任何失败都交给逐个重读照原次序得出
            catch (Exception)
#pragma warning restore CA1031
            {
                System.Threading.Interlocked.Exchange(ref failed, 1);
                state.Stop();
            }
        });
        if (failed != 0)
        {
            return false;
        }

        // 累计越限（逐个读时在越限处拒绝）：交给逐个重读。
        long sumTris = tris, sumVerts = verts, sumComps = comps, sumObjects = objectCounter.Value;
        foreach ((ModelPart? part, _, long t, long v, long c, long o) in read)
        {
            if (part is null)
            {
                return false;
            }

            sumTris += t;
            sumVerts += v;
            sumComps += c;
            sumObjects += o;
            if (sumTris >= int.MaxValue || sumVerts >= int.MaxValue || sumComps >= int.MaxValue || sumObjects > objectCounter.Limit)
            {
                return false;
            }
        }

        for (int i = 0; i < entries.Count; i++)
        {
            ZipEntry e = entries[i];
            parsedNames.Add(PartNames.FoldAscii(e.Name));
            if (!relTargets.Contains(PartNames.FoldAscii(e.Name)))
            {
                report.Warn(MdlCodes.WarnOpcNoRels, e.Name);
            }

            report.Append(read[i].Report);
            parts.Add(read[i].Part!);
        }

        tris = sumTris;
        verts = sumVerts;
        comps = sumComps;
        objectCounter.Value = sumObjects;
        return true;
    }

    /// <summary>
    /// 风格 B 导入：照原版 load_3mf 组物体，只读 LB-2；高度范围、层高曲线、brim 耳朵、逐层 G-code 原版此路不读，条目只原样保留；
    /// 物体已在组装时按实例拆开（原版 load_3mf 末尾整份复制），不再走第三方拆分。
    /// </summary>
    private static Scene ImportStyleB(Context ctx, IPackageSource source, ImportOptions opt, ModelPart root, List<ModelPart> parts, ZipDirectory dir,
        HashSet<string> parsedNames, string relsPath, Dictionary<int, long> prefix, ImportReport report, string? displayName)
    {
        Dictionary<int, StyleB.ObjectMeta>? config = ctx.Find(LbModelConfig) is ZipEntry lb
            ? StyleB.ReadConfig(ctx.OpenGuarded(lb), lb.Name, ctx.MaxChars(lb))
            : null;
        (List<ModelObject> objects, List<Plate> plates) = StyleB.Build(root, parts, config, displayName, report, opt);

        var layout = new List<(ZipEntry, Xml.XElem?, long)>();
        Dictionary<string, ModelPart> partIndex = PartIndex(parts);
        foreach (ZipEntry e in dir.Entries)
        {
            if (e.IsDirectory)
            {
                continue;
            }

            ModelPart? mp = partIndex.TryGetValue(PartNames.FoldAscii(e.Name), out ModelPart? found) ? found : null;
            layout.Add((e, mp?.Root, prefix[e.Index]));
        }

        var plateSettings = new Dictionary<int, IReadOnlyList<KeyValuePair<string, string>>> { [1] = [] };
        ModelFeatures features = FeatureScan.Scan(dir.Entries, parsedNames, PartNames.FoldAscii(relsPath), parts, objects, [], styleB: true);
        return new Scene(ProjectStyle.StyleB, objects, plates, report, features, plateSettings, new PackageLayout(source, opt.Zip, layout))
        {
            GeneratorApplication = root.Application,
            GeneratorOrcaSlicer = root.OrcaSlicerTag,
        };
    }

    /// <summary>本家工程判定，见 <c>PlateOrigin.IsHomeProject</c>（两处共用一个判定与版本读法）。</summary>
    internal static bool IsHomeProject(string? application, string? orcaSlicer) =>
        Pipeline.PlateOrigin.IsHomeProject(application, orcaSlicer, out _);

    /// <summary>第三方 3MF 按实例拆物体〔Snapmaker Orca 2.4.1 bbs_3mf.cpp 1942–1983；OrcaSlicer 2.5.2 bbs_3mf.cpp 2141 起，行为照原版，代码自写〕：多实例物体依次把最后一个实例移到新物体并追加在物体表末尾，直到只剩第一个实例。新物体只有按组件展开的零件（<paramref
    /// name="bare"/>）、名称 <paramref name="newName"/>、没有任何设置；盘成员随之改指新物体。</summary>
    internal static List<Plate> SplitInstances(List<ModelObject> objects, List<(string Path, int Id)> keys, List<Plate> plates, Func<int, ModelObject> bare, string newName)
    {
        var order = new int[objects.Count];
        for (int i = 0; i < order.Length; i++)
        {
            order[i] = i;
        }

        Collections.StableSort.Sort(order, Comparer<int>.Create((a, b) =>
        {
            int c = string.CompareOrdinal(keys[a].Path, keys[b].Path);
            return c != 0 ? c : keys[a].Id.CompareTo(keys[b].Id);
        }));

        var moved = new Dictionary<(int, int), (int, int)>();
        foreach (int o in order)
        {
            ModelObject obj = objects[o];
            if (obj.Instances.Count < 2)
            {
                continue;
            }

            ModelObject plain = bare(o);
            for (int i = obj.Instances.Count - 1; i >= 1; i--)
            {
                moved[(o, i)] = (objects.Count, 0);
                objects.Add(new ModelObject(obj.Id, newName, plain.Parts, [obj.Instances[i] with { Index = 0 }], []));
            }

            objects[o] = new ModelObject(obj.Id, obj.Name, obj.Parts, [obj.Instances[0]], obj.Settings, obj.HeightRanges, obj.LayerHeightProfile, obj.BrimPoints);
        }

        if (moved.Count == 0)
        {
            return plates;
        }

        var result = new List<Plate>(plates.Count);
        foreach (Plate p in plates)
        {
            var members = new List<(int, int)>(p.Members.Count);
            foreach ((int o, int i) in p.Members)
            {
                members.Add(moved.TryGetValue((o, i), out (int, int) to) ? to : (o, i));
            }

            result.Add(p with { Members = members });
        }

        return result;
    }

    private static string FileStem(string displayName) => System.IO.Path.GetFileNameWithoutExtension(displayName);

    internal static bool IsModel(string name) => name.EndsWith(".model", StringComparison.OrdinalIgnoreCase);

    private static string RelsPathFor(string part)
    {
        int slash = part.LastIndexOf('/');
        return slash < 0 ? "_rels/" + part + ".rels" : part[..(slash + 1)] + "_rels/" + part[(slash + 1)..] + ".rels";
    }

    // 按首次出现的次序；判重只查表。
    private static List<string> ReferencedPaths(ModelPart root)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (BuildItem it in root.Items)
        {
            if (it.Path is not null && seen.Add(it.Path))
            {
                list.Add(it.Path);
            }
        }

        foreach (ObjectDef o in root.Objects)
        {
            if (o.Components is null)
            {
                continue;
            }

            foreach (ComponentRef c in o.Components)
            {
                if (c.Path is not null && seen.Add(c.Path))
                {
                    list.Add(c.Path);
                }
            }
        }

        return list;
    }

    internal static ModelPart? FindPart(List<ModelPart> parts, string name)
    {
        string f = PartNames.FoldAscii(name);
        foreach (ModelPart p in parts)
        {
            if (PartNames.FoldAscii(p.Path) == f)
            {
                return p;
            }
        }

        return null;
    }

    internal static Dictionary<string, ModelPart> PartIndex(List<ModelPart> parts)
    {
        var d = new Dictionary<string, ModelPart>(StringComparer.Ordinal);
        foreach (ModelPart p in parts)
        {
            d[PartNames.FoldAscii(p.Path)] = p;
        }

        return d;
    }

    private sealed class Context(IPackageSource source, ImportOptions opt, ImportReport report, Dictionary<string, ZipEntry> byName, Dictionary<int, long> prefix)
    {
        public ImportReport Report => report;

        public ZipEntry? Find(string name) => byName.TryGetValue(PartNames.FoldAscii(name), out ZipEntry? e) ? e : null;

        public long MaxChars(ZipEntry e) => Math.Max(1, IsModel(e.Name) ? opt.Zip.ModelPartBytes : opt.Zip.EntryBytes);

        public ZipEntryStream Open(ZipEntry e) => new(source, e, opt.Zip, prefix[e.Index], IsModel(e.Name));

        public XmlGuardStream OpenGuarded(ZipEntry e) => new(Open(e), e.Name, opt.Xml);

        /// <summary>条目的 UTF-8 文本（去掉开头的 BOM）；没有该条目或为空时 null。</summary>
        public string? Text(string name)
        {
            if (EmbossFile(name) is not { } entry || entry.Bytes.Length == 0)
            {
                return null;
            }

            ZipEntryStream.ReserveText(entry.Bytes.Length);

            string text = System.Text.Encoding.UTF8.GetString(entry.Bytes);
            return text.StartsWith((char)0xFEFF) ? text[1..] : text;
        }

        /// <summary>浮雕 shape 的 <c>filepath3mf</c> 指向的包内条目：名字（包内原样）与字节；没有该条目时 null。</summary>
        public (string Name, byte[] Bytes)? EmbossFile(string name)
        {
            if (Find(name) is not ZipEntry e || e.IsDirectory)
            {
                return null;
            }

            using ZipEntryStream s = Open(e);
            return (e.Name, s.ReadAllBytes());
        }
    }
}
