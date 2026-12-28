using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Mdl;
using SlicerNet.Core.Mesh;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Slicing;

/// <summary>
/// 对象标签编号（按盘派生的序号，照原版）：原版按 PrintObject 编号，一个物体的可打印实例按"去掉 XY 平移后的变换"分组，每组一个 PrintObject，组按变换的列主序 16 元逐个比较升序排列；
/// `_id_` 为 PrintObject 在全部物体中的序号，`_copy_` 为实例在组内序号（保持实例次序）；printable = 0 的实例不进任何组，物体没有可打印实例时不占序号〔照 Lix PrintApply.cpp、RC1 GCode.cpp〕。
/// 只用于 EXCLUDE_OBJECT 名字、DEFINE 次序与 <c>; printing object</c> 注释，不改流水线内部序号。
/// </summary>
public sealed class ExcludeLabels
{
    private readonly Dictionary<(int Obj, int Inst), (int Id, int Copy)> _labels;
    private readonly (ObjectIndex Obj, InstanceIndex Inst)[] _order;

    private ExcludeLabels(Dictionary<(int, int), (int, int)> labels, (ObjectIndex, InstanceIndex)[] order)
    {
        _labels = labels;
        _order = order;
    }

    public ReadOnlySpan<(ObjectIndex Obj, InstanceIndex Inst)> Order => _order;

    internal bool SameAs(ExcludeLabels other) => Order.SequenceEqual(other.Order) && Pipeline.SliceBase.Pairs(_labels, other._labels, static (a, b) => a == b);

    public bool TryGet(ObjectIndex obj, InstanceIndex inst, out int id, out int copy)
    {
        if (_labels.TryGetValue((obj.Value, inst.Value), out (int Id, int Copy) l))
        {
            (id, copy) = l;
            return true;
        }

        id = copy = -1;
        return false;
    }

    /// <summary>按场景的物体与构建项变换求标签（物体序 = 场景物体序，与对象表一致）。</summary>
    public static ExcludeLabels FromScene(Scene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        var labels = new Dictionary<(int, int), (int, int)>();
        var order = new List<(ObjectIndex, InstanceIndex)>();
        int nextId = 0;
        for (int o = 0; o < scene.Objects.Count; o++)
        {
            var groups = new List<(double[] Key, List<int> Instances)>();
            IReadOnlyList<Instance> instances = scene.Objects[o].Instances;
            for (int i = 0; i < instances.Count; i++)
            {
                if (!instances[i].Printable)
                {
                    continue;
                }

                double[] key = TrafoKey(instances[i].Transform);
                List<int>? members = null;
                foreach ((double[] k, List<int> list) in groups)
                {
                    if (Compare(k, key) == 0)
                    {
                        members = list;
                        break;
                    }
                }

                if (members is null)
                {
                    groups.Add((key, members = []));
                }

                members.Add(i);
            }

            (double[] Key, List<int> Instances)[] sorted = [.. groups];
            StableSort.Sort(sorted, Comparer<(double[] Key, List<int> Instances)>.Create(static (a, b) => Compare(a.Key, b.Key)));
            foreach ((double[] _, List<int> members) in sorted)
            {
                for (int c = 0; c < members.Count; c++)
                {
                    labels[(o, members[c])] = (nextId, c);
                    order.Add((new ObjectIndex(o), new InstanceIndex(members[c])));
                }

                nextId++;
            }
        }

        return new ExcludeLabels(labels, [.. order]);
    }

    /// <summary>
    /// 原版 Transform3d 的列主序 16 元、XY 平移置 0。3MF 的 ST_Matrix3D 为行向量写法，原版线性部分 A(r, c) = M(c, r)，列主序依次为 M00 M01 M02 0 M10 M11 M12 0 M20 M21
    /// M22 0 0 0 M32 1。
    /// 原版对全部实例乘同一个收缩补偿缩放，不改变组的相等与次序，这里不乘。混色层高改写（<see cref="MixedLayerHeights"/>）按同一键分 PrintObject。
    /// </summary>
    internal static double[] TrafoKey(AffineRaw m) =>
        [m.M00, m.M01, m.M02, 0, m.M10, m.M11, m.M12, 0, m.M20, m.M21, m.M22, 0, 0, 0, m.M32, 1];

    // transform3d_lower：逐元素 < / >，相等看下一元（NaN 不会出现：放置阶段已拒非有限变换）。
    internal static int Compare(double[] a, double[] b)
    {
        for (int k = 0; k < a.Length; k++)
        {
            if (a[k] < b[k])
            {
                return -1;
            }

            if (a[k] > b[k])
            {
                return 1;
            }
        }

        return 0;
    }
}
