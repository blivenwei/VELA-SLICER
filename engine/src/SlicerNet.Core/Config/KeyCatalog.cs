using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace SlicerNet.Core.Config;

/// <summary>
/// 配置键目录的运行时检查。只读内嵌的 <c>support_table.json</c>（由 scripts/gen-support-table.py 生成，代码不另设开关）。
/// 开关为 <c>on</c> 时，取非默认值的键：未编目（附录 A 键而 <c>readers</c> 与 <c>no_effect</c> 都空）记为 <see cref="Hit.Uncatalogued"/>；
/// 登记为"未生效"（<c>kind</c> = <c>not_applied</c>）的记为提示；读取与其余不起作用的键不记。附录 A 以外的键不在范围内。
/// </summary>
internal static class KeyCatalog
{
    /// <summary>诊断码（P1 记录，经 <c>M4InputsResult.ToWarnings</c> 映射到 <c>ConfigWarnings.NotApplied</c>）。</summary>
    public const string WarningCode = "W-NOTAPPLIED";

    /// <summary>未编目键取非默认值（生产）的消息号。</summary>
    public const string UncataloguedMessage = "W-NOTAPPLIED.uncatalogued_key";

    /// <summary>"未生效"键取非默认值的消息号。</summary>
    public const string NotAppliedMessage = "W-NOTAPPLIED.setting_ignored";

    /// <summary>未编目键在自检严格模式下的异常前缀。</summary>
    public const string UncataloguedCode = "UNCATALOGUED_KEY";

    private static readonly Lazy<Data> Table = new(Load);

    /// <summary>未编目键在自检严格模式下的内部错误（测试 / CI）。单列类型，P1 的其他异常出口不吞它。</summary>
    internal sealed class UncataloguedKeyException(string message) : InvalidOperationException(message);

    /// <summary>一条命中：键、取值（全局值，否则第一个与全局不同的局部值）、是否未编目（否则为"未生效"）。</summary>
    internal readonly record struct Hit(string Key, string Value, bool Uncatalogued);

    /// <summary>键在目录中的归类。</summary>
    internal enum Kind
    {
        /// <summary>附录 A 以外的键：不在本检查范围。</summary>
        Unknown,

        /// <summary>既无读取者也无不起作用登记。</summary>
        Uncatalogued,

        /// <summary>有读取者。</summary>
        Read,

        /// <summary>不起作用，改了不提示。</summary>
        NoEffect,

        /// <summary>未生效，改了提示。</summary>
        NotApplied,
    }

    /// <summary>表头开关 <c>strict_catalog</c> 为 <c>on</c>。</summary>
    internal static bool On => Table.Value.On;

    internal static Kind KindOf(string key) => Table.Value.Keys.TryGetValue(key, out Entry e) ? e.Kind : Kind.Unknown;

    /// <summary>键目录登记为不起作用或未生效（没有读取者）：取任何值都不改出件。</summary>
    internal static bool HasNoEffect(string key) => KindOf(key) is Kind.NoEffect or Kind.NotApplied;

    /// <summary>
    /// 检查全局生效配置与局部（物体、零件层）设置。全局：取值与 U1 缺省（数据文件 <c>u1_default</c>，没有时取原版缺省）不同；局部：取值与全局不同。
    /// 同一键只报一次，全局优先。开关为 <c>off</c> 时返回空。
    /// </summary>
    internal static IReadOnlyList<Hit> Check(EffectiveConfig global, IEnumerable<KeyValuePair<string, string>> locals)
    {
        ArgumentNullException.ThrowIfNull(global);
        ArgumentNullException.ThrowIfNull(locals);
        Data data = Table.Value;
        var hits = new List<Hit>();
        if (!data.On)
        {
            return hits;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (EffectiveValue v in global.Values)
        {
            if (Reportable(data, v.Key, out Entry e))
            {
                string text = v.LineText();
                if (!SameValue(text, e.Default, e.Text) && seen.Add(v.Key))
                {
                    hits.Add(new Hit(v.Key, text, e.Kind == Kind.Uncatalogued));
                }
            }
        }

        foreach ((string key, string value) in locals)
        {
            if (!seen.Contains(key) && Reportable(data, key, out Entry e))
            {
                string? globalText = global.Get(key)?.LineText();
                if (!SameValue(value, globalText ?? e.Default, e.Text) && seen.Add(key))
                {
                    hits.Add(new Hit(key, value, e.Kind == Kind.Uncatalogued));
                }
            }
        }

        return [.. hits.OrderBy(h => h.Key, StringComparer.Ordinal)];
    }

    private static bool Reportable(Data data, string key, out Entry entry) =>
        data.Keys.TryGetValue(key, out entry) && entry.Kind is Kind.Uncatalogued or Kind.NotApplied;

    /// <summary>"非默认"口径的取值比较：解析后比较，不是比文本——向量按元素集合（忽略槽位数），数值按值（<c>0.50</c> 与 <c>0.5</c> 同），布尔 <c>true</c> / <c>1</c>
    /// 同，其余逐字。文本类键（模板、脚本、插件参数）整段逐字比较，不按逗号拆。缺省未知（null）时空值算缺省。</summary>
    internal static bool SameValue(string value, string? defaultText, bool text = false)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (defaultText is null)
        {
            return value.Trim().Length == 0;
        }

        if (string.Equals(value, defaultText, StringComparison.Ordinal))
        {
            return true;
        }

        if (text)
        {
            return false;
        }

        List<string> a = Elements(value), b = Elements(defaultText);
        return a.TrueForAll(x => b.Exists(y => SameElement(x, y))) && b.TrueForAll(y => a.Exists(x => SameElement(x, y)));
    }

    private static List<string> Elements(string text)
    {
        var list = new List<string>();
        foreach (string raw in text.Split(','))
        {
            list.Add(raw.Trim().Trim('"'));
        }

        return list;
    }

    /// <summary>元素相等：逐字，或两边都是数（百分号要么都有要么都没有）且值相等，或布尔 <c>true</c>/<c>1</c>、<c>false</c>/<c>0</c>。</summary>
    private static bool SameElement(string x, string y)
    {
        if (string.Equals(x, y, StringComparison.Ordinal))
        {
            return true;
        }

        string bx = Bool(x), by = Bool(y);
        if (string.Equals(bx, by, StringComparison.Ordinal))
        {
            return true;
        }

        bool px = bx.EndsWith('%'), py = by.EndsWith('%');
        return px == py
            && double.TryParse(px ? bx[..^1] : bx, NumberStyles.Float, CultureInfo.InvariantCulture, out double dx)
            && double.TryParse(py ? by[..^1] : by, NumberStyles.Float, CultureInfo.InvariantCulture, out double dy)
            && dx == dy;

        static string Bool(string v) => v switch { "true" => "1", "false" => "0", _ => v };
    }

    private readonly record struct Entry(Kind Kind, string? Default, bool Text);

    private sealed record Data(bool On, Dictionary<string, Entry> Keys);

    private static Data Load()
    {
        using JsonDocument doc = JsonDocument.Parse(Support.SupportTableResource.ReadBytes());
        JsonElement root = doc.RootElement;
        // 表头开关是唯一来源。
        bool on = root.GetProperty("strict_catalog").GetString() switch
        {
            "on" => true,
            "off" => false,
            string other => throw new InvalidOperationException("support_table.json: strict_catalog is neither on nor off: " + other),
            null => throw new InvalidOperationException("support_table.json: strict_catalog is not a string"),
        };
        var keys = new Dictionary<string, Entry>(StringComparer.Ordinal);
        foreach (JsonElement k in root.GetProperty("keys").EnumerateArray())
        {
            string name = k.GetProperty("key").GetString() ?? throw new InvalidOperationException("support_table.json: key without a name");
            bool read = k.GetProperty("readers").GetArrayLength() > 0;
            Kind kind = Kind.Uncatalogued;
            if (read)
            {
                kind = Kind.Read;
            }
            else
            {
                foreach (JsonElement ne in k.GetProperty("no_effect").EnumerateArray())
                {
                    kind = ne.GetProperty("kind").GetString() == "not_applied" ? Kind.NotApplied : Kind.NoEffect;
                }
            }

            string? def = k.GetProperty("u1_default").ValueKind == JsonValueKind.String ? k.GetProperty("u1_default").GetString() : null;
            if (def is null && LixDefaults.TryGet(name, out LixDefaults.Entry lix))
            {
                def = lix.Default;
            }

            keys.Add(name, new Entry(kind, def, KeyRegistry.Find(name)?.Type == ConfigValueType.Text));
        }

        return new Data(on, keys);
    }
}
