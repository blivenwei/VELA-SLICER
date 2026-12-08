using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;

namespace SlicerNet.Core.Session;

/// <summary>工程快照的计费（照 RC2 <c>project_snapshot_charge</c>）：从 1 MiB 起算，逐项加 <c>count × stride</c>，任何一步越过单个上限 256 MiB 即失败。规则照原版：数组载荷 ×4 +
/// 256，文本 长度×8 + 128，容器每项 (sizeof(值)×4 + 128) + 256，配置每键 键文本 + 512 + 值文本，网格顶点与三角形 ×4、另加 顶点数×sizeof(Point)×8，涂色位流 ÷8 ×4。原版计的
/// PresetBundle、vendor 与盘私有数据本库不计；对象、部件、实例的结构体大小取本库定值。</summary>
public static class ProjectSnapshotCharge
{
    /// <summary>原版 <c>snapshot_item_budget</c>（单个快照 / 候选）。</summary>
    public const ulong ItemBudget = 256UL * 1024 * 1024;

    /// <summary>原版 <c>snapshot_global_budget</c>（全部快照 / 全部候选）。</summary>
    public const ulong GlobalBudget = 512UL * 1024 * 1024;

    // 原版 sizeof(ModelObject) 等取 MSVC x64 的结构体大小；本库没有同一结构，取定值。
    private const ulong ObjectBytes = 1024, VolumeBytes = 1024, InstanceBytes = 512, PlateBytes = 1024, PointerBytes = 8;

    /// <summary>算 <paramref name="state"/> 的计费；越过单个上限时返回 null，<paramref name="message"/> 为原版文本。</summary>
    public static ulong? Compute(DocumentState state, ProjectFacts facts, out string? message)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(facts);
        var b = new Budget();
        try
        {
            b.Config(facts.GlobalConfig);
            b.Text(facts.SourcePath);
            b.Text(facts.ProjectUuid);
            b.Nodes(state.Plates.Length, PlateBytes);
            foreach (DocumentPlate p in state.Plates)
            {
                b.Add(1, PlateBytes * 4);
                b.Text(p.Name);
                b.Config(p.Config);
                b.Pod(p.Members?.Length ?? 0, 16);
            }

            b.Nodes(state.Objects.Length, PointerBytes);
            foreach (DocumentObject o in state.Objects)
            {
                b.Add(1, ObjectBytes * 4);
                b.Text(o.Name);
                b.Config(o.Config);
                b.Nodes(o.Instances.Length, PointerBytes);
                b.Add((ulong)o.Instances.Length, InstanceBytes * 4);
                b.Pod(o.LayerHeightProfile.Length, sizeof(double));
                b.Nodes(o.Volumes.Length, PointerBytes);
                foreach (DocumentVolume v in o.Volumes)
                {
                    b.Add(1, VolumeBytes * 4);
                    b.Text(v.Name);
                    b.Config(v.Config);
                    b.Pod(v.Mesh.VertexCount, 12);
                    b.Pod(v.Mesh.TriangleCount, 12);
                    b.Add((ulong)v.Mesh.VertexCount, 8 * 8);
                    b.Facets(v.PaintColor);
                    foreach (KeyValuePair<string, ImmutableArray<string?>> other in v.OtherPaint)
                    {
                        b.Facets(other.Value);
                    }

                    if (v.Emboss is { } e)
                    {
                        // 透传的浮雕元素原文与 SVG 条目。
                        foreach (string element in e.Elements)
                        {
                            b.Text(element);
                        }

                        foreach (EmbossFile f in e.Files)
                        {
                            b.Text(f.Path);
                            b.Pod(f.Bytes.Length, 1);
                        }
                    }

                    b.Facets(v.BasePaintColor);
                }

                Decals(b, o);
            }

            // 读入时脱钩的贴花条目原字节。
            foreach (DetachedDecalEntry d in state.DetachedDecalEntries)
            {
                b.Pod(d.Bytes.Length, 1);
            }

            message = null;
            return b.Charge;
        }
        catch (BudgetExceeded x)
        {
            message = x.Message;
            return null;
        }
    }

    /// <summary>贴花与清单的计费（本库新增项，按同一套规则）：来源文本（SVG 原文 / 文字）与排版参数、编译后的多边形（每点 16 字节）、参数、清单的哈希与消息、LastGood 每项（结构体按部件定值）及其文本。</summary>
    private static void Decals(Budget b, DocumentObject o)
    {
        b.Config(o.OpaqueMetadata); // 透传的对象级元数据
        b.Nodes(o.Decals.Length, PointerBytes);
        foreach (DocumentDecal d in o.Decals)
        {
            b.Add(1, VolumeBytes * 4);
            b.Text(d.Source.Content);
            b.Text(d.Source.FontFile);
            b.Text(d.Source.FontSha256);
            b.Config(d.Source.Layout);
            b.Config(d.Params);
            foreach (DecalGroup g in d.Groups)
            {
                b.Text(g.Effect);
                foreach (DecalPolygon p in g.Polygons)
                {
                    b.Pod(p.Contour.Length, 16);
                    foreach (ImmutableArray<SlicerNet.Core.Geo.Point2> h in p.Holes)
                    {
                        b.Pod(h.Length, 16);
                    }
                }
            }
        }

        if (o.Manifest is { } m)
        {
            b.Add(1, ObjectBytes);
            b.Text(m.InputHash);
            b.Text(m.Message);
            if (m.LastGood is { } last)
            {
                b.Text(last.InputHash);
                b.Nodes(last.Parts.Length, VolumeBytes);
                foreach (DerivedPartEntry e in last.Parts)
                {
                    b.Text(e.Name);
                    b.Text(e.Matrix);
                    b.Text(e.Mesh);
                    b.Text(e.Paint);
                    b.Text(e.OtherPaint);
                }

                b.Nodes(last.Paint.Length, 128);
            }
        }
    }

    private sealed class BudgetExceeded(string message) : Exception(message);

    private sealed class Budget
    {
        public ulong Charge { get; private set; } = 1024 * 1024;

        // 原版 add：stride 为 0、count×stride 越过上限或加上后越过上限时抛。
        public void Add(ulong count, ulong stride = 1)
        {
            if (stride == 0 || count > ItemBudget / stride || Charge > ItemBudget - count * stride)
            {
                throw new BudgetExceeded(string.Create(CultureInfo.InvariantCulture,
                    $"Project snapshot charged-memory budget exceeded: root current={Charge} count={count} stride={stride}"));
            }

            Charge += count * stride;
        }

        public void Text(string? s)
        {
            Add((ulong)(s?.Length ?? 0), 8);
            Add(128);
        }

        public void Nodes(int count, ulong valueBytes)
        {
            Add((ulong)count, (valueBytes * 4) + 128);
            Add(256);
        }

        public void Pod(int count, ulong valueBytes)
        {
            Add((ulong)count, valueBytes * 4);
            Add(256);
        }

        public void Config(ImmutableSortedDictionary<string, string>? c)
        {
            if (c is null)
            {
                return;
            }

            foreach (KeyValuePair<string, string> kv in c)
            {
                Text(kv.Key);
                Add(512);
                Text(kv.Value);
            }
        }

        // 三角形细分位流：每个十六进制字符 4 位，按字节 ×4。
        public void Facets(ImmutableArray<string?> perTriangle)
        {
            if (perTriangle.IsDefaultOrEmpty)
            {
                return;
            }

            ulong bits = 0;
            foreach (string? s in perTriangle)
            {
                bits += (ulong)(s?.Length ?? 0) * 4;
            }

            Add((bits / 8) + (bits % 8 != 0 ? 1UL : 0UL), 4);
            Add(256);
        }
    }
}
