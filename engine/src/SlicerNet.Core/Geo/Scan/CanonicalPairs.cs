using System;

namespace SlicerNet.Core.Geo.Scan;

/// <summary>规范扫描中经过事件点 p 的边参与的新相邻边对所需的次序与回调。</summary>
internal interface ICanonicalPairHost
{
    /// <summary>x = x_p 处经过边与上行边的次序（y_p + ε 处的 x）：dx/dy 升序，水平边为 +∞，再按（环，边）升序。</summary>
    public int CompareAbove(int a, int b);

    /// <summary>提交一个新相邻边对。</summary>
    public void Pair(int a, int b);
}

/// <summary>有经过 p 的边时的新相邻边对。只在 p 处至少有一条经过边（p 处必有确定类违例）时调用；首个检测事件上至多一条经过边，多于一条时的次序只为定义完整。</summary>
internal static class CanonicalPairs
{
    /// <summary>
    /// <paramref name="pass"/>：开内部经过 p 的边（就地重排）；<paramref name="up"/>：上行块（已按 <see cref="ICanonicalPairHost.CompareAbove"/> 升序）；
    /// <paramref name="eL"/> / <paramref name="eR"/>：p 严格西侧 / 东侧紧邻的边（无则为 −1）。
    /// 有上行边：经过边与上行边按 y_p + ε 处的几何次序排成 x = p.x 的一段，新相邻边对为（西邻，第一条上行）、第一条到最后一条上行边之间的相邻各对、（最后一条上行，东邻），西邻 / 东邻可以是经过边。
    /// 无上行边：经过边按同一次序成块，新相邻边对为（eL，块内最西）、（块内最东，eR）。
    /// eL / eR 由调用方按几何状态给出（p 西侧同 x 时 dx/dy 升序、东侧同 x 时降序；扫描器的状态结构按几何维护，二者一致）。
    /// </summary>
    public static void Emit<THost>(ref THost host, Span<int> pass, ReadOnlySpan<int> up, int eL, int eR)
        where THost : struct, ICanonicalPairHost
    {
        int u = up.Length;
        for (int k = 1; k < pass.Length; k++)
        {
            int e = pass[k];
            int t = k - 1;
            while (t >= 0 && host.CompareAbove(pass[t], e) > 0)
            {
                pass[t + 1] = pass[t];
                t--;
            }

            pass[t + 1] = e;
        }

        if (u == 0)
        {
            if (pass.Length > 0)
            {
                if (eL >= 0)
                {
                    host.Pair(eL, pass[0]);
                }

                if (eR >= 0)
                {
                    host.Pair(pass[^1], eR);
                }
            }

            return;
        }

        int prev = eL;
        int i = 0;
        int j = 0;
        while (i < pass.Length || j < u)
        {
            bool isUp = j < u && (i >= pass.Length || host.CompareAbove(up[j], pass[i]) < 0);
            int x = isUp ? up[j++] : pass[i++];
            if (isUp || j > 0)
            {
                if (prev >= 0)
                {
                    host.Pair(prev, x);
                }

                if (!isUp && j == u)
                {
                    return; // 最后一条上行边的东邻是经过边。
                }
            }

            prev = x;
        }

        if (eR >= 0)
        {
            host.Pair(prev, eR);
        }
    }
}
