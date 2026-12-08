using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using SlicerNet.Core.Paint;

namespace SlicerNet.Core.Session;

/// <summary>
/// 部件多色涂色的视口叠加层：按原版 <see cref="TriangleSelector"/>细分（边长下限 0.2，同 GLGizmoMmuSegmentation 的 TriangleSelectorPatch）后逐状态取面，写小端二进制 OPNT
/// 。
/// </summary>
public static class PaintRender
{
    private const float EdgeLimit = 0.2f;

    /// <summary>
    /// <c>"OPNT"</c>、u32 版本 1、u32 原三角形数、u32 组数；每个有面的状态（≥ 1）：u32 状态、u32 顶点数、u32 三角形数、
    /// float xyz（部件本地）、u32 下标。没有多色涂色时零组。
    /// </summary>
    public static byte[] Overlay(DocumentState state, int objectIndex, int volumeIndex)
    {
        DocumentVolume volume = PaintEdit.Volume(state, objectIndex, volumeIndex);
        List<PaintFacets> perState = [];
        ImmutableArray<string?> strings = PaintEdit.Strings(volume, PaintTarget.Color);
        if (!strings.IsEmpty && Data(strings) is { } data)
        {
            var selector = new TriangleSelector(Vertices(volume.Mesh), volume.Mesh.Triangles, EdgeLimit);
            selector.Deserialize(data);
            perState = selector.GetFacetsPerType();
        }

        using var ms = new MemoryStream();
        byte[] u = new byte[4];
        void U32(uint v)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(u, v);
            ms.Write(u);
        }

        ms.Write("OPNT"u8);
        U32(1);
        U32((uint)volume.Mesh.TriangleCount);
        uint groups = 0;
        for (int s = 1; s < perState.Count; s++)
        {
            groups += perState[s].Indices.Count == 0 ? 0u : 1u;
        }

        U32(groups);
        for (int s = 1; s < perState.Count; s++)
        {
            PaintFacets its = perState[s];
            if (its.Indices.Count == 0)
            {
                continue;
            }

            U32((uint)s);
            U32((uint)its.Vertices.Count);
            U32((uint)its.Indices.Count);
            foreach (Vec3f v in its.Vertices)
            {
                BinaryPrimitives.WriteSingleLittleEndian(u, v.X);
                ms.Write(u);
                BinaryPrimitives.WriteSingleLittleEndian(u, v.Y);
                ms.Write(u);
                BinaryPrimitives.WriteSingleLittleEndian(u, v.Z);
                ms.Write(u);
            }

            foreach (Vec3i t in its.Indices)
            {
                U32((uint)t.X);
                U32((uint)t.Y);
                U32((uint)t.Z);
            }
        }

        return ms.ToArray();
    }

    private static float[] Vertices(DocumentMesh mesh)
    {
        var v = new float[mesh.CoordinatesMm.Length];
        for (int i = 0; i < v.Length; i++)
        {
            v[i] = (float)mesh.CoordinatesMm[i];
        }

        return v;
    }

    /// <summary>
    /// 逐三角形的串 → 原版的细分数据（FacetsAnnotation 的存法）：串自末字符起每字符 4 比特（低位先）接到位流；没有可解码的串时为 null。
    /// </summary>
    internal static TriangleSplittingData? Data(ImmutableArray<string?> strings)
    {
        var data = new TriangleSplittingData();
        for (int t = 0; t < strings.Length; t++)
        {
            if (strings[t] is not { Length: > 0 } s)
            {
                continue;
            }

            data.TrianglesToSplit.Add(new TriangleBitStreamMapping(t, data.Bitstream.Count));
            for (int i = s.Length - 1; i >= 0; i--)
            {
                char c = char.ToUpperInvariant(s[i]);
                int value = c <= '9' ? c - '0' : c - 'A' + 10;
                for (int b = 0; b < 4; b++)
                {
                    data.Bitstream.Add((value & (1 << b)) != 0);
                }
            }
        }

        if (data.TrianglesToSplit.Count == 0)
        {
            return null;
        }

        data.ResetUsedStates();
        return data.UpdateUsedStates(0) ? data : null;
    }
}
