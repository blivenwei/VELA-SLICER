using System;
using System.Collections.Generic;
using System.Text;
using SlicerNet.Core.Validation.Parsing;

namespace SlicerNet.Core.Validation.FileStructure;

/// <summary>成对区段的起止行。</summary>
public readonly record struct Section(long Start, long End);

/// <summary>
/// 文件结构索引：预扫描得到的事实，不做判定。标记匹配：注释去掉 <c>;</c> 与首尾空白后字节精确比较。
/// </summary>
public sealed class StructureIndex
{
    private readonly List<long> layers = new();
    private readonly List<Section> towers = new();
    private readonly List<Section> cpBlocks = new();
    private readonly List<Section> objectSections = new();
    private readonly List<string> definedObjects = new();
    private readonly List<(string Key, string Value)> header = new();
    private long towerOpen = -1;
    private long cpOpen = -1;
    private long objectOpen = -1;
    private long primeOpen = -1;
    private Section? primeSection;
    private bool primeBad;
    private bool inHeader;
    private bool inConfig;
    private int keyBlock;

    public Section? HeaderBlock { get; private set; }

    public Section? ExecutableBlock { get; private set; }

    /// <summary>第一个配置块。</summary>
    public Section? ConfigBlock { get; private set; }

    /// <summary>配置块个数。</summary>
    public int ConfigBlockCount { get; private set; }

    /// <summary>第一个配置块中的键值；没有配置块为 null。</summary>
    public ConfigValues? Config { get; private set; }

    /// <summary>原版认作配置块的第一个块中按原版读法读不出的第一个校验键及其行号（<see cref="ValidatorKeyParse"/>）；没有为 null。</summary>
    public (string Key, long Line)? UnreadableKey { get; private set; }

    /// <summary>是否出现过原版认作配置块起点的行（行首为 <c>; CONFIG_BLOCK_START</c>）；没有时原版不予校验。</summary>
    public bool HasValidatorBlock => keyBlock != 0;

    /// <summary>头块中 <c>; key: value</c> 行，按出现顺序。</summary>
    public IReadOnlyList<(string Key, string Value)> Header => header;

    /// <summary><c>;LAYER_CHANGE</c> 的行号。</summary>
    public IReadOnlyList<long> Layers => layers;

    /// <summary>塔段（<c>; WIPE_TOWER_START</c> … <c>END</c>）。</summary>
    public IReadOnlyList<Section> TowerSections => towers;

    /// <summary>CP 块（<c>; CP TOOLCHANGE START</c> … <c>END</c>）。</summary>
    public IReadOnlyList<Section> CpBlocks => cpBlocks;

    /// <summary>对象片段（<c>EXCLUDE_OBJECT_START</c> … <c>END</c>）。</summary>
    public IReadOnlyList<Section> ObjectSections => objectSections;

    /// <summary><c>EXCLUDE_OBJECT_DEFINE</c> 的 NAME，按出现顺序。</summary>
    public IReadOnlyList<string> DefinedObjects => definedObjects;

    /// <summary>不成对的塔标记数（重复 START、孤立 END、文件结束仍未关闭）。</summary>
    public int UnbalancedTowerMarkers { get; private set; }

    /// <summary>
    /// 起打前预挤区段（<c>; CP PRIMING START</c> 到 <c>; CP PRIMING END</c>）：全文件恰有一对、不嵌套、都在第一个 <c>;LAYER_CHANGE</c> 之前时为该段，
    /// 否则为 null（标记缺失、不成对、重复或嵌套，预挤口径一律不适用）。
    /// </summary>
    public Section? PrimingSection => primeBad ? null : primeSection;

    /// <summary>第一个 <c>;LAYER_CHANGE</c> 之后第一个可解析的 <c>;Z:</c>（首层层顶，与 <see cref="State.MachineState.FirstLayerZ"/> 同口径）；没有为 null。</summary>
    public long? FirstLayerZ { get; private set; }

    public int UnbalancedCpMarkers { get; private set; }

    public int UnbalancedObjectMarkers { get; private set; }

    public int PrintEndCount { get; private set; }

    /// <summary>最后一个 <c>PRINT_END</c> 的行号；收尾区从这里起算。没有为 null。</summary>
    public long? LastPrintEndLine { get; private set; }

    /// <summary>第一行开关行 <c>; u1tco_switches = …</c> 的值文本与行号（X-STRUCTURE.15）；没有为 null。</summary>
    public (string Value, long Line)? SwitchLine { get; private set; }

    /// <summary>第一行分道塔计划行 <c>; u1tco_lane_plan = …</c> 的行号（X-STRUCTURE.15 (b)）；没有为 null。</summary>
    public long? LanePlanLine { get; private set; }

    /// <summary>开关行（<c>; u1tco_switches = …</c>，键名去空白后不分大小写）出现的次数（多于 1 行即拦截）。</summary>
    public int SwitchLineCount { get; private set; }

    /// <summary><c>CONFIG_BLOCK_START</c> 之后到文件末尾都没有 <c>CONFIG_BLOCK_END</c>（其后的标记与开关行都被当成配置行）。</summary>
    public bool ConfigBlockUnclosed { get; private set; }

    /// <summary><c>HEADER_BLOCK_START</c> 之后到文件末尾都没有 <c>HEADER_BLOCK_END</c>。</summary>
    public bool HeaderBlockUnclosed { get; private set; }

    public int BedMeshCount { get; private set; }

    /// <summary>全文件 <c>M118</c> 行数。</summary>
    public int M118Count { get; private set; }

    /// <summary>T 类命令词行数（含不合格的）。</summary>
    public int ToolCommandCount { get; private set; }

    /// <summary>头块 <c>; total layer number:</c> 的值。</summary>
    public int? TotalLayerNumber { get; private set; }

    internal void Observe(GcodeLine line)
    {
        long n = line.LineNumber;
        ObserveValidatorKeys(line, n);
        if (line.Kind == CommandKind.None && line.HasComment)
        {
            ObserveComment(line, n);
            return;
        }

        if (line.Kind == CommandKind.Standard)
        {
            if (line.Letter == 'T')
            {
                ToolCommandCount++;
            }
            else if (line.Is('M', 118))
            {
                M118Count++;
            }

            return;
        }

        if (line.Kind != CommandKind.Extended)
        {
            return;
        }

        switch (line.CommandName)
        {
            case "PRINT_END":
                // 与 X-STRUCTURE.20、V-A.9 的收尾区判定同一口径：畸形行不算 PRINT_END（收尾区只会更晚开始、缺 PRINT_END 只会更早报，均偏严）。
                if (!line.IsMalformed)
                {
                    PrintEndCount++;
                    LastPrintEndLine = line.LineNumber;
                }

                break;
            case "BED_MESH_CALIBRATE":
                BedMeshCount++;
                break;
            case "EXCLUDE_OBJECT_DEFINE":
                if (line.TryGetExtendedParameter("NAME"u8, out var name))
                {
                    definedObjects.Add(Encoding.UTF8.GetString(name));
                }

                break;
            case "EXCLUDE_OBJECT_START":
                if (objectOpen >= 0)
                {
                    UnbalancedObjectMarkers++;
                }

                objectOpen = n;
                break;
            case "EXCLUDE_OBJECT_END":
                if (objectOpen < 0)
                {
                    UnbalancedObjectMarkers++;
                }
                else
                {
                    objectSections.Add(new Section(objectOpen, n));
                    objectOpen = -1;
                }

                break;
            default:
                break;
        }
    }

    // 校验键读取照原版自己的配置块认法，与上面的结构索引分开：整行（行尾 \r 已去）以 "; CONFIG_BLOCK_START" 开头进块，
    // 以 "; CONFIG_BLOCK_END" 开头即停（只读第一个块）；块内只读行首就是 "; " 的行，每次出现都读（重复键前一次读不出也算）。
    // 超长行只存开头部分，值不完整，不在此读（超长本身由 X-STRUCTURE 拦截）。
    private void ObserveValidatorKeys(GcodeLine line, long n)
    {
        if (keyBlock == 2)
        {
            return;
        }

        var b = WithoutLineNumber(line);
        if (keyBlock == 0)
        {
            if (b.StartsWith("; CONFIG_BLOCK_START"u8))
            {
                keyBlock = 1;
            }

            return;
        }

        if (b.StartsWith("; CONFIG_BLOCK_END"u8))
        {
            keyBlock = 2;
            return;
        }

        if (UnreadableKey is null
            && b.StartsWith("; "u8)
            && (line.RawTraits & RawLineTraits.Overlong) == 0
            && ValidatorKeyParse.Unreadable(b[2..]) is string bad)
        {
            UnreadableKey = (bad, n);
        }
    }

    /// <summary>
    /// 去掉行首 <c>N{序号} </c>（<c>gcode_add_line_number</c>：原版导出时逐行加，固件跳过）后的整行；没有行号前缀时即原行。
    /// 行号是否合规由 X-STRUCTURE.7 判。
    /// </summary>
    private static ReadOnlySpan<byte> WithoutLineNumber(GcodeLine line)
    {
        var b = line.Bytes;
        if ((line.Traits & LineTraits.LineNumberPrefix) == 0)
        {
            return b;
        }

        int i = 0;
        while (i < b.Length && b[i] is (byte)' ' or (byte)'\t')
        {
            i++;
        }

        i++; // N
        while (i < b.Length && b[i] is >= (byte)'0' and <= (byte)'9')
        {
            i++;
        }

        if (i < b.Length && b[i] == (byte)' ')
        {
            i++; // 原版只加一个空格
        }

        return b[i..];
    }

    private void ObserveComment(GcodeLine line, long n)
    {
        var c = line.CommentTrimmed;
        if (!inConfig)
        {
            // 键名按第一个 '=' 之前的文本去首尾空白、不分大小写比较（"u1tco_switches=…"、"U1TCO_SWITCHES = …" 都认）。
            int eq = c.IndexOf((byte)'=');
            var key = eq > 0 ? GcodeLine.Trim(c[..eq]) : default;
            if (eq > 0 && System.Text.Ascii.EqualsIgnoreCase(key, "u1tco_switches"u8))
            {
                // 值为第一个 '=' 之后的文本去首尾空白；空值按空串（不可解析，X-STRUCTURE.15 (c)）。
                SwitchLineCount++;
                SwitchLine ??= (Encoding.UTF8.GetString(c[(eq + 1)..]).Trim(), n);
            }
            else if (eq > 0 && System.Text.Ascii.EqualsIgnoreCase(key, "u1tco_lane_plan"u8))
            {
                LanePlanLine ??= n;
            }
        }

        if (inConfig)
        {
            if (c.SequenceEqual("CONFIG_BLOCK_END"u8))
            {
                inConfig = false;
                ConfigBlock = new Section(ConfigBlock!.Value.Start, n);
                return;
            }

            // 值文本保留尾部空白：取原注释去掉开头的一个空格。
            var raw = line.Comment;
            if (raw.Length > 0 && raw[0] == (byte)' ')
            {
                raw = raw[1..];
            }

            Config!.TryAddLine(raw);
            return;
        }

        if (inHeader)
        {
            if (c.SequenceEqual("HEADER_BLOCK_END"u8))
            {
                inHeader = false;
                HeaderBlock = new Section(HeaderBlock!.Value.Start, n);
                return;
            }

            int colon = c.IndexOf(": "u8);
            if (colon > 0)
            {
                string key = Encoding.UTF8.GetString(c[..colon]);
                string value = Encoding.UTF8.GetString(c[(colon + 2)..]);
                header.Add((key, value));
                if (key == "total layer number" && GcodeNumber.TryParse(Encoding.ASCII.GetBytes(value.Trim()), out var v) && v.TryGetInt32(out int total))
                {
                    TotalLayerNumber = total;
                }
            }

            return;
        }

        var marker = Markers.Classify(line, out var payload);
        if (marker == MarkerKind.LayerChange)
        {
            layers.Add(n);
        }
        else if (marker == MarkerKind.Z)
        {
            if (layers.Count == 1 && FirstLayerZ is null && GcodeNumber.TryParse(payload, out var z))
            {
                FirstLayerZ = z.Micros;
            }
        }
        else if (marker == MarkerKind.PrimeStart)
        {
            if (primeOpen >= 0 || primeSection is not null || layers.Count > 0)
            {
                primeBad = true;
            }

            primeOpen = n;
        }
        else if (marker == MarkerKind.PrimeEnd)
        {
            if (primeOpen < 0 || primeSection is not null || layers.Count > 0)
            {
                primeBad = true;
            }
            else
            {
                primeSection = new Section(primeOpen, n);
            }

            primeOpen = -1;
        }
        else if (marker == MarkerKind.TowerStart)
        {
            if (towerOpen >= 0)
            {
                UnbalancedTowerMarkers++;
            }

            towerOpen = n;
        }
        else if (marker == MarkerKind.TowerEnd)
        {
            if (towerOpen < 0)
            {
                UnbalancedTowerMarkers++;
            }
            else
            {
                towers.Add(new Section(towerOpen, n));
                towerOpen = -1;
            }
        }
        else if (marker == MarkerKind.CpStart)
        {
            if (cpOpen >= 0)
            {
                UnbalancedCpMarkers++;
            }

            cpOpen = n;
        }
        else if (marker == MarkerKind.CpEnd)
        {
            if (cpOpen < 0)
            {
                UnbalancedCpMarkers++;
            }
            else
            {
                cpBlocks.Add(new Section(cpOpen, n));
                cpOpen = -1;
            }
        }
        else if (c.SequenceEqual("HEADER_BLOCK_START"u8))
        {
            if (HeaderBlock is null)
            {
                inHeader = true;
                HeaderBlock = new Section(n, -1);
            }
        }
        else if (c.SequenceEqual("EXECUTABLE_BLOCK_START"u8))
        {
            ExecutableBlock = new Section(n, -1);
        }
        else if (c.SequenceEqual("EXECUTABLE_BLOCK_END"u8))
        {
            ExecutableBlock = new Section(ExecutableBlock?.Start ?? -1, n);
        }
        else if (c.SequenceEqual("CONFIG_BLOCK_START"u8))
        {
            ConfigBlockCount++;
            if (Config is null)
            {
                inConfig = true;
                Config = new ConfigValues(ConfigValues.BlockSource);
                ConfigBlock = new Section(n, -1);
            }
        }
    }

    internal void Complete()
    {
        if (towerOpen >= 0)
        {
            UnbalancedTowerMarkers++;
        }

        if (cpOpen >= 0)
        {
            UnbalancedCpMarkers++;
        }

        if (objectOpen >= 0)
        {
            UnbalancedObjectMarkers++;
        }

        if (primeOpen >= 0)
        {
            primeBad = true;
        }

        towerOpen = cpOpen = objectOpen = primeOpen = -1;
        ConfigBlockUnclosed = inConfig;
        HeaderBlockUnclosed = inHeader;
        inHeader = false;
        inConfig = false;
    }
}
