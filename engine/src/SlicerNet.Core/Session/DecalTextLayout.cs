using System;
using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using SlicerNet.Core.Mdl.ThreeMf.Write;
using SlicerNet.Core.Text;

namespace SlicerNet.Core.Session;

/// <summary>
/// 文字来源的排版字段：<c>charGap</c>、<c>lineGap</c>（−20000..20000）、<c>boldness</c>（|x| ≤ 5e5）、<c>skew</c>（|x| ≤
/// 100）、<c>alignH</c>、<c>alignV</c>、<c>collection</c>。界限照 Orca 文字工具〔Lix GLGizmoEmboss.cpp〕。
/// 规整后存进 <see cref="DecalSource.Layout"/>：取缺省值的键不写，所以不带新字段的贴花字节不变。派生与哈希不读 Layout，这些字段只影响编译。
/// </summary>
internal static class DecalTextLayout
{
    public const string Size = "size", CharGap = "charGap", LineGap = "lineGap", Boldness = "boldness", Skew = "skew", AlignH = "alignH", AlignV = "alignV",
        Collection = "collection";

    /// <summary>可选字段名。</summary>
    public static readonly string[] Fields = [CharGap, LineGap, Boldness, Skew, AlignH, AlignV, Collection];

    public const string RangeMessage =
        "Text layout requires charGap and lineGap -20000..20000, boldness within 5e5, skew within 100, alignH left|center|right, alignV top|middle|bottom and collection >= 0.";

    /// <summary>从 <c>decal-edit</c> 的文字来源读排版字段（字号已查过）：不合时 null 与 <paramref name="error"/>（InvalidArgument）。</summary>
    public static ImmutableSortedDictionary<string, string>? Read(JsonElement src, float size, out string? error)
    {
        error = RangeMessage;
        ImmutableSortedDictionary<string, string> layout = DecalGuards.EmptyMap.Add(Size, XmlText.Number(size));
        foreach (string gap in (string[])[CharGap, LineGap])
        {
            if (src.TryGetProperty(gap, out JsonElement g))
            {
                if (g.ValueKind != JsonValueKind.Number || !g.TryGetInt32(out int v) || v < -20000 || v > 20000)
                {
                    return null;
                }

                layout = v == 0 ? layout : layout.Add(gap, XmlText.Number(v));
            }
        }

        foreach ((string key, double limit) in ((string, double)[])[(Boldness, 5e5), (Skew, 100)])
        {
            if (src.TryGetProperty(key, out JsonElement x))
            {
                if (x.ValueKind != JsonValueKind.Number || !x.TryGetDouble(out double v) || !double.IsFinite(v) || Math.Abs(v) > limit)
                {
                    return null;
                }

                float f = (float)v;
                layout = f == 0 ? layout : layout.Add(key, XmlText.Number(f));
            }
        }

        if (src.TryGetProperty(AlignH, out JsonElement h))
        {
            if (h.ValueKind != JsonValueKind.String || h.GetString() is not ("left" or "center" or "right") || h.GetString() is not { } hv)
            {
                return null;
            }

            layout = hv == "center" ? layout : layout.Add(AlignH, hv);
        }

        if (src.TryGetProperty(AlignV, out JsonElement va))
        {
            if (va.ValueKind != JsonValueKind.String || va.GetString() is not ("top" or "middle" or "bottom") || va.GetString() is not { } vv)
            {
                return null;
            }

            layout = vv == "middle" ? layout : layout.Add(AlignV, vv);
        }

        if (src.TryGetProperty(Collection, out JsonElement c))
        {
            if (c.ValueKind != JsonValueKind.Number || !c.TryGetUInt32(out uint n) || n > int.MaxValue)
            {
                return null;
            }

            layout = n == 0 ? layout : layout.Add(Collection, XmlText.Number((long)n));
        }

        error = null;
        return layout;
    }

    /// <summary>规整的排版表 → 文字引擎的 <see cref="FontProp"/>（缺的键取缺省）。</summary>
    public static FontProp Prop(ImmutableSortedDictionary<string, string> layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var prop = new FontProp(layout.TryGetValue(Size, out string? s) ? float.Parse(s, CultureInfo.InvariantCulture) : 10f);
        if (layout.TryGetValue(CharGap, out string? cg))
        {
            prop.CharGap = int.Parse(cg, CultureInfo.InvariantCulture);
        }

        if (layout.TryGetValue(LineGap, out string? lg))
        {
            prop.LineGap = int.Parse(lg, CultureInfo.InvariantCulture);
        }

        if (layout.TryGetValue(Boldness, out string? b))
        {
            prop.Boldness = float.Parse(b, CultureInfo.InvariantCulture);
        }

        if (layout.TryGetValue(Skew, out string? k))
        {
            prop.Skew = float.Parse(k, CultureInfo.InvariantCulture);
        }

        prop.AlignHorizontal = layout.GetValueOrDefault(AlignH) switch
        {
            "left" => HorizontalAlign.Left,
            "right" => HorizontalAlign.Right,
            _ => HorizontalAlign.Center,
        };
        prop.AlignVertical = layout.GetValueOrDefault(AlignV) switch
        {
            "top" => VerticalAlign.Top,
            "bottom" => VerticalAlign.Bottom,
            _ => VerticalAlign.Center,
        };
        if (layout.TryGetValue(Collection, out string? n))
        {
            prop.CollectionNumber = uint.Parse(n, CultureInfo.InvariantCulture);
        }

        return prop;
    }

    /// <summary>字体集序号超出该字体的字体数时的拒绝文字；合格（或字体读不出，由编译报错）为 null。</summary>
    public static string? CollectionError(byte[] font, ImmutableSortedDictionary<string, string> layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (!layout.TryGetValue(Collection, out string? n))
        {
            return null;
        }

        int count = TextShape.CollectionCount(font);
        return count > 0 && uint.Parse(n, CultureInfo.InvariantCulture) >= (uint)count
            ? "Text collection must be 0.." + (count - 1).ToString(CultureInfo.InvariantCulture) + " for this font."
            : null;
    }
}
