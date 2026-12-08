using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using SlicerNet.Core.Mdl.Zip;

namespace SlicerNet.Core.Mdl.ThreeMf.Write;

/// <summary>颜色来源里的一种耗材（应用 <c>ColourSourceFilament</c>）。</summary>
public sealed record ColourSourceFilament(string Name, string Type, string Colour, string Vendor);

/// <summary>工程的颜色来源（应用 <c>ProjectColourSource</c>）：外来工程转成 U1 工程前的打印机与耗材名、类型、颜色，只作工程里的引用，不选喷头、不改打印设置。</summary>
public sealed record ColourSource(int SchemaVersion, string Printer, IReadOnlyList<ColourSourceFilament> Filaments, bool JunctionWasSpecified)
{
    /// <summary>按应用的读法（System.Text.Json Web 缺省：属性名不分大小写、数字可写成字符串、未知属性不管）读一个 JSON 对象；形状不对或不合 <see cref="Valid"/> 时 null。</summary>
    public static ColourSource? Read(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        int schema = 0;
        string? printer = null;
        List<ColourSourceFilament>? filaments = null;
        bool junction = false;
        foreach (JsonProperty p in value.EnumerateObject())
        {
            if (Is(p, "schemaVersion"))
            {
                if (!Int(p.Value, out schema))
                {
                    return null;
                }
            }
            else if (Is(p, "printer"))
            {
                if (!Text(p.Value, out printer))
                {
                    return null;
                }
            }
            else if (Is(p, "filaments"))
            {
                filaments = null;
                if (p.Value.ValueKind == JsonValueKind.Array)
                {
                    filaments = [];
                    foreach (JsonElement f in p.Value.EnumerateArray())
                    {
                        if (Filament(f) is not { } filament)
                        {
                            return null;
                        }

                        filaments.Add(filament);
                    }
                }
                else if (p.Value.ValueKind != JsonValueKind.Null)
                {
                    return null;
                }
            }
            else if (Is(p, "junctionWasSpecified"))
            {
                if (p.Value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    return null;
                }

                junction = p.Value.GetBoolean();
            }
        }

        if (printer is null || filaments is null)
        {
            return null;
        }

        var source = new ColourSource(schema, printer, filaments, junction);
        return source.Valid ? source : null;
    }

    /// <summary>应用 <c>ProjectColourSourceArchive.Valid</c> 的界限。</summary>
    public bool Valid
    {
        get
        {
            if (SchemaVersion != 1 || Printer.Length > 512 || Filaments.Count is 0 or > 256)
            {
                return false;
            }

            foreach (ColourSourceFilament f in Filaments)
            {
                if (f.Name.Length > 512 || f.Type.Length > 128 || f.Colour.Length > 32 || f.Vendor.Length > 128)
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>写进工程的字节：同应用 JsonSerializer 的 Web 缺省（驼峰名、不缩进、缺省转义）。</summary>
    public byte[] ToJson()
    {
        using var m = new MemoryStream();
        using (var w = new Utf8JsonWriter(m))
        {
            w.WriteStartObject();
            w.WriteNumber("schemaVersion", SchemaVersion);
            w.WriteString("printer", Printer);
            w.WriteStartArray("filaments");
            foreach (ColourSourceFilament f in Filaments)
            {
                w.WriteStartObject();
                w.WriteString("name", f.Name);
                w.WriteString("type", f.Type);
                w.WriteString("colour", f.Colour);
                w.WriteString("vendor", f.Vendor);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteBoolean("junctionWasSpecified", JunctionWasSpecified);
            w.WriteEndObject();
        }

        return m.ToArray();
    }

    private static ColourSourceFilament? Filament(JsonElement f)
    {
        if (f.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        string? name = null;
        string? type = null;
        string? colour = null;
        string? vendor = string.Empty;
        foreach (JsonProperty p in f.EnumerateObject())
        {
            bool ok = true;
            if (Is(p, "name"))
            {
                ok = Text(p.Value, out name);
            }
            else if (Is(p, "type"))
            {
                ok = Text(p.Value, out type);
            }
            else if (Is(p, "colour"))
            {
                ok = Text(p.Value, out colour);
            }
            else if (Is(p, "vendor"))
            {
                ok = Text(p.Value, out vendor);
            }

            if (!ok)
            {
                return null;
            }
        }

        return name is null || type is null || colour is null || vendor is null ? null : new ColourSourceFilament(name, type, colour, vendor);
    }

    private static bool Is(JsonProperty p, string name) => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase);

    // 字符串或 null（null 由调用方判为不合）。
    private static bool Text(JsonElement e, out string? text)
    {
        text = e.ValueKind == JsonValueKind.String ? e.GetString() : null;
        return e.ValueKind is JsonValueKind.String or JsonValueKind.Null;
    }

    private static bool Int(JsonElement e, out int value)
    {
        value = 0;
        return e.ValueKind switch
        {
            JsonValueKind.Number => e.TryGetInt32(out value),
            JsonValueKind.String => int.TryParse(e.GetString(), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out value),
            _ => false,
        };
    }
}

/// <summary>
/// 工程保存的 <c>Metadata/u1_colour_transfer.json</c>〔应用 Worker ProjectColourTransfer.Preserve〕：请求给了颜色来源时写它；
/// 没给时取源包的这一条目（校验后重写），源包没有就由源包 project_settings 的耗材名、类型、颜色、厂商与打印机名生成；都没有不写。
/// 源包的条目不合时整次保存回 <c>Unsupported</c>（<see cref="Problem"/>）。
/// </summary>
public sealed class ColourSourceParts : IPartPolicy
{
    public const string EntryName = "Metadata/u1_colour_transfer.json";
    private const string ProjectSettingsEntry = "Metadata/project_settings.config";

    private readonly ColourSource? requested;

    public ColourSourceParts(ColourSource? requested) => this.requested = requested;

    /// <summary>源包颜色来源不合时的应答文字；写包随之失败。</summary>
    public string? Problem { get; private set; }

    public string Name => "colour-source";

    public bool Claims(string entryName) => PartNames.FoldAscii(entryName) == PartNames.FoldAscii(EntryName);

    public void Write(PackageWriteContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        ColourSource? identity = requested;
        if (identity is null)
        {
            try
            {
                identity = FromSource(context);
            }
            catch (InvalidDataException e)
            {
                Problem = e.Message;
                throw new ThreeMfWriteException(e.Message, e);
            }
            catch (JsonException e)
            {
                Problem = e.Message;
                throw new ThreeMfWriteException(e.Message, e);
            }
        }

        if (identity is not null)
        {
            context.AddEntry(EntryName, identity.ToJson());
        }
    }

    // 应用 ProjectColourSourceArchive.Read 的次序与文字。
    private static ColourSource? FromSource(PackageWriteContext context)
    {
        int count = 0;
        foreach (string name in context.SourceEntryNames)
        {
            count += string.Equals(name, EntryName, StringComparison.Ordinal) ? 1 : 0;
        }

        if (count > 1)
        {
            throw new InvalidDataException("Duplicate colour source metadata.");
        }

        if (count == 1 && context.TryReadSourceEntry(EntryName, out byte[] provenance))
        {
            if (provenance.LongLength > 256 * 1024)
            {
                throw new InvalidDataException("Colour source metadata exceeds its budget.");
            }

            using JsonDocument doc = JsonDocument.Parse(provenance);
            return ColourSource.Read(doc.RootElement) ?? throw new InvalidDataException("Invalid colour source metadata.");
        }

        if (!context.TryReadSourceEntry(ProjectSettingsEntry, out byte[] settings))
        {
            return null;
        }

        if (settings.LongLength > 4 * 1024 * 1024)
        {
            throw new InvalidDataException("Source settings exceed their budget.");
        }

        using JsonDocument json = JsonDocument.Parse(settings);
        JsonElement root = json.RootElement;
        string[] names = Items(root, "filament_settings_id");
        string[] types = Items(root, "filament_type");
        string[] colours = Items(root, "filament_colour");
        string[] vendors = Items(root, "filament_vendor");
        if (names.Length == 0)
        {
            return null;
        }

        string printer = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("printer_settings_id", out JsonElement p) && p.ValueKind == JsonValueKind.String ? p.GetString()! : string.Empty;
        var filaments = new List<ColourSourceFilament>(names.Length);
        for (int i = 0; i < names.Length; i++)
        {
            filaments.Add(new ColourSourceFilament(names[i], i < types.Length ? types[i] : string.Empty, i < colours.Length ? colours[i] : string.Empty, i < vendors.Length ? vendors[i] : string.Empty));
        }

        bool junction = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("machine_max_junction_deviation", out _);
        var source = new ColourSource(1, printer, filaments, junction);
        return source.Valid ? source : throw new InvalidDataException("Invalid source material references.");
    }

    private static string[] Items(JsonElement root, string key)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty(key, out JsonElement value) || value.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var items = new List<string>();
        foreach (JsonElement x in value.EnumerateArray())
        {
            items.Add(x.ValueKind == JsonValueKind.String ? x.GetString() ?? string.Empty : throw new InvalidDataException("Invalid source material value."));
        }

        return [.. items];
    }
}
