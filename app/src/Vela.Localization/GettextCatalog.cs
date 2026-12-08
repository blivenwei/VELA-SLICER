using System.Buffers.Binary;
using System.Text;

namespace Vela.Localization;

public sealed class GettextCatalog
{
    private const uint Magic = 0x950412de;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Dictionary<string, string[]> messages;
    private readonly PluralRule plurals;
    private GettextCatalog(Dictionary<string, string[]> messages, PluralRule plurals)
    { this.messages = messages; this.plurals = plurals; }
    public int Count => messages.Count;
    public static GettextCatalog Empty { get; } = new(new(StringComparer.Ordinal), PluralRule.Parse("n != 1", 2));

    public static GettextCatalog Read(byte[] bytes)
    {
        if (bytes.Length is < 28 or > 32 * 1024 * 1024) throw new InvalidDataException("Invalid MO catalog size.");
        bool bigEndian = BinaryPrimitives.ReadUInt32LittleEndian(bytes) == 0xde120495;
        uint ReadUInt(int offset) => bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset, 4))
            : BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));
        if (ReadUInt(0) != Magic || ReadUInt(4) >> 16 > 1) throw new InvalidDataException("Unsupported MO catalog.");
        uint count = ReadUInt(8), originals = ReadUInt(12), translations = ReadUInt(16);
        if (count > 100_000 || (ulong)originals + (ulong)count * 8 > (ulong)bytes.Length
            || (ulong)translations + (ulong)count * 8 > (ulong)bytes.Length)
            throw new InvalidDataException("Invalid MO string table.");
        string ReadString(uint table, uint index)
        {
            int entry = checked((int)(table + index * 8));
            uint length = ReadUInt(entry), offset = ReadUInt(entry + 4);
            if ((ulong)offset + length >= (ulong)bytes.Length || bytes[(int)((ulong)offset + length)] != 0)
                throw new InvalidDataException("Invalid MO string bounds.");
            try { return Utf8.GetString(bytes, (int)offset, (int)length); }
            catch (DecoderFallbackException e) { throw new InvalidDataException("MO catalog must use UTF-8.", e); }
        }
        var messages = new Dictionary<string, string[]>(StringComparer.Ordinal);
        string header = "";
        for (uint i = 0; i < count; i++)
        {
            string key = ReadString(originals, i), value = ReadString(translations, i);
            if (key.Length == 0) header = value;
            int plural = key.IndexOf('\0');
            if (plural >= 0) key = key[..plural];
            if (!messages.TryAdd(key, value.Split('\0'))) throw new InvalidDataException("Duplicate MO message.");
        }
        int nplurals = 2; string expression = "n != 1";
        foreach (string line in header.Split('\n'))
        {
            if (line.StartsWith("Content-Type:", StringComparison.OrdinalIgnoreCase)
                && !line.Contains("charset=UTF-8", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("MO catalog must use UTF-8.");
            if (!line.StartsWith("Plural-Forms:", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (string part in line["Plural-Forms:".Length..].Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                int equals = part.IndexOf('=');
                if (equals < 0) throw new InvalidDataException("Invalid MO plural header.");
                string name = part[..equals].Trim(), value = part[(equals + 1)..].Trim();
                if (name == "nplurals")
                { if (!int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out nplurals)) throw new InvalidDataException("Invalid plural count."); }
                else if (name == "plural") expression = value;
            }
        }
        return new(messages, PluralRule.Parse(expression, nplurals));
    }

    private string[]? Find(string source, string? context)
    {
        if (source.Length == 0) return null; // Empty msgid is catalog metadata, never a visible label.
        string key = context is null ? source : context + '\u0004' + source;
        return messages.TryGetValue(key, out var values) ? values : null;
    }

    public string Get(string source, string? context = null) => TryGet(source, context, out var value) ? value : source;

    public bool TryGet(string source, string? context, out string value)
    {
        var values = Find(source, context);
        value = values is { Length: > 0 } && values[0].Length > 0 ? values[0] : source;
        return values is { Length: > 0 } && values[0].Length > 0;
    }

    public string GetPlural(string singular, string plural, long count, string? context = null)
    {
        var values = Find(singular, context);
        int index = plurals.Evaluate(count);
        return values is not null && index < values.Length && values[index].Length > 0
            ? values[index] : count == 1 ? singular : plural;
    }
}
