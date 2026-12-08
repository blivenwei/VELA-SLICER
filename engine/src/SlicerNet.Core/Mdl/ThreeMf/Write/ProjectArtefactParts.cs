using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using SlicerNet.Core.Mdl.Zip;
using SlicerNet.Core.Session;

namespace SlicerNet.Core.Mdl.ThreeMf.Write;

/// <summary>
/// 工程保存中原版从模型重新生成、不从源包拷贝的条目〔RC2 orca_save_model_project_json；Lix bbs_3mf.cpp〕：
/// 未切片的 <c>slice_info.config</c>（只有头）；由会话层高曲线生成的 <c>layer_heights_profile.txt</c>；切片产物与内嵌预设不写；
/// 按对象序号存的 <c>layer_config_ranges.xml</c>、<c>cut_information.xml</c>、<c>brim_ear_points.txt</c>：照源包原文，序号按 <see
/// cref="DocumentObject.SourceObject"/> 改成新序号，源对象已不在会话中的段落去掉；切割段另按切割状态取舍（<see cref="CutEntry"/>）。
/// </summary>
public sealed partial class ProjectArtefactParts : IPartPolicy
{
    private const string SliceInfoEntry = "Metadata/slice_info.config";
    internal const string LayerHeightsEntry = "Metadata/layer_heights_profile.txt";
    internal const string LayerRangesEntry = "Metadata/layer_config_ranges.xml";
    private static readonly string[] ObjectIndexedEntries = [LayerRangesEntry, "Metadata/cut_information.xml", "Metadata/brim_ear_points.txt"];

    /// <summary>按对象序号存的 XML 条目的字符上限（同读入器的条目上限量级）。</summary>
    internal const long MaxXmlChars = 64L * 1024 * 1024;

    private readonly bool keepEmbeddedPresets;

    private readonly bool keepPlateImages;

    /// <param name="keepEmbeddedPresets">
    /// 为 true 时（工程模式 <c>project-save</c>）源包的内嵌预设（<c>print_setting_N</c>、<c>process_settings_N</c>、<c>filament_settings_N</c>、
    /// <c>machine_settings_N.config</c>）不认领、照源包逐字节拷贝：原版以载入时的内嵌预设写回〔RC2 project_save.inc <c>params.project_presets =
    /// s.embedded</c>〕。模型模式为 false（照旧不写）。
    /// </param>
    /// <param name="keepPlateImages">
    /// 为 true 时（全量保存）盘的 <c>plate_no_light_N</c>、<c>top_N</c>、<c>pick_N.png</c> 不认领，由 <see cref="ProjectFileParts"/> 按盘照源包写回
    /// 〔RC2 project_full_save.inc：三者在源包中有则记入盘数据，原生写出器照写〕。
    /// </param>
    public ProjectArtefactParts(bool keepEmbeddedPresets = false, bool keepPlateImages = false)
    {
        this.keepEmbeddedPresets = keepEmbeddedPresets;
        this.keepPlateImages = keepPlateImages;
    }

    public string Name => "project-artefacts";

    public bool Claims(string entryName)
    {
        string f = PartNames.FoldAscii(entryName);
        if ((keepEmbeddedPresets && EmbeddedPreset().IsMatch(f)) || (keepPlateImages && ProjectFileParts.IsPlateImage(f)))
        {
            return false;
        }

        if (f == PartNames.FoldAscii(SliceInfoEntry) || f == PartNames.FoldAscii(LayerHeightsEntry) || Stale().IsMatch(f))
        {
            return true;
        }

        foreach (string e in ObjectIndexedEntries)
        {
            if (f == PartNames.FoldAscii(e))
            {
                return true;
            }
        }

        return false;
    }

    public void Write(PackageWriteContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.AddEntry(SliceInfoEntry, SliceInfo(context.Generator.OrcaFormatVersion));
        if (LayerHeights(context) is { } profile)
        {
            context.AddEntry(LayerHeightsEntry, profile);
        }

        WriteObjectIndexed(context);
    }

    /// <summary>条目是按对象序号存的三者之一。</summary>
    internal static bool IsObjectIndexed(string entryName)
    {
        string f = PartNames.FoldAscii(entryName);
        foreach (string e in ObjectIndexedEntries)
        {
            if (f == PartNames.FoldAscii(e))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 按对象序号存的条目：照源包原文，序号按 <see cref="DocumentObject.SourceObject"/> 改为新序号，源对象已不在的段落去掉。
    /// 一个源序号可以对应多个对象（实例拆成的独立对象与原对象同源，同原版整对象复制带着这些数据），同一段按每个新序号各写一份。
    /// </summary>
    internal static void WriteObjectIndexed(PackageWriteContext context)
    {
        // 源对象序号 → 新序号（从 1 起，升序）。
        Dictionary<int, List<int>> map = SourceMap(context.State, _ => true);

        foreach (string entry in ObjectIndexedEntries)
        {
            if (entry == LayerRangesEntry && SessionRanges(context.State))
            {
                if (LayerRanges(context, map) is { } generated)
                {
                    context.AddEntry(entry, Encoding.UTF8.GetBytes(generated));
                }

                continue;
            }

            if (!context.TryReadSourceEntry(entry, out byte[] bytes))
            {
                continue;
            }

            if (entry == CutInfo.Entry)
            {
                if (CutEntry(context.State, bytes) is { } cut)
                {
                    context.AddEntry(entry, Encoding.UTF8.GetBytes(cut));
                }

                continue;
            }

            string? rewritten = entry.EndsWith(".txt", StringComparison.Ordinal) ? RemapLines(Encoding.UTF8.GetString(bytes), map) : RemapXml(bytes, map);
            if (rewritten is not null)
            {
                context.AddEntry(entry, Encoding.UTF8.GetBytes(rewritten));
            }
        }
    }

    /// <summary>
    /// <c>cut_information.xml</c>：同 <see cref="RemapXml"/> 按 <see cref="DocumentObject.SourceObject"/> 改号，
    /// 但 <see cref="CutState.Invalidated"/> 的对象不参与（原版 <c>is_cut()</c> 为假的对象不写段）；
    /// <see cref="CutState.ConnectorsDropped"/> 的对象的段去掉 <c>connectors</c> 子元素（原版存盘只按零件上的连接件标记写连接件，单位换算重建的零件不带这个标记）。一段都不剩时 null（不写该条目）。
    /// </summary>
    internal static string? CutEntry(DocumentState state, byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(state);
        Dictionary<int, List<int>> map = SourceMap(state, o => o.CutState != CutState.Invalidated);
        var drop = new HashSet<int>();
        for (int i = 0; i < state.Objects.Length; i++)
        {
            DocumentObject o = state.Objects[i];
            if (o.SourceObject > 0 && o.CutState == CutState.ConnectorsDropped)
            {
                drop.Add(i + 1); // 按对象取：同源的对象可以一个换算过（连接件已丢）、一个没有
            }
        }

        string? text = RemapXml(bytes, map);
        return text is null || drop.Count == 0 ? text : DropConnectors(text, drop);
    }

    internal static Dictionary<int, List<int>> SourceMap(DocumentState state, Func<DocumentObject, bool> take)
    {
        var map = new Dictionary<int, List<int>>();
        for (int i = 0; i < state.Objects.Length; i++)
        {
            DocumentObject o = state.Objects[i];
            if (o.SourceObject > 0 && take(o))
            {
                if (!map.TryGetValue(o.SourceObject, out List<int>? list))
                {
                    map[o.SourceObject] = list = [];
                }

                list.Add(i + 1);
            }
        }

        return map;
    }

    /// <summary>去掉序号在 <paramref name="objects"/> 里的段的 <c>connectors</c> 子元素（连同其前的空白）。原版写法的段按文字去掉，其余文字逐字不变；去不干净（读入器接受的其它写法）时按解析结果重写。</summary>
    private static string DropConnectors(string text, HashSet<int> objects)
    {
        string textual = ObjectBlock().Replace(text, m => objects.Contains(PtreeInt(m.Groups["id"].Value)) ? ConnectorsBlock().Replace(m.Value, string.Empty) : m.Value);
        if (!HasConnectors(XDocument.Parse(textual), objects))
        {
            return textual;
        }

        XDocument doc = XDocument.Parse(text, LoadOptions.PreserveWhitespace);
        if (doc.Root is not { } root)
        {
            return text;
        }

        bool changed = false;
        foreach (XElement o in root.Elements())
        {
            if (!objects.Contains(PtreeInt(o.Attribute("id")?.Value)))
            {
                continue;
            }

            foreach (XElement c in new List<XElement>(o.Elements("connectors")))
            {
                if (c.PreviousNode is XText gap && string.IsNullOrWhiteSpace(gap.Value))
                {
                    gap.Remove();
                }

                c.Remove();
                changed = true;
            }
        }

        if (!changed)
        {
            return text;
        }

        int start = text.IndexOf("<" + root.Name.LocalName, StringComparison.Ordinal);
        int end = text.LastIndexOf('>');
        return text[..start] + root.ToString(SaveOptions.DisableFormatting) + text[(end + 1)..];

        static bool HasConnectors(XDocument d, HashSet<int> objects)
        {
            foreach (XElement o in d.Root?.Elements() ?? [])
            {
                if (objects.Contains(PtreeInt(o.Attribute("id")?.Value)) && o.Element("connectors") is not null)
                {
                    return true;
                }
            }

            return false;
        }
    }

    [GeneratedRegex("\\s*<connectors\\b(?:[^>]*/>|.*?</connectors\\s*>)", RegexOptions.Singleline)]
    private static partial Regex ConnectorsBlock();

    private static bool SessionRanges(DocumentState state)
    {
        foreach (DocumentObject o in state.Objects)
        {
            if (o.LayerRanges is not null)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 按会话生成 <c>layer_config_ranges.xml</c>，写法照原版〔2.4.1 bbs_3mf.cpp <c>_add_layer_config_ranges_file_to_archive</c>〕：对象依写出次序编号（从 1
    /// 起），空表的对象不写；每段 <c>range@min_z@max_z</c>，
    /// 其下每个键一个 <c>option@opt_key</c>（键按字节序，同原版 <c>config.keys()</c>）；缩进照原版的美化替换。数值写往返记号
    /// （原版 ptree 写 17 位有效数字，读回相同；已登记差异）。<see cref="DocumentObject.LayerRanges"/> 为 null 的对象取源包里它的段（按
    /// <see cref="DocumentObject.SourceObject"/> 改号，同 <see cref="RemapXml"/>）。一段都没有时 null（不写条目，同原版）。
    /// </summary>
    internal static string? LayerRanges(PackageWriteContext context, IReadOnlyDictionary<int, List<int>> map)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(map);

        // 未解析的对象：源包里本对象的段，改成新序号后按新序号取（同源的多个对象各取一份）。
        Dictionary<int, List<XElement>>? copied = null;
        var passthrough = new Dictionary<int, List<int>>();
        foreach (KeyValuePair<int, List<int>> kv in map)
        {
            List<int> unresolved = kv.Value.FindAll(dst => context.State.Objects[dst - 1].LayerRanges is null);
            if (unresolved.Count > 0)
            {
                passthrough[kv.Key] = unresolved;
            }
        }

        if (passthrough.Count > 0 && context.TryReadSourceEntry(LayerRangesEntry, out byte[] bytes) && RemapXml(bytes, passthrough) is { } remapped)
        {
            copied = [];
            foreach (XElement o in XDocument.Parse(remapped, LoadOptions.PreserveWhitespace).Root?.Elements() ?? [])
            {
                int id = PtreeInt(o.Attribute("id")?.Value);
                if (!copied.TryGetValue(id, out List<XElement>? list))
                {
                    copied[id] = list = [];
                }

                list.Add(o);
            }
        }

        var sb = new StringBuilder();
        for (int i = 0; i < context.State.Objects.Length; i++)
        {
            DocumentObject obj = context.State.Objects[i];
            if (obj.LayerRanges is not { } ranges)
            {
                foreach (XElement e in copied?.GetValueOrDefault(i + 1) ?? [])
                {
                    sb.Append("\n ").Append(e.ToString(SaveOptions.DisableFormatting));
                }

                continue;
            }

            if (ranges.IsEmpty)
            {
                continue;
            }

            sb.Append("\n <object id=\"").Append((i + 1).ToString(CultureInfo.InvariantCulture)).Append("\">");
            foreach (DocumentLayerRange r in ranges)
            {
                sb.Append("\n  <range min_z=\"").Append(XmlText.Number(r.MinZ)).Append("\" max_z=\"").Append(XmlText.Number(r.MaxZ)).Append('"');
                if (r.Config.IsEmpty)
                {
                    sb.Append("/>");
                    continue;
                }

                sb.Append('>');
                foreach (KeyValuePair<string, string> kv in r.Config)
                {
                    sb.Append("\n   <option opt_key=\"").Append(XmlText.Escape(kv.Key)).Append("\">").Append(XmlText.Escape(kv.Value)).Append("</option>");
                }

                sb.Append("\n  </range>");
            }

            sb.Append("\n </object>");
        }

        return sb.Length == 0 ? null : "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<objects>" + sb + "\n</objects>";
    }

    /// <summary>未切片工程的 slice_info：只有头三项〔Lix bbs_3mf.cpp，X-SM-Client-Version 为四段两位〕。</summary>
    private static byte[] SliceInfo(string version)
    {
        string[] parts = (version + ".0").Split('.');
        string full = string.Empty;
        if (parts.Length == 4)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < 4; i++)
            {
                sb.Append(parts[i].PadLeft(2, '0'));
                if (i < 3)
                {
                    sb.Append('.');
                }
            }

            full = sb.ToString();
        }

        string xml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<config>\n  <header>\n"
            + "    <header_item key=\"X-SM-Client-Type\" value=\"slicer\"/>\n"
            + "    <header_item key=\"X-SM-Client-Version\" value=\"" + full + "\"/>\n"
            + "    <header_item key=\"Snapmaker_Orca-Version\" value=\"" + XmlText.Escape(version) + "\"/>\n"
            + "  </header>\n</config>\n";
        return Encoding.UTF8.GetBytes(xml);
    }

    internal static byte[]? LayerHeights(PackageWriteContext context)
    {
        var sb = new StringBuilder();
        Span<byte> buffer = stackalloc byte[Numerics.NumberFormatter.MaxExactLength];
        for (int i = 0; i < context.State.Objects.Length; i++)
        {
            System.Collections.Immutable.ImmutableArray<double> p = context.State.Objects[i].LayerHeightProfile;
            if (p.IsDefaultOrEmpty || p.Length < 4 || p.Length % 2 != 0)
            {
                continue;
            }

            sb.Append("object_id=").Append(context.Numbering.ObjectIds[i].ToString(CultureInfo.InvariantCulture)).Append('|');
            for (int k = 0; k < p.Length; k++)
            {
                if (k > 0)
                {
                    sb.Append(';');
                }

                // %f：六位小数（曲线读入时已取整到纳米）。
                int n = Numerics.NumberFormatter.FormatDoubleExact(p[k], 6, buffer, new Numerics.NumberFormatOptions(trimTrailingZeros: false));
                sb.Append(Encoding.ASCII.GetString(buffer[..n]));
            }

            sb.Append('\n');
        }

        return sb.Length == 0 ? null : Encoding.UTF8.GetBytes("layer_heights_profile_format_version=2\n" + sb);
    }

    /// <summary>
    /// XML 条目：各 <c>objects/object</c> 按其 <c>id</c>（读法同读入器：去空白、可带符号的整数）改序号或去掉；一个都不剩时 null（不写该条目）。
    /// 源文是原版写法（<c>&lt;object id="N"&gt;</c>，每个对象恰好命中一次）时只替换数字、保留原文；否则按解析结果重写（读入器接受的单引号、等号两侧空白、id 不在首位等写法）。读不成 XML 时 null。
    /// </summary>
    internal static string? RemapXml(byte[] bytes, IReadOnlyDictionary<int, int> map) => RemapXml(bytes, Multi(map));

    /// <summary>同上，一个源序号可对应多个新序号：这一段按每个新序号各写一份，几份紧挨着、照原段的缩进分行。</summary>
    internal static string? RemapXml(byte[] bytes, IReadOnlyDictionary<int, List<int>> map)
    {
        XDocument doc;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            using XmlReader r = Xml.XmlReaderFactory.Create(stream, MaxXmlChars, new NameTable());
            doc = XDocument.Load(r);
        }
        catch (XmlException)
        {
            return null;
        }

        var objects = new List<XElement>(doc.Root?.Elements() ?? []); // 读入器把 objects 的每个直接子元素都当对象记录
        var ids = new List<int>(objects.Count);
        foreach (XElement o in objects)
        {
            ids.Add(PtreeInt(o.Attribute("id")?.Value));
        }

        string text = Encoding.UTF8.GetString(bytes);
        MatchCollection blocks = ObjectBlock().Matches(text);
        bool canonical = blocks.Count == objects.Count;
        for (int k = 0; canonical && k < blocks.Count; k++)
        {
            canonical = PtreeInt(blocks[k].Groups["id"].Value) == ids[k];
        }

        int kept = 0;
        if (canonical)
        {
            string result = ObjectBlock().Replace(text, m =>
            {
                if (map.TryGetValue(PtreeInt(m.Groups["id"].Value), out List<int>? dsts) && dsts.Count > 0)
                {
                    kept++;
                    string gap = Gap(text, m.Index);
                    var copies = new StringBuilder();
                    foreach (int dst in dsts)
                    {
                        copies.Append(copies.Length == 0 ? string.Empty : gap)
                            .Append(m.Groups["head"].Value).Append(dst.ToString(CultureInfo.InvariantCulture)).Append(m.Groups["tail"].Value);
                    }

                    return copies.ToString();
                }

                return string.Empty;
            });
            return kept == 0 ? null : BlankLines().Replace(result, "\n");
        }

        for (int k = 0; k < objects.Count; k++)
        {
            if (map.TryGetValue(ids[k], out List<int>? dsts) && dsts.Count > 0)
            {
                objects[k].SetAttributeValue("id", dsts[0].ToString(CultureInfo.InvariantCulture));
                XElement last = objects[k];
                for (int c = 1; c < dsts.Count; c++)
                {
                    var copy = new XElement(objects[k]);
                    copy.SetAttributeValue("id", dsts[c].ToString(CultureInfo.InvariantCulture));
                    last.AddAfterSelf(copy);
                    last = copy;
                }

                kept++;
            }
            else
            {
                // 连同其前的空白一起去掉，不留空行。
                if (objects[k].PreviousNode is XText gap && string.IsNullOrWhiteSpace(gap.Value))
                {
                    gap.Remove();
                }

                objects[k].Remove();
            }
        }

        if (kept == 0)
        {
            return null;
        }

        var settings = new XmlWriterSettings { Indent = true, IndentChars = " ", NewLineChars = "\n", Encoding = new UTF8Encoding(false) };
        using var ms = new MemoryStream();
        using (var w = XmlWriter.Create(ms, settings))
        {
            doc.Save(w);
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    internal static int PtreeInt(string? text)
    {
        if (text is null)
        {
            return -1;
        }

        ReadOnlySpan<char> t = text.AsSpan().Trim(" \t\n\v\f\r");
        return int.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int v) ? v : -1;
    }

    internal static string? RemapLines(string text, IReadOnlyDictionary<int, int> map) => RemapLines(text, Multi(map));

    /// <summary>同上，一个源序号可对应多个新序号：这一行按每个新序号各写一行。</summary>
    internal static string? RemapLines(string text, IReadOnlyDictionary<int, List<int>> map)
    {
        var sb = new StringBuilder();
        int kept = 0;
        foreach (string line in text.Split('\n'))
        {
            Match m = ObjectLine().Match(line);
            if (!m.Success)
            {
                if (line.Length > 0)
                {
                    sb.Append(line).Append('\n');
                }

                continue;
            }

            if (int.TryParse(m.Groups["id"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out int src) && map.TryGetValue(src, out List<int>? dsts))
            {
                foreach (int dst in dsts)
                {
                    kept++;
                    sb.Append("object_id=").Append(dst.ToString(CultureInfo.InvariantCulture)).Append(line.AsSpan(m.Length)).Append('\n');
                }
            }
        }

        return kept == 0 ? null : sb.ToString();
    }

    private static Dictionary<int, List<int>> Multi(IReadOnlyDictionary<int, int> map)
    {
        var multi = new Dictionary<int, List<int>>(map.Count);
        foreach (KeyValuePair<int, int> kv in map)
        {
            multi[kv.Key] = [kv.Value];
        }

        return multi;
    }

    private static string Gap(string text, int index)
    {
        int k = index;
        while (k > 0 && text[k - 1] is ' ' or '\t')
        {
            k--;
        }

        return k > 0 && text[k - 1] == '\n' ? "\n" + text[k..index] : string.Empty;
    }

    [GeneratedRegex("^metadata/(plate_[0-9]+\\.gcode(\\.md5)?|plate_[0-9]+\\.json|top_[0-9]+\\.png|pick_[0-9]+\\.png|plate_no_light_[0-9]+\\.png|filament_sequence\\.json|print_profile\\.config|bbl_thumbnail\\.png|(print_setting|process_settings|filament_settings|machine_settings)_[0-9]+\\.config)$")]
    private static partial Regex Stale();

    [GeneratedRegex("^metadata/(print_setting|process_settings|filament_settings|machine_settings)_[0-9]+\\.config$")]
    private static partial Regex EmbeddedPreset();

    [GeneratedRegex("(?<head><object\\s+id=\")(?<id>[0-9]+)(?<tail>\"[^>]*>.*?</object>)", RegexOptions.Singleline)]
    private static partial Regex ObjectBlock();

    [GeneratedRegex("\\n[ \\t]*\\n")]
    private static partial Regex BlankLines();

    [GeneratedRegex("^object_id=(?<id>[0-9]+)")]
    private static partial Regex ObjectLine();
}
