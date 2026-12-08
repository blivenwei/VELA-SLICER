using System;

namespace SlicerNet.Core.Infill;

/// <summary>
/// <c>extra_solid_infills</c> 的层号模式〔Lix `utils.cpp` `check_layer_id_pattern`；`PrintObject.cpp`：命中的层把本区域稀疏整层改为内部实心〕。层号按 1 起算。
/// <list type="bullet">
/// <item>去掉全部空白与首尾各一个引号；为空不命中。</item>
/// <item>含逗号：逐项（空项跳过）；<c>n</c> 命中第 n 层，<c>b#c</c> 命中 [b, b + c)（c 缺省 1，b、c 须为正）；读不出的项忽略。</item>
/// <item>否则 <c>N#K</c>（或 <c>N</c> = <c>N#1</c>）：N、K 为正时命中 layer ≥ N 且 layer mod N &lt; K；读不出或非正不命中。</item>
/// </list>
/// 数字照 <c>std::stoi</c>：可选正负号后至少一位数字，其后的字符不看；超出 int 范围算读不出。
/// </summary>
internal static class ExtraSolidLayers
{
    /// <summary>第 <paramref name="layerIndex"/> 层（0 起）是否命中。</summary>
    internal static bool Matches(string? pattern, int layerIndex)
    {
        if (string.IsNullOrEmpty(pattern) || layerIndex < 0)
        {
            return false;
        }

        int layer = layerIndex + 1;
        var buf = new System.Text.StringBuilder(pattern.Length);
        foreach (char c in pattern)
        {
            if (c is not (' ' or '\t' or '\n' or '\r'))
            {
                buf.Append(c);
            }
        }

        string p = buf.ToString();
        if (p.Length > 0 && p[0] is '"' or '\'')
        {
            p = p[1..];
        }

        if (p.Length > 0 && p[^1] is '"' or '\'')
        {
            p = p[..^1];
        }

        if (p.Length == 0)
        {
            return false;
        }

        if (p.Contains(',', StringComparison.Ordinal))
        {
            foreach (string token in p.Split(','))
            {
                if (token.Length == 0)
                {
                    continue;
                }

                int hash = token.IndexOf('#', StringComparison.Ordinal);
                if (hash < 0)
                {
                    if (Stoi(token) is int v && v == layer)
                    {
                        return true;
                    }

                    continue;
                }

                if (Stoi(token[..hash]) is not int b)
                {
                    continue;
                }

                string countText = token[(hash + 1)..];
                int? count = countText.Length == 0 ? 1 : Stoi(countText);
                if (count is int n && b > 0 && n > 0 && layer >= b && layer - b < n)
                {
                    return true;
                }
            }

            return false;
        }

        int h = p.IndexOf('#', StringComparison.Ordinal);
        int? interval = Stoi(h < 0 ? p : p[..h]);
        int? k = h < 0 || h + 1 == p.Length ? 1 : Stoi(p[(h + 1)..]);
        if (interval is not int iv || k is not int kv || iv <= 0 || kv <= 0 || layer < iv)
        {
            return false;
        }

        return layer % iv < kv;
    }

    /// <summary><c>std::stoi</c> 的前缀解析（空白已去）：可选符号、至少一位数字；读不出或越界为 null。</summary>
    private static int? Stoi(string s)
    {
        int i = 0;
        while (i < s.Length && s[i] is '\v' or '\f')
        {
            i++; // std::stoi 跳过前导 C 空白；空格、\t、\n、\r 已在预处理中去掉，这里只剩 \v、\f
        }

        bool neg = false;
        if (i < s.Length && s[i] is '+' or '-')
        {
            neg = s[i] == '-';
            i++;
        }

        long v = 0;
        int start = i;
        while (i < s.Length && s[i] is >= '0' and <= '9')
        {
            v = (v * 10) + (s[i] - '0');
            if (v > (long)int.MaxValue + 1)
            {
                return null;
            }

            i++;
        }

        if (i == start)
        {
            return null;
        }

        v = neg ? -v : v;
        return v is < int.MinValue or > int.MaxValue ? null : (int)v;
    }
}
