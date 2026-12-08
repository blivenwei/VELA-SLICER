using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 进度标记（<c>u1tco_progress_markers</c>）：P8 写完之后、P9 之前对写出流插入 <c>M400</c> 与 <c>M118 TCO …</c>。
/// 原版做法〔U1-TCO Core RC1 ProgressMarkers.cpp；读行为后自写〕：按文件次序逐行处理，只在 <c>; EXECUTABLE_BLOCK_START</c> 之后、<c>; EXECUTABLE_BLOCK_END</c> 之前插；命令词转大写比较。
/// 开打阶段：第一个 <c>;LAYER_CHANGE</c> 之前，19 个阶段命令（<see cref="StartPhases"/>）与 <c>T{n}</c> 行，每条之前 <c>M400</c> + <c>START_PHASE {seq} 0
/// {tool}</c>，至多 39 条，之后再一条收尾。
/// 换刀：第 i 个 <c>T{n}</c> 行（1 起）在 i ≤ 50 或 (i − 50) mod k = 0 时，之前 <c>M400</c> + <c>TC_BEGIN {seq} {layer} {n}</c>，其后 <c>TC_END</c>；k =
/// max(1, ⌈(N − 50) ÷ 50⌉)，N 为全文件换刀次数。
/// 换层：<c>;LAYER_CHANGE</c> 之后，第 j 层（1 起）在 (j − 1) mod k_L = 0 时 <c>LAYER {seq} {layer} {tool}</c>，不加 <c>M400</c>；k_L = max(1, ⌈层数 ÷ 60⌉)。
/// 全文件 <c>M118</c> ≤ 300：先到先得，模板中已有的 <c>M118</c> 读到时计入；放不下的标记不插，之后不重算。标记行登记在 <see cref="GcStream.MarkerLines"/>：P9 计时时不计。
/// </summary>
internal static class ProgressMarkers
{
    internal const string SwitchKey = "u1tco_progress_markers";

    private const int MaxM118Lines = 300;
    private const int StartLines = 40;
    private const int FullToolchanges = 50;
    private const int LayerLines = 60;

    /// <summary>原版 <c>start_phases()</c> 的 19 个阶段命令（大写；<c>T{n}</c> 另判）。</summary>
    private static readonly HashSet<string> StartPhases = new(StringComparer.Ordinal)
    {
        "G28", "DEFECT_DETECT_NOODLE_FIRST", "DEFECT_DETECTION_DETECT_BED", "SM_PRINT_CHECK_SWITCH_EXTRUDER",
        "SM_PRINT_EXTRUDER_PREHEAT", "SM_PRINT_AUTO_FEED", "SM_PRINT_FLOW_CALIBRATE", "SM_PRINT_PREEXTRUDE_FILAMENT",
        "MOVE_TO_DISCARD_FILAMENT_POSITION", "ROUGHLY_CLEAN_NOZZLE_WITH_DISCARD", "ROUGHLY_CLEAN_NOZZLE",
        "MOVE_TO_XY_IDLE_POSITION_EXTRUDER", "DETECT_BED_PLATE", "FINELY_CLEAN_NOZZLE_STAGE_1", "FINELY_CLEAN_NOZZLE_STAGE_2",
        "M109", "M190", "WAIT_CHAMBER_TEMP", "BED_MESH_CALIBRATE",
    };

    private enum Stage : byte
    {
        Header,
        Start,
        Body,
        End,
    }

    private enum Kind : byte
    {
        Phase,
        Layer,
        Toolchange,
    }

    /// <summary>一处标记：物理位置（宿主下标、附属行下标，宿主为 −1）、种类、序号、层号、工具。</summary>
    private readonly record struct Candidate(int Host, int After, Kind Kind, int Seq, int Layer, int Tool);

    public static int Insert(GcStream stream, LineFamilyTable families, int totalToolchanges, int layerCount)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(families);
        GcStream.LineList lines = stream.Lines;
        int toolchangeStep = totalToolchanges > FullToolchanges
            ? Math.Max(1, CeilDiv(totalToolchanges - FullToolchanges, (MaxM118Lines - StartLines - LayerLines - (2 * FullToolchanges)) / 2))
            : 1;
        int layerStep = Math.Max(1, CeilDiv(Math.Max(0, layerCount), LayerLines));
        var kept = new List<Candidate>();
        var stage = Stage.Header;
        int m118 = 0, startLines = 0, seq = 0, layer = 0, toolchanges = 0, tool = 0;

        bool Reserve(int n)
        {
            if (m118 + n > MaxM118Lines)
            {
                return false;
            }

            m118 += n;
            return true;
        }

        void Visit(ReadOnlySpan<byte> text, int host, int after)
        {
            ReadOnlySpan<byte> word = Word(text);
            if (System.Text.Ascii.EqualsIgnoreCase(word, "M118"u8))
            {
                m118++; // 文件中已有的 M118 读到时计入上限
            }

            int t = ToolOf(word);
            switch (stage)
            {
                case Stage.Header:
                    if (text.StartsWith("; EXECUTABLE_BLOCK_START"u8))
                    {
                        stage = Stage.Start;
                    }

                    break;
                case Stage.Start:
                    if (text.StartsWith(";LAYER_CHANGE"u8))
                    {
                        stage = Stage.Body;
                        if (Reserve(1))
                        {
                            kept.Add(new Candidate(host, after, Kind.Phase, ++seq, 0, tool)); // 开打序列结束
                        }
                    }
                    else if ((t >= 0 || IsStartPhase(word)) && startLines < StartLines - 1 && Reserve(1))
                    {
                        startLines++;
                        kept.Add(new Candidate(host, after, Kind.Phase, ++seq, 0, tool));
                    }

                    break;
                case Stage.Body:
                    if (text.StartsWith("; EXECUTABLE_BLOCK_END"u8))
                    {
                        stage = Stage.End;
                    }
                    else if (t >= 0)
                    {
                        toolchanges++;
                        bool sampled = toolchanges <= FullToolchanges || (toolchanges - FullToolchanges) % toolchangeStep == 0;
                        if (sampled && Reserve(2))
                        {
                            kept.Add(new Candidate(host, after, Kind.Toolchange, ++seq, layer, t));
                        }
                    }

                    break;
                default:
                    break;
            }

            if (t >= 0)
            {
                tool = t;
            }

            if (stage == Stage.Body && text.StartsWith(";LAYER_CHANGE"u8))
            {
                layer++;
                if ((layer - 1) % layerStep == 0 && Reserve(1))
                {
                    kept.Add(new Candidate(host, after, Kind.Layer, ++seq, layer, tool));
                }
            }
        }

        for (int i = 0; i < lines.Count; i++)
        {
            GcStreamLine l = lines[i];
            if (!l.Dropped)
            {
                Visit(l.Text, i, -1);
            }

            for (int a = 0; a < l.After.Count; a++)
            {
                Visit(l.After[a], i, a);
            }
        }

        if (kept.Count == 0)
        {
            stream.MarkerLines ??= new HashSet<byte[]>(ReferenceEqualityComparer.Instance);   // 保留写出器已登记的不计时行（预热注入）
            return 0;
        }

        var markers = new HashSet<byte[]>(ReferenceEqualityComparer.Instance);
        var before = new SortedDictionary<(int, int), List<byte[]>>();
        var afterMap = new SortedDictionary<(int, int), List<byte[]>>();
        byte[] buffer = new byte[256];

        byte[] Marker(string type, int seqNo, int layerNo, int toolNo)
        {
            int n = LineFamilyTable.RenderTemplate(families["tco.marker"], [GcEmitter.A("type", type), GcEmitter.A("seq", seqNo), GcEmitter.A("layer", layerNo), GcEmitter.A("tool", toolNo)], buffer);
            byte[] b = buffer.AsSpan(0, n).ToArray();
            markers.Add(b);
            return b;
        }

        byte[] Wait()
        {
            int n = LineFamilyTable.RenderTemplate(families["wait.m400"], [], buffer);
            byte[] b = buffer.AsSpan(0, n).ToArray();
            markers.Add(b);
            return b;
        }

        void Add(SortedDictionary<(int, int), List<byte[]>> map, Candidate c, byte[] line)
        {
            if (!map.TryGetValue((c.Host, c.After), out List<byte[]>? list))
            {
                map[(c.Host, c.After)] = list = [];
            }

            list.Add(line);
        }

        int count = 0;
        foreach (Candidate c in kept)
        {
            switch (c.Kind)
            {
                case Kind.Phase:
                    Add(before, c, Wait());
                    Add(before, c, Marker("START_PHASE", c.Seq, 0, c.Tool));
                    count++;
                    break;
                case Kind.Layer:
                    Add(afterMap, c, Marker("LAYER", c.Seq, c.Layer, c.Tool));
                    count++;
                    break;
                default:
                    Add(before, c, Wait());
                    Add(before, c, Marker("TC_BEGIN", c.Seq, c.Layer, c.Tool));
                    Add(afterMap, c, Marker("TC_END", c.Seq, c.Layer, c.Tool));
                    count += 2;
                    break;
            }
        }

        Apply(stream, before, afterMap);
        if (stream.MarkerLines is { } prior)
        {
            markers.UnionWith(prior);   // 写出器已登记的不计时行（预热注入）
        }

        stream.MarkerLines = markers;
        return count;
    }

    private static int CeilDiv(int a, int b) => b == 0 ? a : (a + b - 1) / b;

    private static bool IsStartPhase(ReadOnlySpan<byte> word)
    {
        if (word.Length == 0 || word.Length > 40)
        {
            return false;
        }

        Span<byte> upper = stackalloc byte[word.Length];
        for (int i = 0; i < word.Length; i++)
        {
            byte c = word[i];
            upper[i] = c >= (byte)'a' && c <= (byte)'z' ? (byte)(c - 32) : c;
        }

        return StartPhases.Contains(System.Text.Encoding.ASCII.GetString(upper));
    }

    private static void Apply(GcStream stream, SortedDictionary<(int, int), List<byte[]>> before, SortedDictionary<(int, int), List<byte[]>> after)
    {
        GcStream.LineList lines = stream.Lines;
        var touched = new SortedSet<int>();
        foreach ((int host, int a) in before.Keys)
        {
            if (a < 0 && host == 0)
            {
                throw new InvalidOperationException("a progress marker cannot precede the first stream line");
            }

            touched.Add(a < 0 ? host - 1 : host);
        }

        foreach ((int host, _) in after.Keys)
        {
            touched.Add(host);
        }

        foreach (int i in touched)
        {
            GcStreamLine l = lines[i];
            var list = new List<byte[]>();
            int split = -1;
            if (after.TryGetValue((i, -1), out List<byte[]>? hostAfter))
            {
                list.AddRange(hostAfter);
            }

            for (int a = 0; a < l.After.Count; a++)
            {
                if (before.TryGetValue((i, a), out List<byte[]>? b))
                {
                    list.AddRange(b);
                }

                if (a == l.SplitAfter)
                {
                    split = list.Count;
                }

                list.Add(l.After[a]);
                if (after.TryGetValue((i, a), out List<byte[]>? f))
                {
                    list.AddRange(f);
                }
            }

            if (i + 1 < lines.Count && before.TryGetValue((i + 1, -1), out List<byte[]>? next))
            {
                list.AddRange(next);
            }

            l.ReplaceAfter(list, split);
        }
    }

    /// <summary>命令词：跳过行首空白，到空白或 <c>;</c> 为止。</summary>
    private static ReadOnlySpan<byte> Word(ReadOnlySpan<byte> line)
    {
        int i = 0;
        while (i < line.Length && (line[i] == (byte)' ' || line[i] == (byte)'\t'))
        {
            i++;
        }

        int s = i;
        while (i < line.Length && line[i] != (byte)' ' && line[i] != (byte)'\t' && line[i] != (byte)';')
        {
            i++;
        }

        return line[s..i];
    }

    /// <summary><c>T{n}</c>（1–4 位数字）的 n，否则 −1。</summary>
    private static int ToolOf(ReadOnlySpan<byte> word)
    {
        if (word.Length < 2 || word.Length > 5 || (word[0] | 0x20) != (byte)'t')
        {
            return -1;
        }

        int v = 0;
        for (int i = 1; i < word.Length; i++)
        {
            if (word[i] < (byte)'0' || word[i] > (byte)'9')
            {
                return -1;
            }

            v = (v * 10) + (word[i] - (byte)'0');
        }

        return v;
    }
}
