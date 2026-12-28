using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;

namespace SlicerNet.Core.Text;

/// <summary>Bambu 文字的模式〔Bambu 2.9.2.62 Model.hpp:888–893 <c>TextInfo::TextType</c>〕。</summary>
public enum BambuTextType
{
    /// <summary>不环绕。</summary>
    Horizontal = 0,

    /// <summary>环绕表面（缺省）。</summary>
    Surface = 1,

    /// <summary>环绕 + 水平。</summary>
    SurfaceHorizontal = 2,

    /// <summary>按字符投影环绕。</summary>
    SurfaceChar = 3,
}

/// <summary>
/// 零件的 Bambu 文字信息（<c>TextInfo</c> 与它带的 <c>text_configuration</c> 中写进 3MF 的部分）〔Bambu 2.9.2.62 Model.hpp:874–905；bbs_3mf.cpp:275–296、
/// 417–431（属性名）、5486–5577（读）、8611–8667（写）〕。
/// </summary>
public sealed record BambuTextInfo
{
    /// <summary>新工具写的版本〔Bambu GLGizmoText.hpp:30 CUR_FONT_VERSION〕。</summary>
    public const string CurrentFontVersion = "2.8";

    public string Text { get; init; } = string.Empty;

    public string FontName { get; init; } = string.Empty;

    public string FontVersion { get; init; } = CurrentFontVersion;

    public string StyleName { get; init; } = string.Empty;

    /// <summary>加粗量（字体单位）；读入时版本 ≤ 2.2 为 null〔bbs_3mf.cpp:5505〕。</summary>
    public float? Boldness { get; init; }

    public float? Skew { get; init; }

    public int FontIndex { get; init; } = -1;

    public float FontSize { get; init; } = 10f;

    public float Thickness { get; init; } = 2f;

    public float EmbeddedDepth { get; init; }

    public float RotateAngle { get; init; }

    public float TextGap { get; init; }

    /// <summary>行距（字体单位）；0 不写。</summary>
    public int? LineGap { get; init; }

    public HorizontalAlignName Horizontal { get; init; } = HorizontalAlignName.Center;

    public VerticalAlignName Vertical { get; init; } = VerticalAlignName.Middle;

    public bool Bold { get; init; } = true;

    public bool Italic { get; init; }

    /// <summary>模式（旧文件由 surface_text / keep_horizontal 换算）。</summary>
    public BambuTextType SurfaceType { get; init; } = BambuTextType.Surface;

    /// <summary>旧版（font_version &lt; 2.0）的两个标志，原样写回。</summary>
    public bool IsSurfaceText { get; init; }

    public bool KeepHorizontal { get; init; }

    /// <summary>贴附的零件下标；−1 为未贴附。</summary>
    public int HitMesh { get; init; } = -1;

    /// <summary>命中点（贴附零件的本地坐标，float）。</summary>
    public (float X, float Y, float Z) HitPosition { get; init; }

    /// <summary>命中法向（贴附零件的本地坐标，float）。</summary>
    public (float X, float Y, float Z) HitNormal { get; init; }

    /// <summary>版本号数值（<c>std::atof</c>，空为 0）。</summary>
    public double VersionNumber => ParseLeadingDouble(FontVersion);

    /// <summary>Bambu 1.x 的旧文字（无版本或 &lt; 2.0）〔Bambu GLGizmoText.cpp:4157–4168〕。</summary>
    public bool IsOld => VersionNumber < 2.0 || FontVersion.Length == 0;

    /// <summary>元素名。</summary>
    public const string ElementName = "text_info";

    /// <summary>零件的文字信息：浮雕透传里第一个文字非空的 <c>text_info</c>；没有时 null。</summary>
    internal static BambuTextInfo? Of(Session.EmbossPassthrough? emboss)
    {
        if (emboss is not { } e)
        {
            return null;
        }

        foreach (string element in e.Elements)
        {
            if (element.StartsWith("<" + ElementName, StringComparison.Ordinal) && Parse(element) is { Text.Length: > 0 } info)
            {
                return info;
            }
        }

        return null;
    }

    /// <summary>读一个 <c>&lt;text_info …/&gt;</c> 元素的原文〔Bambu bbs_3mf.cpp:5486–5577〕。不是该元素或解析失败时为 null。</summary>
    public static BambuTextInfo? Parse(string element)
    {
        ArgumentNullException.ThrowIfNull(element);
        try
        {
            using var reader = XmlReader.Create(new StringReader(element), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreComments = true });
            if (!reader.Read() || reader.NodeType != XmlNodeType.Element || reader.LocalName != ElementName)
            {
                return null;
            }

            string Str(string name) => reader.GetAttribute(name) ?? string.Empty;
            float F(string name) => ParseFloat(reader.GetAttribute(name));
            int I(string name) => ParseInt(reader.GetAttribute(name));
            string version = Str("font_version");
            var info = new BambuTextInfo
            {
                Text = Str("text"),
                FontName = Str("font_name"),
                FontVersion = version,
                StyleName = Str("style_name"),
                FontIndex = I("font_index"),
                FontSize = F("font_size"),
                Thickness = F("thickness"),
                EmbeddedDepth = F("embeded_depth"),
                RotateAngle = F("rotate_angle"),
                TextGap = F("text_gap"),
                Bold = I("bold") != 0,
                Italic = I("italic") != 0,
                HitMesh = I("hit_mesh"),
                HitPosition = Vec3(reader.GetAttribute("hit_position")),
                HitNormal = Vec3(reader.GetAttribute("hit_normal")),
            };
            if (ParseLeadingDouble(version) > 2.2f)
            {
                info = info with { Boldness = F("boldness"), Skew = F("skew") };
            }

            if (reader.GetAttribute("line_gap") is { } lg && ParseInt(lg) is int lineGap && lineGap != 0)
            {
                info = info with { LineGap = lineGap };
            }

            info = info with
            {
                Horizontal = Str("horizontal") switch
                {
                    "left" or "0" => HorizontalAlignName.Left,
                    "right" or "2" => HorizontalAlignName.Right,
                    _ => HorizontalAlignName.Center,
                },
                Vertical = Str("vertical") switch
                {
                    "top" or "0" => VerticalAlignName.Top,
                    "bottom" or "2" => VerticalAlignName.Bottom,
                    _ => VerticalAlignName.Middle,
                },
            };
            if (reader.GetAttribute("surface_type") is { } st)
            {
                info = info with { SurfaceType = (BambuTextType)Math.Clamp(ParseInt(st), 0, 3) };
            }
            else
            {
                // old version: surface_text + keep_horizontal〔bbs_3mf.cpp:5546–5564〕
                bool surface = I("surface_text") != 0, horizontal = I("keep_horizontal") != 0;
                info = info with
                {
                    IsSurfaceText = surface,
                    KeepHorizontal = horizontal,
                    SurfaceType = surface && horizontal ? BambuTextType.SurfaceHorizontal : surface ? BambuTextType.Surface : BambuTextType.Horizontal,
                };
            }

            return info;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    /// <summary>写成一个元素〔Bambu bbs_3mf.cpp:8611–8667〕（不含缩进与换行）。</summary>
    public string ToXml()
    {
        var sb = new StringBuilder();
        sb.Append('<').Append(ElementName).Append(' ');
        Attr(sb, "text", EscapeAttribute(Text));
        Attr(sb, "font_name", XmlEscape(FontName));
        Attr(sb, "font_version", FontVersion);
        Attr(sb, "style_name", EscapeAttribute(StyleName));
        Attr(sb, "boldness", Num(Boldness ?? 0));
        Attr(sb, "skew", Num(Skew ?? 0));
        Attr(sb, "font_index", FontIndex.ToString(CultureInfo.InvariantCulture));
        Attr(sb, "font_size", Num(FontSize));
        Attr(sb, "thickness", Num(Thickness));
        Attr(sb, "embeded_depth", Num(EmbeddedDepth));
        Attr(sb, "rotate_angle", Num(RotateAngle));
        Attr(sb, "text_gap", Num(TextGap));
        if (LineGap is int lineGap)
        {
            Attr(sb, "line_gap", lineGap.ToString(CultureInfo.InvariantCulture));
        }

        Attr(sb, "horizontal", Horizontal switch { HorizontalAlignName.Left => "left", HorizontalAlignName.Right => "right", _ => "center" });
        Attr(sb, "vertical", Vertical switch { VerticalAlignName.Top => "top", VerticalAlignName.Bottom => "bottom", _ => "middle" });
        Attr(sb, "bold", Bold ? "1" : "0");
        Attr(sb, "italic", Italic ? "1" : "0");
        if (VersionNumber < 2.0)
        {
            Attr(sb, "surface_text", IsSurfaceText ? "1" : "0");
            Attr(sb, "keep_horizontal", KeepHorizontal ? "1" : "0");
        }
        else
        {
            Attr(sb, "surface_type", ((int)SurfaceType).ToString(CultureInfo.InvariantCulture));
        }

        Attr(sb, "hit_mesh", HitMesh.ToString(CultureInfo.InvariantCulture));
        Attr(sb, "hit_position", Num(HitPosition.X) + " " + Num(HitPosition.Y) + " " + Num(HitPosition.Z));
        Attr(sb, "hit_normal", Num(HitNormal.X) + " " + Num(HitNormal.Y) + " " + Num(HitNormal.Z));
        sb.Append("/>");
        return sb.ToString();
    }

    private static void Attr(StringBuilder sb, string name, string value) => sb.Append(name).Append("=\"").Append(value).Append("\" ");

    /// <summary>C++ 流的缺省写法（precision 6，%g）：float 先转 double。</summary>
    internal static string Num(float v)
    {
        if (float.IsNaN(v))
        {
            return "nan";
        }

        if (float.IsInfinity(v))
        {
            return v > 0 ? "inf" : "-inf";
        }

#pragma warning disable RS0030 // 3MF 属性照 C++ 流的 %g 写法（Bambu bbs_3mf.cpp），不进 G-code
        string s = ((double)v).ToString("G6", CultureInfo.InvariantCulture);
#pragma warning restore RS0030
        int e = s.IndexOf('E', StringComparison.Ordinal);
        if (e < 0)
        {
            return s;
        }

        // %g 的指数：至少两位，小写 e，带符号
        string mantissa = s[..e];
        string exp = s[(e + 1)..];
        char sign = exp[0] == '-' ? '-' : '+';
        string digits = exp.TrimStart('+', '-').TrimStart('0');
        if (digits.Length < 2)
        {
            digits = digits.PadLeft(2, '0');
        }

        return mantissa + "e" + sign + digits;
    }

    /// <summary><c>xml_escape</c>〔Bambu utils.cpp:1241–1266〕。</summary>
    internal static string XmlEscape(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            sb.Append(c switch { '"' => "&quot;", '\'' => "&apos;", '&' => "&amp;", '<' => "&lt;", '>' => "&gt;", _ => c.ToString() });
        }

        return sb.ToString();
    }

    /// <summary><c>xml_escape_double_quotes_attribute_value</c>〔Bambu utils.cpp:1271–1294〕。</summary>
    internal static string EscapeAttribute(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            sb.Append(c switch { '"' => "&quot;", '&' => "&amp;", '<' => "&lt;", '\r' => "&#xD;", '\n' => "&#xA;", '\t' => "&#x9;", _ => c.ToString() });
        }

        return sb.ToString();
    }

    private static (float, float, float) Vec3(string? s)
    {
        if (string.IsNullOrEmpty(s))
        {
            return default;
        }

        string[] parts = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3)
        {
            return default;
        }

        return ((float)ParseLeadingDouble(parts[0]), (float)ParseLeadingDouble(parts[1]), (float)ParseLeadingDouble(parts[2]));
    }

    /// <summary>fast_float：读不出为 0。</summary>
    private static float ParseFloat(string? s)
    {
        if (string.IsNullOrEmpty(s))
        {
            return 0f;
        }

        return (float)ParseLeadingDouble(s);
    }

    /// <summary>qi::int_：前导整数，读不出为 0。</summary>
    private static int ParseInt(string? s)
    {
        if (string.IsNullOrEmpty(s))
        {
            return 0;
        }

        int i = 0;
        if (i < s.Length && (s[i] == '-' || s[i] == '+'))
        {
            i++;
        }

        int start = i;
        while (i < s.Length && char.IsAsciiDigit(s[i]))
        {
            i++;
        }

        return i > start && int.TryParse(s.AsSpan(0, i), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int v) ? v : 0;
    }

    /// <summary><c>std::atof</c>：最长的前导浮点数，读不出为 0。</summary>
    internal static double ParseLeadingDouble(string? s)
    {
        if (string.IsNullOrEmpty(s))
        {
            return 0;
        }

        s = s.TrimStart();
        for (int len = s.Length; len > 0; len--)
        {
            if (double.TryParse(s.AsSpan(0, len), NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
            {
                return v;
            }
        }

        return 0;
    }
}

/// <summary>3MF 的水平对齐名。</summary>
public enum HorizontalAlignName
{
    Left = 0,
    Center = 1,
    Right = 2,
}

/// <summary>3MF 的竖直对齐名（<c>middle</c> 为居中）。</summary>
public enum VerticalAlignName
{
    Top = 0,
    Middle = 1,
    Bottom = 2,
}
