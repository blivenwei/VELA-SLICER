using System;
using System.Collections.Generic;
using System.Globalization;

namespace SlicerNet.Core.ToolChange;

/// <summary>自定层顺序的一组（<c>other_layers_print_sequence</c>）：层号 1 起的闭区间与耗材序列（逻辑号，0 起）。</summary>
internal readonly record struct ToolOrderGroup(int FromLayer, int ToLayer, int[] Filaments);

/// <summary>
/// 自定换刀顺序〔Lix `GCode/ToolOrdering.cpp`、`ParameterUtils.cpp`〕：
/// <c>first_layer_print_sequence</c>、<c>other_layers_print_sequence</c>（含 <c>_nums</c>）、<c>toolchange_ordering</c> = cyclic（含 <c>toolchange_cyclic_order</c>、
/// <c>toolchange_cyclic_first_layer</c>）。耗材号一律换成逻辑号（0 起）；键值中的 0 与越界项不匹配任何耗材。
/// </summary>
internal sealed record ToolOrderSettings(int[] FirstLayer, ToolOrderGroup[] Groups, bool Cyclic, int[] CyclicOrder, bool CyclicFirstLayer)
{
    public static ToolOrderSettings None { get; } = new([], [], false, [], false);

    /// <summary>
    /// 是否可能使某层换刀次数达到 |U_j|（不以上一层末位开头）：有自定组或循环顺序时为真；P2 塔上界据此把每层事件数上限由 |U| − 1 放宽到 |U|。
    /// 首层自定顺序不影响（初始工具即首层首位）。
    /// </summary>
    public bool MayExceedMinimalChanges => Groups.Length > 0 || Cyclic || (TowerFilament is int && Array.Exists(FirstLayer, f => f >= 0));
    // ↑ 指定塔耗材且首层有自定顺序时：初始工具按插入前定，而自定顺序可能把 w 排在它前面，首层多一次换刀。
    //   其余情形：上一层末位 c ∈ U_j 时本层 |U_j| − 1 次，c ∉ U_j 时 |U_j| ≤ |U| − 1，插入 w 后仍成立（U 已含 w）。

    /// <summary>
    /// 擦拭塔指定耗材（`wipe_tower_filament`，逻辑号 0 起）：开塔且取值有效时非 null。塔层范围内（首层到插入前最后一次换刀层）缺它的层补一个只换刀的空块，
    /// 再按本设置排序〔Lix：GCode/ToolOrdering.cpp insert_wipe_tower_extruder〕。
    /// </summary>
    public int? TowerFilament { get; init; }

    /// <summary><see cref="TowerFilament"/> 所在的物理头（空块的 <c>ToolBlock.Tool</c>）。</summary>
    public int TowerFilamentHead { get; init; }

    /// <summary>
    /// 前瞻截断（各头独立层高）：输出层 j 与 j + 1 之间夹着合层跳过、只写层头的细层（物体层）时含 j。原版这些细层在 ToolOrdering 里是耗材集合为空的层，
    /// 定序的前瞻看到空的下一层，不前瞻〔Lix 3bd21e04：GCode/ToolOrderUtils.cpp next_lf = layer_filaments[layer + 1]〕。为 null 时没有这类层。
    /// </summary>
    public IReadOnlySet<int>? LookaheadCut { get; init; }

    /// <summary>
    /// 贪心排序（本层多于 20 个耗材）能否把起点耗材排到最前：原版贪心以 int 记当前最小冲刷量，排序矩阵各项 v = float(prime_volume) × 倍率
    /// 为整数时"等于上一耗材"的候选才能替换先找到的，否则起点不前移〔Lix：GCode/ToolOrderUtils.cpp、ToolOrdering.cpp〕。
    /// </summary>
    public bool GreedyKeepsStart { get; init; } = true;

    /// <summary>
    /// type1 塔的排序矩阵：非 null 时第 2 个输出层起按真实冲刷矩阵求最小冲刷（<see cref="Type1.Type1Order"/>），不走均匀矩阵的闭式规则
    /// 〔Lix 3bd21e04：ToolOrdering.cpp type1 取 <c>flush_volumes_matrix</c>〕。type2 为 null。
    /// </summary>
    public float[][]? Type1SortMatrix { get; init; }

    /// <summary>
    /// <see cref="LookaheadCut"/> 的取值：<paramref name="headerOnly"/>（P5a 的只写层头细层层顶，升序）中不在 <paramref name="layers"/> 任一层上（相差大于 100 nm）的，
    /// 取其下方最近的输出层号。没有时 null。
    /// </summary>
    internal static IReadOnlySet<int>? LookaheadCutOf(Paths.OutputLayerPlan layers, IReadOnlyList<long> headerOnly)
    {
        const long Eps = 100;
        HashSet<int>? cut = null;
        int k = 0;
        foreach (long z in headerOnly)
        {
            while (k + 1 < layers.Count && layers[k + 1].ZNm < z - Eps)
            {
                k++;
            }

            if (k + 1 < layers.Count && layers[k].ZNm < z - Eps && layers[k + 1].ZNm > z + Eps)
            {
                (cut ??= []).Add(k);
            }
        }

        return cut;
    }

    /// <summary>整数向量（逗号分隔）；空串为空表。非整数返回 null（由调用方判不支持）。</summary>
    internal static int[]? ParseInts(string text)
    {
        string t = text.Trim().Trim('"');
        if (t.Length == 0)
        {
            return [];
        }

        var list = new List<int>();
        foreach (string e in t.Split(','))
        {
            if (!int.TryParse(e.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int v))
            {
                return null;
            }

            list.Add(v);
        }

        return [.. list];
    }

    /// <summary>
    /// 原版 <c>get_other_layers_print_sequence</c>：按 n 等分，每组 [起层, 止层, 耗材…]；n = 0 或序列为空时无组。
    /// 长度不是 n 的倍数或组长 ≤ 2 时返回 null（原版此时只有断言；我方判不支持）。
    /// </summary>
    internal static ToolOrderGroup[]? ParseGroups(int n, int[] seq)
    {
        if (n == 0 || seq.Length == 0 || (seq.Length == 1 && seq[0] == 0))
        {
            return [];
        }

        if (n < 0 || seq.Length % n != 0 || seq.Length / n <= 2)
        {
            return null;
        }

        int len = seq.Length / n;
        var groups = new ToolOrderGroup[n];
        for (int i = 0; i < n; i++)
        {
            var f = new int[len - 2];
            for (int k = 0; k < f.Length; k++)
            {
                f[k] = seq[(i * len) + 2 + k] - 1;
            }

            groups[i] = new ToolOrderGroup(seq[i * len], seq[(i * len) + 1], f);
        }

        return groups;
    }

    /// <summary>原版 <c>parse_cyclic_order</c>：逗号分隔的 1 起耗材号；非整数（须整项为整数）、越界、重复的项丢弃。</summary>
    internal static int[] ParseCyclicOrder(string text, int filamentCount)
    {
        var order = new List<int>();
        foreach (string token in text.Trim().Trim('"').Split(','))
        {
            if (int.TryParse(token.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int f)
                && f >= 1 && f <= filamentCount && !order.Contains(f - 1))
            {
                order.Add(f - 1);
            }
        }

        return [.. order];
    }
}
