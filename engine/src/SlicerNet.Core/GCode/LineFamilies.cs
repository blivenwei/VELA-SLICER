using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.GCode;

internal enum GcArgFormat
{
    /// <summary>整数（i）。</summary>
    Int,

    /// <summary>ASCII 字符串原样。</summary>
    Str,

    /// <summary>UTF-8 字符串原样（对象名：照原版保留非 ASCII；不得含控制字符）。</summary>
    Utf8,

    /// <summary>配置块的值：UTF-8 原样，可含 TAB（模板里的 TAB 照原版原样写出，原版 escape_string_cstyle 只转义换行、回车、反斜杠与引号）；不得含其他控制字符。</summary>
    ConfigValue,

    /// <summary>长度 nm，sN。</summary>
    NmS,

    /// <summary>长度 nm，fN。</summary>
    NmF,

    /// <summary>长度 nm，g6。</summary>
    NmG6,

    /// <summary>E 缩放整数（10^-N mm），sN。</summary>
    ScaledS,

    /// <summary>E 缩放整数（10^-N mm），fN。</summary>
    ScaledF,

    /// <summary>天然浮点量，sN。</summary>
    DoubleS,
}

/// <summary>一个参数的格式：类型 + 小数位（g6 / int / str 时为 0）。</summary>
internal readonly record struct GcArgSpec(GcArgFormat Format, int Decimals)
{
    public static GcArgSpec Parse(string text) => text switch
    {
        "int" => new(GcArgFormat.Int, 0),
        "str" => new(GcArgFormat.Str, 0),
        "utf8" => new(GcArgFormat.Utf8, 0),
        "cfg" => new(GcArgFormat.ConfigValue, 0),
        "nm/g6" => new(GcArgFormat.NmG6, 0),
        _ when text.StartsWith("nm/s", StringComparison.Ordinal) => new(GcArgFormat.NmS, Digit(text, 4)),
        _ when text.StartsWith("nm/f", StringComparison.Ordinal) => new(GcArgFormat.NmF, Digit(text, 4)),
        _ when text.StartsWith("dbl/s", StringComparison.Ordinal) => new(GcArgFormat.DoubleS, Digit(text, 5)),
        _ when text.Length == 5 && text[0] == 'e' && text[2] == '/' && text[3] == 's' => new(GcArgFormat.ScaledS, Digit(text, 4)),
        _ when text.Length == 5 && text[0] == 'e' && text[2] == '/' && text[3] == 'f' => new(GcArgFormat.ScaledF, Digit(text, 4)),
        _ => throw new InvalidDataException("unknown parameter format: " + text),
    };

    private static int Digit(string text, int index)
    {
        if (text.Length != index + 1 || text[index] < '0' || text[index] > '9')
        {
            throw new InvalidDataException("bad parameter format: " + text);
        }

        return text[index] - '0';
    }
}

internal readonly record struct GcArg(long Integer, double Real, string? Text)
{
    public static GcArg Of(long value) => new(value, 0, null);

    public static GcArg Of(double value) => new(0, value, null);

    public static GcArg Of(string value) => new(0, 0, value);
}

internal enum LineFamilyKind
{
    Template,
    G1Plain,
    G1Tower,
}

internal sealed class LineFamily
{
    internal LineFamily(string id, LineFamilyKind kind, string clause, IReadOnlyDictionary<string, GcArgSpec> parameters, IReadOnlyList<TemplateSegment> segments, IReadOnlyList<string> combos, IReadOnlyList<string> safetyCombos)
    {
        Combos = combos;
        SafetyCombos = safetyCombos;
        Id = id;
        Kind = kind;
        Clause = clause;
        Parameters = parameters;
        Segments = segments;
    }

    public string Id { get; }

    public LineFamilyKind Kind { get; }

    public string Clause { get; }

    public IReadOnlyDictionary<string, GcArgSpec> Parameters { get; }

    /// <summary>G1 族允许的参数组合（字母按写出顺序，例 "XYE"）。空表示不限。</summary>
    public IReadOnlyList<string> Combos { get; }

    /// <summary>只在换刀前安全移动中允许的组合（"Y"）。</summary>
    public IReadOnlyList<string> SafetyCombos { get; }

    /// <summary>模板族的片段（字面量或参数名）；G1 族为空。</summary>
    public IReadOnlyList<TemplateSegment> Segments { get; }
}

/// <summary>模板的一段：字面量字节，或参数名。</summary>
internal readonly record struct TemplateSegment(byte[]? Literal, string? Parameter);

/// <summary>
/// 行族表：嵌入资源 <c>GCode/Data/line_families.json</c> 的只读视图与渲染。代码只发出"行请求"（族 + 参数值），文本、空格、注释、数字格式全部来自数据。
/// </summary>
internal sealed class LineFamilyTable
{
    public const string ResourceName = "SlicerNet.Core.GCode.Data.line_families.json";

    private static readonly Lazy<LineFamilyTable> DefaultTable = new(() => Load(ReadResource()));

    private readonly Dictionary<string, LineFamily> _byId;
    private readonly List<LineFamily> _ordered;

    private LineFamilyTable(Dictionary<string, LineFamily> byId, List<LineFamily> ordered)
    {
        _byId = byId;
        _ordered = ordered;
    }

    public static LineFamilyTable Default => DefaultTable.Value;

    /// <summary>全部行族，按数据文件中的顺序。</summary>
    public IReadOnlyList<LineFamily> Families => _ordered;

    public LineFamily this[string id] =>
        _byId.TryGetValue(id, out LineFamily? f) ? f : throw new KeyNotFoundException("unknown line family: " + id);

    public static LineFamilyTable Load(ReadOnlySpan<byte> utf8Json)
    {
        using JsonDocument doc = JsonDocument.Parse(utf8Json.ToArray());
        var byId = new Dictionary<string, LineFamily>(StringComparer.Ordinal);
        var ordered = new List<LineFamily>();
        foreach (JsonElement f in doc.RootElement.GetProperty("families").EnumerateArray())
        {
            string id = f.GetProperty("id").GetString()!;
            string clause = f.GetProperty("clause").GetString()!;
            var parameters = new Dictionary<string, GcArgSpec>(StringComparer.Ordinal);
            if (f.TryGetProperty("params", out JsonElement ps))
            {
                foreach (JsonProperty p in ps.EnumerateObject())
                {
                    parameters.Add(p.Name, GcArgSpec.Parse(p.Value.GetString()!));
                }
            }

            LineFamilyKind kind = f.TryGetProperty("kind", out JsonElement k)
                ? k.GetString() switch
                {
                    "g1_plain" => LineFamilyKind.G1Plain,
                    "g1_tower" => LineFamilyKind.G1Tower,
                    var other => throw new InvalidDataException("unknown family kind: " + other),
                }
                : LineFamilyKind.Template;
            IReadOnlyList<TemplateSegment> segments = kind == LineFamilyKind.Template
                ? ParseTemplate(f.GetProperty("template").GetString()!, parameters, id)
                : [];
            var family = new LineFamily(id, kind, clause, parameters, segments, ReadList(f, "combos"), ReadList(f, "safety_combos"));
            if (!byId.TryAdd(id, family))
            {
                throw new InvalidDataException("duplicate line family: " + id);
            }

            ordered.Add(family);
        }

        return new LineFamilyTable(byId, ordered);
    }

    public static int RenderTemplate(LineFamily family, ReadOnlySpan<KeyValuePair<string, GcArg>> args, Span<byte> dest)
    {
        if (family.Kind != LineFamilyKind.Template)
        {
            throw new InvalidOperationException(family.Id + " is not a template family");
        }

        if (args.Length != family.Parameters.Count)
        {
            throw new ArgumentException("argument count mismatch for " + family.Id);
        }

        int n = 0;
        foreach (TemplateSegment seg in family.Segments)
        {
            if (seg.Literal is { } lit)
            {
                lit.CopyTo(dest[n..]);
                n += lit.Length;
                continue;
            }

            GcArg value = Find(args, seg.Parameter!, family.Id);
            n += Format(family.Parameters[seg.Parameter!], value, dest[n..]);
        }

        return n;
    }

    /// <summary>普通 G1 族：<c>G1[ X][ Y][ Z][ E][ F]</c>，单空格，顺序固定；写哪些参数由调用方（运动状态机的省略规则）决定，本方法只负责文本。</summary>
    public static int RenderG1Plain(LineFamily family, long? x, long? y, long? z, long? e, double? f, Span<byte> dest, bool safetyMove = false, double minFeed = SpeedPlanner.MinFeedMmPerMin)
    {
        if (family.Kind != LineFamilyKind.G1Plain)
        {
            throw new InvalidOperationException(family.Id + " is not a plain G1 family");
        }

        string combo = (x.HasValue ? "X" : string.Empty) + (y.HasValue ? "Y" : string.Empty) + (z.HasValue ? "Z" : string.Empty)
            + (e.HasValue ? "E" : string.Empty) + (f.HasValue ? "F" : string.Empty);
        bool allowed = family.Combos.Count == 0 || Contains(family.Combos, combo) || (safetyMove && Contains(family.SafetyCombos, combo));
        if (!allowed)
        {
            throw new InvalidOperationException("G1 parameter combination '" + combo + "' is not allowed in " + family.Id + " (S-GC-000 3.2.3-2(a))");
        }

        if (f is double feed)
        {
            SpeedPlanner.RequireFeed(feed, minFeed);
        }

        int n = Ascii("G1", dest);
        n += Param(family, "X", x, null, dest[n..]);
        n += Param(family, "Y", y, null, dest[n..]);
        n += Param(family, "Z", z, null, dest[n..]);
        n += Param(family, "E", e, null, dest[n..]);
        n += Param(family, "F", null, f, dest[n..]);
        return n;
    }

    /// <summary>塔 G1 族：<c>G1␣</c> + [<c>␣X</c>] + [<c>␣Y</c>] + gap 个空格 + [<c>␣E</c>] + [<c>␣F</c>]。gap ∈ {0,1,2} 由规划决定，本方法不推断。</summary>
    public static int RenderG1Tower(LineFamily family, long? x, long? y, long? e, long? f, int gap, Span<byte> dest)
    {
        if (family.Kind != LineFamilyKind.G1Tower)
        {
            throw new InvalidOperationException(family.Id + " is not a tower G1 family");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(gap);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(gap, 2);
        if (f is long feed)
        {
            SpeedPlanner.RequireFeed(feed); // 塔 F 为整数 mm/min（MotionState.TryTower）
        }

        int n = Ascii("G1 ", dest);
        n += Param(family, "X", x, null, dest[n..]);
        n += Param(family, "Y", y, null, dest[n..]);
        for (int i = 0; i < gap; i++)
        {
            dest[n++] = (byte)' ';
        }

        n += Param(family, "E", e, null, dest[n..]);
        n += Param(family, "F", f, null, dest[n..]);
        return n;
    }

    /// <summary>
    /// 塔墙圆弧（<c>move.tower_arc</c>）：<c>G2␣</c> / <c>G3␣</c> + [<c>␣X</c>] + [<c>␣Y</c>] + 两个空格 + <c>␣I␣J</c> + <c>␣E</c> + [<c>␣F</c>]。
    /// 原版生成器的圆弧行恒写 X、Y（两个记号），后处理去掉记号后留下两个空格〔照 Lix GCode.cpp〕。
    /// </summary>
    public static int RenderTowerArc(LineFamily family, bool ccw, long? x, long? y, long i, long j, long e, long? f, Span<byte> dest)
    {
        if (family.Kind != LineFamilyKind.G1Tower)
        {
            throw new InvalidOperationException(family.Id + " is not a tower family");
        }

        if (f is long feed)
        {
            SpeedPlanner.RequireFeed(feed);
        }

        int n = Ascii(ccw ? "G3 " : "G2 ", dest);
        n += Param(family, "X", x, null, dest[n..]);
        n += Param(family, "Y", y, null, dest[n..]);
        dest[n++] = (byte)' ';
        dest[n++] = (byte)' ';
        n += Param(family, "I", i, null, dest[n..]);
        n += Param(family, "J", j, null, dest[n..]);
        n += Param(family, "E", e, null, dest[n..]);
        n += Param(family, "F", f, null, dest[n..]);
        return n;
    }

    private static bool Contains(IReadOnlyList<string> list, string value)
    {
        foreach (string s in list)
        {
            if (string.Equals(s, value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static int Param(LineFamily family, string letter, long? integer, double? real, Span<byte> dest)
    {
        if (integer is null && real is null)
        {
            return 0;
        }

        dest[0] = (byte)' ';
        dest[1] = (byte)letter[0];
        GcArg arg = real is double r ? GcArg.Of(r) : GcArg.Of(integer!.Value);
        return 2 + Format(family.Parameters[letter], arg, dest[2..]);
    }

    private static int Format(GcArgSpec spec, GcArg value, Span<byte> dest) => spec.Format switch
    {
        GcArgFormat.Int => NumberFormatter.FormatFixed(value.Integer, 0, dest),
        GcArgFormat.Str => Ascii(value.Text ?? throw new ArgumentException("string argument missing"), dest),
        GcArgFormat.Utf8 => Utf8(value.Text ?? throw new ArgumentException("string argument missing"), dest, allowTab: false),
        GcArgFormat.ConfigValue => Utf8(value.Text ?? throw new ArgumentException("string argument missing"), dest, allowTab: true),
        GcArgFormat.NmS => NumberFormatter.FormatNm(value.Integer, spec.Decimals, dest, NumberFormatOptions.TokenS),
        GcArgFormat.NmF => NumberFormatter.FormatNm(value.Integer, spec.Decimals, dest, NumberFormatOptions.TokenF),
        GcArgFormat.NmG6 => NumberFormatter.FormatG6Nm(value.Integer, dest),
        GcArgFormat.ScaledS => NumberFormatter.FormatFixed(value.Integer, spec.Decimals, dest, NumberFormatOptions.TokenS),
        GcArgFormat.ScaledF => NumberFormatter.FormatFixed(value.Integer, spec.Decimals, dest, NumberFormatOptions.TokenF),
        GcArgFormat.DoubleS => NumberFormatter.FormatDoubleExact(value.Real, spec.Decimals, dest, NumberFormatOptions.TokenS),
        _ => throw new InvalidOperationException("unknown format"),
    };

    private static GcArg Find(ReadOnlySpan<KeyValuePair<string, GcArg>> args, string name, string familyId)
    {
        foreach (KeyValuePair<string, GcArg> kv in args)
        {
            if (string.Equals(kv.Key, name, StringComparison.Ordinal))
            {
                return kv.Value;
            }
        }

        throw new ArgumentException("missing argument '" + name + "' for " + familyId);
    }

    private static int Ascii(string text, Span<byte> dest)
    {
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c < 0x20 || c > 0x7E)
            {
                throw new ArgumentException("engine line text must be printable ASCII");
            }

            dest[i] = (byte)c;
        }

        return text.Length;
    }

    /// <summary>
    /// 严格 UTF-8（主机严格解码），不得含 C0 控制字符与 DEL；配置值（<paramref name="allowTab"/>）例外放行 TAB：
    /// 模板里的 TAB 由用户写入，原版配置块照原样写出〔照 Lix Config.cpp escape_string_cstyle，不转义 TAB〕，否则任何含 TAB 的模板都切成内部错误。
    /// </summary>
    private static int Utf8(string text, Span<byte> dest, bool allowTab)
    {
        foreach (char c in text)
        {
            if ((c < 0x20 && !(allowTab && c == '\t')) || c == 0x7F)
            {
                throw new ArgumentException("config value must not contain control characters (S-GC-000 §2)");
            }
        }

        var enc = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        return enc.GetBytes(text, dest);
    }

    private static List<TemplateSegment> ParseTemplate(string template, Dictionary<string, GcArgSpec> parameters, string id)
    {
        var segments = new List<TemplateSegment>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        int i = 0;
        while (i < template.Length)
        {
            int open = template.IndexOf('{', i);
            if (open < 0)
            {
                segments.Add(new TemplateSegment(Encoding.ASCII.GetBytes(template[i..]), null));
                break;
            }

            if (open > i)
            {
                segments.Add(new TemplateSegment(Encoding.ASCII.GetBytes(template[i..open]), null));
            }

            int close = template.IndexOf('}', open);
            string name = template[(open + 1)..close];
            if (!parameters.ContainsKey(name))
            {
                throw new InvalidDataException("template parameter '" + name + "' not declared in " + id);
            }

            used.Add(name);
            segments.Add(new TemplateSegment(null, name));
            i = close + 1;
        }

        if (used.Count != parameters.Count)
        {
            throw new InvalidDataException("declared but unused parameters in " + id);
        }

        return segments;
    }

    private static List<string> ReadList(JsonElement family, string name)
    {
        var list = new List<string>();
        if (family.TryGetProperty(name, out JsonElement arr))
        {
            foreach (JsonElement e in arr.EnumerateArray())
            {
                list.Add(e.GetString()!);
            }
        }

        return list;
    }

    private static byte[] ReadResource()
    {
        using Stream s = typeof(LineFamilyTable).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException("embedded resource missing: " + ResourceName);
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }
}
