using System;
using System.Collections.Generic;
using SlicerNet.Core.GCode;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Estimate;

/// <summary>估算输入不满足前置条件（逐耗材键缺失或元素个数不符；退出码 5）。</summary>
internal sealed class EstimateInputException(string message) : Exception(message);

/// <summary>映射行的三种状态（缺键与有键但不可解析必须区分）。</summary>
internal enum MapState : byte
{
    Present,
    Missing,
    Unparsable,
}

/// <summary>
/// 估算从 G-code 配置块读取的输入（管线与独立运行同一条路径）。耗材数取 <c>filament_type</c> 的元素个数；<c>filament_diameter</c>、<c>filament_density</c>、
/// <c>filament_cost</c> 缺失或个数不符为前置条件失败；<c>nozzle_diameter</c> 的元素个数为物理头数；<c>filament_map</c> 缺失或不可解析不失败。
/// </summary>
internal sealed record EstimateConfig(
    int FilamentCount, int HeadCount, double[] Diameter, double[] Density, double[] Cost, string[] FilamentType, MapState MapState, FilamentMap? Map)
{
    /// <summary>配置块 <c>machine_max_jerk_x</c> 首值（标杆口径的缺省拐角速度）；缺键或不可解析时为固件缺省。</summary>
    public double JerkX { get; init; } = MachineDefaults.SquareCornerVelocity;

    /// <summary>配置块 <c>machine_tool_change_time</c>（标杆口径每次换刀的固定时长）；缺键或不可解析时为 0。</summary>
    public double ToolChangeTime { get; init; }

    /// <summary>配置块 <c>disable_m73</c>：为 1 时不插入 M73 进度行〔Lix GCode/GCodeProcessor.cpp〕；缺键或不可解析时为假（原版缺省 0）。</summary>
    public bool DisableM73 { get; init; }

    /// <summary>配置块 <c>gcode_add_line_number</c>：为 1 时输出字节每行加 <c>N{序号} </c>（<see cref="GCode.LineNumbers"/>）；缺键或不可解析时为假（原版缺省 0）。</summary>
    public bool LineNumbers { get; init; }

    /// <summary>配置块 <c>gcode_skip_config_block</c>：为 1 时输出字节不含配置块（<see cref="GCode.ConfigBlock"/>）；缺键或不可解析时为假（原版缺省 0）。</summary>
    public bool SkipConfigBlock { get; init; }

    /// <summary>配置块 <c>z_offset</c>（mm，可为负；预览换回打印坐标用）；缺键或不可解析时为 0。估算只用相邻点之差，不用它。</summary>
    public double ZOffset { get; init; }

    /// <summary>配置块 <c>extruder_offset</c> 每头一点（mm，按物理头号；预览用）；缺键为 null，不可解析的元素按 (0, 0)。</summary>
    public (double X, double Y)[]? HeadOffsets { get; init; }

    public const string BlockStart = "; CONFIG_BLOCK_START";
    public const string BlockEnd = "; CONFIG_BLOCK_END";

    public static EstimateConfig Read(IEnumerable<string> lines) =>
        FromKeys(ReadKeys(lines) ?? throw new EstimateInputException("the G-code has no config block"));

    /// <summary>配置块的键值（<c>; 键 = 值</c> 的行，同键取先出现者）；没有配置块时为 null。<see cref="Read"/> 只由它决定，两份文本的键值相同即配置相同。</summary>
    internal static Dictionary<string, string>? ReadKeys(IEnumerable<string> lines)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var reader = new KeyReader();
        foreach (string l in lines)
        {
            reader.Push(l);
        }

        return reader.Keys;
    }

    /// <summary><see cref="ReadKeys"/> 的逐行形式：按文本行序逐行推入，结果与对同一批行调用 <see cref="ReadKeys"/> 相同。</summary>
    internal sealed class KeyReader
    {
        private readonly Dictionary<string, string> _keys = new(StringComparer.Ordinal);
        private bool _inBlock;
        private bool _seen;

        /// <summary>到此为止读到的键值；还没见过配置块时为 null。</summary>
        public Dictionary<string, string>? Keys => _seen ? _keys : null;

        public void Push(string l)
        {
            if (l == BlockStart)
            {
                _inBlock = _seen = true;
            }
            else if (l == BlockEnd)
            {
                _inBlock = false;
            }
            else if (_inBlock && l.StartsWith("; ", StringComparison.Ordinal))
            {
                int eq = l.IndexOf(" = ", StringComparison.Ordinal);
                if (eq > 2)
                {
                    _ = _keys.TryAdd(l[2..eq], l[(eq + 3)..]);
                }
            }
        }
    }

    internal static EstimateConfig FromKeys(Dictionary<string, string> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        double jerkX = Scalar(keys, "machine_max_jerk_x") ?? MachineDefaults.SquareCornerVelocity;
        bool disableM73 = keys.TryGetValue("disable_m73", out string? m73) && m73.Trim() is "1" or "true";
        bool lineNumbers = keys.TryGetValue("gcode_add_line_number", out string? ln) && ln.Trim() is "1" or "true";
        bool skipConfigBlock = keys.TryGetValue("gcode_skip_config_block", out string? sc) && sc.Trim() is "1" or "true";
        double toolChange = Scalar(keys, "machine_tool_change_time") ?? 0;
        double zOffset = Signed(keys, "z_offset") ?? 0;
        (double X, double Y)[]? headOffsets = Points(keys, "extruder_offset");
        string[] types = Required(keys, "filament_type").Split(';');   // 字符串向量以 ; 分隔（数值向量以 , 分隔）
        int n = types.Length;
        int heads = Required(keys, "nozzle_diameter").Split(',').Length;
        double[] diameter = Vector(keys, "filament_diameter", n), density = Vector(keys, "filament_density", n), cost = Vector(keys, "filament_cost", n);
        if (!keys.TryGetValue("filament_map", out string? mapText))
        {
            return new EstimateConfig(n, heads, diameter, density, cost, types, MapState.Missing, null) { JerkX = jerkX, ToolChangeTime = toolChange, ZOffset = zOffset, HeadOffsets = headOffsets, DisableM73 = disableM73, LineNumbers = lineNumbers, SkipConfigBlock = skipConfigBlock };
        }

        FilamentMap? map = ConfigBlockMap.Parse(mapText, n, heads);
        return new EstimateConfig(n, heads, diameter, density, cost, types, map is null ? MapState.Unparsable : MapState.Present, map) { JerkX = jerkX, ToolChangeTime = toolChange, ZOffset = zOffset, HeadOffsets = headOffsets, DisableM73 = disableM73, LineNumbers = lineNumbers, SkipConfigBlock = skipConfigBlock };
    }

    /// <summary>账本的输入：映射为从 1 起的头号列表（不可解析时 <see cref="LedgerInputs.MapUnparsable"/>）。</summary>
    public LedgerInputs LedgerInputs(int? preToolFilament) => MapState switch
    {
        MapState.Present => new LedgerInputs(FilamentCount, HeadCount, OneBased(Map!), preToolFilament),
        MapState.Unparsable => new LedgerInputs(FilamentCount, HeadCount, null, preToolFilament, MapUnparsable: true),
        _ => new LedgerInputs(FilamentCount, HeadCount, null, preToolFilament),
    };

    /// <summary>逻辑 → 物理头（从 0 起），扫描器与计时用；与账本同一口径（单耗材缺键时恒等）。</summary>
    public IReadOnlyList<int?> HeadsOf() => LedgerScanner.HeadsOf(LedgerInputs(null));

    private static int[] OneBased(FilamentMap map)
    {
        var r = new int[map.Count];
        for (int i = 0; i < r.Length; i++)
        {
            r[i] = map.ToolOf(new Model.FilamentId(i)).Value + 1;
        }

        return r;
    }

    /// <summary>标量或向量键的首值（非负有限数）；缺键或不可解析时为 null。</summary>
    private static double? Scalar(Dictionary<string, string> keys, string key) =>
        keys.TryGetValue(key, out string? v) && EstimateFormat.TryParseNano(v.Split(',')[0].AsSpan().Trim(), out Int128 nano) && nano >= 0
            ? EstimateFormat.ToDouble(nano)
            : null;

    /// <summary>标量键（可为负的有限数）；缺键或不可解析时为 null。</summary>
    private static double? Signed(Dictionary<string, string> keys, string key) =>
        keys.TryGetValue(key, out string? v) && EstimateFormat.TryParseNano(v.AsSpan().Trim(), out Int128 nano) ? EstimateFormat.ToDouble(nano) : null;

    /// <summary>点向量键（<c>AxB</c>，以 , 分隔）；缺键为 null，不可解析的元素按 (0, 0)。</summary>
    private static (double X, double Y)[]? Points(Dictionary<string, string> keys, string key)
    {
        if (!keys.TryGetValue(key, out string? v))
        {
            return null;
        }

        string[] parts = v.Split(',');
        var r = new (double X, double Y)[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            ReadOnlySpan<char> p = parts[i].AsSpan().Trim();
            int x = p.IndexOf('x');
            if (x > 0 && EstimateFormat.TryParseNano(p[..x], out Int128 a) && EstimateFormat.TryParseNano(p[(x + 1)..], out Int128 b))
            {
                r[i] = (EstimateFormat.ToDouble(a), EstimateFormat.ToDouble(b));
            }
        }

        return r;
    }

    private static string Required(Dictionary<string, string> keys, string key) =>
        keys.TryGetValue(key, out string? v) && v.Length > 0 ? v : throw new EstimateInputException("config block lacks " + key);

    private static double[] Vector(Dictionary<string, string> keys, string key, int n)
    {
        string[] parts = Required(keys, key).Split(',');
        if (parts.Length != n)
        {
            throw new EstimateInputException(key + " has " + parts.Length + " elements, filament_type has " + n);
        }

        var v = new double[n];
        for (int i = 0; i < n; i++)
        {
            v[i] = EstimateFormat.TryParseNano(parts[i].AsSpan().Trim(), out Int128 nano)
                ? EstimateFormat.ToDouble(nano)
                : throw new EstimateInputException(key + " element " + i + " is not a number");
        }

        return v;
    }
}
