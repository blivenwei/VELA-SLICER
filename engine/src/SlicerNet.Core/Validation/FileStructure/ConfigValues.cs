using System;
using System.Collections.Generic;
using System.Text;

namespace SlicerNet.Core.Validation.FileStructure;

/// <summary>
/// 作业配置的键值文本（来自 <c>config.ini</c> 或 G-code 的 CONFIG_BLOCK）。
/// 值文本为第一个 <c> = </c> 之后到行尾的全部字节，不去尾部空白。
/// </summary>
public sealed class ConfigValues
{
    private readonly Dictionary<string, string> values = new(StringComparer.Ordinal);

    /// <summary>键数。</summary>
    public int Count => values.Count;

    /// <summary>重复出现的键个数（后者覆盖前者）。</summary>
    public int DuplicateKeys { get; private set; }

    /// <summary><see cref="Source"/> 取值：调用方给出的 <c>config.ini</c>。</summary>
    public const string IniSource = "config.ini";

    /// <summary><see cref="Source"/> 取值：G-code 中的配置块。</summary>
    public const string BlockSource = "CONFIG_BLOCK";

    /// <summary>来源：<see cref="IniSource"/> 或 <see cref="BlockSource"/>。</summary>
    public string Source { get; }

    public ConfigValues(string source)
    {
        Source = source;
    }

    /// <summary>槽位布局的 <c>config.ini</c> 已由 <see cref="FilamentSlotFold"/> 折成逐耗材视图。</summary>
    public bool SlotFolded { get; private set; }

    /// <summary>折叠前的原文（<see cref="SlotFolded"/> 时；否则为 null）。X-RETRACT 按写出器同一取法重建配置视图时读它。</summary>
    public ConfigValues? Unfolded { get; private init; }

    /// <summary>槽位布局的 <c>config.ini</c> 无法折叠时的原因（X-STRUCTURE.17 据此拦截）；否则为 null。</summary>
    public string? SlotFoldError { get; private set; }

    /// <summary>返回一份副本：<paramref name="folded"/> 中的键换成逐耗材值文本，记 <see cref="SlotFolded"/>。</summary>
    internal ConfigValues WithFold(IReadOnlyDictionary<string, string> folded)
    {
        var c = new ConfigValues(Source) { DuplicateKeys = DuplicateKeys, SlotFolded = true, Unfolded = this };
        foreach (var kv in values)
        {
            c.values[kv.Key] = folded.TryGetValue(kv.Key, out string? f) ? f : kv.Value;
        }

        return c;
    }

    /// <summary>返回一份副本：键 <paramref name="key"/> 的值换成 <paramref name="value"/>（没有该键时加上）。用于 filament_map 的映射来源。</summary>
    internal ConfigValues WithValue(string key, string value)
    {
        var c = new ConfigValues(Source) { DuplicateKeys = DuplicateKeys, SlotFolded = SlotFolded, SlotFoldError = SlotFoldError, Unfolded = Unfolded };
        foreach (var kv in values)
        {
            c.values[kv.Key] = kv.Value;
        }

        c.values[key] = value;
        return c;
    }

    /// <summary>返回去掉 <paramref name="keys"/> 的副本（保留折叠状态与失败原因）。</summary>
    internal ConfigValues Without(IReadOnlyList<string> keys)
    {
        var c = new ConfigValues(Source) { DuplicateKeys = DuplicateKeys, SlotFolded = SlotFolded, SlotFoldError = SlotFoldError, Unfolded = Unfolded };
        foreach (var kv in values)
        {
            bool drop = false;
            foreach (string k in keys)
            {
                drop |= string.Equals(k, kv.Key, StringComparison.Ordinal);
            }

            if (!drop)
            {
                c.values[kv.Key] = kv.Value;
            }
        }

        return c;
    }

    /// <summary>记下折叠失败的原因（原文不变）。</summary>
    internal ConfigValues WithFoldError(string error)
    {
        SlotFoldError = error;
        return this;
    }

    /// <summary>读取 <c>config.ini</c> 文本：每行 <c>key = value</c>；空行与 <c>#</c>、<c>;</c> 开头的行忽略。</summary>
    public static ConfigValues ParseIni(ReadOnlySpan<byte> text)
    {
        var c = new ConfigValues(IniSource);
        foreach (var raw in text.Split((byte)'\n'))
        {
            var lineRange = raw;
            var line = text[lineRange];
            if (line.Length > 0 && line[^1] == (byte)'\r')
            {
                line = line[..^1];
            }

            if (line.IsEmpty || line[0] == (byte)'#' || line[0] == (byte)';')
            {
                continue;
            }

            c.TryAddLine(line);
        }

        return c;
    }

    /// <summary>加入一行 <c>key = value</c>（CONFIG_BLOCK 中已去掉开头的 <c>; </c>）。</summary>
    public bool TryAddLine(ReadOnlySpan<byte> line)
    {
        int eq = line.IndexOf(" = "u8);
        if (eq <= 0)
        {
            return false;
        }

        string key = Encoding.UTF8.GetString(line[..eq]).Trim();
        string value = Encoding.UTF8.GetString(line[(eq + 3)..]);
        if (!values.TryAdd(key, value))
        {
            DuplicateKeys++;
            values[key] = value;
        }

        return true;
    }

    /// <summary>全部键，按序数字节序排列（确定顺序）。</summary>
    public IReadOnlyList<string> Keys
    {
        get
        {
            var keys = new List<string>(values.Count);
            foreach (var kv in values)
            {
                keys.Add(kv.Key);
            }

            SlicerNet.Core.Collections.StableSort.Sort(keys, StringComparer.Ordinal);
            return keys;
        }
    }

    public bool Contains(string key) => values.ContainsKey(key);

    public bool TryGet(string key, out string value) => values.TryGetValue(key, out value!);

    /// <summary>按逗号分隔的数值向量；任一元素不是数值时返回 false。</summary>
    public bool TryGetNumbers(string key, out GcodeNumber[] numbers)
    {
        numbers = [];
        if (!TryGet(key, out string v))
        {
            return false;
        }

        return TryParseNumberList(v, out numbers);
    }

    /// <summary>按逗号分隔的元素个数（空值为 0）。</summary>
    public int ElementCount(string key)
    {
        if (!TryGet(key, out string v) || v.Trim().Length == 0)
        {
            return 0;
        }

        return v.Split(',').Length;
    }

    /// <summary>
    /// 多边形值 <c>x0xy0,x1xy1,…</c>（如 <c>0.5x1,270.5x1,…</c>）解析为 nm 点列；格式不对返回 false。
    /// </summary>
    public bool TryGetPolygon(string key, out (long X, long Y)[] points)
    {
        points = [];
        if (!TryGet(key, out string v))
        {
            return false;
        }

        v = v.Trim();
        if (v.Length == 0)
        {
            return true;
        }

        var parts = v.Split(',');
        var result = new (long, long)[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            string p = parts[i].Trim();
            int x = p.IndexOf('x', StringComparison.Ordinal);
            if (x <= 0
                || !GcodeNumber.TryParse(Encoding.ASCII.GetBytes(p[..x]), out var a)
                || !GcodeNumber.TryParse(Encoding.ASCII.GetBytes(p[(x + 1)..]), out var b))
            {
                return false;
            }

            result[i] = (a.Micros, b.Micros);
        }

        points = result;
        return true;
    }

    internal static bool TryParseNumberList(string v, out GcodeNumber[] numbers)
    {
        numbers = [];
        v = v.Trim();
        if (v.Length == 0)
        {
            return true;
        }

        var parts = v.Split(',');
        var r = new GcodeNumber[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!GcodeNumber.TryParse(Encoding.ASCII.GetBytes(parts[i].Trim()), out r[i]))
            {
                return false;
            }
        }

        numbers = r;
        return true;
    }
}
