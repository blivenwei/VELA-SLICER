using System;
using System.Collections.Generic;
using SlicerNet.Core.Config;

namespace SlicerNet.Core.Slicing;

/// <summary>
/// 一个物体的筏层规划〔照 Lix Slicing.cpp <c>SlicingParameters::create_from_config</c>〕。
/// 全部 Z 为打印坐标 nm（相对床面）。<see cref="Tops"/> 为各筏层层顶，层 0 底为 0；物体层从 <see cref="LiftNm"/> 起（物体首层厚 = 物体层高）。
/// </summary>
public sealed record RaftPlan
{
    /// <summary><c>raft_layers</c>（N ≥ 1）。</summary>
    public required int Layers { get; init; }

    /// <summary>基层数 floor(N/2)（N = 1 时为 0）。</summary>
    public required int BaseLayers { get; init; }

    /// <summary>界面层数（含接触层）ceil(N/2)。</summary>
    public required int InterfaceLayers { get; init; }

    /// <summary>各筏层层顶（nm），长度 N；末层为接触层。</summary>
    public required long[] Tops { get; init; }

    /// <summary>接触层顶 <c>raft_contact_top_z</c>（nm）。</summary>
    public long ContactTopNm => Tops[^1];

    /// <summary>筏与物体的间隙 <c>gap_raft_object</c>（nm）。</summary>
    public required long GapNm { get; init; }

    /// <summary>筏界面层厚 max(层高, 0.75 × 界面头喷嘴径)〔照 Lix Slicing.cpp〕；经典树一层筏另建的界面层用它。</summary>
    public long InterfaceHeightNm { get; init; }

    /// <summary>物体抬升 <c>object_print_z_min</c> = 接触层顶 + 间隙（nm）。</summary>
    public long LiftNm => ContactTopNm + GapNm;

    public long InterfaceTopNm => Layers > 1 ? Tops[^2] : 0;

    public long ContactHeightNm => ContactTopNm - InterfaceTopNm;

    /// <summary>求本规划所用的物体层高（nm）：有筏时物体层从抬升起按它等厚（首层厚同）。</summary>
    public long ObjectLayerNm { get; init; }

    /// <summary>筏层 k 的层厚（Z 差）。</summary>
    public long HeightOf(int k) => Tops[k] - (k > 0 ? Tops[k - 1] : 0);

    public RaftLayerKind KindOf(int k) =>
        k == Layers - 1 ? RaftLayerKind.Contact : k < BaseLayers ? RaftLayerKind.Base : RaftLayerKind.Interface;

    /// <summary>
    /// 由物体所在表项的视图求筏规划；<c>raft_layers</c> = 0 时为 null。支撑 / 界面头的喷嘴照原版：耗材为 0 且 <c>support_nozzle_diameter</c> &gt; 0 取后者，
    /// 否则取 <c>nozzle_diameter</c> 第 (耗材 − 1) 个元素，越界取第 0 个。
    /// </summary>
    public static RaftPlan? FromView(ConfigView v, long objectLayerNm)
    {
        ArgumentNullException.ThrowIfNull(v);
        return From(
            key => Require(v.GetInt(key), key),
            (key, head) => Require(v.GetLengthNm(key, head), key),
            key => Require(v.GetBool(key), key),
            v.HeadCount,
            objectLayerNm);
    }

    /// <summary>
    /// 同 <see cref="FromView"/>，读值经调用方的读取函数（P6s 的视图只许文本读，由 <c>SupportConfig</c> 按文本解析后给出；两条路径同一换算）。
    /// <paramref name="length"/> 的头号为 −1 时读标量。
    /// </summary>
    public static RaftPlan? From(Func<string, int> whole, Func<string, int, long> length, Func<string, bool> flag, int headCount, long objectLayerNm)
    {
        ArgumentNullException.ThrowIfNull(whole);
        ArgumentNullException.ThrowIfNull(length);
        ArgumentNullException.ThrowIfNull(flag);
        int n = whole("raft_layers");
        if (n <= 0)
        {
            return null;
        }

        double layer = objectLayerNm / 1e6;
        double first = length("initial_layer_print_height", -1) / 1e6;
        if (first <= 0)
        {
            first = layer; // 原版：首层高 ≤ 0 取层高
        }

        double restricted = length("support_nozzle_diameter", -1) / 1e6;
        double Nozzle(string key)
        {
            int f = whole(key);
            if (f == 0 && restricted > 0)
            {
                return restricted;
            }

            int head = f - 1 >= 0 && f - 1 < headCount ? f - 1 : 0;
            return length("nozzle_diameter", head) / 1e6;
        }

        double supportNozzle = Nozzle("support_filament");
        double interfaceNozzle = Nozzle("support_interface_filament");

        // 间隙：raft_contact_distance 或 support_top_z_distance 为 0 时为 0；
        // 否则按物体层高取整，独立层高且无塔时不取整。
        double topGap = length("support_top_z_distance", -1) / 1e6;
        double raftGap = length("raft_contact_distance", -1) / 1e6;
        double gap = 0;
        if (raftGap != 0 && topGap != 0)
        {
            gap = raftGap;
            bool independent = flag("independent_support_layer_height");
            bool tower = flag("enable_prime_tower");
            if (!independent || tower)
            {
                gap = Math.Floor((gap / layer) + 1e-10 + 0.5) * layer; // std::round(g / h + EPSILON) · h（EPSILON = 1e-10，正数）
            }
        }

        int iface = (n + 1) / 2;
        int bases = n - iface;
        double baseH = Math.Max(layer, 0.75 * supportNozzle);
        double ifaceH = Math.Max(layer, 0.75 * interfaceNozzle);
        double contactH = ifaceH;

        // Z 栈：N = 1 时唯一一层即接触层，顶 = 首层高；否则层 0 为首个基层。
        var tops = new long[n];
        if (n == 1)
        {
            tops[0] = Nm(first);
        }
        else
        {
            double z = first;
            tops[0] = Nm(z);
            int k = 1;
            for (int i = 1; i < bases; i++, k++)
            {
                z = first + (i * baseH);
                tops[k] = Nm(z);
            }

            double baseTop = first + ((bases - 1) * baseH);
            for (int i = 1; i < iface; i++, k++)
            {
                tops[k] = Nm(baseTop + (i * ifaceH));
            }

            double ifaceTop = baseTop + ((iface - 1) * ifaceH);
            tops[k] = Nm(ifaceTop + contactH);
        }

        return new RaftPlan
        {
            Layers = n,
            BaseLayers = n == 1 ? 0 : bases,
            InterfaceLayers = n == 1 ? 1 : iface,
            Tops = tops,
            GapNm = Nm(gap),
            InterfaceHeightNm = Nm(ifaceH),
            ObjectLayerNm = objectLayerNm,
        };
    }

    /// <summary>筏层与读到的键（P2 / P3 同一函数的读集）。</summary>
    public static IReadOnlyList<string> Keys { get; } =
    [
        "raft_layers", "raft_contact_distance", "initial_layer_print_height", "support_nozzle_diameter", "support_filament",
        "support_interface_filament", "nozzle_diameter", "support_top_z_distance", "independent_support_layer_height", "enable_prime_tower",
    ];

    private static long Nm(double mm) => (long)Math.Floor((mm * 1e6) + 0.5);

    private static T Require<T>(ConfigRead<T> r, string key) =>
        r.IsOk ? r.Value : throw SlicingException.Unsupported("E-SLC-CONFIG-MISSING.unreadable", key, "unreadable", ("key", key));
}

public enum RaftLayerKind
{
    Base,
    Interface,
    Contact,
}
