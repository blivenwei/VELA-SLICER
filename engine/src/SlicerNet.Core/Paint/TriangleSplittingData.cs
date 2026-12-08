using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Paint;

/// <summary>
/// 涂色状态（int16）：0 = 无，1 = 强制 / 模糊皮肤 / 1 号料，2 = 阻断 / 2 号料，3 起依次为后续料号，上限 255〔照 Lix TriangleSelector.hpp〕。
/// 命名值之外 0–255 的任意值都是合法涂色状态。
/// </summary>
internal enum EnforcerBlockerType : short
{
    /// <summary>未涂。</summary>
    None = 0,

    /// <summary>强制（支撑 / 缝），亦即 FUZZY_SKIN 与 Extruder1。</summary>
    Enforcer = 1,

    /// <summary>阻断，亦即 Extruder2。</summary>
    Blocker = 2,

    /// <summary>可涂状态上限（Snapmaker Orca 物理料 + 混色料）。</summary>
    ExtruderMax = 255,
}

/// <summary>EnforcerBlockerType 的别名值与状态表（原版 EnforcerBlockerStateMap = array&lt;EBT, 256&gt;）。</summary>
internal static class EnforcerBlockerTypes
{
    /// <summary>状态总数（ExtruderMax + 1）。</summary>
    public const int StateCount = (int)EnforcerBlockerType.ExtruderMax + 1;

    /// <summary>模糊皮肤（= Enforcer）。</summary>
    public const EnforcerBlockerType FuzzySkin = EnforcerBlockerType.Enforcer;

    /// <summary>第 n 号料（n 从 1 起；Extruder1 = Enforcer，Extruder2 = Blocker，Extruder3 = 3 …）。</summary>
    public static EnforcerBlockerType Extruder(int n) => (EnforcerBlockerType)n;

    /// <summary>新建 256 项状态表（原版 EnforcerBlockerStateMap），各项初值为 None。</summary>
    public static EnforcerBlockerType[] NewStateMap() => new EnforcerBlockerType[StateCount];
}

/// <summary>原始三角形到位流起点的映射。</summary>
internal readonly record struct TriangleBitStreamMapping(int TriangleIdx, int BitstreamStartIdx);

/// <summary>涂色细分树的压缩存储：各原始三角形的位流起点、位流本身、位流中出现过的状态〔照 Lix TriangleSelector.hpp / .cpp〕。相等比较同原版 operator==：三项逐元素相同。</summary>
internal sealed class TriangleSplittingData : IEquatable<TriangleSplittingData>
{
    /// <summary>有细分或非 None 状态的原始三角形及其位流起点。</summary>
    public List<TriangleBitStreamMapping> TrianglesToSplit { get; } = [];

    /// <summary>细分信息位流。</summary>
    public List<bool> Bitstream { get; } = [];

    /// <summary>位流中用到的状态（长 256）。</summary>
    public List<bool> UsedStates { get; } = new List<bool>(new bool[EnforcerBlockerTypes.StateCount]);

    /// <summary>清空已用状态并补足到 256 项。</summary>
    public void ResetUsedStates()
    {
        while (UsedStates.Count < EnforcerBlockerTypes.StateCount)
        {
            UsedStates.Add(false);
        }

        for (int i = 0; i < UsedStates.Count; i++)
        {
            UsedStates[i] = false;
        }
    }

    /// <summary>从 <paramref name="bitstreamStartIdx"/> 起逐棵树解码到位流末尾，记下出现过的状态；树被截断或编码非法时返回 false 且不改 UsedStates。</summary>
    public bool UpdateUsedStates(int bitstreamStartIdx)
    {
        const int maxState = (int)EnforcerBlockerType.ExtruderMax;
        int ibit = bitstreamStartIdx;
        var states = new bool[EnforcerBlockerTypes.StateCount];
        do
        {
            // 深度优先走一棵树，pending 为待读节点数；细分节点加上其子数。
            for (int pending = 1; pending > 0; --pending)
            {
                if (!ReadNibble(ref ibit, out int code))
                {
                    return false;
                }

                int numOfSplitSides = code & 0b11;
                if (numOfSplitSides != 0)
                {
                    if (!SplitCodeValid(code))
                    {
                        return false;
                    }

                    pending += numOfSplitSides + 1;
                    continue;
                }

                int facetState = code >> 2;
                if (facetState == 0b11)
                {
                    // "11" 前缀后为 (state − 3) 的 4 位块，0b1111 表示加 15 再读下一块；超过 ExtruderMax 即非法。
                    if (!ReadNibble(ref ibit, out int nibble))
                    {
                        return false;
                    }

                    facetState = 3;
                    while (nibble == 0b1111)
                    {
                        facetState += 15;
                        if (facetState > maxState || !ReadNibble(ref ibit, out nibble))
                        {
                            return false;
                        }
                    }

                    facetState += nibble;
                    if (facetState > maxState)
                    {
                        return false;
                    }
                }

                states[facetState] = true;
            }
        }
        while (ibit < Bitstream.Count);

        int n = Math.Min(UsedStates.Count, states.Length);
        for (int i = 0; i < n; i++)
        {
            if (states[i])
            {
                UsedStates[i] = true;
            }
        }

        return true;
    }

    /// <summary>读 ibit 处的 4 位码（低位在前）并前移；不足 4 位时返回 false 且不前移。</summary>
    public bool ReadNibble(ref int ibit, out int nibble)
    {
        nibble = 0;
        if (ibit < 0 || (long)ibit + 4 > Bitstream.Count)
        {
            return false;
        }

        for (int i = 0; i < 4; ++i)
        {
            nibble |= (Bitstream[ibit++] ? 1 : 0) << i;
        }

        return true;
    }

    /// <summary>细分码合法：三边细分忽略高两位；一、二边细分时高两位为边号，不能是 3。</summary>
    internal static bool SplitCodeValid(int code) => (code & 0b11) == 3 || (code >> 2) != 3;

    /// <summary>三项逐元素相同。</summary>
    public bool Equals(TriangleSplittingData? other)
    {
        if (other is null)
        {
            return false;
        }

        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return SequenceEqual(TrianglesToSplit, other.TrianglesToSplit)
            && SequenceEqual(Bitstream, other.Bitstream)
            && SequenceEqual(UsedStates, other.UsedStates);
    }

    /// <inheritdoc/>
    public override bool Equals(object? obj) => Equals(obj as TriangleSplittingData);

    /// <summary>确定性的内容哈希（FNV-1a）。</summary>
    public override int GetHashCode()
    {
        unchecked
        {
            uint h = 2166136261;
            foreach (TriangleBitStreamMapping m in TrianglesToSplit)
            {
                h = (h ^ (uint)m.TriangleIdx) * 16777619;
                h = (h ^ (uint)m.BitstreamStartIdx) * 16777619;
            }

            foreach (bool b in Bitstream)
            {
                h = (h ^ (b ? 1u : 0u)) * 16777619;
            }

            foreach (bool b in UsedStates)
            {
                h = (h ^ (b ? 3u : 2u)) * 16777619;
            }

            return (int)h;
        }
    }

    /// <summary>内容相等。</summary>
    public static bool operator ==(TriangleSplittingData? a, TriangleSplittingData? b) => a is null ? b is null : a.Equals(b);

    /// <summary>内容不等。</summary>
    public static bool operator !=(TriangleSplittingData? a, TriangleSplittingData? b) => !(a == b);

    private static bool SequenceEqual<T>(List<T> a, List<T> b)
        where T : IEquatable<T>
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        for (int i = 0; i < a.Count; i++)
        {
            if (!a[i].Equals(b[i]))
            {
                return false;
            }
        }

        return true;
    }
}
