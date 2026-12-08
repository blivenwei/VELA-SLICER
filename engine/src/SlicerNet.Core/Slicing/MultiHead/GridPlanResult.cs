using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Slicing.MultiHead;

/// <summary>规划结果的身份：规范字节的 SHA-256（小写十六进制）。只在作业内比较，不跨作业复用。</summary>
public sealed record PlanIdentity(string Hex)
{
    internal static PlanIdentity Of(Action<CanonicalWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        write(new CanonicalWriter(buffer));
        return new PlanIdentity(Convert.ToHexStringLower(SHA256.HashData(buffer.WrittenSpan)));
    }
}

/// <summary>P2 冻结的基础网格规划：P2 调用 <see cref="GridLayerPlanner.Plan"/> 一次产出本结果，P3 经数据边读取，不再读层高配置键、不重做基础网格规划。
/// 含规划所用有效值快照 <see cref="Input"/>、规划 <see cref="Plan"/>、每个物体用到的物理头 <see cref="ObjectHeads"/>（P2 由 P0 / P1 的映射求出）
/// 与基础结果身份 <see cref="Identity"/>（见 <see cref="ComputeIdentity"/>）。</summary>
public sealed class GridPlanResult
{
    /// <summary>算法版本：规划器或身份的字节格式改动时加一，旧结果随之失配。</summary>
    public const string AlgorithmVersion = "S-MT-001 v0.5j grid 2";   // grid 2：全部头与外墙线宽进身份

    private GridPlanResult(GridPlanInput input, GridPlan plan, IReadOnlyList<IReadOnlyList<int>> objectHeads, PlanIdentity identity)
    {
        Input = input;
        Plan = plan;
        ObjectHeads = objectHeads;
        Identity = identity;
    }

    public GridPlanInput Input { get; }

    public GridPlan Plan { get; }

    /// <summary>有区域组的物体按序号排列，各自的头集合（升序）。</summary>
    public IReadOnlyList<IReadOnlyList<int>> ObjectHeads { get; }

    public PlanIdentity Identity { get; }

    /// <summary>P2：由规划输入（每个（物体，头）一组）求一次规划并冻结。<paramref name="objects"/> 为本作业的对象表（高度范围进身份；单元测试可为 null）。</summary>
    public static GridPlanResult Create(GridPlanInput input, ObjectTable? objects)
    {
        ArgumentNullException.ThrowIfNull(input);
        GridPlan plan = GridLayerPlanner.Plan(input);
        ObjectLayerInput[] used = [.. PlannedObjects(input)];
        IReadOnlyList<IReadOnlyList<int>> heads = [.. used.Select(o => (IReadOnlyList<int>)[.. o.Groups.Select(g => g.Head).Distinct().Order()])];
        return new GridPlanResult(input, plan, heads, ComputeIdentity(input, [.. used.Select(o => o.Index.Value)], heads, plan.Enabled, objects));
    }

    /// <summary>基础结果身份 <c>GridPlanIdentity</c>：对有效配置值快照、区域组稳定键、头映射结果、高度范围（各实例 Z_top）、启用状态、设备能力（各头 nozzle_diameter）
    /// 与 <see cref="AlgorithmVersion"/> 求规范字节哈希。P3 用 P2 的快照与头集合、本作业的对象表重算并与 P2 的身份比较（头集合与 P3 区域组的关系另由包含断言核对，
    /// 见 <see cref="ForP3Groups"/>）。</summary>
    public static PlanIdentity ComputeIdentity(GridPlanInput input, IReadOnlyList<int> objectIndices, IReadOnlyList<IReadOnlyList<int>> objectHeads, bool enabled, ObjectTable? objects)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(objectIndices);
        ArgumentNullException.ThrowIfNull(objectHeads);
        return PlanIdentity.Of(w =>
        {
            w.WriteString(AlgorithmVersion);
            w.WriteBool(enabled);
            w.WriteInt64(input.LayerNm);
            w.WriteInt64(input.FirstLayerNm);
            w.WriteBool(input.Exact);
            w.WriteBool(input.TowerEnabled);
            w.WriteCount(input.UsedHeads.Count);
            foreach (HeadLayerInput h in input.UsedHeads.OrderBy(h => h.Head))
            {
                w.WriteInt32(h.Head);
                w.WriteInt64(h.PreferredNm);
                w.WriteInt64(h.NozzleNm);
                w.WriteBool(h.MinLayerNm.HasValue);
                w.WriteInt64(h.MinLayerNm ?? 0);
                w.WriteInt64(h.MaxLayerNm);
            }

            IReadOnlyList<HeadLayerInput> all = input.AllHeads ?? [];
            w.WriteCount(all.Count);
            foreach (HeadLayerInput h in all.OrderBy(h => h.Head))
            {
                w.WriteInt32(h.Head);
                w.WriteInt64(h.PreferredNm);
                w.WriteInt64(h.NozzleNm);
                w.WriteBool(h.MinLayerNm.HasValue);
                w.WriteInt64(h.MinLayerNm ?? 0);
                w.WriteInt64(h.MaxLayerNm);
            }

            w.WriteCount(objectIndices.Count);
            for (int i = 0; i < objectIndices.Count; i++)
            {
                w.WriteInt32(objectIndices[i]);
                ObjectLayerInput? o = input.Objects.FirstOrDefault(x => x.Index.Value == objectIndices[i]);
                w.WriteBool(o?.LayerOverrideNm is not null);
                w.WriteInt64(o?.LayerOverrideNm ?? 0);
                w.WriteCount(objectHeads[i].Count);
                foreach (int h in objectHeads[i])
                {
                    w.WriteInt32(h);
                }

                // 断段用的外墙线宽按组写入。
                IReadOnlyList<GroupLayerInput> gs = o?.Groups ?? [];
                w.WriteCount(gs.Count);
                foreach (GroupLayerInput g in gs)
                {
                    w.WriteInt32(g.Head);
                    long outer = 0;
                    foreach ((string key, long width) in g.LineWidths)
                    {
                        if (key == "outer_wall_line_width")
                        {
                            outer = width;
                        }
                    }

                    w.WriteInt64(outer);
                }
            }

            w.WriteBool(objects is not null);
            if (objects is not null)
            {
                w.WriteCount(objects.Objects.Length);
                foreach (ObjectInfo o in objects.Objects)
                {
                    w.WriteInt32(o.Index.Value);
                    w.WriteCount(o.Instances.Length);
                    foreach (ObjectInstanceInfo inst in o.Instances)
                    {
                        w.WriteInt32(inst.Instance.Value);
                        w.WriteBool(inst.HeightNm.HasValue);
                        w.WriteInt64(inst.HeightNm ?? 0);
                    }
                }
            }
        });
    }

    /// <summary>
    /// P3：把 P2 按（物体，头）求出的规划换成按 P3 区域组键（物体，实例，逻辑耗材）的规划，不重做规划。
    /// 头集合断言为包含：P3 每个物体的头集合 ⊆ P2 规划所用的头集合 <see cref="ObjectHeads"/>（H_used 按"可能用到"静态计入，可以多于 P3 实际建组的头，所以不能断言相等）；
    /// P3 用到规划之外的头或 P2 没有规划的物体，为内部错误。
    /// 身份：头集合取 P2 的值，P3 用 P2 的快照与头集合、本作业的对象表重算，与 <see cref="Identity"/> 比较；不用 P3 自己的头集合重算，因为它可以是 P2 的真子集，必然失配。
    /// 不一致为内部错误（P3 阶段级失败，退出码 70）。
    /// </summary>
    internal GridPlan ForP3Groups(IReadOnlyList<MultiHeadObject> p3Objects, ObjectTable? objects)
    {
        ArgumentNullException.ThrowIfNull(p3Objects);
        int[] p2Indices = [.. ObjectIndicesOfP2()];
        foreach (MultiHeadObject o in p3Objects)
        {
            int i = Array.IndexOf(p2Indices, o.Index.Value);
            if (i < 0)
            {
                throw new InvalidOperationException("internal error: object " + o.Index.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) + " has region groups in P3 but no P2 grid plan (R-0080 C-11)");
            }

            int[] p3Heads = [.. o.Groups.Select(g => g.Head).Distinct().Order()];
            if (!p3Heads.All(h => ObjectHeads[i].Contains(h)))
            {
                throw new InvalidOperationException("internal error: object " + o.Index.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    + " uses heads {" + string.Join(",", p3Heads) + "} in P3, not a subset of {" + string.Join(",", ObjectHeads[i]) + "} in P2 (R-0080 C-11)");
            }
        }

        if (ComputeIdentity(Input, p2Indices, ObjectHeads, Plan.Enabled, objects) != Identity)
        {
            throw new InvalidOperationException("internal error: GridPlanIdentity does not match this job's inputs (ADR-040 D13.1)");
        }

        var translated = new List<ObjectGridPlan>();
        foreach (MultiHeadObject o in p3Objects.OrderBy(o => o.Index.Value))
        {
            ObjectGridPlan p2 = Plan.Objects.Single(x => x.Index == o.Index);
            var groups = new List<GroupGridPlan>();
            foreach (MultiHeadGroup g in o.Groups)
            {
                GroupGridPlan source = p2.Groups.FirstOrDefault(x => x.Head == g.Head)
                    ?? throw new InvalidOperationException("internal error: no multiple planned for head " + g.Head.ToString(System.Globalization.CultureInfo.InvariantCulture) + " in the P2 grid plan (R-0080 C-11)");
                groups.Add(source with { Key = g.Key });
            }

            translated.Add(new ObjectGridPlan(o.Index, p2.GridNm, groups));
        }

        return new GridPlan(Plan.Mode, Plan.GridNm, Plan.Effective, Plan.Rounded, Plan.Pinned, translated, Plan.Issues, Plan.TowerLimitNm) { AllEffective = Plan.AllEffective, HeadInputs = Plan.HeadInputs };
    }

    private IEnumerable<int> ObjectIndicesOfP2() => PlannedObjects(Input).Select(o => o.Index.Value);

    /// <summary>有区域组的物体（P3 只为有可打印零件的物体建组），按物体序号升序。</summary>
    private static IEnumerable<ObjectLayerInput> PlannedObjects(GridPlanInput input) => input.Objects.Where(o => o.Groups.Count > 0).OrderBy(o => o.Index.Value);
}

/// <summary>几何成段结果的身份 <c>SegmentPlanIdentity</c>：（<c>GridPlanIdentity</c>，各（物体，组）逐细层非空位图的规范字节，存在性算法版本）的哈希。
/// Z 包围盒、内部负体积或断层不同的两件，位图不同，身份不同。</summary>
public static class SegmentPlanIdentity
{
    /// <summary>存在性算法版本：非空判定口径（负体积减除之后、材料归属之前）改动时加一。</summary>
    public const string ExistenceVersion = "S-MT-001 3.3.3 nonempty 1";

    /// <summary>
    /// 位图按组的合并序给出；N = 1 的组不预切，位图为空（只写长度 0）。<paramref name="customFine"/> 为 C 类物体各组的细层顶：
    /// 非空时追加写入，免得与均匀细网格的成段身份相撞；为空时不写。
    /// </summary>
    public static PlanIdentity Compute(PlanIdentity grid, IReadOnlyList<(RegionGroupKey Key, bool[] NonEmpty)> groups, IReadOnlyList<(RegionGroupKey Key, long[] Tops)>? customFine = null)
    {
        ArgumentNullException.ThrowIfNull(grid);
        ArgumentNullException.ThrowIfNull(groups);
        return PlanIdentity.Of(w =>
        {
            w.WriteString(ExistenceVersion);
            w.WriteString(grid.Hex);
            w.WriteCount(groups.Count);
            foreach ((RegionGroupKey key, bool[] bits) in groups)
            {
                w.WriteInt32(key.ObjectIndex.Value);
                w.WriteInt32(key.Instance.Value);
                w.WriteInt32(key.Filament.Value);
                w.WriteCount(bits.Length);
                foreach (bool b in bits)
                {
                    w.WriteBool(b);
                }
            }

            if (customFine is { Count: > 0 })
            {
                w.WriteString("D-MHV-001 custom fine tops 1");
                w.WriteCount(customFine.Count);
                foreach ((RegionGroupKey key, long[] tops) in customFine)
                {
                    w.WriteInt32(key.ObjectIndex.Value);
                    w.WriteInt32(key.Instance.Value);
                    w.WriteInt32(key.Filament.Value);
                    w.WriteCount(tops.Length);
                    foreach (long t in tops)
                    {
                        w.WriteInt64(t);
                    }
                }
            }
        });
    }
}
