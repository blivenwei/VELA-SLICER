using System;
using System.Globalization;
using System.Text;
using SlicerNet.Core.Session;

namespace SlicerNet.Core.Mdl.ThreeMf.Write;

/// <summary>
/// 逐层自定义 G-code 条目 <c>Metadata/custom_gcode_per_layer.xml</c>〔Lix 3bd21e04 <c>bbs_3mf.cpp</c>：原版一切写包都由模型的 <c>plates_custom_gcodes</c>
/// 重写〕：按盘记录次序，带条目的盘各写一个 <c>&lt;plate&gt;</c>；没有盘带条目时不写。
/// <c>gcode</c> 属性：暂停取 <c>machine_pause_gcode</c>、模板取 <c>template_custom_gcode</c>（由 <paramref name="configText"/>
/// 给出写包所用配置的原文值，缺省为会话配置）、换料为 <c>tool_change</c>，其余为 <c>extra</c>。
/// 会话没有盘记录（读入器合成的那一块盘）时照源包原文拷贝；该盘的条目（<see cref="DocumentState.SyntheticPlateGcodes"/>）改过时重写为盘 1。
/// </summary>
public sealed class CustomGcodeParts(Func<string, string>? configText = null) : IPartPolicy
{
    private const string EntryName = "Metadata/custom_gcode_per_layer.xml";

    public string Name => "custom-gcode-per-layer";

    public bool Claims(string entryName) => string.Equals(entryName, EntryName, StringComparison.OrdinalIgnoreCase);

    public void Write(PackageWriteContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        DocumentState state = context.State;
        if (state.Plates.IsEmpty)
        {
            if (state.SyntheticPlateGcodes is { } synthetic && !ReferenceEquals(synthetic, state.Origin?.SyntheticPlateGcodes))
            {
                DocumentState view = state with { Plates = [new DocumentPlate(0, string.Empty, false, DocumentState.EmptySettings) { CustomGcodes = synthetic }] };
                context.AddEntry(EntryName, Encoding.UTF8.GetBytes(Build(view, configText ?? (key => SessionText(state.Config, key)))!));
                return;
            }

            foreach (string name in context.SourceEntryNames)
            {
                if (Claims(name) && context.TryReadSourceEntry(name, out byte[] bytes))
                {
                    context.AddEntry(name, bytes);
                    return;
                }
            }

            return;
        }

        if (Build(context.State, configText ?? (key => SessionText(context.State.Config, key))) is { } xml)
        {
            context.AddEntry(EntryName, Encoding.UTF8.GetBytes(xml));
        }
    }

    /// <summary>条目全文；没有盘带条目时 null。</summary>
    internal static string? Build(DocumentState state, Func<string, string> configText)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < state.Plates.Length; i++)
        {
            if (state.Plates[i].CustomGcodes is not { } info)
            {
                continue;
            }

            sb.Append("<plate>\n<plate_info id=\"").Append((i + 1).ToString(CultureInfo.InvariantCulture)).Append("\"/>\n");
            foreach (CustomGcodeItem item in info.Items)
            {
                string gcode = item.Type switch
                {
                    CustomGcodeItem.PausePrint => configText("machine_pause_gcode"),
                    CustomGcodeItem.Template => configText("template_custom_gcode"),
                    CustomGcodeItem.ToolChange => "tool_change",
                    _ => item.Extra,
                };
                sb.Append("<layer top_z=\"").Append(Number(item.PrintZ))
                    .Append("\" type=\"").Append(item.Type.ToString(CultureInfo.InvariantCulture))
                    .Append("\" extruder=\"").Append(item.Extruder.ToString(CultureInfo.InvariantCulture))
                    .Append("\" color=\"").Append(Escape(item.Color))
                    .Append("\" extra=\"").Append(Escape(item.Extra))
                    .Append("\" gcode=\"").Append(Escape(gcode)).Append("\"/>\n");
            }

            string mode = info.Mode switch
            {
                CustomGcodeMode.SingleExtruder => "SingleExtruder",
                CustomGcodeMode.MultiAsSingle => "MultiAsSingle",
                _ => "MultiExtruder",
            };
            sb.Append("<mode value=\"").Append(mode).Append("\"/>\n</plate>\n");
        }

        return sb.Length == 0 ? null : "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<custom_gcodes_per_layer>\n" + sb.ToString() + "</custom_gcodes_per_layer>";
    }

    /// <summary>由写包所写的工程配置（<c>project_settings.config</c> 的 JSON 字节）取键的原文〔原版 project-save 以 <c>project_global_config_for_save</c>
    /// 的结果为写包配置〕；没有工程配置、没有该键或不是字符串时为空串。</summary>
    public static Func<string, string> SettingsText(byte[]? settings)
    {
        var values = new System.Collections.Generic.Dictionary<string, string>(StringComparer.Ordinal);
        if (settings is not null)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(settings);
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    foreach (string key in (string[])["machine_pause_gcode", "template_custom_gcode"])
                    {
                        if (doc.RootElement.TryGetProperty(key, out System.Text.Json.JsonElement v) && v.ValueKind == System.Text.Json.JsonValueKind.String)
                        {
                            values[key] = v.GetString()!;
                        }
                    }
                }
            }
            catch (System.Text.Json.JsonException)
            {
            }
        }

        return key => values.TryGetValue(key, out string? v) ? v : string.Empty;
    }

    /// <summary>会话配置中键的原文（规范写法为 C 风格转义的字符串）；没有或读不成时为空串。</summary>
    internal static string SessionText(SessionConfig config, string key) =>
        config.TryGet(key, out string canonical) && SlicerNet.Core.Config.ConfigTextCodec.TryUnescapeCStyle(canonical, out string raw) ? raw : string.Empty;

    /// <summary>
    /// property_tree 写双精度：17 位有效数字，同 <c>%.17g</c>（量级 −4..16 为定点、去尾零；更小时为指数写法 <c>d.ddde-XX</c>，指数至少两位）。
    /// 非有限值与 |v| ≥ 2^53（读入的层高不会出现）按往返记号写。
    /// </summary>
    internal static string Number(double v)
    {
        if (!double.IsFinite(v) || Math.Abs(v) >= 9007199254740992.0)
        {
            return double.IsFinite(v) ? XmlText.Number(v) : SlicerNet.Core.Numerics.ShortestDecimal.ToText(v);
        }

        Span<byte> buf = stackalloc byte[SlicerNet.Core.Numerics.NumberFormatter.MaxSignificantLength];
        int n = SlicerNet.Core.Numerics.NumberFormatter.FormatSignificant(v, 17, buf);
        string text = Encoding.ASCII.GetString(buf[..n]);
        string sign = text.StartsWith('-') ? "-" : string.Empty;
        string body = text[sign.Length..];
        if (!body.StartsWith("0.0000", StringComparison.Ordinal))
        {
            return text;
        }

        string fraction = body[2..];
        int zeros = fraction.Length - fraction.TrimStart('0').Length;
        string digits = fraction[zeros..];
        string mantissa = digits.Length > 1 ? digits[..1] + "." + digits[1..] : digits;
        return sign + mantissa + "e-" + (zeros + 1).ToString("00", CultureInfo.InvariantCulture);
    }

    /// <summary>property_tree <c>write_xml</c> 的属性转义：<c>&amp; &lt; &gt; " '</c> 五个，其余原样（换行不转）。</summary>
    private static string Escape(string s)
    {
        if (s.AsSpan().IndexOfAny("&<>\"'") < 0)
        {
            return s;
        }

        var sb = new StringBuilder(s.Length + 16);
        foreach (char c in s)
        {
            sb.Append(c switch
            {
                '&' => "&amp;",
                '<' => "&lt;",
                '>' => "&gt;",
                '"' => "&quot;",
                '\'' => "&apos;",
                _ => c.ToString(),
            });
        }

        return sb.ToString();
    }
}
