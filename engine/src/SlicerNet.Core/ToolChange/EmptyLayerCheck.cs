using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Config;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Pipeline;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.ToolChange;

/// <summary>
/// 空层与首层为空：照原版写出前收集各物体打印层时的两项拒切〔Lix GCode.cpp collect_layers_to_print〕。
/// 原版对每个物体按 print_z 合并物体层与支撑层，有挤出的层若高于"上一个有挤出层的 print_z + 本层层厚 + 支撑间隙"（再加 2ε），记一段空层，
/// 有空层即发 CRITICAL 警告（SlicingEmptyGcodeLayers）：原版界面只出"严重警告"、照常出 G-code 可打印〔官方 2.4.1 GCode.cpp 1915–1945、Plater.cpp 15154–15157〕，
/// 命令行不带 no_check 时才以 CLI_SLICING_ERROR 退出〔Snapmaker_Orca.cpp 5160–5168〕；开头只有截面、没有挤出的层（太窄出不了线）跳过，跳过后第一层仍没有挤出
/// （截面为空，或只有空的支撑层）即 SlicingError 拒切〔GCode.cpp 1915–1930〕。
/// 本引擎：空层照原版界面发 <c>W-SLC-EMPTY-LAYERS</c>（每物体一条，切片后校验已为同一物体发过的不再发）后照常出件（D-OPM-001 0.2、D-FIX-006）；首层为空判 R1。
/// </summary>
/// <remarks>
/// 逐实例判（原版按 PrintObject 判，不同变换的实例是不同的 PrintObject）。与原版的差别：支撑层按
/// "该实例最低与最高有支撑路径的层之间"认定（原版的支撑层自下而上连续生成，中间没有挤出的空支撑层也算），只影响取 <c>support_bottom_z_distance</c>
/// 还是 <c>support_top_z_distance</c>；筏层判不支持（RAFT），不实现筏的间隙。
/// </remarks>
internal static class EmptyLayerCheck
{
    /// <summary>原版 EPSILON（1e-4 mm）的两倍。</summary>
    private const long TwoEpsilonNm = 200;

    public const string EmptyLayersCode = "EMPTY_LAYERS";

    public const string EmptyFirstLayerCode = "EMPTY_FIRST_LAYER";

    /// <summary>
    /// 逐实例判定。首层为空抛 R1（<c>EMPTY_FIRST_LAYER</c>）；空层返回场景警告 <c>W-SLC-EMPTY-LAYERS</c>（每物体一条，取编号最小的有空层的实例），
    /// <paramref name="earlier"/> 中已有同一物体的空层警告（切片后校验按截面发出）时不再发。
    /// </summary>
    public static List<SceneIssue> Run(LayerPlan plan, OutputLayerPlan output, LayerToolpaths[] layers, UnitSlot<SliceUnitResult>[] regions, ObjectTable objects,
        ConfigView global, IReadOnlyDictionary<int, ConfigView>? objectViews, IReadOnlyList<SceneIssue>? earlier = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(layers);
        ArgumentNullException.ThrowIfNull(regions);
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(global);

        var instances = new HashSet<(int, int)>();
        for (int r = 0; r < plan.GroupCount; r++)
        {
            RegionGroupKey k = plan.GroupKey(new RegionGroupId(r));
            instances.Add((k.ObjectIndex.Value, k.Instance.Value));
        }

        var reasons = new List<SupportReason>();
        var warnings = new List<SceneIssue>();
        var warned = new HashSet<int>();
        foreach (SceneIssue e in earlier ?? [])
        {
            if (e.RuleOrder == Pipeline.Stages.PostSliceStage.RuleEmptyLayers)
            {
                warned.Add(e.ObjectOrder);
            }
        }

        foreach ((int o, int inst) in Sorted(instances))
        {
            ConfigView view = objectViews is not null && objectViews.TryGetValue(o, out ConfigView? v) ? v : global;
            double lh = Mm(view.GetLengthNm("layer_height"), "layer_height");
            double top = Mm(view.GetLengthNm("support_top_z_distance"), "support_top_z_distance");
            double bottom = Mm(view.GetLengthNm("support_bottom_z_distance"), "support_bottom_z_distance");
            bottom = bottom == 0 ? top : bottom;
            // 有机树的实际间隙按层高取整（原版不论支撑层高是否独立都取整）。
            long topCd = (long)Math.Floor((Math.Ceiling(top / lh) * lh * 1e6) + 0.5);
            long bottomCd = (long)Math.Floor((Math.Ceiling(bottom / lh) * lh * 1e6) + 0.5);

            List<Entry> entries = Collect(plan, output, layers, regions, new ObjectRef(new ObjectIndex(o), new InstanceIndex(inst)));
            string name = objects[new ObjectIndex(o)].Name + string.Create(CultureInfo.InvariantCulture, $" (instance {inst})");
            if (JudgeReason(entries, topCd, bottomCd, name) is SupportReason reason)
            {
                if (reason.Code == EmptyFirstLayerCode)
                {
                    reasons.Add(reason);
                }
                else if (warned.Add(o))
                {
                    // 原版界面：严重警告，照常出件（不比原版严，负责人 2026-12-16）。
                    string objectName = objects[new ObjectIndex(o)].Name;
                    warnings.Add(new SceneIssue(o, Pipeline.Stages.PostSliceStage.RuleEmptyLayers,
                        Messages.MessageTable.Text("W-SLC-EMPTY-LAYERS", Messages.MessageArg.List("ranges", RangeArgs(Ranges(entries, topCd, bottomCd))), ("object", objectName)), null, objectName));
                }
            }
        }

        if (reasons.Count > 0)
        {
            throw PipelineFailureException.Unsupported(ToolchangePlanStage.UnsupportedErrorCode, reasons);
        }

        return warnings;
    }

    /// <summary>
    /// 一个物体的判定：首层为空优先（原版先抛 SlicingError），否则列出空层区间（原版最多列 5 段）。没有问题返回 null。
    /// </summary>
    internal static string? Judge(List<Entry> entries, long topCdNm, long bottomCdNm, string name, out string? code)
    {
        SupportReason? reason = JudgeReason(entries, topCdNm, bottomCdNm, name);
        code = reason?.Code;
        return reason?.Message;
    }

    /// <summary>同 <see cref="Judge"/>，返回原因（消息号为判定行 <c>EMPTY_FIRST_LAYER</c> / <c>EMPTY_LAYERS</c>，值为物体名）。</summary>
    internal static SupportReason? JudgeReason(List<Entry> entries, long topCdNm, long bottomCdNm, string name)
    {
        List<(long From, long To)> ranges = Ranges(entries, topCdNm, bottomCdNm);

        // 开头太窄出不了线的层（有截面、没有挤出）跳过；跳过后第一层仍没有挤出即首层为空。
        int first = 0;
        while (first < entries.Count && !entries[first].HasExtrusions && entries[first].HasSlices)
        {
            first++;
        }

        if (first >= entries.Count || !entries[first].HasExtrusions)
        {
            return SupportReason.Of("dynamic", EmptyFirstLayerCode, name, EmptyFirstLayerCode);
        }

        if (ranges.Count == 0)
        {
            return null;
        }

        return SupportReason.Of("dynamic", EmptyLayersCode, name, EmptyLayersCode, Messages.MessageArg.List("ranges", RangeArgs(ranges)));
    }

    /// <summary>空层区间：有挤出的层高于"上一挤出层 print_z + 层厚 + 支撑间隙"再加 2ε 时记一段〔官方 2.4.1 GCode.cpp 1840、1880–1911〕。</summary>
    private static List<(long From, long To)> Ranges(List<Entry> entries, long topCdNm, long bottomCdNm)
    {
        var ranges = new List<(long From, long To)>();
        long? last = null;
        foreach (Entry e in entries)
        {
            if (e.ObjectExtrusions || e.Support)
            {
                long extra = e.Support ? bottomCdNm : topCdNm;
                long maximal = (last ?? 0) + e.SpanNm + Math.Max(0, extra);
                if (e.HasExtrusions && e.PrintZNm > maximal + TwoEpsilonNm)
                {
                    ranges.Add((last ?? 0, e.PrintZNm));
                }
            }

            if (e.HasExtrusions)
            {
                last = e.PrintZNm;
            }
        }

        return ranges;
    }

    // 组合消息：原版每段区间一句（只渲染前 5 段），再接物体一行与提示句。
    private static List<Messages.MessageArg[]> RangeArgs(List<(long From, long To)> ranges)
    {
        var items = new List<Messages.MessageArg[]>(ranges.Count);
        foreach ((long from, long to) in ranges)
        {
            items.Add([("from", string.Create(CultureInfo.InvariantCulture, $"{from / 1e6:0.###}")), ("to", string.Create(CultureInfo.InvariantCulture, $"{to / 1e6:0.###}"))]);
        }

        return items;
    }

    /// <summary>该实例按输出层顺序的打印层：本层有它的单元即一项（输出层 print_z 升序，同一 print_z 的物体层与支撑层自然合并）。</summary>
    private static List<Entry> Collect(LayerPlan plan, OutputLayerPlan output, LayerToolpaths[] layers, UnitSlot<SliceUnitResult>[] regions, ObjectRef who)
    {
        var entries = new List<Entry>();
        for (int j = 0; j < output.Count; j++)
        {
            OutputLayer layer = output[j];
            bool present = false, slices = false;
            long span = 0;
            foreach (UnitRef u in layer.Units)
            {
                RegionGroupKey k = plan.GroupKey(u.Group);
                if (k.ObjectIndex != who.ObjectIndex || k.Instance != who.Instance)
                {
                    continue;
                }

                present = true;
                span = Math.Max(span, plan.LayerSet(u.Group)[u.GroupLayer].ThicknessNm);
                SliceUnitResult? unit = regions[plan.Slot(u.Group, u.GroupLayer)].Value;
                foreach (LayerRegion lr in unit is null ? [] : unit.Regions)
                {
                    span = Math.Max(span, lr.Descriptor.WallRun?.HeightNm ?? 0); // 只合墙段高（原版 wall_combined_height）
                }

                slices |= !(unit?.NotOutput ?? true);
            }

            bool objectPaths = false, supportPaths = false;
            foreach (ToolBlock b in layers[j].Blocks)
            {
                foreach (PathSegment s in b.Segments)
                {
                    Classify(s, who, ref objectPaths, ref supportPaths);
                }
            }

            // Local-Z 子层路径（P7 裁出、不在块里）也是本层的物体挤出：原版在 G-code 生成前按物体层判空层，Local-Z 裁分不影响判定。
            if (layers[j].LocalZPasses is { } passes)
            {
                foreach (LocalZPass pass in passes)
                {
                    foreach ((FilamentId _, ToolId _, IReadOnlyList<PathSegment> segs) in pass.ByFilament)
                    {
                        foreach (PathSegment s in segs)
                        {
                            Classify(s, who, ref objectPaths, ref supportPaths);
                        }
                    }
                }
            }

            if (present || supportPaths)
            {
                entries.Add(new Entry(layer.ZNm, span > 0 ? span : layer.ThicknessNm, slices, objectPaths, supportPaths, supportPaths));
            }
        }

        // 支撑层：最低与最高有支撑路径的层之间都算（原版支撑层连续，空支撑层也算支撑层）。
        int lo = entries.FindIndex(e => e.SupportPaths), hi = entries.FindLastIndex(e => e.SupportPaths);
        for (int i = lo; lo >= 0 && i <= hi; i++)
        {
            entries[i] = entries[i] with { Support = true };
        }

        return entries;
    }

    private static void Classify(PathSegment s, ObjectRef who, ref bool objectPaths, ref bool supportPaths)
    {
        if (s.Owner != who)
        {
            return;
        }

        foreach (ExtrusionPath p in s.Paths)
        {
            if (p.Role is ExtrusionRole.Support or ExtrusionRole.SupportInterface or ExtrusionRole.SupportTransition)
            {
                supportPaths = true;
            }
            else if (p.Role is not (ExtrusionRole.Skirt or ExtrusionRole.Brim or ExtrusionRole.PrimeTower or ExtrusionRole.Custom))
            {
                objectPaths = true;
            }
        }
    }

    private static List<(int Object, int Instance)> Sorted(HashSet<(int, int)> instances)
    {
        var list = new List<(int, int)>(instances);

        Collections.StableSort.Sort(list, Comparer<(int, int)>.Default);
        return list;
    }

    private static double Mm(ConfigRead<long> r, string key) =>
        r.IsOk ? r.Value / 1e6 : throw new InvalidOperationException("internal error: P7t could not read " + key + " for the empty-layer check (" + r.Status.ToString() + ")");

    /// <summary>一个打印层：print_z、层厚（同一层多个区域组取最大，对应原版的合并墙高）、有无截面、有无物体挤出、是否支撑层、有无支撑挤出。</summary>
    internal readonly record struct Entry(long PrintZNm, long SpanNm, bool HasSlices, bool ObjectExtrusions, bool Support, bool SupportPaths)
    {
        public bool HasExtrusions => ObjectExtrusions || SupportPaths;
    }
}
