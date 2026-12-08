using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Xml;
using SlicerNet.Core.Config;
using SlicerNet.Core.Mdl.Xml;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Mdl.ThreeMf;

/// <summary>
/// 高度范围条目 <c>Metadata/layer_config_ranges.xml</c>。
/// 结构 <c>objects/object@id/range@min_z@max_z/option@opt_key</c>；<c>object@id</c> 是物体在模型中的序号（从 1 起，按构建项首次引用的次序，
/// 与 <see cref="Expander"/> 的物体顺序相同）〔Lix：<c>bbs_3mf.cpp</c> 按 <c>object.second + 1</c> 查，物体在构建项处创建〕。
/// </summary>
internal static class LayerConfigRanges
{
    internal const string EntryName = "metadata/layer_config_ranges.xml";

    /// <summary>读出的范围（按物体序号，0 起）。</summary>
    internal sealed record Result(Dictionary<int, List<HeightRange>> ByObject);

    /// <summary>
    /// 读条目，照原版（〔Lix：<c>bbs_3mf.cpp</c>〕，原版用 property_tree 按字面元素名取子节点）：
    /// 根元素不是 <c>objects</c>、缺 <c>min_z</c> / <c>max_z</c> / <c>opt_key</c> → <c>E-PRJ-RANGE</c>；<c>min_z</c>、<c>max_z</c> 不合文法 →
    /// <c>E-NUM-SYNTAX</c>（原版这些情形抛异常，整份读入失败）。<c>objects</c> 的每个子元素都按物体条目读（原版不看元素名）：
    /// <c>id</c> 缺失、读不成整数或 ≤ 0，或与已登记的物体重复 → <c>W-PRJ-RANGE-SKIP</c>，跳过该条目（原版 add_error 只记日志、继续）；
    /// <c>id</c> 大于物体数的条目对不上物体，不用（原版按物体下标 + 1 查不到）。<c>min_z</c> ≥ <c>max_z</c> 给 <c>W-PRJ-RANGE-EMPTY</c>，范围照样保留（原版规范化时它仍推进下界）。
    /// 没有范围的条目不登记，不算重复〔Lix：空列表不插入〕。同一范围内同一键出现多次时后者生效〔Lix：<c>set_deserialize</c> 逐个覆盖〕。其他元素、属性与文本不看。
    /// </summary>
    internal static Result Read(Stream guarded, string path, long maxChars, int objectCount, ImportReport report)
    {
        var byObject = new Dictionary<int, List<HeightRange>>();
        var registered = new HashSet<int>();
        using XmlReader r = XmlReaderFactory.Create(guarded, maxChars, new NameTable());
        try
        {
            r.MoveToContent();
            if (r.Name != "objects")
            {
                throw new ImportException(MdlCodes.PrjRange, "layer config ranges root element is not objects", path);
            }

            if (r.IsEmptyElement)
            {
                return new Result(byObject);
            }

            int d = r.Depth;
            while (r.Read() && r.Depth > d)
            {
                if (!ChildElement(r, d))
                {
                    continue;
                }

                // 先判 id 与重复、再读范围（原版跳过的条目不解析，其中的坏范围不报错）；重复按已登记的 id 计，含大于物体数的。
                int id = PtreeInt(r.GetAttribute("id"));
                if (id <= 0 || registered.Contains(id))
                {
                    report.Warn(MdlCodes.WarnPrjRangeSkip, path);
                    XmlSkip.Subtree(r);
                    continue;
                }

                List<HeightRange> ranges = ReadObject(r, path, report);
                if (ranges.Count == 0)
                {
                    continue;
                }

                registered.Add(id);
                if (id <= objectCount)
                {
                    byObject.Add(id - 1, ranges);
                }
            }
        }
        catch (XmlException e)
        {
            throw XmlReaderFactory.Malformed(e, path);
        }

        return new Result(byObject);
    }

    // property_tree 的 get<int>(path, -1)：缺失为 −1；流读入整数（前导空白、可选符号、十进制数字）后只许尾随空白，否则（含溢出）为 −1。
    private static int PtreeInt(string? text)
    {
        if (text is null)
        {
            return -1;
        }

        ReadOnlySpan<char> t = text.AsSpan().Trim(" \t\n\v\f\r");
        return int.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int v) ? v : -1;
    }

    private static List<HeightRange> ReadObject(XmlReader r, string path, ImportReport report)
    {
        var ranges = new List<HeightRange>();
        if (r.IsEmptyElement)
        {
            return ranges;
        }

        int d = r.Depth;
        while (r.Read() && r.Depth > d)
        {
            if (!ChildElement(r, d))
            {
                continue;
            }

            if (r.Name != "range")
            {
                XmlSkip.Subtree(r);
                continue;
            }

            long min = Z(r.GetAttribute("min_z"), "min_z", path, out double minMm);
            long max = Z(r.GetAttribute("max_z"), "max_z", path, out double maxMm);
            if (min >= max)
            {
                report.Warn(MdlCodes.WarnPrjRangeEmpty, path);
            }

            List<KeyValuePair<string, string>> options = ReadOptions(r, path);
            ranges.Add(new HeightRange(min, max, options) { Raw = (minMm, maxMm, options) });
        }

        return ranges;
    }

    private static List<KeyValuePair<string, string>> ReadOptions(XmlReader r, string path)
    {
        var options = new List<KeyValuePair<string, string>>();
        if (r.IsEmptyElement)
        {
            return options;
        }

        int d = r.Depth;
        bool positioned = false; // ReadElementContentAsString 之后读取器已在下一个节点上
        while ((positioned || r.Read()) && r.Depth > d)
        {
            positioned = false;
            if (!ChildElement(r, d))
            {
                continue;
            }

            if (r.Name != "option")
            {
                XmlSkip.Subtree(r);
                continue;
            }

            string key = r.GetAttribute("opt_key") ?? throw new ImportException(MdlCodes.PrjRange, "layer config range option without opt_key", path);
            string text = string.Empty;
            if (!r.IsEmptyElement)
            {
                text = r.ReadElementContentAsString();
                positioned = true;
            }

            // 旧键读入改名或改写；与新键同在时后出现的胜（下方按键去重），同原版按文档顺序读入；原版丢弃的不收。
            if (ConfigTables.RewriteLegacy(key, text) is { } legacy)
            {
                if (legacy.Key.Length == 0)
                {
                    continue;
                }

                (key, text) = legacy;
            }

            options.RemoveAll(kv => kv.Key == key);
            options.Add(new(key, text));
        }

        return options;
    }

    private static long Z(string? text, string attribute, string path, out double mm)
    {
        mm = 0;
        if (text is null)
        {
            throw new ImportException(MdlCodes.PrjRange, "layer config range without " + attribute, path);
        }

        ConversionResult c;
        try
        {
            c = LengthConversion.ParseMm(text, attribute);
        }
        catch (FormatException)
        {
            throw new ImportException(MdlCodes.NumSyntax, "layer config range " + attribute + " is not a decimal length", path);
        }

        mm = double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture); // ParseMm 已按同一文法读过
        return c.IsOk ? c.Value : throw new ImportException(MdlCodes.NumSyntax, "layer config range " + attribute + " is out of range", path);
    }

    // 深度 d 的元素的直接子元素（文本与其他节点不看）。
    private static bool ChildElement(XmlReader r, int d) => r.Depth == d + 1 && r.NodeType == XmlNodeType.Element;
}
