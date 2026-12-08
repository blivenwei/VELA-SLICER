using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Xml;
using SlicerNet.Core.Mdl.Xml;

namespace SlicerNet.Core.Mdl.ThreeMf;

/// <summary>
/// 逐层自定义 G-code 条目 <c>Metadata/custom_gcode_per_layer.xml</c>〔Lix 3bd21e04：<c>bbs_3mf.cpp</c>；<c>CustomGCode.cpp</c>
/// <c>check_mode_for_custom_gcode_per_print_z</c>〕。
/// 结构 <c>custom_gcodes_per_layer/plate/plate_info@id</c>、<c>plate/mode@value</c>、<c>plate/layer@top_z@type@extruder@color@extra</c>；
/// 整个文件没有 <c>plate</c> 时根下的 <c>mode</c> / <c>layer</c> 归第 1 盘。
/// </summary>
internal static partial class CustomGcodePerLayer
{
    internal const string EntryName = "metadata/custom_gcode_per_layer.xml";

    /// <summary>
    /// 读条目，照原版（property_tree 按字面元素名取子节点）：根元素不是 <c>custom_gcodes_per_layer</c> 时整个文件不起作用（返回空表）；
    /// 必需属性缺失或不合文法（<c>plate_info@id</c>、<c>mode@value</c>、<c>layer</c> 的 <c>top_z</c> / <c>extruder</c> / <c>color</c>，有 <c>type</c> 时的
    /// <c>extra</c>、没有 <c>type</c> 时的 <c>gcode</c>）→ <c>E-PRJ-CUSTOM-GCODE</c>（原版 <c>get</c> 抛异常）。没有 <c>plate_info</c> 的 <c>plate</c> 跳过。
    /// 条目保持文件次序，不排序；同一盘号出现多次时条目接着追加、mode 后者胜（原版按下标写同一个 Info）。读完后 mode 未给出的盘照原版补。
    /// </summary>
    internal static Dictionary<int, CustomGcodeInfo> Read(Stream guarded, string path, long maxChars)
    {
        var plates = new Dictionary<int, (CustomGcodeMode Mode, List<CustomGcodeItem> Items)>();
        // 属性不规范化空白：原版写出的字面换行读回仍是换行。
        using XmlReader r = XmlReaderFactory.CreateUnnormalized(guarded, maxChars, new NameTable());
        try
        {
            r.MoveToContent();
            if (r.Name != "custom_gcodes_per_layer" || r.IsEmptyElement)
            {
                return [];
            }

            // 先收根下各子元素（原版先遍历一次找 plate，没有时再把根当作第 1 盘读）。
            int d = r.Depth;
            var loose = new List<(string Name, Dictionary<string, string> Attributes)>();
            bool hasPlate = false;
            while (r.Read() && r.Depth > d)
            {
                if (!ChildElement(r, d))
                {
                    continue;
                }

                if (r.Name == "plate")
                {
                    hasPlate = true;
                    List<(string Name, Dictionary<string, string> Attributes)> codes = Children(r);
                    int plateId = -1;
                    foreach ((string name, Dictionary<string, string> attributes) in codes)
                    {
                        if (name == "plate_info")
                        {
                            plateId = PtreeInt(Attribute(attributes, "id", path), "id", path);
                        }
                    }

                    if (plateId != -1)
                    {
                        Extract(plates, plateId, codes, path);
                    }

                    continue;
                }

                loose.Add((r.Name, Attributes(r)));
                XmlSkip.Subtree(r);
            }

            if (!hasPlate)
            {
                Extract(plates, 1, loose, path);
            }
        }
        catch (XmlException e)
        {
            throw XmlReaderFactory.Malformed(e, path);
        }

        var result = new Dictionary<int, CustomGcodeInfo>();
        foreach ((int plate, (CustomGcodeMode mode, List<CustomGcodeItem> items)) in plates)
        {
            result[plate] = new CustomGcodeInfo(mode == CustomGcodeMode.Undef ? CheckMode(items) : mode, items);
        }

        return result;
    }

    private static void Extract(Dictionary<int, (CustomGcodeMode Mode, List<CustomGcodeItem> Items)> plates, int plateId,
        List<(string Name, Dictionary<string, string> Attributes)> codes, string path)
    {
        (CustomGcodeMode mode, List<CustomGcodeItem> items) = plates.TryGetValue(plateId, out var existing) ? existing : (CustomGcodeMode.Undef, []);
        foreach ((string name, Dictionary<string, string> a) in codes)
        {
            if (name == "mode")
            {
                mode = Attribute(a, "value", path) switch
                {
                    "SingleExtruder" => CustomGcodeMode.SingleExtruder,
                    "MultiAsSingle" => CustomGcodeMode.MultiAsSingle,
                    _ => CustomGcodeMode.MultiExtruder,
                };
            }

            if (name == "layer")
            {
                double printZ = PtreeDouble(Attribute(a, "top_z", path), "top_z", path);
                int extruder = PtreeInt(Attribute(a, "extruder", path), "extruder", path);
                string color = Attribute(a, "color", path);
                int type;
                string extra;
                if (!a.TryGetValue("type", out string? typeText))
                {
                    // 旧式（PrusaSlicer 2.2.0 及以前）：按 gcode 属性推类型。
                    string gcode = Attribute(a, "gcode", path);
                    type = gcode switch
                    {
                        "M600" => CustomGcodeItem.ColorChange,
                        "M601" => CustomGcodeItem.PausePrint,
                        "tool_change" => CustomGcodeItem.ToolChange,
                        _ => CustomGcodeItem.Custom,
                    };
                    extra = type == CustomGcodeItem.PausePrint ? color : type == CustomGcodeItem.Custom ? gcode : string.Empty;
                }
                else
                {
                    type = PtreeInt(typeText, "type", path);
                    extra = Attribute(a, "extra", path);
                }

                items.Add(new CustomGcodeItem(printZ, type, extruder, color, extra));
            }
        }

        plates[plateId] = (mode, items);
    }

    /// <summary>mode 未给出时照原版补：有换料条目为 MultiAsSingle；否则有耗材号 &gt; 1 的换色为 MultiExtruder；否则为 SingleExtruder。</summary>
    private static CustomGcodeMode CheckMode(List<CustomGcodeItem> items)
    {
        bool single = true;
        foreach (CustomGcodeItem item in items)
        {
            if (item.Type == CustomGcodeItem.ToolChange)
            {
                return CustomGcodeMode.MultiAsSingle;
            }

            if (item.Type == CustomGcodeItem.ColorChange && item.Extruder > 1)
            {
                single = false;
            }
        }

        return single ? CustomGcodeMode.SingleExtruder : CustomGcodeMode.MultiExtruder;
    }

    private static List<(string Name, Dictionary<string, string> Attributes)> Children(XmlReader r)
    {
        var codes = new List<(string, Dictionary<string, string>)>();
        if (r.IsEmptyElement)
        {
            return codes;
        }

        int d = r.Depth;
        while (r.Read() && r.Depth > d)
        {
            if (!ChildElement(r, d))
            {
                continue;
            }

            codes.Add((r.Name, Attributes(r)));
            XmlSkip.Subtree(r);
        }

        return codes;
    }

    private static Dictionary<string, string> Attributes(XmlReader r)
    {
        var a = new Dictionary<string, string>(StringComparer.Ordinal);
        if (r.MoveToFirstAttribute())
        {
            do
            {
                a.TryAdd(r.Name, r.Value); // property_tree 取同名属性的第一个
            }
            while (r.MoveToNextAttribute());

            r.MoveToElement();
        }

        return a;
    }

    private static string Attribute(Dictionary<string, string> a, string name, string path) =>
        a.TryGetValue(name, out string? v) ? v : throw new ImportException(MdlCodes.PrjCustomGcode, "custom G-code entry without " + name, path);

    // property_tree 的 get<int>：流读入整数（前导空白、可选符号、十进制数字）后只许尾随空白，否则（含溢出）抛异常。
    private static int PtreeInt(string text, string name, string path)
    {
        ReadOnlySpan<char> t = text.AsSpan().Trim(" \t\n\v\f\r");
        return int.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int v)
            ? v
            : throw new ImportException(MdlCodes.PrjCustomGcode, "custom G-code " + name + " is not an integer", path);
    }

    // property_tree 的 get<double>：流读入十进制浮点数（前导空白、可选符号、小数、指数）后只许尾随空白，否则抛异常。
    private static double PtreeDouble(string text, string name, string path)
    {
        string t = text.Trim(" \t\n\v\f\r".ToCharArray());
        return Decimal().IsMatch(t) && double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && double.IsFinite(v)
            ? v
            : throw new ImportException(MdlCodes.PrjCustomGcode, "custom G-code " + name + " is not a decimal number", path);
    }

    [GeneratedRegex(@"^[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?$")]
    private static partial Regex Decimal();

    private static bool ChildElement(XmlReader r, int d) => r.Depth == d + 1 && r.NodeType == XmlNodeType.Element;
}
