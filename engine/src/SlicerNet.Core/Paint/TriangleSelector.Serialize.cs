using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Paint;

/// <summary>细分树的位流存取〔照 Lix TriangleSelector.cpp〕。</summary>
internal sealed partial class TriangleSelector
{
    /// <summary>
    /// 把各原始三角形的细分树压成位流。每个节点 4 位 xxyy（低位先写）：叶 yy = 0、xx = 状态（0–2）；
    /// 状态 ≥ 3 时 xx = 11，其后为 (状态 − 3) 的 4 位块链（0b1111 = 加 15 续读）；非叶 xx = 特殊边、yy = 细分边数，子节点倒序写（兼容 PrusaSlicer 2.3.1）。
    /// </summary>
    public TriangleSplittingData Serialize()
    {
        var data = new TriangleSplittingData();
        for (int i = 0; i < _origSizeIndices; ++i)
        {
            ref readonly Triangle tr = ref _triangles[i];
            if (tr.IsSplit || tr.State != EnforcerBlockerType.None)
            {
                data.TrianglesToSplit.Add(new TriangleBitStreamMapping(i, data.Bitstream.Count));
                SerializeNode(i, data);
            }
        }

        return data;
    }

    private void SerializeNode(int facetIdx, TriangleSplittingData data)
    {
        ref readonly Triangle tr = ref _triangles[facetIdx];
        List<bool> bits = data.Bitstream;

        // 细分边数总写（叶为 0）。
        int splitSides = tr.NumberOfSplits;
        bits.Add((splitSides & 0b01) != 0);
        bits.Add((splitSides & 0b10) != 0);

        if (splitSides != 0)
        {
            bits.Add((tr.SpecialSideIdx & 0b01) != 0);
            bits.Add((tr.SpecialSideIdx & 0b10) != 0);
            for (int childIdx = splitSides; childIdx >= 0; --childIdx)
            {
                SerializeNode(tr.Child(childIdx), data);
            }
        }
        else
        {
            int n = (int)tr.State;
            if (n >= 0 && n <= (int)EnforcerBlockerType.ExtruderMax)
            {
                data.UsedStates[n] = true;
            }

            if (n >= 3)
            {
                bits.Add(true);
                bits.Add(true);
                n -= 3;
                while (n >= 15)
                {
                    PushNibble(bits, 0b1111);
                    n -= 15;
                }

                PushNibble(bits, n);
            }
            else
            {
                // 兼容 PrusaSlicer 2.3.1：2 位状态。
                bits.Add((n & 0b01) != 0);
                bits.Add((n & 0b10) != 0);
            }
        }
    }

    private static void PushNibble(List<bool> bits, int value)
    {
        for (int bitIdx = 0; bitIdx < 4; ++bitIdx)
        {
            bits.Add((value & (1 << bitIdx)) != 0);
        }
    }

    private struct ProcessingInfo
    {
        public int FacetId;
        public Vec3i Neighbors;
        public int ProcessedChildren;
        public int TotalChildren;
    }

    /// <summary>
    /// 载入位流（网格须与写出时相同）。<paramref name="needsReset"/> 先清空；状态可经 <paramref name="stateMap"/>（256 项）
    /// 重映射，否则把 <paramref name="toDeleteFilament"/> 换成 <paramref name="replaceFilament"/> 且其上的料号减一；超过 <paramref name="maxEbt"/> 者记为 None。
    /// 位流截断或细分码非法的三角形丢弃其涂色。三角形号越界时整体放弃（原版只记日志）。
    /// </summary>
    public void Deserialize(
        TriangleSplittingData data,
        bool needsReset = true,
        EnforcerBlockerType maxEbt = EnforcerBlockerType.ExtruderMax,
        EnforcerBlockerType toDeleteFilament = EnforcerBlockerType.None,
        EnforcerBlockerType replaceFilament = EnforcerBlockerType.None,
        EnforcerBlockerType[]? stateMap = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (needsReset)
        {
            Reset();
        }

        foreach (TriangleBitStreamMapping m in data.TrianglesToSplit)
        {
            if (m.TriangleIdx >= _triangleCount)
            {
                return;
            }
        }

        var parents = new List<ProcessingInfo>();
        foreach (TriangleBitStreamMapping mapping in data.TrianglesToSplit)
        {
            int triangleId = mapping.TriangleIdx;
            int ibit = mapping.BitstreamStartIdx;

            // 位流用尽或细分码非法时置位。
            bool corrupt = false;

            parents.Clear();
            while (true)
            {
                int code = NextNibble(data, ref ibit, ref corrupt);
                int numOfSplitSides = code & 0b11;
                int numOfChildren = numOfSplitSides == 0 ? 0 : numOfSplitSides + 1;
                bool isSplit = numOfChildren != 0;

                // 只在叶时有效。
                EnforcerBlockerType state = isSplit
                    ? EnforcerBlockerType.None
                    : ((code & 0b1100) == 0b1100 ? DecodeLeafState(data, ref ibit, ref corrupt) : (EnforcerBlockerType)(code >> 2));
                if (isSplit && !TriangleSplittingData.SplitCodeValid(code))
                {
                    corrupt = true;
                }

                if (corrupt)
                {
                    break;
                }

                // BBS / Orca：料号重映射（状态表，或删料 / 替换的退路）。
                if (stateMap != null && state != EnforcerBlockerType.None)
                {
                    int stateIdx = (int)state;
                    state = stateIdx < stateMap.Length ? stateMap[stateIdx] : EnforcerBlockerType.None;
                }
                else
                {
                    if (state == toDeleteFilament)
                    {
                        state = replaceFilament;
                    }
                    else if (toDeleteFilament != EnforcerBlockerType.None && state != EnforcerBlockerType.None)
                    {
                        state = state > toDeleteFilament ? (EnforcerBlockerType)((int)state - 1) : state;
                    }
                }

                if (state > maxEbt)
                {
                    state = EnforcerBlockerType.None;
                }

                // 只在细分时有效。
                int specialSide = numOfSplitSides == 3 ? 0 : code >> 2;

                if (parents.Count == 0)
                {
                    if (isSplit)
                    {
                        // 根已细分：入父栈并细分，接着读下一个。
                        Vec3i neighbors = _neighbors[triangleId];
                        parents.Add(new ProcessingInfo { FacetId = triangleId, Neighbors = neighbors, ProcessedChildren = 0, TotalChildren = numOfChildren });
                        _triangles[triangleId].SetDivision(numOfSplitSides, specialSide);
                        PerformSplit(triangleId, neighbors, EnforcerBlockerType.None);
                        continue;
                    }

                    // 根未细分：设状态即完。
                    _triangles[triangleId].State = state;
                    break;
                }

                // 非首个：属于最后一个父节点。
                int lastIdx = parents.Count - 1;
                ProcessingInfo last = parents[lastIdx];
                if (isSplit)
                {
                    int childIdx = last.TotalChildren - last.ProcessedChildren - 1;
                    Vec3i neighbors = ChildNeighbors(in _triangles[last.FacetId], last.Neighbors, childIdx);
                    int thisIdx = _triangles[last.FacetId].Child(childIdx);
                    _triangles[thisIdx].SetDivision(numOfSplitSides, specialSide);
                    PerformSplit(thisIdx, neighbors, EnforcerBlockerType.None);
                    parents.Add(new ProcessingInfo { FacetId = thisIdx, Neighbors = neighbors, ProcessedChildren = 0, TotalChildren = numOfChildren });
                }
                else
                {
                    int childIdx = last.TotalChildren - last.ProcessedChildren - 1;
                    _triangles[_triangles[last.FacetId].Child(childIdx)].State = state;
                    last.ProcessedChildren++;
                    parents[lastIdx] = last;
                }

                // 父节点的子都已认领则回到祖父。
                while (parents[^1].ProcessedChildren == parents[^1].TotalChildren)
                {
                    parents.RemoveAt(parents.Count - 1);
                    if (parents.Count == 0)
                    {
                        break;
                    }

                    ProcessingInfo gp = parents[^1];
                    gp.ProcessedChildren++;
                    parents[^1] = gp;
                }

                // 弹回根即完成。
                if (parents.Count == 0)
                {
                    break;
                }
            }

            if (corrupt)
            {
                // 每次细分都已分配全部子三角形，部分树可干净撤销。
                UndivideTriangle(triangleId);
                _triangles[triangleId].State = EnforcerBlockerType.None;
            }
        }
    }

    private static int NextNibble(TriangleSplittingData data, ref int ibit, ref bool corrupt)
    {
        if (!data.ReadNibble(ref ibit, out int n))
        {
            corrupt = true;
        }

        return n;
    }

    // "11" 前缀后的叶状态：(状态 − 3) 的 4 位块链；超过 ExtruderMax 记为损坏。
    private static EnforcerBlockerType DecodeLeafState(TriangleSplittingData data, ref int ibit, ref bool corrupt)
    {
        int state = 3;
        int nibble = NextNibble(data, ref ibit, ref corrupt);
        while (nibble == 0b1111 && state <= (int)EnforcerBlockerType.ExtruderMax)
        {
            state += 15;
            nibble = NextNibble(data, ref ibit, ref corrupt);
        }

        state += nibble;
        if (state > (int)EnforcerBlockerType.ExtruderMax)
        {
            corrupt = true;
            return EnforcerBlockerType.None;
        }

        return (EnforcerBlockerType)state;
    }

    /// <summary>只读位流判断是否存在 <paramref name="testState"/> 的叶（轻量反序列化）。</summary>
    public static bool HasFacets(TriangleSplittingData data, EnforcerBlockerType testState)
    {
        ArgumentNullException.ThrowIfNull(data);
        var parentsChildren = new List<int>(64);
        foreach (TriangleBitStreamMapping m in data.TrianglesToSplit)
        {
            int ibit = m.BitstreamStartIdx;

            // 位流截断或叶状态链超过 ExtruderMax 时停读本三角形。
            bool truncated = false;
            int state = NumChildrenOrState(data, ref ibit, ref truncated);
            if (truncated)
            {
                continue;
            }

            if (state < 0)
            {
                // 根已细分。
                parentsChildren.Clear();
                parentsChildren.Add(-state);
                do
                {
                    if (--parentsChildren[^1] >= 0)
                    {
                        int s = NumChildrenOrState(data, ref ibit, ref truncated);
                        if (truncated)
                        {
                            break;
                        }

                        if (s < 0)
                        {
                            parentsChildren.Add(-s);
                        }
                        else if (s == (int)testState)
                        {
                            return true;
                        }
                    }
                    else
                    {
                        parentsChildren.RemoveAt(parentsChildren.Count - 1);
                    }
                }
                while (parentsChildren.Count > 0);
            }
            else if (state == (int)testState)
            {
                return true;
            }
        }

        return false;
    }

    // < 0：负的子数；≥ 0：叶状态。
    private static int NumChildrenOrState(TriangleSplittingData data, ref int ibit, ref bool truncated)
    {
        int code = NextNibble(data, ref ibit, ref truncated);
        int numOfSplitSides = code & 0b11;
        if (numOfSplitSides != 0)
        {
            return -numOfSplitSides - 1;
        }

        if ((code & 0b1100) != 0b1100)
        {
            return code >> 2;
        }

        int state = 3;
        int nextCode = NextNibble(data, ref ibit, ref truncated);
        while (nextCode == 0b1111 && state <= (int)EnforcerBlockerType.ExtruderMax)
        {
            state += 15;
            nextCode = NextNibble(data, ref ibit, ref truncated);
        }

        state += nextCode;
        if (state > (int)EnforcerBlockerType.ExtruderMax)
        {
            truncated = true;
            return 0;
        }

        return state;
    }

    /// <summary>位流中用到的全部状态（按值升序）。</summary>
    public static List<EnforcerBlockerType> ExtractUsedFacetStates(TriangleSplittingData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var output = new List<EnforcerBlockerType>();
        for (int i = 0; i < data.UsedStates.Count; ++i)
        {
            if (data.UsedStates[i])
            {
                output.Add((EnforcerBlockerType)i);
            }
        }

        return output;
    }
}
