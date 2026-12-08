using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text;

namespace SlicerNet.Core.Session;

/// <summary>
/// 逐三角形涂色串上的状态操作，不建几何：读出用到的状态，按表改叶状态后重写串。串格式同 <see cref="Mdl.PaintTree"/>：十六进制码从串尾往前读；分割码低 2 位为分割边数；叶码低 2 位为 0，高 2 位为状态，状态 ≥ 3 时高
/// 2 位为 <c>11</c>、后续码为 状态 − 3（码 15 表示加 15 再读）〔Lix TriangleSelector.cpp deserialize / serialize〕。
/// </summary>
internal static class PaintStates
{
    /// <summary>串中出现的叶状态（坏串不计）。</summary>
    public static void Collect(string text, ISet<int> states)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(states);
        var leaves = new List<int>();
        if (Walk(text, null, leaves) is not null)
        {
            foreach (int s in leaves)
            {
                states.Add(s);
            }
        }
    }

    /// <summary>
    /// 按 <paramref name="map"/>（旧状态 → 新状态）改叶状态并重写串〔Lix FacetsAnnotation::remap_states〕。不在表中的状态不变；坏串原样返回。原版 serialize 只写有分割或状态非 0 的三角形
    /// ：映射目标都 ≥ 1，未涂（0）的三角形不变，所以只需改码。
    /// </summary>
    public static string Remap(string text, IReadOnlyDictionary<int, int> map)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(map);
        if (text.Length == 0)
        {
            return text;
        }

        var codes = new List<int>();
        return Walk(text, map, null, codes) is null ? text : Write(codes);
    }

    /// <summary>对一个部件的每个三角形串做 <see cref="Remap"/>。</summary>
    public static ImmutableArray<string?> Remap(ImmutableArray<string?> paint, IReadOnlyDictionary<int, int> map)
    {
        if (paint.IsDefaultOrEmpty || map.Count == 0)
        {
            return paint;
        }

        ImmutableArray<string?>.Builder b = paint.ToBuilder();
        for (int i = 0; i < b.Count; i++)
        {
            if (b[i] is { Length: > 0 } s)
            {
                b[i] = Remap(s, map);
            }
        }

        return b.MoveToImmutable();
    }

    /// <summary>
    /// 先序读码。<paramref name="codes"/> 非 null 时按读出次序记下要写出的码（叶状态经 <paramref name="map"/> 改写）；
    /// <paramref name="leaves"/> 非 null 时记下叶状态。成功返回读到的位置（下一个未读字符），坏串返回 null。
    /// </summary>
    private static int? Walk(string text, IReadOnlyDictionary<int, int>? map, List<int>? leaves, List<int>? codes = null)
    {
        int pos = text.Length - 1;
        long pending = 1;
        while (pending > 0)
        {
            if (pos < 0)
            {
                return null;
            }

            int code = Nibble(text[pos--]);
            int sides = code & 0b11;
            pending--;
            if (sides != 0)
            {
                if ((code >> 2) == 3 && sides != 3)
                {
                    return null;
                }

                codes?.Add(code);
                pending += sides + 1;
                continue;
            }

            int state = code >> 2;
            if (state == 3)
            {
                state = 3;
                if (pos < 0)
                {
                    return null;
                }

                int n = Nibble(text[pos--]);
                while (n == 0b1111 && state <= Mdl.PaintTree.MaxState)
                {
                    state += 15;
                    if (pos < 0)
                    {
                        return null;
                    }

                    n = Nibble(text[pos--]);
                }

                state += n;
                if (state > Mdl.PaintTree.MaxState)
                {
                    return null;
                }
            }

            leaves?.Add(state);
            if (codes is not null)
            {
                int mapped = map is not null && map.TryGetValue(state, out int to) ? to : state;
                Leaf(mapped, codes);
            }
        }

        return pos;
    }

    /// <summary>叶码：状态 &lt; 3 为 状态 &lt;&lt; 2；否则 <c>1100</c> 后接 状态 − 3，每满 15 写一个 <c>1111</c>。</summary>
    private static void Leaf(int state, List<int> codes)
    {
        if (state < 3)
        {
            codes.Add(state << 2);
            return;
        }

        codes.Add(0b1100);
        int rest = state - 3;
        while (rest >= 15)
        {
            codes.Add(0b1111);
            rest -= 15;
        }

        codes.Add(rest);
    }

    /// <summary>码按读出次序存，串从尾往前读，所以倒序写出（大写十六进制）。</summary>
    private static string Write(List<int> codes)
    {
        var sb = new StringBuilder(codes.Count);
        for (int i = codes.Count - 1; i >= 0; i--)
        {
            sb.Append("0123456789ABCDEF"[codes[i]]);
        }

        return sb.ToString();
    }

    private static int Nibble(char ch) => ch switch
    {
        >= '0' and <= '9' => ch - '0',
        >= 'A' and <= 'F' => 10 + (ch - 'A'),
        _ => 0,
    };
}
